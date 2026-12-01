using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.Reports1C;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;

namespace Office.Server.Orders;

/// <summary>Заказ нельзя продублировать; текст показывается пользователю.</summary>
public sealed class LegacyOrderException(string message) : Exception(message);

/// <summary>
/// Дублирует заказы в FranchOrders старого портала, откуда их забирают внешние системы.
/// Включается настройкой LegacyOrders:Enabled.
/// Копия заказа находится по точке, типу, дате доставки и артикулам правила, поэтому отдельная связь не нужна:
/// так же находятся и заказы, перенесённые из старого портала (Sql/20261130_Orders_FromLegacy.sql).
/// </summary>
public class LegacyOrderMirror(
    RKNETDBContext db,
    Reports1CContext reports1C,
    IConfiguration configuration,
    ILogger<LegacyOrderMirror> logger)
{
    // Свои номера заведомо больше старых: те собраны из даты и времени (MMddHHmmss) и не превышают 1231235959.
    private const int OwnNumberBase = 2_000_000_000;
    private const int LockTimeoutError = 50020;
    private static readonly TimeSpan PriceTimeout = TimeSpan.FromSeconds(5);

    private sealed record RuleMap(int TypeId, string TypeName, Func<DateTime, DateTime> Delivery, string? MaxTime = null, string? MinDelivery = null);

    // Даты и подписи повторяют старый портал (включая опечатку в названии типа). Сдвиг отгрузки точки сюда не входит:
    // в старом портале его нет, а дата служит ключом, по которому копия находится при правке.
    private static readonly Dictionary<int, RuleMap> Rules = new()
    {
        [2] = new(1, "регулярный заказ", closing => closing.Date.AddDays(1), "12:00", "Завтра"),
        [3] = new(1, "регулярный заказ", closing => closing.Date.AddDays(2), "17:00", "Послезавтра"),
        [4] = new(1, "регулярный заказ", closing => closing.Date.AddDays(3), "17:00", "За_З_дня"),
        // воскресенье недели, в понедельник которой закрылся заказ
        [5] = new(2, "еженедельный заказ", closing => closing.Date.AddDays(6)),
        // закрытие — последний день месяца, дата — последний день следующего
        [7] = new(3, "ежемесяный заказ", closing => LastDayOfMonth(closing.Date.AddDays(1))),
        [8] = new(4, "ежемесячный ценники", closing => LastDayOfMonth(closing.Date)),
    };

    /// <summary>Всё, что нужно для копии и что читается до транзакции.</summary>
    public sealed record Target(
        int TypeId,
        string TypeName,
        string? MaxTime,
        string? MinDelivery,
        DateTime DeliveryDate,
        string PointName,
        int PointCode,
        int Obd,
        Dictionary<string, decimal> Prices);

    /// <summary>null — заказ не дублируется.</summary>
    public async Task<Target?> PrepareAsync(int ruleId, Guid locationGuid, DateTime closing, CancellationToken cancellationToken)
    {
        if (!configuration.GetValue<bool>("LegacyOrders:Enabled"))
            return null;

        if (!Rules.TryGetValue(ruleId, out var map))
        {
            logger.LogWarning("Order rule {RuleId} has no legacy type, the order is not mirrored to FranchOrders.", ruleId);
            return null;
        }

        var point = await db.Locations.AsNoTracking()
            .Where(x => x.Guid == locationGuid)
            .Select(x => new { x.Name, x.AggregatorsCode })
            .FirstAsync(cancellationToken);
        if (point.AggregatorsCode is not int code)
            throw new LegacyOrderException($"У точки «{point.Name}» не заполнен код, заказ не сохранён. Обратитесь к администратору портала.");

        var obd = await db.LocationVersions.AsNoTracking()
            .Where(x => x.LocationGuid == locationGuid && x.Actual == 1 && x.OBD != null)
            .OrderByDescending(x => x.VersionStartDate)
            .Select(x => x.OBD)
            .FirstOrDefaultAsync(cancellationToken) ?? 0;

        return new Target(
            map.TypeId, map.TypeName, map.MaxTime, map.MinDelivery, map.Delivery(closing),
            point.Name.Trim(), code, obd, await TryReadPricesAsync(obd, cancellationToken));
    }

    /// <summary>
    /// Сохранения заказов идут по одному: таблица без индексов читается целиком, и параллельные удаление и вставка
    /// взаимно блокируются. Блокировка снимается вместе с транзакцией.
    /// </summary>
    public async Task LockAsync(CancellationToken cancellationToken)
    {
        if (!db.Database.IsRelational())
            return;

        try
        {
            await db.Database.ExecuteSqlRawAsync("""
                DECLARE @result int;
                EXEC @result = sp_getapplock @Resource = N'Office.LegacyOrders', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 20000;
                IF @result < 0 THROW 50020, N'Legacy orders lock timeout.', 1;
                """, cancellationToken);
        }
        catch (SqlException ex) when (ex.Number == LockTimeoutError)
        {
            throw new LegacyOrderException("Сейчас сохраняется много заказов. Повторите сохранение через минуту.");
        }
    }

    /// <summary>Заменяет копию заказа. Вызывается в транзакции заказа, после сохранения его строк.</summary>
    /// <param name="previousItemIds">Позиции заказа до правки: в каталоге они могли перейти к другому правилу.</param>
    /// <param name="isNew">Заказа не было в новом портале: найденные старые строки приняты мимо него.</param>
    public async Task ReplaceAsync(
        Target target, OfficeOrder order, IReadOnlyCollection<int> previousItemIds, string userName, bool isNew, CancellationToken cancellationToken)
    {
        var lines = await db.OfficeOrderLines.AsNoTracking()
            .Where(x => x.OrderId == order.Id)
            .Select(x => new { x.ItemId, x.Quantity, x.Item!.Rkcode, x.Item.Name, x.Item.Step })
            .ToListAsync(cancellationToken);

        var itemIds = lines.Select(x => x.ItemId).Concat(previousItemIds).Distinct().ToList();
        var articles = (await db.OfficeOrderItems.AsNoTracking()
                .Where(x => x.Rkcode != null && (x.RuleId == order.RuleId || itemIds.Contains(x.Id)))
                .Select(x => x.Rkcode!.Value)
                .ToListAsync(cancellationToken))
            .Select(Article)
            .ToList();

        var copy = db.FranchOrders.Where(x => x.TTCode == target.PointCode
            && x.OrderTypeId == target.TypeId
            && x.DeliveryDate == target.DeliveryDate
            && articles.Contains(x.Article!));

        var replaced = await copy.AsNoTracking()
            .Select(x => new { x.Id, x.OrderNumber, x.OrderName, x.FormingDateTime })
            .ToListAsync(cancellationToken);

        if (isNew && replaced.Count > 0)
        {
            logger.LogWarning(
                "Order {OrderId} replaces {Rows} rows of old portal orders {Numbers} that were absent in Office.",
                order.Id, replaced.Count, string.Join(", ", replaced.Select(x => x.OrderNumber).Distinct()));
        }

        if (replaced.Count > 0)
        {
            if (db.Database.IsRelational())
                await copy.ExecuteDeleteAsync(cancellationToken);
            else
                db.FranchOrders.RemoveRange(await copy.ToListAsync(cancellationToken));
        }

        // Номер остаётся за заказом и после правки.
        var latest = replaced
            .Where(x => x.OrderNumber != null)
            .OrderByDescending(x => x.FormingDateTime)
            .ThenByDescending(x => x.Id)
            .FirstOrDefault();
        var number = latest?.OrderNumber ?? OwnNumberBase + order.Id;
        var name = latest?.OrderName ?? $"Заказ № {number}";
        var now = DateTime.Now;

        foreach (var line in lines)
        {
            if (line.Rkcode is not int rkcode)
            {
                logger.LogWarning("Order {OrderId}: item {ItemId} has no article and is not mirrored.", order.Id, line.ItemId);
                continue;
            }

            var article = Article(rkcode);
            db.FranchOrders.Add(new FranchOrder
            {
                OrderNumber = number,
                OrderName = name,
                TTName = target.PointName,
                TTCode = target.PointCode,
                TTOBD = target.Obd,
                Article = article,
                SKU = line.Name,
                minCount = line.Step,
                Count = line.Quantity,
                maxTime = target.MaxTime,
                FormingDateTime = now,
                minDeliveryDate = target.MinDelivery,
                DeliveryDate = target.DeliveryDate,
                // Пользователи порталов не совпадают; 0, а не NULL: старый портал читает поле как обязательное.
                UserID = 0,
                UserName = userName,
                OrderTypeId = target.TypeId,
                OrderTypeName = target.TypeName,
                LastPrice = target.Prices.TryGetValue(article, out var price) ? price : null,
            });
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Цена единицы по последней отгрузке за 30 дней.</summary>
    protected virtual async Task<Dictionary<string, decimal>> ReadPricesAsync(int obd, CancellationToken cancellationToken)
    {
        var since = DateTime.Now.AddDays(-30);
        var consignee = (decimal)obd;
        var shipments = await reports1C.ShipmentsByGP.AsNoTracking()
            .Where(x => x.DateOfShipmentChange >= since && x.ConsigneeCodeN == consignee && x.Article != null)
            .Select(x => new { x.Article, x.DateOfShipmentChange, x.OrderPrice, x.Quantity })
            .ToListAsync(cancellationToken);

        return shipments
            .GroupBy(x => x.Article!.Trim())
            .Select(group => (Article: group.Key, Last: group.OrderByDescending(x => x.DateOfShipmentChange).First()))
            .Where(x => x.Last.OrderPrice is not null && x.Last.Quantity is > 0)
            .ToDictionary(x => x.Article, x => x.Last.OrderPrice!.Value / x.Last.Quantity!.Value);
    }

    // Цена справочная: без неё заказ всё равно должен уйти.
    private async Task<Dictionary<string, decimal>> TryReadPricesAsync(int obd, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(PriceTimeout);
        try
        {
            return await ReadPricesAsync(obd, timeout.Token);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "1C prices were not read, the order copy is written without LastPrice.");
            return [];
        }
    }

    private static string Article(int rkcode) => rkcode.ToString(CultureInfo.InvariantCulture);

    private static DateTime LastDayOfMonth(DateTime date) =>
        new(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month));
}
