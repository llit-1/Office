using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Office.Server.Controllers;
using Office.Server.DbContexts.Reports1C;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Orders;
using Office.Server.Services;
using Xunit;

namespace Office.Server.Tests;

/// <summary>Дублирование заказов в FranchOrders старого портала через сохранение заказа.</summary>
public class LegacyOrderMirrorTests
{
    private const int TomorrowRule = 2;
    private const int AfterTomorrowRule = 3;
    private const int UnknownRule = 99;
    private const int UserId = 5;
    private static readonly Guid Point = Guid.NewGuid();
    private static readonly Guid OtherPoint = Guid.NewGuid();
    private static readonly DateTime Closing = new(2030, 1, 10, 12, 0, 0);
    private static readonly DateTime Delivery = new(2030, 1, 11);

    private sealed class FakeMirror(RKNETDBContext db, IConfiguration configuration, Dictionary<string, decimal>? prices)
        : LegacyOrderMirror(db, new Reports1CContext(new DbContextOptions<Reports1CContext>()), configuration, NullLogger<LegacyOrderMirror>.Instance)
    {
        protected override Task<Dictionary<string, decimal>> ReadPricesAsync(int obd, CancellationToken cancellationToken) =>
            prices is null ? throw new InvalidOperationException("1С недоступна") : Task.FromResult(prices);
    }

    private static RKNETDBContext CreateDb()
    {
        var db = new RKNETDBContext(new DbContextOptionsBuilder<RKNETDBContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.OfficeOrderRules.AddRange(
            new OfficeOrderRule { Id = TomorrowRule, Name = "Завтра", Interval = "0 12 * * *", ShipmentInterval = "0 0 * * *" },
            new OfficeOrderRule { Id = AfterTomorrowRule, Name = "Послезавтра", Interval = "0 17 * * *", ShipmentInterval = "0 0 * * *", DefaultShipmentDayOffset = 1 },
            new OfficeOrderRule { Id = 4, Name = "За 3 дня", Interval = "0 17 * * *", ShipmentInterval = "0 0 * * *", DefaultShipmentDayOffset = 2 },
            new OfficeOrderRule { Id = 5, Name = "Еженедельный", Interval = "0 10 * * 1", ShipmentInterval = "0 10 * * 1" },
            new OfficeOrderRule { Id = 7, Name = "Ежемесячный", Interval = "0 12 L * *", ShipmentInterval = "0 0 16-22 * 1" },
            new OfficeOrderRule { Id = 8, Name = "Ценники", Interval = "0 0 1 * *", ShipmentInterval = "0 0 L * *" },
            new OfficeOrderRule { Id = UnknownRule, Name = "Новое", Interval = "0 12 * * *", ShipmentInterval = "0 0 * * *" });
        db.OfficeOrderGroups.Add(new OfficeOrderGroup { Id = 1, Name = "Хлеб" });
        db.OfficeOrderItems.AddRange(
            Item(1, 100, "Батон", TomorrowRule, 2), Item(2, 101, "Багет", TomorrowRule),
            Item(3, 200, "Торт", AfterTomorrowRule), Item(4, 300, "Пирог", 4), Item(5, 400, "Пакет", 5),
            Item(6, 500, "Мыло", 7), Item(7, 600, "Ценник", 8), Item(8, 700, "Новинка", UnknownRule));
        var point = new Location { Guid = Point, Name = "Тореза 9", Actual = 1, AggregatorsCode = 34, RKCode = 7 };
        var other = new Location { Guid = OtherPoint, Name = "Невский 87", Actual = 1, AggregatorsCode = 35 };
        db.LocationVersions.Add(new LocationVersion { Guid = Guid.NewGuid(), LocationGuid = Point, Name = "Тореза 9", Actual = 1, OBD = 777 });
        var user = new OfficeUser("shop", "Анна") { Id = UserId, Surname = "Петрова", Patronymic = "Ивановна", Actual = 1 };
        user.Locations.AddRange([point, other]);
        db.OfficeUser.Add(user);
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return db;
    }

    private static OfficeOrderItem Item(int id, int rkcode, string name, int rule, double step = 1) =>
        new() { Id = id, Rkcode = rkcode, Name = name, Step = step, GroupId = 1, RuleId = rule };

    private static FranchOrder Legacy(string article, DateTime delivery, int number = 1129101010, int tt = 34, int type = 1) => new()
    {
        OrderNumber = number,
        OrderName = $"Заказ № {number}",
        TTCode = tt,
        Article = article,
        Count = 3,
        DeliveryDate = delivery,
        OrderTypeId = type,
        FormingDateTime = new DateTime(2029, 12, 1),
    };

    private static async Task<IActionResult?> SaveAsync(
        RKNETDBContext db, int rule, DateTime closing, (int Id, double Quantity)[] lines,
        bool enabled = true, Dictionary<string, decimal>? prices = null, bool pricesFail = false, Guid? point = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["LegacyOrders:Enabled"] = enabled ? "true" : "false" }).Build();
        var controller = new OrderController(db, new GlobalService(db), new FakeMirror(db, configuration, pricesFail ? null : prices ?? []))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, UserId.ToString()), new Claim(ClaimTypes.Role, "Order_man")], "Test")),
                },
            },
        };
        var result = (await controller.SaveOrder(new OrderController.SaveOrderRequest
        {
            LocationGuid = point ?? Point,
            RuleId = rule,
            CreationDateTime = closing,
            Items = lines.Select(x => new OrderController.SaveOrderLine { Id = x.Id, Quantity = x.Quantity }).ToList(),
        })).Result;
        db.ChangeTracker.Clear();
        return result;
    }

    private static Task<List<FranchOrder>> RowsAsync(RKNETDBContext db) =>
        db.FranchOrders.AsNoTracking().OrderBy(x => x.Article).ToListAsync();

    private static DateTime Date(string value) => DateTime.Parse(value, CultureInfo.InvariantCulture);

    [Fact]
    public async Task NewOrder_IsWrittenWithEveryLegacyField()
    {
        using var db = CreateDb();

        var result = await SaveAsync(db, TomorrowRule, Closing, [(1, 4)], prices: new() { ["100"] = 12.5m });

        var order = Assert.IsType<OrderController.OrderDto>(Assert.IsType<OkObjectResult>(result).Value);
        var row = Assert.Single(await RowsAsync(db));
        Assert.Equal(2_000_000_000 + order.Id, row.OrderNumber);
        Assert.Equal($"Заказ № {row.OrderNumber}", row.OrderName);
        Assert.Equal(("Тореза 9", 34, 777), (row.TTName, row.TTCode, row.TTOBD));
        Assert.Equal(("100", "Батон", 2d, 4d), (row.Article, row.SKU, row.minCount, row.Count));
        Assert.Equal(("12:00", "Завтра"), (row.maxTime, row.minDeliveryDate));
        Assert.Equal(Delivery, row.DeliveryDate);
        Assert.Equal((0, "Петрова Анна Ивановна"), (row.UserID, row.UserName));
        Assert.Equal((1, "регулярный заказ"), (row.OrderTypeId, row.OrderTypeName));
        Assert.Equal(12.5m, row.LastPrice);
        Assert.True((DateTime.Now - row.FormingDateTime!.Value).Duration() < TimeSpan.FromMinutes(1));
    }

    [Theory]
    [InlineData(2, 1, "2030-01-10T12:00", "2030-01-11", 1, "регулярный заказ", "12:00", "Завтра")]
    [InlineData(3, 3, "2030-01-10T17:00", "2030-01-12", 1, "регулярный заказ", "17:00", "Послезавтра")]
    [InlineData(4, 4, "2030-01-10T17:00", "2030-01-13", 1, "регулярный заказ", "17:00", "За_З_дня")]
    // закрытие в понедельник, в старом портале дата недельного заказа — воскресенье той же недели
    [InlineData(5, 5, "2030-01-07T10:00", "2030-01-13", 2, "еженедельный заказ", null, null)]
    [InlineData(7, 6, "2030-01-31T12:00", "2030-02-28", 3, "ежемесяный заказ", null, null)]
    [InlineData(8, 7, "2030-02-01T00:00", "2030-02-28", 4, "ежемесячный ценники", null, null)]
    public async Task EachRule_HasItsLegacyTypeAndDeliveryDate(
        int rule, int item, string closing, string delivery, int type, string typeName, string? maxTime, string? minDelivery)
    {
        using var db = CreateDb();

        Assert.IsType<OkObjectResult>(await SaveAsync(db, rule, Date(closing), [(item, 2)]));

        var row = Assert.Single(await RowsAsync(db));
        Assert.Equal(Date(delivery), row.DeliveryDate);
        Assert.Equal((type, typeName, maxTime, minDelivery), (row.OrderTypeId!.Value, row.OrderTypeName!, row.maxTime, row.minDeliveryDate));
    }

    [Fact]
    public async Task SavingAgain_ReplacesRowsUnderTheSameNumber()
    {
        using var db = CreateDb();
        await SaveAsync(db, TomorrowRule, Closing, [(1, 4), (2, 1)]);
        var number = (await RowsAsync(db))[0].OrderNumber;

        await SaveAsync(db, TomorrowRule, Closing, [(1, 6)]);

        var row = Assert.Single(await RowsAsync(db));
        Assert.Equal((number, "100", 6d), (row.OrderNumber, row.Article, row.Count));
    }

    [Fact]
    public async Task EmptiedOrder_LeavesNoLegacyRows()
    {
        using var db = CreateDb();
        await SaveAsync(db, TomorrowRule, Closing, [(1, 4)]);

        await SaveAsync(db, TomorrowRule, Closing, []);

        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task OrderTakenInOldPortal_IsReplacedAndKeepsItsLatestNumber()
    {
        using var db = CreateDb();
        var latest = Legacy("101", Delivery, 1129111111);
        latest.FormingDateTime = new DateTime(2029, 12, 2);
        db.FranchOrders.AddRange(latest, Legacy("100", Delivery));
        db.SaveChanges();

        await SaveAsync(db, TomorrowRule, Closing, [(1, 4)]);

        var row = Assert.Single(await RowsAsync(db));
        Assert.Equal((1129111111, "Заказ № 1129111111", "100", 4d), (row.OrderNumber, row.OrderName, row.Article, row.Count));
    }

    [Fact]
    public async Task OtherLegacyRows_AreNotTouched()
    {
        using var db = CreateDb();
        db.FranchOrders.AddRange(
            Legacy("200", Delivery),               // позиция другого правила того же регулярного заказа
            Legacy("9999", Delivery),              // позиции нет в каталоге
            Legacy("100", Delivery.AddDays(1)),    // другая дата
            Legacy("100", Delivery, tt: 35),       // другая точка
            Legacy("100", Delivery, type: 2));     // другой тип
        db.SaveChanges();

        await SaveAsync(db, TomorrowRule, Closing, [(1, 4)]);

        Assert.Equal(6, await db.FranchOrders.CountAsync());
        Assert.Equal(5, await db.FranchOrders.CountAsync(x => x.Count == 3));
    }

    [Fact]
    public async Task ItemMovedToAnotherRule_IsStillRemovedWithItsOrder()
    {
        using var db = CreateDb();
        await SaveAsync(db, TomorrowRule, Closing, [(1, 4), (2, 1)]);
        db.OfficeOrderItems.Single(x => x.Id == 2).RuleId = AfterTomorrowRule;
        db.SaveChanges();

        await SaveAsync(db, TomorrowRule, Closing, [(1, 4)]);

        Assert.Equal("100", Assert.Single(await RowsAsync(db)).Article);
    }

    [Fact]
    public async Task Disabled_WritesOnlyTheOrder()
    {
        using var db = CreateDb();

        Assert.IsType<OkObjectResult>(await SaveAsync(db, TomorrowRule, Closing, [(1, 4)], enabled: false));

        Assert.Empty(await RowsAsync(db));
        Assert.Equal(1, await db.OfficeOrders.CountAsync());
    }

    [Fact]
    public async Task RuleWithoutLegacyType_IsSavedWithoutACopy()
    {
        using var db = CreateDb();

        Assert.IsType<OkObjectResult>(await SaveAsync(db, UnknownRule, Closing, [(8, 1)]));

        Assert.Empty(await RowsAsync(db));
    }

    [Fact]
    public async Task PriceSourceFailure_DoesNotBlockTheOrder()
    {
        using var db = CreateDb();

        Assert.IsType<OkObjectResult>(await SaveAsync(db, TomorrowRule, Closing, [(1, 4)], pricesFail: true));

        Assert.Null(Assert.Single(await RowsAsync(db)).LastPrice);
    }

    [Fact]
    public async Task PointWithoutObd_IsWrittenWithZero()
    {
        using var db = CreateDb();

        Assert.IsType<OkObjectResult>(await SaveAsync(db, TomorrowRule, Closing, [(1, 4)], point: OtherPoint));

        var row = Assert.Single(await RowsAsync(db));
        Assert.Equal((35, 0), (row.TTCode, row.TTOBD));
    }

    [Fact]
    public async Task PointWithoutCode_IsRejectedAndNothingIsSaved()
    {
        using var db = CreateDb();
        db.Locations.Single(x => x.Guid == Point).AggregatorsCode = null;
        db.SaveChanges();

        Assert.IsType<ConflictObjectResult>(await SaveAsync(db, TomorrowRule, Closing, [(1, 4)]));

        Assert.Empty(await RowsAsync(db));
        Assert.Equal(0, await db.OfficeOrders.CountAsync());
    }
}
