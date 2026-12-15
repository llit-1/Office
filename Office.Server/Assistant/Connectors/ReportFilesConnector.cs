using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.KnowledgeLibrary;
using Office.Server.Reports;

namespace Office.Server.Assistant.Connectors;

/// <summary>
/// «Другие отчёты»: файлы из корня сетевой папки, как в ReportsController.BrowseFiles (роль ReportsOther,
/// без вложенных папок, без скрытых и системных). Файл читается тем же извлечением текста, что вложения чата.
/// </summary>
public sealed class ReportFilesConnector(RKNETDBContext db, IOptions<AssistantOptions> options, ILogger<ReportFilesConnector> logger)
    : IAssistantConnector
{
    public const string ListTool = "report_files_list";
    public const string ReadTool = "report_files_read";

    private static readonly TimeZoneInfo Moscow = ResolveMoscow();

    public string Title => "Другие отчёты";

    public string Instructions =>
        "Файлы отчётов из сетевой папки (Excel, Word, PDF). Сначала посмотри список report_files_list, затем прочитай " +
        "нужный файл report_files_read. Из большой таблицы приходит только начало; если нужна дальше, проси part=1, 2 и т. д. " +
        "Если вывод сделан не по всему файлу, скажи об этом.";

    public IReadOnlyList<AssistantToolDefinition> Tools { get; } =
    [
        new(ListTool, "Список файлов в папке «Другие отчёты»: имя, размер, дата изменения (по Москве).",
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }),
        new(ReadTool, "Текст файла из папки «Другие отчёты» частями.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["file"] = new JsonObject { ["type"] = "string", ["description"] = "Имя файла из списка" },
                    ["part"] = new JsonObject { ["type"] = "integer", ["description"] = "Номер части с 0" },
                },
                ["required"] = new JsonArray("file"),
            }),
    ];

    public Task<bool> IsAvailableAsync(AssistantToolContext context, CancellationToken cancellationToken) =>
        Task.FromResult(context.User.IsInRole(ReportRoles.Other));

    public string Describe(AssistantToolCall call) => call.Name == ListTool
        ? "Смотрю папку «Другие отчёты»"
        : $"Читаю отчёт {AssistantArguments.String(call, "file")}";

    public async Task<string> ExecuteAsync(AssistantToolCall call, AssistantToolContext context, CancellationToken cancellationToken)
    {
        // Тот же путь, что в ReportsController.GetFilesRootAsync: общая настройка «Других отчётов».
        var root = ReportSettingsWriter.Clean(await db.OfficeReportSettings.AsNoTracking()
            .Where(x => x.ReportCode == ReportCatalog.Other && x.OfficeUserId == null)
            .Select(x => x.Value)
            .FirstOrDefaultAsync(cancellationToken));
        if (root is null)
            return AssistantConnectors.Error("Папка «Другие отчёты» не настроена.");

        context.AddSource("Другие отчёты", "/Reports/Other");
        try
        {
            if (!Directory.Exists(root))
                return AssistantConnectors.Error("Папка с отчётами не найдена.");
            return call.Name == ListTool ? List(root) : await ReadAsync(root, call, context, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            logger.LogWarning(exception, "Report folder {Path} is unavailable for the assistant.", root);
            return AssistantConnectors.Error("Сетевая папка с отчётами недоступна.");
        }
    }

    private static IEnumerable<FileInfo> VisibleFiles(string root) =>
        new DirectoryInfo(root).EnumerateFiles()
            .Where(file => !file.Attributes.HasFlag(FileAttributes.Hidden)
                && !file.Attributes.HasFlag(FileAttributes.System)
                && !file.Name.StartsWith("~$", StringComparison.Ordinal)
                && KnowledgeLibraryFilePolicy.IsAllowedFile(file.Name));

    private static string List(string root)
    {
        var files = VisibleFiles(root)
            .OrderBy(file => file.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(file => new
            {
                name = file.Name,
                sizeKb = file.Length / 1024,
                modified = TimeZoneInfo.ConvertTimeFromUtc(file.LastWriteTimeUtc, Moscow).ToString("dd.MM.yyyy HH:mm"),
                readable = AssistantFileText.IsSupported(file.Name),
            })
            .ToList();
        return JsonSerializer.Serialize(new { files }, AssistantConnectors.Json);
    }

    private async Task<string> ReadAsync(string root, AssistantToolCall call, AssistantToolContext context, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var name = AssistantArguments.String(call, "file") ?? "";
        // Только файл из списка: без путей, как в разделе.
        var file = VisibleFiles(root).FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        if (file is null)
            return AssistantConnectors.Error("Файла нет в папке. Посмотри список report_files_list.");
        if (!AssistantFileText.IsSupported(file.Name))
            return AssistantConnectors.Error("Этот формат прочитать нельзя.");
        if (file.Length > settings.MaxAttachmentBytes)
            return AssistantConnectors.Error($"Файл больше {settings.MaxAttachmentBytes / 1024 / 1024} МБ, его не прочитать.");

        var part = AssistantArguments.Parse(call)?["part"] is JsonValue value && value.TryGetValue<int>(out var number) ? Math.Max(0, number) : 0;
        var partChars = Math.Min(settings.KnowledgePartChars, Math.Max(0, Math.Min(context.RemainingChars, settings.MaxToolResultChars) - 500));
        if (partChars == 0)
            return AssistantConnectors.Error("Лимит данных на этот ответ исчерпан. Отвечай по уже полученному.");

        var bytes = await File.ReadAllBytesAsync(file.FullName, cancellationToken);
        AssistantFileContent content;
        try
        {
            // Части считаются от начала: файл читается до конца нужной части, лишнее не разворачивается.
            content = AssistantFileText.Extract(bytes, file.Name, settings.KnowledgePartChars * part + partChars);
        }
        catch (AssistantFileException exception)
        {
            return AssistantConnectors.Error(exception.Message);
        }

        var offset = settings.KnowledgePartChars * part;
        if (offset >= content.Text.Length)
            return AssistantConnectors.Error("Такой части нет: файл закончился раньше.");
        var text = content.Text.Substring(offset, Math.Min(partChars, content.Text.Length - offset));
        return JsonSerializer.Serialize(new
        {
            file = file.Name,
            part,
            hasMore = content.Truncated || offset + text.Length < content.Text.Length,
            text,
        }, AssistantConnectors.Json);
    }

    private static TimeZoneInfo ResolveMoscow()
    {
        foreach (var id in new[] { "Russian Standard Time", "Europe/Moscow" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
            }
        }
        return TimeZoneInfo.CreateCustomTimeZone("MSK", TimeSpan.FromHours(3), "MSK", "MSK");
    }
}
