using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.Reports;
using Office.Server.Services;

namespace Office.Server.Assistant.Connectors;

/// <summary>
/// «Отчёты франчайзи»: тот же FranchiseeReportBuilder и те же правила, что ReportsController.GetFranchiseeReport:
/// роль ReportsFranchisee, только точки пользователя с кодом R-Keeper, период не длиннее MaxPeriodDays.
/// Модели уходит не таблица, а итоги, сведённые на сервере.
/// </summary>
public sealed class FranchiseeReportsConnector(
    RKNETDBContext db,
    GlobalService global,
    FranchiseeReportBuilder reports,
    TimeProvider clock) : IAssistantConnector
{
    public const string ReportTool = "franchisee_report";
    public const string Day = "day";
    private const int MaxGroups = 80;

    private static readonly TimeZoneInfo Moscow = ResolveMoscow();

    /// <summary>Как сворачивать отчёт по умолчанию: по каким колонкам группировать.</summary>
    private static readonly Dictionary<string, string[]> DefaultGroups = new()
    {
        ["sales"] = ["product"],
        ["returns"] = ["product"],
        ["inventory"] = ["product"],
        ["write-offs"] = ["product", "currency"],
        ["aggregators"] = ["aggregator", "product"],
        ["defects"] = ["product", "reason"],
        ["shipment"] = ["nomenclature"],
        ["prices"] = ["nomenclature", "article"],
    };

    public string Title => "Отчёты франчайзи";

    public string Instructions =>
        "Данные R-Keeper и 1С по точкам сотрудника: " +
        string.Join("; ", FranchiseeReportBuilder.Definitions.Select(x => $"{x.Code} — {x.Title.ToLowerInvariant()}")) +
        $". Период не длиннее {FranchiseeReportBuilder.MaxPeriodDays + 1} дней. Функция возвращает итоги, сгруппированные " +
        "по колонкам group_by (по умолчанию по товару); group_by=[\"day\"] даёт динамику по дням. Колонка «Цена» в продажах, " +
        "возвратах и списаниях это сумма строки со скидкой, её сумма по группе и есть выручка. Для сравнения периодов или точек " +
        "вызови функцию несколько раз.";

    public IReadOnlyList<AssistantToolDefinition> Tools { get; } =
    [
        new(ReportTool,
            "Строит отчёт франчайзи по одной точке сотрудника и возвращает итоги по группам: количество, суммы, число строк.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["report"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray(FranchiseeReportBuilder.Definitions.Select(x => (JsonNode)JsonValue.Create(x.Code)!).ToArray()),
                    },
                    ["location"] = new JsonObject { ["type"] = "string", ["description"] = "Часть названия точки сотрудника" },
                    ["date_from"] = new JsonObject { ["type"] = "string", ["description"] = "yyyy-MM-dd; для prices не нужен" },
                    ["date_to"] = new JsonObject { ["type"] = "string", ["description"] = "yyyy-MM-dd включительно; для prices не нужен" },
                    ["group_by"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "Колонки группировки и/или \"day\". Пусто = по умолчанию для отчёта",
                    },
                },
                ["required"] = new JsonArray("report", "location"),
            }),
    ];

    public Task<bool> IsAvailableAsync(AssistantToolContext context, CancellationToken cancellationToken) =>
        Task.FromResult(context.User.IsInRole(ReportRoles.Franchisee));

    public string Describe(AssistantToolCall call)
    {
        var report = FranchiseeReportBuilder.Find(AssistantArguments.String(call, "report"));
        var location = AssistantArguments.String(call, "location");
        return $"Строю отчёт «{report?.Title ?? "франчайзи"}»" + (string.IsNullOrWhiteSpace(location) ? "" : $": {location}");
    }

    public async Task<string> ExecuteAsync(AssistantToolCall call, AssistantToolContext context, CancellationToken cancellationToken)
    {
        var report = FranchiseeReportBuilder.Find(AssistantArguments.String(call, "report"));
        if (report is null)
            return AssistantConnectors.Error("Неизвестный отчёт. Доступны: " + string.Join(", ", FranchiseeReportBuilder.Definitions.Select(x => x.Code)) + ".");

        // Те же точки, что в разделе: свои действующие и только с кодом R-Keeper.
        var locations = (await global.GetUserLocationsAsync(context.UserId, cancellationToken)).Where(x => x.RKCode != null).ToList();
        var query = AssistantArguments.String(call, "location")?.Trim() ?? "";
        var matches = locations.Where(x => x.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (x.AltName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        var exact = matches.Where(x => string.Equals(x.Name, query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) matches = exact;
        if (query.Length == 0 || matches.Count == 0)
            return AssistantConnectors.Error($"Укажи точку сотрудника. Его точки: {string.Join(", ", locations.Select(x => x.Name))}.");
        if (matches.Count > 1)
            return AssistantConnectors.Error($"Под «{query}» подходят несколько точек: {string.Join(", ", matches.Select(x => x.Name))}. Уточни.");
        var location = matches[0];

        var start = default(DateTime);
        var endExclusive = default(DateTime);
        string? period = null;
        if (report.UsesPeriod)
        {
            var from = AssistantArguments.Date(call, "date_from");
            var to = AssistantArguments.Date(call, "date_to");
            if (from is null || to is null || from > to)
                return AssistantConnectors.Error("Нужны date_from и date_to в формате yyyy-MM-dd, начало не позже конца.");
            if (to.Value.DayNumber - from.Value.DayNumber > FranchiseeReportBuilder.MaxPeriodDays)
                return AssistantConnectors.Error($"Период не длиннее {FranchiseeReportBuilder.MaxPeriodDays + 1} дней: разбей на части.");
            start = from.Value.ToDateTime(TimeOnly.MinValue);
            endExclusive = to.Value.AddDays(1).ToDateTime(TimeOnly.MinValue);
            period = $"{from:dd.MM.yyyy}–{to:dd.MM.yyyy}";
        }

        int? obd = null;
        if (report.Uses1C)
        {
            if (!reports.Is1CConfigured)
                return AssistantConnectors.Error("Подключение к базе отчётов 1С не настроено, данных 1С нет.");
            obd = await db.LocationVersions.AsNoTracking()
                .Where(x => x.LocationGuid == location.Guid && x.Actual == 1 && x.OBD != null)
                .OrderByDescending(x => x.VersionStartDate)
                .Select(x => x.OBD)
                .FirstOrDefaultAsync(cancellationToken);
            if (obd is null)
                return AssistantConnectors.Error("У точки не заполнен код 1С (OBD), данные 1С получить нельзя.");
        }

        var now = TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, Moscow);
        var data = await reports.BuildAsync(report, location.RKCode!.Value, obd, start, endExclusive, now, cancellationToken);
        context.AddSource("Отчёты франчайзи", "/Reports/Franchisee");

        var groupBy = GroupBy(call) ?? DefaultGroups.GetValueOrDefault(report.Code) ?? [];
        var summary = Summarize(data, groupBy, MaxGroups);
        return JsonSerializer.Serialize(new { report = report.Title, location = location.Name, period, summary }, AssistantConnectors.Json);
    }

    private static string[]? GroupBy(AssistantToolCall call) =>
        AssistantArguments.Parse(call)?["group_by"] is JsonArray array && array.Count > 0
            ? array.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToArray()
            : null;

    /// <summary>
    /// Сворачивает таблицу отчёта: группы по текстовым колонкам и/или дню, в каждой сумма числовых колонок и число строк.
    /// Группы упорядочены по первой денежной колонке (иначе по первой числовой) по убыванию.
    /// </summary>
    public static JsonObject Summarize(FranchiseeReportData data, IReadOnlyList<string> groupBy, int maxGroups)
    {
        var textKeys = data.Columns.Where(x => x.Type == "text").Select(x => x.Key).ToHashSet();
        var dateKey = data.Columns.FirstOrDefault(x => x.Type == "datetime")?.Key;
        var unknown = groupBy.Where(x => !textKeys.Contains(x) && !(x == Day && dateKey != null)).ToList();
        if (unknown.Count > 0)
        {
            var allowed = textKeys.Concat(dateKey != null ? [Day] : []);
            return new JsonObject { ["error"] = $"Нельзя группировать по {string.Join(", ", unknown)}. Можно: {string.Join(", ", allowed)}." };
        }

        var numeric = data.Columns.Where(x => x.Type is "number" or "money").ToList();
        var orderKey = (numeric.FirstOrDefault(x => x.Type == "money") ?? numeric.FirstOrDefault())?.Key;
        var labels = data.Columns.ToDictionary(x => x.Key, x => x.Label);

        string KeyPart(Dictionary<string, object?> row, string column) => column == Day
            ? (row.GetValueOrDefault(dateKey!)?.ToString() is { Length: >= 10 } date ? date[..10] : "")
            : row.GetValueOrDefault(column)?.ToString() ?? "";

        var groups = data.Rows
            .GroupBy(row => string.Join("\u001f", groupBy.Select(column => KeyPart(row, column))))
            .Select(group =>
            {
                var first = group.First();
                var node = new JsonObject();
                foreach (var column in groupBy)
                    node[column == Day ? "day" : labels[column]] = KeyPart(first, column);
                foreach (var column in numeric)
                    node[labels[column.Key]] = Math.Round(group.Sum(row => ToDecimal(row.GetValueOrDefault(column.Key))), 2);
                node["строк"] = group.Count();
                var day = groupBy.Contains(Day) ? KeyPart(first, Day) : "";
                return (Node: node, Order: orderKey is null ? 0 : group.Sum(row => ToDecimal(row.GetValueOrDefault(orderKey))), Day: day);
            })
            .OrderBy(x => x.Day, StringComparer.Ordinal)
            .ThenByDescending(x => x.Order)
            .ToList();

        var totals = new JsonObject { ["строк"] = data.Rows.Count };
        foreach (var column in numeric)
            totals[labels[column.Key]] = Math.Round(data.Rows.Sum(row => ToDecimal(row.GetValueOrDefault(column.Key))), 2);

        return new JsonObject
        {
            ["totals"] = totals,
            ["groups_total"] = groups.Count,
            ["note"] = groups.Count > maxGroups ? $"Показаны первые {maxGroups} групп из {groups.Count}." : null,
            ["groups"] = new JsonArray(groups.Take(maxGroups).Select(x => (JsonNode)x.Node).ToArray()),
        };
    }

    private static decimal ToDecimal(object? value) => value switch
    {
        null => 0,
        decimal number => number,
        IConvertible convertible => decimal.TryParse(convertible.ToString(CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
        _ => 0,
    };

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
