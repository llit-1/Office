using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;

namespace Office.Server.Assistant.Connectors;

/// <summary>
/// «Торговые точки»: справочник локаций. Раздел открыт роли Location и показывает все точки без фильтра
/// по пользователю (TTController.GetList), поэтому и здесь фильтра нет. Только чтение.
/// </summary>
public sealed class TradePointsConnector(RKNETDBContext db) : IAssistantConnector
{
    public const string Role = "Location";
    public const string FindTool = "trade_points_find";

    private const int MaxResults = 30;

    public string Title => "Торговые точки";

    public string Instructions =>
        "Справочник локаций сети: название, тип, адрес, коды R-Keeper, агрегаторов и ОБД, юрлицо, дата открытия. " +
        "Ищи функцией trade_points_find по части названия, адреса или по коду.";

    public IReadOnlyList<AssistantToolDefinition> Tools { get; } =
    [
        new(FindTool,
            "Находит действующие локации по части названия, адреса, юрлица или по коду (R-Keeper, агрегаторов, ОБД). " +
            "Пустой запрос вернёт первые точки списка и общее число.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Часть названия, адреса, юрлица или код" },
                },
            }),
    ];

    public Task<bool> IsAvailableAsync(AssistantToolContext context, CancellationToken cancellationToken) =>
        Task.FromResult(context.User.IsInRole(Role));

    public string Describe(AssistantToolCall call) => "Смотрю справочник торговых точек";

    public async Task<string> ExecuteAsync(AssistantToolCall call, AssistantToolContext context, CancellationToken cancellationToken)
    {
        var query = AssistantArguments.String(call, "query")?.Trim() ?? "";
        var code = int.TryParse(query, out var parsed) ? parsed : (int?)null;

        var versions = db.LocationVersions.AsNoTracking()
            .Where(x => x.Actual == 1 && x.VersionEndDate == null && x.Location != null);
        if (query.Length > 0)
        {
            versions = versions.Where(x =>
                x.Name.Contains(query)
                || (x.Location!.AltName != null && x.Location.AltName.Contains(query))
                || (x.Address != null && x.Address.Contains(query))
                || (x.Entity != null && x.Entity.Name.Contains(query))
                || (code != null && (x.Location!.RKCode == code || x.Location.AggregatorsCode == code || x.OBD == code)));
        }

        var total = await versions.CountAsync(cancellationToken);
        var rows = await versions
            .OrderBy(x => x.Name)
            .Take(MaxResults)
            .Select(x => new
            {
                guid = x.LocationGuid,
                name = x.Name,
                altName = x.Location!.AltName,
                type = x.Location.LocationType != null ? x.Location.LocationType.Name : null,
                address = x.Address,
                entity = x.Entity != null ? x.Entity.Name : null,
                rkCode = x.Location.RKCode,
                aggregatorsCode = x.Location.AggregatorsCode,
                obd = x.OBD,
                openDate = x.VersionStartDate,
                phone = x.Location.Phone,
            })
            .ToListAsync(cancellationToken);

        foreach (var row in rows.Take(5))
            context.AddSource(row.name, $"/TT/Edit/{row.guid}");

        return JsonSerializer.Serialize(new
        {
            total,
            shown = rows.Count,
            note = total > rows.Count ? $"Показаны первые {rows.Count}, уточни запрос." : null,
            locations = rows.Select(x => new { x.name, x.altName, x.type, x.address, x.entity, x.rkCode, x.aggregatorsCode, x.obd, openDate = x.openDate?.ToString("dd.MM.yyyy"), x.phone }),
        }, AssistantConnectors.Json);
    }
}
