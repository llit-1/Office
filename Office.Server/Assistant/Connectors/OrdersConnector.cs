using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Orders;
using Office.Server.Services;

namespace Office.Server.Assistant.Connectors;

/// <summary>
/// «Заказы ТТ»: роли раздела (OrderRoles.Section) и только точки пользователя из GlobalService.GetUserLocationsAsync,
/// тем же правилом, что OrderController. Чужая точка не находится даже по точному названию. Только чтение.
/// </summary>
public sealed class OrdersConnector(RKNETDBContext db, GlobalService global, TimeProvider clock) : IAssistantConnector
{
    public const string LocationsTool = "orders_my_locations";
    public const string GetTool = "orders_get";

    /// <summary>Насколько назад можно смотреть историю и какой период за один запрос.</summary>
    public const int HistoryDays = 92;
    public const int MaxPeriodDays = 31;
    private const int FutureDays = 14;
    private const int MaxOrders = 60;

    private static readonly string[] Roles = OrderRoles.Section.Split(',');

    public string Title => "Заказы ТТ";

    public string Instructions =>
        $"Заказы торговых точек этого сотрудника: позиции и количества. История за последние {HistoryDays} дня, " +
        $"не больше {MaxPeriodDays} дня за запрос. Дата заказа это момент закрытия приёма (обычно накануне отгрузки). " +
        "Сначала узнай точки и типы заказов функцией orders_my_locations, затем бери данные orders_get. " +
        "Для сравнений и итогов используй mode=totals, для состава конкретных заказов mode=orders.";

    public IReadOnlyList<AssistantToolDefinition> Tools { get; } =
    [
        new(LocationsTool,
            "Точки, по которым этот сотрудник видит заказы, и типы заказов (например «на завтра»).",
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }),
        new(GetTool,
            "Заказы точек сотрудника за период. mode=totals: сумма по каждой позиции на точку за период; " +
            "mode=orders: каждый заказ с позициями.",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["location"] = new JsonObject { ["type"] = "string", ["description"] = "Часть названия точки; пусто = все точки сотрудника" },
                    ["date_from"] = new JsonObject { ["type"] = "string", ["description"] = "Дата закрытия приёма от, yyyy-MM-dd" },
                    ["date_to"] = new JsonObject { ["type"] = "string", ["description"] = "Дата закрытия приёма по (включительно), yyyy-MM-dd" },
                    ["order_type"] = new JsonObject { ["type"] = "string", ["description"] = "Часть названия типа заказа; пусто = все" },
                    ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("totals", "orders") },
                },
                ["required"] = new JsonArray("date_from", "date_to"),
            }),
    ];

    public Task<bool> IsAvailableAsync(AssistantToolContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Roles.Any(context.User.IsInRole));

    public string Describe(AssistantToolCall call)
    {
        if (call.Name == LocationsTool)
            return "Смотрю ваши точки в заказах";
        var location = AssistantArguments.String(call, "location");
        return string.IsNullOrWhiteSpace(location) ? "Смотрю заказы ваших точек" : $"Смотрю заказы: {location}";
    }

    public async Task<string> ExecuteAsync(AssistantToolCall call, AssistantToolContext context, CancellationToken cancellationToken)
    {
        var locations = await global.GetUserLocationsAsync(context.UserId, cancellationToken);
        context.AddSource("Заказы ТТ", "/Orders");

        if (call.Name == LocationsTool)
        {
            var rules = await db.OfficeOrderRules.AsNoTracking().OrderBy(x => x.Id).Select(x => x.Name).ToListAsync(cancellationToken);
            return JsonSerializer.Serialize(new { locations = locations.Select(x => x.Name), orderTypes = rules }, AssistantConnectors.Json);
        }

        return await GetOrdersAsync(call, locations, cancellationToken);
    }

    private async Task<string> GetOrdersAsync(AssistantToolCall call, List<Location> locations, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var from = AssistantArguments.Date(call, "date_from");
        var to = AssistantArguments.Date(call, "date_to");
        if (from is null || to is null || from > to)
            return AssistantConnectors.Error("Нужны date_from и date_to в формате yyyy-MM-dd, начало не позже конца.");
        if (from < today.AddDays(-HistoryDays))
            return AssistantConnectors.Error($"История заказов доступна с {today.AddDays(-HistoryDays):yyyy-MM-dd}.");
        if (to > today.AddDays(FutureDays))
            return AssistantConnectors.Error($"Заказов дальше {today.AddDays(FutureDays):yyyy-MM-dd} не бывает.");
        if (to.Value.DayNumber - from.Value.DayNumber + 1 > MaxPeriodDays)
            return AssistantConnectors.Error($"Не больше {MaxPeriodDays} дня за запрос: разбей период.");

        var locationQuery = AssistantArguments.String(call, "location")?.Trim();
        var chosen = string.IsNullOrEmpty(locationQuery)
            ? locations
            : locations.Where(x => x.Name.Contains(locationQuery, StringComparison.OrdinalIgnoreCase)
                || (x.AltName?.Contains(locationQuery, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        if (chosen.Count == 0)
            return AssistantConnectors.Error($"Среди точек сотрудника нет «{locationQuery}». Его точки: {string.Join(", ", locations.Select(x => x.Name))}.");

        var guids = chosen.Select(x => x.Guid).ToList();
        var start = from.Value.ToDateTime(TimeOnly.MinValue);
        var end = to.Value.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var orders = db.OfficeOrders.AsNoTracking()
            .Where(x => guids.Contains(x.LocationGuid) && x.CreationDateTime >= start && x.CreationDateTime < end && x.Lines.Any());

        var orderType = AssistantArguments.String(call, "order_type")?.Trim();
        if (!string.IsNullOrEmpty(orderType))
            orders = orders.Where(x => x.Rule != null && x.Rule.Name.Contains(orderType));

        var names = chosen.ToDictionary(x => x.Guid, x => x.Name);
        var lines = await orders
            .SelectMany(x => x.Lines.Select(line => new
            {
                x.Id,
                x.LocationGuid,
                x.CreationDateTime,
                Rule = x.Rule != null ? x.Rule.Name : "",
                Item = line.Item != null ? line.Item.Name : null,
                line.Quantity,
            }))
            .ToListAsync(cancellationToken);
        if (lines.Count == 0)
            return JsonSerializer.Serialize(new { found = 0, message = "Заказов за этот период нет." }, AssistantConnectors.Json);

        if (AssistantArguments.String(call, "mode") == "orders")
        {
            var now = clock.GetLocalNow().DateTime;
            var grouped = lines.GroupBy(x => x.Id).OrderBy(x => x.First().CreationDateTime).ToList();
            return JsonSerializer.Serialize(new
            {
                found = grouped.Count,
                note = grouped.Count > MaxOrders ? $"Показаны первые {MaxOrders}, сузь период или точку." : null,
                orders = grouped.Take(MaxOrders).Select(order => new
                {
                    location = names[order.First().LocationGuid],
                    type = order.First().Rule,
                    closes = order.First().CreationDateTime.ToString("dd.MM.yyyy HH:mm"),
                    open = order.First().CreationDateTime > now,
                    lines = order.Select(x => new { item = x.Item ?? "?", quantity = x.Quantity }),
                }),
            }, AssistantConnectors.Json);
        }

        return JsonSerializer.Serialize(new
        {
            period = $"{from:dd.MM.yyyy}–{to:dd.MM.yyyy}",
            locations = lines.GroupBy(x => x.LocationGuid).Select(location => new
            {
                location = names[location.Key],
                orders = location.Select(x => x.Id).Distinct().Count(),
                items = location.GroupBy(x => x.Item ?? "?")
                    .Select(item => new { item = item.Key, quantity = Math.Round(item.Sum(x => x.Quantity), 3) })
                    .OrderByDescending(x => x.quantity),
            }),
        }, AssistantConnectors.Json);
    }
}
