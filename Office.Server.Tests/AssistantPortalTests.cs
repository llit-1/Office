using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Office.Server.Assistant;
using Office.Server.Assistant.Connectors;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Xunit;

namespace Office.Server.Tests;

/// <summary>Разделы портала в чате: только то, что пользователь видит в разделе, и только чтение.</summary>
public class AssistantPortalTests
{
    private const int UserId = 7;
    private static readonly Guid Own = Guid.NewGuid();
    private static readonly Guid Foreign = Guid.NewGuid();

    private static RKNETDBContext Portal()
    {
        var db = AssistantTests.NewDb();
        var own = new Location { Guid = Own, Name = "Ленина 5", Actual = 1, RKCode = 501 };
        var foreign = new Location { Guid = Foreign, Name = "Мира 12", Actual = 1, RKCode = 512 };
        var user = new OfficeUser("shop", "Анна") { Id = UserId, Actual = 1 };
        user.Locations.Add(own);
        db.Locations.Add(foreign);
        db.OfficeUser.Add(user);
        db.LocationVersions.AddRange(
            new LocationVersion { Guid = Guid.NewGuid(), LocationGuid = Own, Name = "Ленина 5", Actual = 1, Address = "ул. Ленина, 5", OBD = 77 },
            new LocationVersion { Guid = Guid.NewGuid(), LocationGuid = Foreign, Name = "Мира 12", Actual = 1, Address = "пр. Мира, 12" });

        db.OfficeOrderRules.Add(new OfficeOrderRule { Id = 1, Name = "На завтра", Interval = "0 12 * * *", ShipmentInterval = "0 0 * * *" });
        db.OfficeOrderGroups.Add(new OfficeOrderGroup { Id = 1, Name = "Хлеб" });
        db.OfficeOrderItems.AddRange(
            new OfficeOrderItem { Id = 1, Name = "Батон", Step = 1, GroupId = 1, RuleId = 1 },
            new OfficeOrderItem { Id = 2, Name = "Багет", Step = 1, GroupId = 1, RuleId = 1 });
        db.OfficeOrders.AddRange(
            Order(1, Own, new DateTime(2026, 12, 5, 12, 0, 0), (1, 10), (2, 4)),
            Order(2, Own, new DateTime(2026, 12, 6, 12, 0, 0), (1, 6)),
            Order(3, Foreign, new DateTime(2026, 12, 6, 12, 0, 0), (2, 99)));
        db.SaveChanges();
        return db;
    }

    private static OfficeOrder Order(int id, Guid location, DateTime closes, params (int Item, double Quantity)[] lines)
    {
        var order = new OfficeOrder { Id = id, LocationGuid = location, CreationDateTime = closes, OfficeUserId = UserId, RuleId = 1 };
        foreach (var (item, quantity) in lines)
            order.Lines.Add(new OfficeOrderLine { ItemId = item, Quantity = quantity });
        return order;
    }

    /// <summary>Модель вызывает одну функцию, получает результат и отвечает. Возвращает этот результат.</summary>
    private static async Task<(string Result, AssistantTests.FakeModel Model, OfficeAssistantMessage Answer)> AskWithTool(
        RKNETDBContext db, string tool, string arguments, params string[] roles)
    {
        var model = new AssistantTests.FakeModel();
        model.Rounds.Enqueue([new(null, null, [new AssistantToolCall("c1", tool, arguments)])]);
        model.Chunks.Add(new("Готово.", null));
        var controller = AssistantTests.Controller(db, UserId, model, null, ["Assistant", .. roles]);

        await controller.Send(new(null, "Вопрос", null), CancellationToken.None);

        var answer = await db.OfficeAssistantMessages.SingleAsync(x => x.Role == "assistant");
        return (model.Requests[1][^1].Content, model, answer);
    }

    private static IEnumerable<string> ToolNames(AssistantTests.FakeModel model) =>
        model.Tools[0]?.Select(x => x.Name) ?? [];

    [Fact]
    public async Task Order_totals_cover_only_the_users_own_locations()
    {
        await using var db = Portal();

        var (result, model, answer) = await AskWithTool(db, OrdersConnector.GetTool,
            """{"date_from":"2026-12-01","date_to":"2026-12-08","mode":"totals"}""", "Order_view");

        var location = Assert.Single(JsonNode.Parse(result)!["locations"]!.AsArray())!;
        Assert.Equal("Ленина 5", location["location"]!.ToString());
        Assert.Equal(2, location["orders"]!.GetValue<int>());
        Assert.Equal(["Батон:16", "Багет:4"], location["items"]!.AsArray().Select(x => $"{x!["item"]}:{x["quantity"]}"));
        Assert.DoesNotContain("Мира", result);
        Assert.Contains(OrdersConnector.GetTool, ToolNames(model));
        Assert.EndsWith("**Источники на портале:**\n- [Заказы ТТ](/Orders)", answer.Content);
    }

    [Fact]
    public async Task Foreign_location_is_not_found_even_by_exact_name()
    {
        await using var db = Portal();

        var (result, _, _) = await AskWithTool(db, OrdersConnector.GetTool,
            """{"location":"Мира 12","date_from":"2026-12-01","date_to":"2026-12-08","mode":"orders"}""", "Order_view");

        var error = JsonNode.Parse(result)!["error"]!.ToString();
        Assert.Equal("Среди точек сотрудника нет «Мира 12». Его точки: Ленина 5.", error);
        Assert.DoesNotContain("99", result);
    }

    [Theory]
    [InlineData("2026-11-01", "2026-12-08", "Не больше 31 дня за запрос: разбей период.")]
    [InlineData("2026-08-01", "2026-08-10", "История заказов доступна с 2026-09-08.")]
    [InlineData("08.12.2026", "2026-12-08", "Нужны date_from и date_to в формате yyyy-MM-dd, начало не позже конца.")]
    public async Task Order_period_is_limited(string from, string to, string expected)
    {
        await using var db = Portal();

        var (result, _, _) = await AskWithTool(db, OrdersConnector.GetTool,
            $$"""{"date_from":"{{from}}","date_to":"{{to}}"}""", "Order_view");

        Assert.Equal(expected, JsonNode.Parse(result)!["error"]!.ToString());
    }

    [Fact]
    public async Task Without_section_roles_the_model_gets_no_portal_tools_and_cannot_call_them()
    {
        await using var db = Portal();

        var model = new AssistantTests.FakeModel();
        model.Chunks.Add(new("Не знаю.", null));
        await AssistantTests.Controller(db, UserId, model, null, "Assistant").Send(new(null, "Что заказала Ленина?", null), CancellationToken.None);

        // Без ролей разделов остаётся только сборка файла, данных портала нет.
        Assert.Equal([FileOutputConnector.CreateTool], ToolNames(model));
        Assert.DoesNotContain(AssistantConnectors.CommonInstructions, model.Requests[0][0].Content);

        // Даже если модель назовёт функцию сама, без роли раздела её не выполнить.
        var options = Options.Create(AssistantTests.Settings());
        var connectors = AssistantTests.Connectors(db, options, TimeProvider.System);
        var context = new AssistantToolContext(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Location")], "test")), UserId, 100_000);
        var available = await connectors.AvailableAsync(context, CancellationToken.None);
        var result = await connectors.ExecuteAsync(available, new AssistantToolCall("c1", OrdersConnector.GetTool, "{}"), context, CancellationToken.None);
        Assert.Equal($"Функции {OrdersConnector.GetTool} нет или она недоступна этому пользователю.", JsonNode.Parse(result)!["error"]!.ToString());
    }

    [Fact]
    public async Task Trade_points_are_found_by_code_with_a_link_to_the_card()
    {
        await using var db = Portal();

        var (result, model, answer) = await AskWithTool(db, TradePointsConnector.FindTool, """{"query":"512"}""", "Location");

        var point = Assert.Single(JsonNode.Parse(result)!["locations"]!.AsArray())!;
        Assert.Equal("пр. Мира, 12", point["address"]!.ToString());
        Assert.Equal([TradePointsConnector.FindTool, FileOutputConnector.CreateTool], ToolNames(model));
        Assert.EndsWith($"- [Мира 12](/TT/Edit/{Foreign})", answer.Content);
    }

    private sealed class LongConnector : IAssistantConnector
    {
        public string Title => "Длинный";
        public string Instructions => "";
        public IReadOnlyList<AssistantToolDefinition> Tools { get; } = [new("long", "", new JsonObject())];
        public Task<bool> IsAvailableAsync(AssistantToolContext context, CancellationToken cancellationToken) => Task.FromResult(true);
        public string Describe(AssistantToolCall call) => "";
        public Task<string> ExecuteAsync(AssistantToolCall call, AssistantToolContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new string('x', 500));
    }

    [Fact]
    public async Task Tool_results_are_cut_to_the_per_result_and_per_answer_limits()
    {
        var connectors = new AssistantConnectors([new LongConnector()],
            Options.Create(new AssistantOptions { MaxToolResultChars = 300 }));
        var context = new AssistantToolContext(new ClaimsPrincipal(), UserId, charBudget: 450);
        var available = await connectors.AvailableAsync(context, CancellationToken.None);
        var call = new AssistantToolCall("c", "long", "{}");

        var first = await connectors.ExecuteAsync(available, call, context, CancellationToken.None);
        var second = await connectors.ExecuteAsync(available, call, context, CancellationToken.None);
        var third = await connectors.ExecuteAsync(available, call, context, CancellationToken.None);

        Assert.StartsWith(new string('x', 300) + "\n…(обрезано", first);
        Assert.Equal(new string('x', 450 - first.Length) + "\n…(обрезано: сузь запрос)", second);
        Assert.Contains("Лимит данных на этот ответ исчерпан", third);
    }
}
