using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Office.Server.Assistant;

/// <summary>
/// Функции библиотеки знаний для модели: поиск и чтение. Только чтение OfficeKnowledgeDocuments,
/// только среди документов, которые пользователь мог бы открыть в самой библиотеке.
/// </summary>
public sealed class AssistantKnowledgeTools(AssistantKnowledgeAccess access, IOptions<AssistantOptions> options) : IAssistantConnector
{
    public const string SearchTool = "search_knowledge_library";
    public const string ReadTool = "read_knowledge_document";

    private const int MaxSearchWords = 6;
    private const int MaxSearchResults = 8;
    private const int CandidatesPerWord = 200;
    private const int SnippetRadius = 200;
    private const int MinWordLength = 3;
    private const int StemFrom = 6;

    private static readonly JsonSerializerOptions Json = AssistantConnectors.Json;

    public string Title => "Библиотека знаний";

    IReadOnlyList<AssistantToolDefinition> IAssistantConnector.Tools => Definitions;

    public static readonly IReadOnlyList<AssistantToolDefinition> Definitions =
    [
        new(SearchTool,
            "Поиск по внутренней библиотеке знаний компании: регламенты, инструкции, приказы, справочники. " +
            "Ищет вхождения слов в названии и тексте документов. Передавай 2-5 ключевых слов без предлогов, " +
            "лучше основы слов: «возврат брак поставщ». Ничего не нашлось, попробуй синонимы.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Ключевые слова через пробел" },
                },
                ["required"] = new JsonArray("query"),
            }),
        new(ReadTool,
            "Читает текст документа библиотеки по id из результатов поиска. Длинный документ отдаётся частями, " +
            "номер части начинается с 1.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["document_id"] = new JsonObject { ["type"] = "string" },
                    ["part"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                },
                ["required"] = new JsonArray("document_id"),
            }),
    ];

    /// <summary>Инструкция модели для этого раздела.</summary>
    public const string Instructions =
        "Регламенты, инструкции, приказы и справочники компании. Если вопрос может касаться внутренних правил, " +
        "процессов или документов, сначала поищи в библиотеке и прочитай подходящие документы. Отвечай выжимкой: " +
        "главное, шаги, сроки, ответственные; не переписывай документ и не цитируй большие куски. Если документы " +
        "расходятся, скажи об этом. Не нашёл ответа в библиотеке, прямо скажи и не выдавай общие знания за правила компании.";

    string IAssistantConnector.Instructions => Instructions;

    public async Task<bool> IsAvailableAsync(AssistantToolContext context, CancellationToken cancellationToken) =>
        (await access.GetSectionsAsync(context.User, cancellationToken)).Count > 0;

    public string Describe(AssistantToolCall call)
    {
        if (call.Name != SearchTool)
            return "Читаю документ из библиотеки знаний";
        try
        {
            var query = JsonNode.Parse(call.Arguments)?["query"]?.ToString();
            return string.IsNullOrWhiteSpace(query) ? "Ищу в библиотеке знаний" : $"Ищу в библиотеке знаний: {query}";
        }
        catch (JsonException)
        {
            return "Ищу в библиотеке знаний";
        }
    }

    public async Task<string> ExecuteAsync(AssistantToolCall call, AssistantToolContext context, CancellationToken cancellationToken)
    {
        JsonNode? arguments;
        try
        {
            arguments = JsonNode.Parse(call.Arguments);
        }
        catch (JsonException)
        {
            return Error("Аргументы функции не разобрались как JSON.");
        }

        return call.Name switch
        {
            SearchTool => await SearchAsync(arguments?["query"]?.ToString() ?? "", context.User, context.UserId, cancellationToken),
            ReadTool => await ReadAsync(arguments?["document_id"]?.ToString() ?? "", ReadPart(arguments), context, cancellationToken),
            _ => Error($"Функции {call.Name} нет."),
        };
    }

    /// <summary>Ссылка на папку документа в библиотеке: открыть сам файл по ссылке библиотека не умеет.</summary>
    public static string LibraryUrl(Guid sectionId, string relativePath)
    {
        var slash = relativePath.LastIndexOf('/');
        var folder = slash < 0 ? "" : relativePath[..slash];
        return $"/KnowledgeLibrary?section={sectionId}" + (folder.Length > 0 ? "&path=" + Uri.EscapeDataString(folder) : "");
    }

    /// <summary>Слова запроса для LIKE: короткие отбрасываются, длинные обрезаются до грубой основы.</summary>
    public static IReadOnlyList<string> SearchWords(string query) => query
        .Split([' ', ',', '.', ';', ':', '!', '?', '"', '«', '»', '(', ')', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(word => word.Trim().ToLowerInvariant())
        .Where(word => word.Length >= MinWordLength)
        .Select(word => word.Length >= StemFrom ? word[..^2] : word)
        .Distinct()
        .Take(MaxSearchWords)
        .ToList();

    private async Task<string> SearchAsync(string query, ClaimsPrincipal user, int userId, CancellationToken cancellationToken)
    {
        var words = SearchWords(query);
        if (words.Count == 0)
            return Error("Нужны ключевые слова длиной от трёх букв.");

        var sections = await access.GetSectionsAsync(user, cancellationToken);
        var hits = new List<SearchHit>();
        foreach (var section in sections)
        {
            var documents = (await access.DocumentsAsync(user, userId, section.Id, cancellationToken))
                .Where(x => !x.IsDirectory);
            var matched = new Dictionary<Guid, (DocumentRow Row, List<string> Words)>();

            foreach (var word in words)
            {
                var rows = await documents
                    .Where(x => x.Name.Contains(word) || (x.Content != null && x.Content.Contains(word)))
                    .OrderByDescending(x => x.LastWriteTimeUtc)
                    .Take(CandidatesPerWord)
                    .Select(x => new DocumentRow(x.Id, x.Name, x.RelativePath))
                    .ToListAsync(cancellationToken);
                foreach (var row in rows)
                {
                    if (!matched.TryGetValue(row.Id, out var entry))
                        matched[row.Id] = entry = (row, []);
                    entry.Words.Add(word);
                }
            }

            hits.AddRange(matched.Values.Select(x => new SearchHit(section.Id, section.Title, x.Row, x.Words)));
        }

        var top = hits
            .OrderByDescending(x => x.Words.Count)
            .ThenByDescending(x => x.Words.Count(word => x.Row.Name.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .Take(MaxSearchResults)
            .ToList();
        if (top.Count == 0)
            return JsonSerializer.Serialize(new { found = 0, message = "Ничего не найдено. Попробуй другие слова или синонимы." }, Json);

        var results = new List<object>();
        foreach (var hit in top)
        {
            var documents = await access.DocumentsAsync(user, userId, hit.SectionId, cancellationToken);
            var snippet = await Snippet(documents, hit.Row.Id, hit.Words[0], cancellationToken);
            results.Add(new
            {
                id = hit.Row.Id,
                name = hit.Row.Name,
                section = hit.SectionTitle,
                path = hit.Row.RelativePath,
                matchedWords = hit.Words,
                snippet,
            });
        }

        return JsonSerializer.Serialize(new { found = results.Count, results }, Json);
    }

    private static async Task<string> Snippet(
        IQueryable<Office.Server.DbContexts.RKNETDB.Models.OfficeKnowledgeDocument> documents,
        Guid documentId,
        string word,
        CancellationToken cancellationToken)
    {
        // Кусок вокруг слова режется на стороне SQL: тексты бывают на мегабайты.
        var snippet = await documents
            .Where(x => x.Id == documentId && x.Content != null)
            .Select(x => new { Text = x.Content!, Position = x.Content!.IndexOf(word) })
            .Select(x => new { x.Text, Start = x.Position > SnippetRadius ? x.Position - SnippetRadius : 0 })
            // Длина ограничена остатком текста: SQL Server это прощает, а InMemory в тестах нет.
            .Select(x => x.Text.Substring(x.Start, x.Text.Length - x.Start < SnippetRadius * 3 ? x.Text.Length - x.Start : SnippetRadius * 3))
            .FirstOrDefaultAsync(cancellationToken);
        return string.Join(' ', (snippet ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private async Task<string> ReadAsync(
        string documentIdText,
        int part,
        AssistantToolContext context,
        CancellationToken cancellationToken)
    {
        var user = context.User;
        var userId = context.UserId;
        if (!Guid.TryParse(documentIdText, out var documentId))
            return Error("document_id должен быть id из результатов поиска.");

        var settings = options.Value;
        // Запас на обёртку JSON, чтобы общий предел не обрезал текст посередине.
        var budget = context.RemainingChars - 500;
        if (budget <= 0)
            return Error("Лимит чтения на этот ответ исчерпан. Отвечай по уже прочитанному.");

        foreach (var section in await access.GetSectionsAsync(user, cancellationToken))
        {
            var documents = await access.DocumentsAsync(user, userId, section.Id, cancellationToken);
            var length = Math.Min(Math.Min(settings.KnowledgePartChars, budget), settings.MaxToolResultChars - 500);
            var offset = (part - 1) * settings.KnowledgePartChars;
            var document = await documents
                .Where(x => x.Id == documentId && !x.IsDirectory)
                .Select(x => new
                {
                    x.Id,
                    x.Name,
                    x.RelativePath,
                    Total = x.Content == null ? 0 : x.Content.Length,
                    Text = x.Content == null || x.Content.Length <= offset
                        ? null
                        : x.Content.Substring(offset, x.Content.Length - offset < length ? x.Content.Length - offset : length),
                })
                .FirstOrDefaultAsync(cancellationToken);
            if (document is null)
                continue;

            if (string.IsNullOrWhiteSpace(document.Text))
            {
                return document.Total == 0
                    ? Error("У этого документа нет извлечённого текста (скан, картинка или неподдерживаемый формат).")
                    : Error($"Такой части нет, всего частей: {PartCount(document.Total, settings.KnowledgePartChars)}.");
            }

            context.AddSource(document.Name, LibraryUrl(section.Id, document.RelativePath));

            return JsonSerializer.Serialize(new
            {
                name = document.Name,
                section = section.Title,
                part,
                parts = PartCount(document.Total, settings.KnowledgePartChars),
                text = document.Text,
            }, Json);
        }

        return Error("Документ не найден или недоступен этому пользователю.");
    }

    private static int ReadPart(JsonNode? arguments) =>
        arguments?["part"] is JsonValue value && value.TryGetValue<int>(out var part) && part > 0 ? part : 1;

    private static int PartCount(int total, int partChars) => Math.Max(1, (total + partChars - 1) / partChars);

    private static string Error(string message) => JsonSerializer.Serialize(new { error = message }, Json);

    private sealed record DocumentRow(Guid Id, string Name, string RelativePath);

    private sealed record SearchHit(Guid SectionId, string SectionTitle, DocumentRow Row, List<string> Words);
}
