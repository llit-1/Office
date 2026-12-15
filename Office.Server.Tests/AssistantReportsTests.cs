using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Office.Server.Assistant;
using Office.Server.Assistant.Connectors;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Reports;
using Xunit;

namespace Office.Server.Tests;

/// <summary>Отчёты в чате: франчайзи по своим точкам итогами и файлы «Других отчётов».</summary>
public sealed class AssistantReportsTests : IDisposable
{
    private const int UserId = 7;
    private static readonly Guid Own = Guid.NewGuid();
    private readonly string root = Path.Combine(Path.GetTempPath(), $"office-assistant-reports-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private static RKNETDBContext Portal()
    {
        var db = AssistantTests.NewDb();
        var user = new OfficeUser("shop", "Анна") { Id = UserId, Actual = 1 };
        user.Locations.Add(new Location { Guid = Own, Name = "Ленина 5", Actual = 1, RKCode = 501 });
        user.Locations.Add(new Location { Guid = Guid.NewGuid(), Name = "Склад без кассы", Actual = 1 });
        db.Locations.Add(new Location { Guid = Guid.NewGuid(), Name = "Мира 12", Actual = 1, RKCode = 512 });
        db.OfficeUser.Add(user);
        db.SaveChanges();
        return db;
    }

    private static async Task<(string Result, AssistantToolContext Context)> Call(
        RKNETDBContext db, string tool, string arguments, string role)
    {
        var options = Options.Create(AssistantTests.Settings());
        var connectors = AssistantTests.Connectors(db, options, TimeProvider.System);
        var context = new AssistantToolContext(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test")), UserId, 100_000);
        var available = await connectors.AvailableAsync(context, CancellationToken.None);
        return (await connectors.ExecuteAsync(available, new AssistantToolCall("c1", tool, arguments), context, CancellationToken.None), context);
    }

    private static string Error(string result) => JsonNode.Parse(result)!["error"]!.ToString();

    private static FranchiseeReportData Sales() => new(
        [new("product", "Товар", "text"), new("quantity", "Количество", "number"), new("sum", "Цена", "money"), new("currency", "Валюта", "text"), new("date", "Дата", "datetime")],
        [
            new() { ["product"] = "Багет", ["quantity"] = 2.0, ["sum"] = 100m, ["currency"] = "Наличные", ["date"] = "2026-12-01T10:00:00" },
            new() { ["product"] = "Круассан", ["quantity"] = 1.0, ["sum"] = 150m, ["currency"] = "Карта", ["date"] = "2026-12-01T11:00:00" },
            new() { ["product"] = "Багет", ["quantity"] = 3.0, ["sum"] = 150m, ["currency"] = "Карта", ["date"] = "2026-12-02T09:00:00" },
        ]);

    [Fact]
    public void Report_is_summed_by_product_with_the_biggest_revenue_first()
    {
        var summary = FranchiseeReportsConnector.Summarize(Sales(), ["product"], 80);

        Assert.Equal("""{"строк":3,"Количество":6,"Цена":400}""", summary["totals"]!.ToJsonString(AssistantConnectors.Json));
        Assert.Equal(
            ["""{"Товар":"Багет","Количество":5,"Цена":250,"строк":2}""", """{"Товар":"Круассан","Количество":1,"Цена":150,"строк":1}"""],
            summary["groups"]!.AsArray().Select(x => x!.ToJsonString(AssistantConnectors.Json)));
    }

    [Fact]
    public void Report_by_day_goes_in_date_order_and_unknown_columns_are_named()
    {
        var byDay = FranchiseeReportsConnector.Summarize(Sales(), [FranchiseeReportsConnector.Day], 80);
        var wrong = FranchiseeReportsConnector.Summarize(Sales(), ["sum"], 80);

        Assert.Equal(["2026-12-01:250", "2026-12-02:150"], byDay["groups"]!.AsArray().Select(x => $"{x!["day"]}:{x["Цена"]}"));
        Assert.Equal("Нельзя группировать по sum. Можно: product, currency, day.", wrong["error"]!.ToString());
    }

    [Fact]
    public async Task Franchisee_report_is_built_only_for_the_users_points_with_a_till()
    {
        await using var db = Portal();

        var foreign = await Call(db, FranchiseeReportsConnector.ReportTool,
            """{"report":"sales","location":"Мира","date_from":"2026-12-01","date_to":"2026-12-07"}""", ReportRoles.Franchisee);
        var own = await Call(db, FranchiseeReportsConnector.ReportTool,
            """{"report":"sales","location":"ленина","date_from":"2026-12-01","date_to":"2026-12-07"}""", ReportRoles.Franchisee);

        Assert.Equal("Укажи точку сотрудника. Его точки: Ленина 5.", Error(foreign.Result));
        Assert.Contains("\"строк\":0", own.Result);
        var report = JsonNode.Parse(own.Result)!;
        Assert.Equal("Ленина 5", report["location"]!.ToString());
        Assert.Equal(0, report["summary"]!["totals"]!["строк"]!.GetValue<int>());
        Assert.Equal([new AssistantSource("Отчёты франчайзи", "/Reports/Franchisee")], own.Context.Sources);
    }

    [Theory]
    [InlineData("""{"report":"sales","location":"Ленина","date_from":"2026-10-01","date_to":"2026-11-11"}""", "Период не длиннее 41 дней: разбей на части.")]
    [InlineData("""{"report":"defects","location":"Ленина","date_from":"2026-11-01","date_to":"2026-11-10"}""", "Подключение к базе отчётов 1С не настроено, данных 1С нет.")]
    [InlineData("""{"report":"salary","location":"Ленина"}""", "Неизвестный отчёт. Доступны: sales, write-offs, returns, aggregators, inventory, defects, shipment, prices.")]
    public async Task Franchisee_report_keeps_the_section_limits(string arguments, string expected)
    {
        await using var db = Portal();

        var (result, _) = await Call(db, FranchiseeReportsConnector.ReportTool, arguments, ReportRoles.Franchisee);

        Assert.Equal(expected, Error(result));
    }

    [Fact]
    public async Task Report_files_are_listed_and_read_only_from_the_folder_itself()
    {
        await using var db = Portal();
        Directory.CreateDirectory(Path.Combine(root, "Вложенная"));
        await File.WriteAllTextAsync(Path.Combine(root, "Остатки.csv"), "Точка;Остаток\nЛенина 5;12");
        await File.WriteAllTextAsync(Path.Combine(root, "~$Остатки.xlsx"), "lock");
        await File.WriteAllTextAsync(Path.Combine(root, "Вложенная", "Секрет.csv"), "секрет");
        db.OfficeReportSettings.Add(new OfficeReportSetting { ReportCode = ReportCatalog.Other, Value = root, UpdatedAtUtc = DateTime.UtcNow });
        db.SaveChanges();

        var (list, context) = await Call(db, ReportFilesConnector.ListTool, "{}", ReportRoles.Other);
        var (read, _) = await Call(db, ReportFilesConnector.ReadTool, """{"file":"остатки.csv"}""", ReportRoles.Other);
        var (nested, _) = await Call(db, ReportFilesConnector.ReadTool, """{"file":"Вложенная/Секрет.csv"}""", ReportRoles.Other);
        var (withoutRole, _) = await Call(db, ReportFilesConnector.ListTool, "{}", ReportRoles.Franchisee);

        Assert.Equal(["Остатки.csv"], JsonNode.Parse(list)!["files"]!.AsArray().Select(x => x!["name"]!.ToString()));
        Assert.Equal([new AssistantSource("Другие отчёты", "/Reports/Other")], context.Sources);
        Assert.Contains("Ленина 5;12", JsonNode.Parse(read)!["text"]!.ToString());
        Assert.False(JsonNode.Parse(read)!["hasMore"]!.GetValue<bool>());
        Assert.Equal("Файла нет в папке. Посмотри список report_files_list.", Error(nested));
        Assert.Equal($"Функции {ReportFilesConnector.ListTool} нет или она недоступна этому пользователю.", Error(withoutRole));
    }
}
