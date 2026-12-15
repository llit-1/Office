using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Office.Server.Controllers;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Xunit;

namespace Office.Server.Tests;

public class DeliveryRequestsControllerTests
{
    private const int UserId = 5;
    private static readonly Guid ShopGuid = Guid.NewGuid();
    private static readonly Guid NoDeliveryShopGuid = Guid.NewGuid();
    private static readonly Guid TradePointType = Guid.Parse("94AD659C-AF5B-4CA0-50AD-08DBDF6ABE84");

    private sealed class FakeYandexHandler : HttpMessageHandler
    {
        public List<(string Path, string Body)> Requests { get; } = [];
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public string ResponseBody { get; set; } = "{\"blocks\":[]}";
        public string ResponseContentType { get; set; } = "application/json";
        public List<string> RequestUrls { get; } = [];
        /// <summary>Ответы по пути запроса; остальные пути получают общий StatusCode и ResponseBody.</summary>
        public Dictionary<string, (HttpStatusCode Status, string Body)> ByPath { get; } = new(StringComparer.OrdinalIgnoreCase);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            RequestUrls.Add(request.RequestUri.PathAndQuery);
            Requests.Add((
                path,
                request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));

            var (status, body) = ByPath.TryGetValue(path, out var byPath) ? byPath : (StatusCode, ResponseBody);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, ResponseContentType),
            };
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed record Fixture(DeliveryRequestsController Controller, FakeYandexHandler Handler, RKNETDBContext Db) : IDisposable
    {
        public void Dispose() => Db.Dispose();
    }

    private static Fixture Create()
    {
        var db = new RKNETDBContext(new DbContextOptionsBuilder<RKNETDBContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Locations.Add(new Location
        {
            Guid = ShopGuid,
            Name = "Пекарня на Лесной",
            Actual = 1,
            LocationTypeGuid = TradePointType,
            AggregatorsCode = 321,
            Delivery = 1,
        });
        // Точка без доставки: на вкладке «Запросы» её быть не должно.
        db.Locations.Add(new Location
        {
            Guid = NoDeliveryShopGuid,
            Name = "Пекарня без доставки",
            Actual = 1,
            LocationTypeGuid = TradePointType,
            Delivery = 0,
        });
        db.OfficeUser.Add(new OfficeUser
        {
            Id = UserId,
            Login = "ivanov",
            Surname = "Иванов",
            Name = "Иван",
            Actual = 1,
            DefaultLocations = 1,
        });
        db.SaveChanges();

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DeliveryMenuApi:YandexUrl"] = "https://yeapi.test/yandex",
            ["DeliveryMenuApi:StopUrl"] = "https://yeapi.test/api/stop",
            ["DeliveryMenuApi:BaseUrl"] = "https://yeapi.test/itemmanager",
        }).Build();

        var handler = new FakeYandexHandler();
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, "ivanov"),
            new(ClaimTypes.NameIdentifier, UserId.ToString()),
            new(ClaimTypes.Role, "DeliveryRequests"),
        };
        var controller = new DeliveryRequestsController(
            db,
            new FakeHttpClientFactory(handler),
            configuration,
            NullLogger<DeliveryRequestsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) },
            },
        };

        return new Fixture(controller, handler, db);
    }

    private static BlockRequest ValidBlock() => new()
    {
        LocationGuid = ShopGuid,
        From = new DateTime(2026, 9, 16, 10, 0, 0),
        To = new DateTime(2026, 9, 16, 18, 30, 0),
        Message = "  Ремонт печи  ",
    };

    [Fact]
    public async Task StopLogsAskYeapiForPeriodAndFillNamesFromReference()
    {
        using var fixture = Create();
        // 832518 есть в меню доставки — название пришло от yeapi; 832608 только в справочнике R-Keeper.
        fixture.Handler.ByPath["/api/stop/logs"] = (HttpStatusCode.OK, """
            [{"id":2,"location":"00000000-0000-0000-0000-000000000001","item":832608,"itemName":null,"begin":"2026-11-24T10:00:00","end":"2026-11-25T00:00:00","permissionLevel":2,"user":"Петрова","created":"2026-11-24T10:00:01","type":"Create"},
             {"id":1,"location":"00000000-0000-0000-0000-000000000001","item":832518,"itemName":"Бриошь","begin":"2026-11-23T09:00:00","end":"2026-11-23T12:00:00","permissionLevel":1,"user":"Аудитор","created":"2026-11-23T12:00:00","type":"Delete"}]
            """);
        fixture.Handler.ByPath["/itemmanager/getmenu"] = (HttpStatusCode.OK,
            """{"categories":[{"code":3,"name":"Выпечка","categories":[],"items":[{"code":832608,"name":"Булочка Неаполитанская","price":12500}]}]}""");

        var result = await fixture.Controller.StopLogs(ShopGuid, new DateOnly(2026, 11, 18), new DateOnly(2026, 11, 25), CancellationToken.None);

        var entries = Assert.IsAssignableFrom<IReadOnlyList<StopLogEntryDto>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(["Булочка Неаполитанская", "Бриошь"], entries.Select(x => x.ItemName));
        Assert.Equal(new DateTime(2026, 11, 24, 10, 0, 1), entries[0].Created);
        Assert.Contains($"/api/stop/logs?location={ShopGuid}&from=2026-11-18&to=2026-11-25", fixture.Handler.RequestUrls);
    }

    [Fact]
    public async Task StopLogsRejectForeignLocationAndBadPeriodWithoutCallingYeapi()
    {
        using var fixture = Create();

        var foreign = await fixture.Controller.StopLogs(NoDeliveryShopGuid, new DateOnly(2026, 11, 18), new DateOnly(2026, 11, 25), CancellationToken.None);
        var reversed = await fixture.Controller.StopLogs(ShopGuid, new DateOnly(2026, 11, 25), new DateOnly(2026, 11, 18), CancellationToken.None);

        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsType<ObjectResult>(foreign.Result).StatusCode);
        Assert.IsType<BadRequestObjectResult>(reversed.Result);
        Assert.Empty(fixture.Handler.Requests);
    }

    [Fact]
    public async Task StopLogsReportUnavailableService()
    {
        using var fixture = Create();
        fixture.Handler.ByPath["/api/stop/logs"] = (HttpStatusCode.InternalServerError, "boom");

        var result = await fixture.Controller.StopLogs(ShopGuid, new DateOnly(2026, 11, 18), new DateOnly(2026, 11, 25), CancellationToken.None);

        Assert.Equal(StatusCodes.Status502BadGateway, Assert.IsType<ObjectResult>(result.Result).StatusCode);
    }

    [Fact]
    public async Task BlockForwardsTrimmedPayloadWithSecondsInPeriod()
    {
        using var fixture = Create();

        var result = await fixture.Controller.Block(ValidBlock(), CancellationToken.None);

        Assert.IsType<ContentResult>(result);
        var (path, body) = Assert.Single(fixture.Handler.Requests);
        Assert.Equal("/yandex/block", path);
        using var payload = JsonDocument.Parse(body);
        Assert.Equal(ShopGuid, payload.RootElement.GetProperty("locationGuid").GetGuid());
        // Введено по Москве (10:00–18:30), Яндекс считает время UTC — отправляем на 3 часа раньше.
        Assert.Equal("2026-09-16T07:00:00", payload.RootElement.GetProperty("from").GetString());
        Assert.Equal("2026-09-16T15:30:00", payload.RootElement.GetProperty("to").GetString());
        Assert.Equal("Ремонт печи", payload.RootElement.GetProperty("message").GetString());
        // Тег проставляет yeapi — мы его не передаём.
        Assert.False(payload.RootElement.TryGetProperty("tag", out _));
    }

    [Theory]
    [InlineData("menu")]
    [InlineData("menu_stop_list")]
    public async Task MenuImportForwardsKnownOperationTypes(string operationType)
    {
        using var fixture = Create();

        var result = await fixture.Controller.MenuImport(new MenuImportRequest { LocationGuid = ShopGuid, OperationType = operationType }, CancellationToken.None);

        Assert.IsType<ContentResult>(result);
        var (path, body) = Assert.Single(fixture.Handler.Requests);
        Assert.Equal("/yandex/menu/import", path);
        using var payload = JsonDocument.Parse(body);
        Assert.Equal(operationType, payload.RootElement.GetProperty("operationType").GetString());
    }

    [Fact]
    public async Task MenuImportRejectsUnknownOperationType()
    {
        using var fixture = Create();

        var result = await fixture.Controller.MenuImport(new MenuImportRequest { LocationGuid = ShopGuid, OperationType = "drop_everything" }, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(fixture.Handler.Requests);
    }

    [Fact]
    public async Task ShowsAndAcceptsOnlyLocationsWithDelivery()
    {
        using var fixture = Create();

        var locations = Assert.IsAssignableFrom<IEnumerable<DeliveryRequestLocationDto>>(
            Assert.IsType<OkObjectResult>((await fixture.Controller.GetLocations(CancellationToken.None)).Result).Value);
        Assert.Equal([ShopGuid], locations.Select(x => x.Guid));

        var block = ValidBlock();
        block.LocationGuid = NoDeliveryShopGuid;
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsType<ObjectResult>(await fixture.Controller.Block(block, CancellationToken.None)).StatusCode);
        var import = await fixture.Controller.MenuImport(new MenuImportRequest { LocationGuid = NoDeliveryShopGuid, OperationType = "menu" }, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsType<ObjectResult>(import).StatusCode);
        Assert.Empty(fixture.Handler.Requests);
    }

    [Fact]
    public async Task SalesLoadForwardsCalendarDateWithoutShift()
    {
        using var fixture = Create();

        var result = await fixture.Controller.SalesLoad(new SalesLoadRequest { Date = new DateTime(2026, 9, 15, 17, 45, 0) }, CancellationToken.None);

        Assert.IsType<ContentResult>(result);
        var (path, body) = Assert.Single(fixture.Handler.Requests);
        Assert.Equal("/yandex/sales/load", path);
        using var payload = JsonDocument.Parse(body);
        Assert.Equal("2026-09-15T00:00:00", payload.RootElement.GetProperty("date").GetString());
    }

    [Fact]
    public async Task SalesLoadRejectsFutureDate()
    {
        using var fixture = Create();

        var result = await fixture.Controller.SalesLoad(new SalesLoadRequest { Date = DateTime.Today.AddDays(1) }, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(fixture.Handler.Requests);
    }

    [Fact]
    public async Task BlockRejectsMissingReasonAndForeignLocation()
    {
        using var fixture = Create();

        var withoutMessage = ValidBlock();
        withoutMessage.Message = "   ";
        Assert.IsType<BadRequestObjectResult>(await fixture.Controller.Block(withoutMessage, CancellationToken.None));

        var foreign = ValidBlock();
        foreign.LocationGuid = Guid.NewGuid();
        var foreignResult = Assert.IsType<ObjectResult>(await fixture.Controller.Block(foreign, CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, foreignResult.StatusCode);

        var backwards = ValidBlock();
        backwards.To = backwards.From.AddHours(-1);
        Assert.IsType<BadRequestObjectResult>(await fixture.Controller.Block(backwards, CancellationToken.None));

        Assert.Empty(fixture.Handler.Requests);
    }

    [Fact]
    public async Task UnblockNeedsIdsAndSendsThemOnce()
    {
        using var fixture = Create();

        Assert.IsType<BadRequestObjectResult>(await fixture.Controller.Unblock(
            new UnblockRequest { LocationGuid = ShopGuid, BlockIds = ["  "] }, CancellationToken.None));

        var result = await fixture.Controller.Unblock(
            new UnblockRequest { LocationGuid = ShopGuid, BlockIds = [" b-1 ", "b-2", "b-1"] }, CancellationToken.None);

        Assert.IsType<ContentResult>(result);
        var (path, body) = Assert.Single(fixture.Handler.Requests);
        Assert.Equal("/yandex/unblock", path);
        using var payload = JsonDocument.Parse(body);
        Assert.Equal(new[] { "b-1", "b-2" }, payload.RootElement.GetProperty("blockIds").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task ServiceErrorKeepsYandexMessageAndNonJsonAnswerIsWrapped()
    {
        using var fixture = Create();
        fixture.Handler.StatusCode = HttpStatusCode.BadRequest;
        fixture.Handler.ResponseBody = "{\"message\":\"Ресторан уже заблокирован\"}";

        var failure = Assert.IsType<ObjectResult>(await fixture.Controller.Block(ValidBlock(), CancellationToken.None));
        Assert.Equal(StatusCodes.Status400BadRequest, failure.StatusCode);
        var message = failure.Value!.GetType().GetProperty("message")!.GetValue(failure.Value) as string;
        Assert.Contains("уже заблокирован", message);

        fixture.Handler.StatusCode = HttpStatusCode.OK;
        fixture.Handler.ResponseBody = "Служба на обслуживании";
        fixture.Handler.ResponseContentType = "text/plain";

        var wrapped = Assert.IsType<ContentResult>(await fixture.Controller.Block(ValidBlock(), CancellationToken.None));
        using var content = JsonDocument.Parse(wrapped.Content!);
        Assert.Equal("Служба на обслуживании", content.RootElement.GetProperty("raw").GetString());
    }

    /// <summary>Сотрудник с одной точкой вместо всех.</summary>
    private static async Task LimitToShopAsync(Fixture fixture)
    {
        var user = fixture.Db.OfficeUser.Single();
        user.DefaultLocations = 0;
        user.Locations.Add(fixture.Db.Locations.Single(x => x.Guid == ShopGuid));
        await fixture.Db.SaveChangesAsync();
        fixture.Handler.ByPath["/yandex/orders/history"] = (HttpStatusCode.OK, "{\"orders\":[{\"eats_id\":\"260922-1\"}]}");
    }

    [Fact]
    public async Task OrderOfAnotherLocationIsNotShown()
    {
        using var fixture = Create();
        await LimitToShopAsync(fixture);

        var details = await fixture.Controller.OrdersDetails(
            new OrdersDetailsRequest { LocationGuid = ShopGuid, EatsIds = ["260922-1", "260922-2"] }, CancellationToken.None);
        var logs = await fixture.Controller.OrderLogs("260922-2", ShopGuid, CancellationToken.None);
        var foreignLocation = await fixture.Controller.OrderLogs("260922-2", NoDeliveryShopGuid, CancellationToken.None);

        Assert.IsType<NotFoundObjectResult>(details);
        Assert.IsType<NotFoundObjectResult>(logs);
        Assert.Equal(404, Assert.IsType<ObjectResult>(foreignLocation).StatusCode);
        Assert.All(fixture.Handler.Requests, x => Assert.Equal("/yandex/orders/history", x.Path));
    }

    [Fact]
    public async Task OrderOfOwnLocationIsShownWithDetailsAndLogs()
    {
        using var fixture = Create();
        await LimitToShopAsync(fixture);

        Assert.IsType<ContentResult>(await fixture.Controller.OrdersDetails(
            new OrdersDetailsRequest { LocationGuid = ShopGuid, EatsIds = ["260922-1"] }, CancellationToken.None));
        Assert.IsType<ContentResult>(await fixture.Controller.OrderLogs("260922-1", ShopGuid, CancellationToken.None));

        using var history = JsonDocument.Parse(fixture.Handler.Requests[0].Body);
        Assert.Equal(ShopGuid, history.RootElement.GetProperty("locationGuid").GetGuid());
        Assert.Equal("2026-09-21T00:00:00", history.RootElement.GetProperty("from").GetString());
        Assert.Equal("2026-09-24T00:00:00", history.RootElement.GetProperty("to").GetString());
    }

    [Fact]
    public async Task FailedOrderCheckDoesNotOpenTheOrder()
    {
        using var fixture = Create();
        await LimitToShopAsync(fixture);
        fixture.Handler.ByPath["/yandex/orders/history"] = (HttpStatusCode.InternalServerError, "boom");

        var result = await fixture.Controller.OrderLogs("260922-1", ShopGuid, CancellationToken.None);

        Assert.Equal(502, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Single(fixture.Handler.Requests);
    }

    [Fact]
    public async Task UserWithAllLocationsOpensAnyOrderWithoutTheCheck()
    {
        using var fixture = Create();

        Assert.IsType<ContentResult>(await fixture.Controller.OrdersDetails(
            new OrdersDetailsRequest { EatsIds = ["260922-2"] }, CancellationToken.None));

        Assert.Equal("/yandex/orders/details", Assert.Single(fixture.Handler.Requests).Path);
    }

    [Fact]
    public async Task OrdersHistoryValidatesPagingAndListsOnlyAllowedLocations()
    {
        using var fixture = Create();

        var tooMany = new OrdersHistoryRequest
        {
            LocationGuid = ShopGuid,
            From = new DateTime(2026, 9, 1),
            To = new DateTime(2026, 9, 2),
            Limit = 5000,
        };
        Assert.IsType<BadRequestObjectResult>(await fixture.Controller.OrdersHistory(tooMany, CancellationToken.None));

        var locations = (await fixture.Controller.GetLocations(CancellationToken.None)).Result as OkObjectResult;
        var items = Assert.IsAssignableFrom<IReadOnlyList<DeliveryRequestLocationDto>>(locations!.Value);
        Assert.Equal(ShopGuid, Assert.Single(items).Guid);
    }
}
