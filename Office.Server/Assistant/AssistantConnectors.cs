using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace Office.Server.Assistant;

/// <summary>Ссылка на страницу портала, откуда взяты данные ответа. Url внутренний, вида /Раздел?...</summary>
public sealed record AssistantSource(string Title, string Url);

/// <summary>Готовый файл ответа: плитка со ссылкой на скачивание.</summary>
public sealed record AssistantFileDto(int Id, string FileName, int SizeBytes);

/// <summary>Кто спрашивает и что накопилось за один ответ: источники и сколько текста уже отдано модели.</summary>
public sealed class AssistantToolContext(ClaimsPrincipal user, int userId, int charBudget)
{
    public ClaimsPrincipal User { get; } = user;
    public int UserId { get; } = userId;
    public List<AssistantSource> Sources { get; } = [];

    /// <summary>Чат, в котором идёт ответ: к нему привязываются созданные файлы.</summary>
    public int ChatId { get; set; }

    /// <summary>Файлы, собранные за этот ответ.</summary>
    public List<AssistantFileDto> Files { get; } = [];
    public int CharsServed { get; set; }
    public int RemainingChars => Math.Max(0, charBudget - CharsServed);

    public void AddSource(string title, string url)
    {
        if (Sources.All(x => x.Url != url || x.Title != title))
            Sources.Add(new AssistantSource(title, url));
    }
}

/// <summary>
/// Раздел портала, подключённый к чату. Только чтение и только то, что пользователь видит в самом разделе:
/// права проверяются правилами раздела. Разделы с персональными данными (зарплата, пользователи,
/// сотрудники завода, СКУД) не подключаются: данные уходят внешнему провайдеру.
/// </summary>
public interface IAssistantConnector
{
    /// <summary>Данные раздела портала (а не служебная функция вроде сборки файла): от этого зависит общая инструкция.</summary>
    bool IsPortalData => true;

    /// <summary>Название раздела для подсказки модели.</summary>
    string Title { get; }

    /// <summary>Что раздел умеет и как с ним работать: добавляется к системному промпту.</summary>
    string Instructions { get; }

    IReadOnlyList<AssistantToolDefinition> Tools { get; }

    Task<bool> IsAvailableAsync(AssistantToolContext context, CancellationToken cancellationToken);

    /// <summary>Строка статуса в чате, пока функция выполняется.</summary>
    string Describe(AssistantToolCall call);

    /// <summary>Результат для модели текстом (обычно JSON). Ошибки тоже текстом: модель их прочитает.</summary>
    Task<string> ExecuteAsync(AssistantToolCall call, AssistantToolContext context, CancellationToken cancellationToken);
}

/// <summary>Все подключённые разделы: какие доступны пользователю, их функции и вызов по имени.</summary>
public sealed class AssistantConnectors(IEnumerable<IAssistantConnector> connectors, IOptions<AssistantOptions> options)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public const string CommonInstructions =
        "Тебе доступны данные разделов портала через функции, перечисленные ниже. Это ровно то, что этот сотрудник видит " +
        "на портале сам. Если вопрос касается этих данных, получи их функциями, а не угадывай. Отвечай выжимкой по вопросу: " +
        "цифры, выводы, таблица, если она уместна. Не выдумывай данные, которых не вернули функции; если чего-то нет или " +
        "нет доступа, так и скажи. Изменять данные портала ты не можешь (оформлять заказы, править справочники): если просят " +
        "такое, объясни, где это сделать на портале. Это не касается файлов: выгрузку в файл собери функцией create_file. " +
        "Список источников не пиши: система добавит его сама.";

    public async Task<IReadOnlyList<IAssistantConnector>> AvailableAsync(AssistantToolContext context, CancellationToken cancellationToken)
    {
        var available = new List<IAssistantConnector>();
        foreach (var connector in connectors)
        {
            if (await connector.IsAvailableAsync(context, cancellationToken))
                available.Add(connector);
        }
        return available;
    }

    public static string Instructions(IReadOnlyList<IAssistantConnector> available)
    {
        var parts = available.Select(x => x.IsPortalData ? $"Раздел «{x.Title}». {x.Instructions}" : x.Instructions).ToList();
        if (available.Any(x => x.IsPortalData))
            parts.Insert(0, CommonInstructions);
        return string.Join("\n\n", parts);
    }

    public static string Describe(IReadOnlyList<IAssistantConnector> available, AssistantToolCall call) =>
        Owner(available, call)?.Describe(call) ?? "Получаю данные портала";

    public async Task<string> ExecuteAsync(
        IReadOnlyList<IAssistantConnector> available,
        AssistantToolCall call,
        AssistantToolContext context,
        CancellationToken cancellationToken)
    {
        var owner = Owner(available, call);
        if (owner is null)
            return Error($"Функции {call.Name} нет или она недоступна этому пользователю.");
        if (context.RemainingChars == 0)
            return Error("Лимит данных на этот ответ исчерпан. Отвечай по уже полученному.");

        var result = await owner.ExecuteAsync(call, context, cancellationToken);
        var limit = Math.Min(options.Value.MaxToolResultChars, context.RemainingChars);
        if (result.Length > limit)
            result = result[..limit] + "\n…(обрезано: сузь запрос)";
        context.CharsServed += result.Length;
        return result;
    }

    public static string Error(string message) => JsonSerializer.Serialize(new { error = message }, Json);

    private static IAssistantConnector? Owner(IReadOnlyList<IAssistantConnector> available, AssistantToolCall call) =>
        available.FirstOrDefault(connector => connector.Tools.Any(tool => tool.Name == call.Name));
}

/// <summary>Чтение аргументов вызова функции. Неразборчивые аргументы считаются отсутствующими.</summary>
public static class AssistantArguments
{
    public static JsonNode? Parse(AssistantToolCall call)
    {
        try
        {
            return JsonNode.Parse(call.Arguments);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? String(AssistantToolCall call, string name) =>
        Parse(call)?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static DateOnly? Date(AssistantToolCall call, string name) =>
        DateOnly.TryParseExact(String(call, name), "yyyy-MM-dd", out var date) ? date : null;
}
