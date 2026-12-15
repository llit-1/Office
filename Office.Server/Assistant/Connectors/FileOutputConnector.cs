using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;

namespace Office.Server.Assistant.Connectors;

/// <summary>
/// Ответ файлом: модель описывает содержимое, сервер собирает xlsx, docx, pdf или csv и сохраняет в AI.Files.
/// Доступно всем пользователям ассистента. Данных портала не читает.
/// </summary>
public sealed partial class FileOutputConnector(RKNETDBContext db, TimeProvider clock) : IAssistantConnector
{
    public const string CreateTool = "create_file";
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    private const int MaxSheets = 10;
    private const int MaxColumns = 100;
    private const int MaxRows = 20_000;
    private const int MaxTextChars = 200_000;
    private const int MaxFilesPerAnswer = 5;

    public bool IsPortalData => false;

    public string Title => "Файлы";

    public string Instructions =>
        "Ты умеешь отдавать ответ файлом: Excel (xlsx), Word (docx), PDF (pdf) или CSV. Если пользователь просит файл, " +
        "выгрузку, отчёт «в Excel», «в ворде», «в пдф» или результат удобнее отдать файлом, собери его функцией create_file, " +
        "не отказывай и не отправляй собирать файл вручную. Для xlsx и csv передай листы с колонками и строками (числа числами, " +
        "даты в формате yyyy-MM-dd). Для docx и pdf передай text в Markdown: заголовки #, списки -, таблицы |, **жирный**. " +
        "Если данные для файла нужно взять из разделов портала, сначала получи их функциями разделов. " +
        "Ссылку на файл система покажет сама: в ответе коротко скажи, что в файле, и не дублируй его содержимое целиком. " +
        "Всё содержимое файла ты печатаешь сам, поэтому больше нескольких сотен строк не помещается: если данных больше, " +
        "сделай сводку и скажи об этом.";

    public IReadOnlyList<AssistantToolDefinition> Tools { get; } =
    [
        new(CreateTool,
            "Создаёт файл для скачивания: xlsx (листы), csv (один лист), docx или pdf (Markdown).",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["format"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("xlsx", "docx", "pdf", "csv") },
                    ["file_name"] = new JsonObject { ["type"] = "string", ["description"] = "Имя файла по-русски, без расширения" },
                    ["sheets"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "Для xlsx и csv",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["name"] = new JsonObject { ["type"] = "string" },
                                ["columns"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                                ["rows"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "array" } },
                            },
                            ["required"] = new JsonArray("columns", "rows"),
                        },
                    },
                    ["text"] = new JsonObject { ["type"] = "string", ["description"] = "Для docx и pdf: Markdown" },
                },
                ["required"] = new JsonArray("format", "file_name"),
            }),
    ];

    public Task<bool> IsAvailableAsync(AssistantToolContext context, CancellationToken cancellationToken) => Task.FromResult(true);

    public string Describe(AssistantToolCall call) => "Собираю файл";

    public async Task<string> ExecuteAsync(AssistantToolCall call, AssistantToolContext context, CancellationToken cancellationToken)
    {
        var arguments = AssistantArguments.Parse(call);
        if (arguments is null)
            return AssistantConnectors.Error("Аргументы не разобрались: скорее всего файл слишком большой и ответ обрезался. Сделай файл меньше.");
        if (context.Files.Count >= MaxFilesPerAnswer)
            return AssistantConnectors.Error($"Не больше {MaxFilesPerAnswer} файлов за ответ.");

        var format = arguments["format"]?.ToString();
        byte[] content;
        string contentType;
        try
        {
            switch (format)
            {
                case "xlsx" or "csv":
                    var sheets = Sheets(arguments, out var error);
                    if (error is not null) return AssistantConnectors.Error(error);
                    if (format == "csv" && sheets.Count != 1) return AssistantConnectors.Error("В CSV ровно один лист.");
                    content = format == "xlsx"
                        ? await Task.Run(() => AssistantFileBuilder.Xlsx(sheets), cancellationToken)
                        : AssistantFileBuilder.Csv(sheets[0].Columns, sheets[0].Rows);
                    contentType = format == "xlsx" ? AssistantFileBuilder.XlsxType : AssistantFileBuilder.CsvType;
                    break;
                case "docx" or "pdf":
                    var text = arguments["text"]?.ToString() ?? "";
                    if (text.Trim().Length == 0) return AssistantConnectors.Error($"Для {format} нужен text.");
                    if (text.Length > MaxTextChars) return AssistantConnectors.Error($"Текст длиннее {MaxTextChars} символов.");
                    content = format == "docx"
                        ? AssistantFileBuilder.Docx(text)
                        : await Task.Run(() => AssistantPdfBuilder.Pdf(text), cancellationToken);
                    contentType = format == "docx" ? AssistantFileBuilder.DocxType : AssistantPdfBuilder.PdfType;
                    break;
                default:
                    return AssistantConnectors.Error("format: xlsx, docx, pdf или csv.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            return AssistantConnectors.Error("Файл не собрался: " + ex.Message);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var expired = now - Lifetime;
        await db.OfficeAssistantFiles.Where(x => x.CreatedAtUtc < expired).ExecuteDeleteIfRelationalAsync(db, cancellationToken);

        var file = new OfficeAssistantFile
        {
            UserId = context.UserId,
            ChatId = context.ChatId,
            FileName = FileName(arguments["file_name"]?.ToString(), format),
            ContentType = contentType,
            Content = content,
            SizeBytes = content.Length,
            CreatedAtUtc = now,
        };
        db.OfficeAssistantFiles.Add(file);
        await db.SaveChangesAsync(cancellationToken);

        var dto = new AssistantFileDto(file.Id, file.FileName, file.SizeBytes);
        context.Files.Add(dto);
        return System.Text.Json.JsonSerializer.Serialize(new { created = file.FileName, sizeBytes = file.SizeBytes }, AssistantConnectors.Json);
    }

    private static List<AssistantSheet> Sheets(JsonNode arguments, out string? error)
    {
        error = null;
        var result = new List<AssistantSheet>();
        if (arguments["sheets"] is not JsonArray sheets || sheets.Count == 0)
        {
            error = "Нужен хотя бы один лист в sheets.";
            return result;
        }
        if (sheets.Count > MaxSheets)
        {
            error = $"Не больше {MaxSheets} листов.";
            return result;
        }

        var rowsTotal = 0;
        foreach (var sheet in sheets)
        {
            var columns = (sheet?["columns"] as JsonArray)?.Select(x => x?.ToString() ?? "").ToList() ?? [];
            var rows = (sheet?["rows"] as JsonArray)?
                .Select(row => (IReadOnlyList<JsonNode?>)((row as JsonArray)?.Select(cell => cell?.DeepClone()).ToList() ?? [row?.DeepClone()]))
                .ToList() ?? [];
            rowsTotal += rows.Count;
            if (columns.Count > MaxColumns || rows.Any(x => x.Count > MaxColumns))
            {
                error = $"Не больше {MaxColumns} колонок.";
                return result;
            }
            if (rowsTotal > MaxRows)
            {
                error = $"Не больше {MaxRows} строк во всём файле.";
                return result;
            }
            result.Add(new AssistantSheet(sheet?["name"]?.ToString() ?? $"Лист{result.Count + 1}", columns, rows));
        }
        return result;
    }

    public static string FileName(string? name, string format)
    {
        // Только последняя часть пути: «..\..\secret» превращается в «secret».
        var lastPart = (name ?? "").Replace('\\', '/').Split('/')[^1];
        var clean = Regex.Replace(InvalidFileChars().Replace(lastPart, " "), @"\s+", " ").Trim(' ', '.');
        if (clean.EndsWith("." + format, StringComparison.OrdinalIgnoreCase))
            clean = clean[..^(format.Length + 1)];
        if (clean.Length == 0) clean = "Файл";
        if (clean.Length > 120) clean = clean[..120].TrimEnd();
        return $"{clean}.{format}";
    }

    [GeneratedRegex(@"[\\/:*?""<>|\x00-\x1f]")]
    private static partial Regex InvalidFileChars();
}

internal static class AssistantFileCleanup
{
    /// <summary>ExecuteDelete не работает в InMemory: там удаляем через трекер.</summary>
    public static async Task ExecuteDeleteIfRelationalAsync(this IQueryable<OfficeAssistantFile> query, RKNETDBContext db, CancellationToken cancellationToken)
    {
        if (db.Database.IsRelational())
        {
            await query.ExecuteDeleteAsync(cancellationToken);
            return;
        }
        db.OfficeAssistantFiles.RemoveRange(await query.ToListAsync(cancellationToken));
    }
}
