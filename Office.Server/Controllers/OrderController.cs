using System.Globalization;
using System.Security.Claims;
using Cronos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Orders;
using Office.Server.Services;

namespace Office.Server.Controllers;

/// <summary>Раздел «Заказы»: номенклатура, доступная торговым точкам для заказа.</summary>
[Route("api/[controller]")]
[ApiController]
[Authorize(Roles = OrderRoles.Section)]
public class OrderController : ControllerBase
{
    private const string AdminRole = OrderRoles.Admin;

    private const int PreviousOrdersPerLocation = 10;
    private const int UpcomingCreationDateTimes = 7;
    private const double QuantityTolerance = 1e-6;
    private const int MaxEarlierShipmentDays = 6;
    private const int MaxLaterShipmentDays = 14;

    private readonly RKNETDBContext _context;
    private readonly GlobalService _globalService;
    private readonly LegacyOrderMirror _legacyOrders;

    public OrderController(RKNETDBContext context, GlobalService globalService, LegacyOrderMirror legacyOrders)
    {
        _context = context;
        _globalService = globalService;
        _legacyOrders = legacyOrders;
    }

    public class OrderItemGroupDto
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public List<OfficeOrderItem> Items { get; set; } = [];
    }

    public class LocationRulesDto
    {
        public List<Location> Locations { get; set; } = [];
        public List<OfficeOrderRule> Rules { get; set; } = [];

        /// <summary>Правила, в которых пользователю доступна хотя бы одна действующая позиция: по остальным заказывать нечего.</summary>
        public List<int> AvailableRuleIds { get; set; } = [];
    }

    public class OrdersDTO
    {
        public string Location { get; set; } = "";
        public Guid LocationGUID { get; set; }
        public List<OrderDto>? OfficeOrders { get; set; }
    }

    /// <summary>Заказ в списке: поля OfficeOrder плюс то, чего в таблице нет, — кто оформил и когда отгрузка.</summary>
    public class OrderDto
    {
        public int Id { get; set; }
        public DateTime CreationDateTime { get; set; }

        /// <summary>Предполагаемая отгрузка; null — расписание отгрузки правила задано с ошибкой.</summary>
        public DateTime? ShipmentDateTime { get; set; }

        public Guid LocationGuid { get; set; }
        public int RuleId { get; set; }
        public int OfficeUserId { get; set; }

        /// <summary>Кто оформил: ФИО, а если оно не заполнено — логин.</summary>
        public string UserName { get; set; } = "";

        public List<OrderLineDto> Items { get; set; } = [];
    }

    /// <summary>Позиция заказа: поля позиции каталога и сколько её заказано.</summary>
    public class OrderLineDto
    {
        /// <summary>Id позиции каталога.</summary>
        public int Id { get; set; }
        public int? Rkcode { get; set; }
        public string? Name { get; set; }
        public double Step { get; set; }
        public int GroupId { get; set; }
        public int RuleId { get; set; }
        public int AvaliableForNative { get; set; }
        public int Actual { get; set; }

        public double Quantity { get; set; }
    }

    /// <summary>Тело запроса на сохранение заказа. Пользователь берётся из токена.</summary>
    public class SaveOrderRequest
    {
        public DateTime CreationDateTime { get; set; }
        public Guid LocationGuid { get; set; }
        public int RuleId { get; set; }
        public List<SaveOrderLine> Items { get; set; } = [];
    }

    public class SaveOrderLine
    {
        /// <summary>Id позиции каталога.</summary>
        public int Id { get; set; }
        public double Quantity { get; set; }
    }

    public class OrderContentsDto
    {
        public List<DateTimeMatch> DateTimeMatches { get; set; } = new();
        public List<OrderItemGroupDto> ItemGroups { get; set; } = new();
        public DateTime OrderCreationDateTime { get; set; }
        public DateTime OrderShipmentDateTime { get; set; }
        public List<OrderLineDto> OrderItems { get; set; } = new();

    }

    public class  DateTimeMatch
    {
        public List<DateTime> OrderCreationDateTime { get; set; } = new();
        public List<DateTime> OrderShipmentDateTime { get; set; } = new();
    }

    /// <summary>Сдвиги дня доставки по точкам для одного правила.</summary>
    public class ShipmentOffsetsDto
    {
        /// <summary>Ближайшая доставка без сдвига точки; null — её не посчитать по расписанию правила.</summary>
        public DateTime? BaseShipmentDateTime { get; set; }

        /// <summary>При меньшем сдвиге доставка окажется раньше закрытия заказа.</summary>
        public int MinOffset { get; set; }
        public int MaxOffset { get; set; }
        public List<LocationShipmentOffsetDto> Locations { get; set; } = [];
    }

    public class LocationShipmentOffsetDto
    {
        public Guid LocationGuid { get; set; }
        public string Name { get; set; } = "";
        public int ShipmentDayOffset { get; set; }
    }

    public class SaveShipmentOffsetRequest
    {
        /// <summary>null — поле не прислали: сдвиг не сбрасываем молча в ноль.</summary>
        public int? ShipmentDayOffset { get; set; }
    }

    // GET: api/Order/rules/{ruleId}/shipment-offsets
    // Все действующие точки с кодом ТТ, а не только точки администратора: настройки у раздела общие.
    [Authorize(Roles = AdminRole)]
    [HttpGet("rules/{ruleId:int}/shipment-offsets")]
    public async Task<ActionResult<ShipmentOffsetsDto>> GetShipmentOffsets(int ruleId)
    {
        var rule = await _context.OfficeOrderRules.AsNoTracking().FirstOrDefaultAsync(x => x.Id == ruleId);
        if (rule == null)
            return NotFound(new { message = "Правило заказа не найдено." });

        var offsets = await _context.OfficeOrderLocationRules.AsNoTracking()
            .Where(x => x.RuleId == ruleId)
            .ToDictionaryAsync(x => x.LocationGuid, x => x.ShipmentDayOffset);
        var locations = await OrderLocations()
            .OrderBy(x => x.Name)
            .Select(x => new { x.Guid, x.Name })
            .ToListAsync();

        var (nearest, minOffset) = GetShipmentLimits(rule);
        return Ok(new ShipmentOffsetsDto
        {
            BaseShipmentDateTime = nearest,
            MinOffset = minOffset,
            MaxOffset = MaxLaterShipmentDays,
            Locations = locations
                .Select(x => new LocationShipmentOffsetDto
                {
                    LocationGuid = x.Guid,
                    Name = x.Name,
                    ShipmentDayOffset = offsets.GetValueOrDefault(x.Guid)
                })
                .ToList()
        });
    }

    // PUT: api/Order/rules/{ruleId}/locations/{locationGuid}/shipment-offset
    [Authorize(Roles = AdminRole)]
    [HttpPut("rules/{ruleId:int}/locations/{locationGuid:guid}/shipment-offset")]
    public async Task<ActionResult> SaveShipmentOffset(int ruleId, Guid locationGuid, [FromBody] SaveShipmentOffsetRequest request)
    {
        if (request.ShipmentDayOffset is not int offset)
            return BadRequest(new { message = "Укажите сдвиг доставки." });

        var rule = await _context.OfficeOrderRules.AsNoTracking().FirstOrDefaultAsync(x => x.Id == ruleId);
        if (rule == null)
            return NotFound(new { message = "Правило заказа не найдено." });
        if (!await OrderLocations().AnyAsync(x => x.Guid == locationGuid))
            return NotFound(new { message = "Торговая точка не найдена." });

        var (_, minOffset) = GetShipmentLimits(rule);
        if (offset < minOffset || offset > MaxLaterShipmentDays)
            return BadRequest(new { message = $"Сдвиг доставки может быть от {minOffset} до {MaxLaterShipmentDays} дн." });

        var existing = await _context.OfficeOrderLocationRules
            .FirstOrDefaultAsync(x => x.RuleId == ruleId && x.LocationGuid == locationGuid);
        if (existing != null)
            existing.ShipmentDayOffset = offset;
        else if (offset != 0)
            _context.OfficeOrderLocationRules.Add(new OfficeOrderLocationRule
            {
                RuleId = ruleId,
                LocationGuid = locationGuid,
                ShipmentDayOffset = offset
            });

        try
        {
            await _context.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return Conflict(new { message = "Сдвиг этой точки только что изменил другой пользователь. Повторите сохранение." });
        }

        return NoContent();
    }

    // GET: api/Order/rules/{ruleId}/items?actual=1
    [Authorize(Roles = OrderRoles.Editors)]
    [HttpGet("rules/{ruleId:int}/items")]
    public async Task<ActionResult<List<OrderItemGroupDto>>> GetItems(int ruleId, [FromQuery] int? actual = null)
    {
        var query = UsableItems(_context.OfficeOrderItems.AsNoTracking().Where(x => x.RuleId == ruleId));
        if (actual is int actualValue)
            query = query.Where(x => x.Actual == actualValue);

        return Ok(await BuildItemGroupsAsync(query));
    }

    // POST: api/Order/items
    [Authorize(Roles = AdminRole)]
    [HttpPost("items")]
    public async Task<ActionResult<OfficeOrderItem>> CreateItem([FromBody] OfficeOrderItem item)
    {
        item.Id = 0;

        var error = await ValidateItemAsync(item);
        if (error != null)
            return error;

        _context.OfficeOrderItems.Add(item);
        await _context.SaveChangesAsync();

        return Ok(item);
    }

    // PUT: api/Order/items/{id}
    [Authorize(Roles = AdminRole)]
    [HttpPut("items/{id:int}")]
    public async Task<ActionResult<OfficeOrderItem>> UpdateItem(int id, [FromBody] OfficeOrderItem item)
    {
        var existing = await _context.OfficeOrderItems.FindAsync(id);
        if (existing == null)
            return NotFound(new { message = "Позиция не найдена." });

        item.Id = id;

        var error = await ValidateItemAsync(item);
        if (error != null)
            return error;

        _context.Entry(existing).CurrentValues.SetValues(item);
        await _context.SaveChangesAsync();

        return Ok(existing);
    }

    // DELETE: api/Order/items/{id}
    [Authorize(Roles = AdminRole)]
    [HttpDelete("items/{id:int}")]
    public async Task<ActionResult> DeleteItem(int id)
    {
        var item = await _context.OfficeOrderItems.FindAsync(id);
        if (item == null)
            return NotFound(new { message = "Позиция не найдена." });

        item.Actual = 0;
        await _context.SaveChangesAsync();

        return NoContent();
    }


    // GET: api/Order/rules
    [HttpGet("rules")]
    public async Task<ActionResult<LocationRulesDto>> GetRules()
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        return Unauthorized();
        // Точку без кода ТТ не предлагаем: заказ дублируется в FranchOrders по этому коду и без него не сохранится
        var locations = (await _globalService.GetUserLocationsAsync(userId))
            .Where(x => x.AggregatorsCode != null)
            .ToList();
        // типы заказов — в порядке заведения (по Id): «завтра», «послезавтра», «за 3 дня», дальше остальные
        var rules = await _context.OfficeOrderRules.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
        // с учётом роли: «Собственное управление» видит только позиции с AvaliableForNative = 1
        var availableRuleIds = await UsableItems(_context.OfficeOrderItems.AsNoTracking().Where(x => x.Actual == 1))
            .Select(x => x.RuleId)
            .Distinct()
            .ToListAsync();
        return Ok(new LocationRulesDto
        {
            Locations = locations,
            Rules = rules,
            AvailableRuleIds = availableRuleIds.Order().ToList()
        });
    }

    // GET: api/Order/rules/{ruleId}/orders?locationGuid=...
    [HttpGet("rules/{ruleId:int}/orders")]
    public async Task<ActionResult<List<OrdersDTO>>> GetOrders(int ruleId, [FromQuery] Guid? locationGuid = null)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return Unauthorized();

        var locations = await _globalService.GetUserLocationsAsync(userId);
        if (locationGuid is Guid guid)
        {
            locations = locations.Where(x => x.Guid == guid).ToList();
            if (locations.Count == 0)
                return Forbid();
        }

        var locationGuids = locations.Select(x => x.Guid).ToList();
        var now = DateTime.Now;

        // CreationDateTime — момент, когда заказ закрывается для правок и уходит на сборку.
        // Заказ без позиций отменён и в список не попадает.
        // Берём все ещё открытые заказы и по PreviousOrdersPerLocation последних закрытых на каждую локацию.
        var previousIds = _context.Locations
            .Where(location => locationGuids.Contains(location.Guid))
            .SelectMany(location => _context.OfficeOrders
                .Where(x => x.LocationGuid == location.Guid && x.RuleId == ruleId && x.CreationDateTime < now && x.Lines.Any())
                .OrderByDescending(x => x.CreationDateTime)
                .Take(PreviousOrdersPerLocation)
                .Select(x => x.Id));

        var orders = await _context.OfficeOrders.AsNoTracking()
            .Include(x => x.Lines).ThenInclude(x => x.Item)
            .Where(x => x.RuleId == ruleId
                && locationGuids.Contains(x.LocationGuid)
                && x.Lines.Any()
                && (x.CreationDateTime >= now || previousIds.Contains(x.Id)))
            .OrderByDescending(x => x.CreationDateTime)
            .ToListAsync();

        var rule = await _context.OfficeOrderRules.AsNoTracking().FirstOrDefaultAsync(x => x.Id == ruleId);
        var orderDtos = await ToOrderDtosAsync(rule, orders);

        // локации без заказов в ответ не попадают
        var ordersByLocation = orderDtos.ToLookup(x => x.LocationGuid);
        return Ok(locations
            .Where(location => ordersByLocation.Contains(location.Guid))
            .Select(location => new OrdersDTO
            {
                Location = location.Name,
                LocationGUID = location.Guid,
                OfficeOrders = ordersByLocation[location.Guid].ToList()
            })
            .ToList());
    }

    // GET: api/Order/orders/{id}/items
    [HttpGet("orders/{id:int}/items")]
    public async Task<ActionResult<List<OrderLineDto>>> GetOrderItems(int id)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return Unauthorized();

        var order = await _context.OfficeOrders.AsNoTracking()
            .Include(x => x.Lines).ThenInclude(x => x.Item)
            .FirstOrDefaultAsync(x => x.Id == id);
        if (order == null)
            return NotFound(new { message = "Заказ не найден." });

        var locations = await _globalService.GetUserLocationsAsync(userId);
        if (!locations.Any(x => x.Guid == order.LocationGuid))
            return Forbid();

        return Ok(ToLineDtos(order.Lines));
    }

    // GET: api/Order/rules/{ruleId}/locations/{locationGuid}/contents?creationDateTime=...
    [Authorize(Roles = OrderRoles.Editors)]
    [HttpGet("rules/{ruleId:int}/locations/{locationGuid:guid}/contents")]
    public async Task<ActionResult<OrderContentsDto>> GetOrderContents(
        int ruleId, Guid locationGuid, [FromQuery] DateTime? creationDateTime = null)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return Unauthorized();

        var locations = await _globalService.GetUserLocationsAsync(userId);
        if (!locations.Any(x => x.Guid == locationGuid))
            return Forbid();

        var rule = await _context.OfficeOrderRules.AsNoTracking().FirstOrDefaultAsync(x => x.Id == ruleId);
        if (rule == null)
            return NotFound(new { message = "Правило заказа не найдено." });

        var now = DateTime.Now;
        var shipmentDayOffset = await _context.OfficeOrderLocationRules.AsNoTracking()
            .Where(x => x.LocationGuid == locationGuid && x.RuleId == ruleId)
            .Select(x => (int?)x.ShipmentDayOffset)
            .FirstOrDefaultAsync() ?? 0;

        List<DateTime> creationDateTimes;
        DateTime orderCreationDateTime;
        DateTime orderShipmentDateTime;
        try
        {
            creationDateTimes = GlobalService.GetNextCronOccurrences(rule.Interval, now, UpcomingCreationDateTimes);
            if (creationDateTimes.Count == 0)
                return Conflict(new { message = "По расписанию правила нет ни одной будущей даты." });

            orderCreationDateTime = creationDateTime is DateTime requested
                ? ToServerLocalTime(requested)
                : creationDateTimes[0];

            if (GlobalService.GetPreviousCronOccurrence(rule.Interval, now) is DateTime previous)
                creationDateTimes.Insert(0, previous);

            if (GetShipmentDateTime(rule, orderCreationDateTime) is not DateTime shipment)
                return Conflict(new { message = "По расписанию отгрузки правила нет ни одной даты." });

            orderShipmentDateTime = shipment.AddDays(shipmentDayOffset);
        }
        catch (CronFormatException)
        {
            return Conflict(new { message = "Расписание правила задано с ошибкой." });
        }

        var order = await _context.OfficeOrders.AsNoTracking()
            .Include(x => x.Lines).ThenInclude(x => x.Item)
            .FirstOrDefaultAsync(x => x.RuleId == ruleId
                && x.LocationGuid == locationGuid
                && x.CreationDateTime == orderCreationDateTime);

        // набор позиций зависит от роли пользователя, а не от точки
        var items = UsableItems(_context.OfficeOrderItems.AsNoTracking().Where(x => x.RuleId == ruleId && x.Actual == 1));

        var dateTimeMatches = new List<DateTimeMatch>
        {
            new DateTimeMatch
            {
                OrderCreationDateTime = creationDateTimes,
                OrderShipmentDateTime = creationDateTimes.Select(x => GetShipmentDateTime(rule, x)?.AddDays(shipmentDayOffset) ?? DateTime.MinValue).ToList()
            }
        };

        return Ok(new OrderContentsDto
        {
            DateTimeMatches = dateTimeMatches,
            ItemGroups = await BuildItemGroupsAsync(items),
            OrderCreationDateTime = orderCreationDateTime,
            OrderShipmentDateTime = orderShipmentDateTime,
            OrderItems = order == null ? [] : ToLineDtos(order.Lines)
        });
    }

    // POST: api/Order/orders
    // Создаёт заказ или, если заказ с теми же CreationDateTime, Location и Rule уже есть, заменяет его позиции.
    // Пустой список позиций отменяет существующий заказ.
    [Authorize(Roles = OrderRoles.Editors)]
    [HttpPost("orders")]
    public async Task<ActionResult<OrderDto>> SaveOrder([FromBody] SaveOrderRequest order)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return Unauthorized();

        var locations = await _globalService.GetUserLocationsAsync(userId);
        if (!locations.Any(x => x.Guid == order.LocationGuid))
            return Forbid();

        var rule = await _context.OfficeOrderRules.AsNoTracking().FirstOrDefaultAsync(x => x.Id == order.RuleId);
        if (rule == null)
            return BadRequest(new { message = "Правило заказа не найдено." });

        var creationDateTime = ToServerLocalTime(order.CreationDateTime);
        try
        {
            if (!GlobalService.IsCronOccurrence(rule.Interval, creationDateTime))
                return BadRequest(new { message = "Дата заказа не соответствует расписанию правила." });
        }
        catch (CronFormatException)
        {
            return Conflict(new { message = "Расписание правила задано с ошибкой." });
        }

        // После CreationDateTime заказ уходит на сборку: менять его может только администратор.
        if (creationDateTime <= DateTime.Now && !User.IsInRole(AdminRole))
            return Conflict(new { message = "Приём изменений по этому заказу уже закрыт." });

        if (order.Items.Count == 0 && !await _context.OfficeOrders.AnyAsync(x => x.RuleId == order.RuleId
                && x.LocationGuid == order.LocationGuid
                && x.CreationDateTime == creationDateTime
                && x.Lines.Any()))
            return BadRequest(new { message = "Добавьте в заказ хотя бы одну позицию." });

        // из позиций в теле запроса берём только Id и количество: сами позиции читаем из базы
        var itemIds = order.Items.Select(x => x.Id).Distinct().ToList();
        if (itemIds.Count != order.Items.Count)
            return BadRequest(new { message = "Позиция указана в заказе больше одного раза." });

        var items = await _context.OfficeOrderItems.AsNoTracking().Where(x => itemIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id);
        if (items.Count != itemIds.Count)
            return BadRequest(new { message = "В заказе есть позиции, которых нет в справочнике." });

        if (!CanUseAllItems && items.Values.FirstOrDefault(x => x.AvaliableForNative != 1) is OfficeOrderItem unavailable)
            return StatusCode(StatusCodes.Status403Forbidden, new { message = $"Позиция «{unavailable.Name}» недоступна для заказа с вашей ролью." });

        // количество кратно шагу позиции; наименьшее — сам шаг. Шаг бывает дробным (12,5),
        // поэтому кратность проверяется с допуском на погрешность чисел с плавающей точкой.
        foreach (var line in order.Items)
        {
            var item = items[line.Id];
            var step = item.Step > 0 ? item.Step : 1;
            var steps = line.Quantity / step;
            if (!double.IsFinite(line.Quantity) || steps < 1 - QuantityTolerance || Math.Abs(steps - Math.Round(steps)) > QuantityTolerance)
                return BadRequest(new
                {
                    message = $"Количество позиции «{item.Name}» должно быть кратно {step.ToString(CultureInfo.GetCultureInfo("ru-RU"))}."
                });
        }

        OfficeOrder existing;
        try
        {
            // Точка и цены читаются до транзакции: в ней остаются только запись заказа и его копии.
            var legacy = await _legacyOrders.PrepareAsync(rule.Id, order.LocationGuid, creationDateTime, HttpContext.RequestAborted);
            existing = await _context.Database.CreateExecutionStrategy()
                .ExecuteAsync(() => WriteOrderAsync(order, creationDateTime, userId, legacy));
        }
        catch (LegacyOrderException ex)
        {
            return Conflict(new { message = ex.Message });
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // Уникальный индекс UX_OfficeOrder_Rule_Location_CreationDateTime: такой же заказ успел создать параллельный запрос.
            return Conflict(new { message = "Этот заказ только что сохранён другим запросом. Повторите сохранение." });
        }

        var saved = await _context.OfficeOrders.AsNoTracking()
            .Include(x => x.Lines).ThenInclude(x => x.Item)
            .FirstAsync(x => x.Id == existing.Id);
        return Ok((await ToOrderDtosAsync(rule, [saved]))[0]);
    }

    /// <summary>Пишет заказ и, если задан <paramref name="legacy"/>, его копию в старую схему одной транзакцией. Повтор безопасен.</summary>
    private async Task<OfficeOrder> WriteOrderAsync(SaveOrderRequest order, DateTime creationDateTime, int userId, LegacyOrderMirror.Target? legacy)
    {
        _context.ChangeTracker.Clear();
        await using var transaction = legacy != null && _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync()
            : null;
        if (legacy != null)
            await _legacyOrders.LockAsync(CancellationToken.None);

        var existing = await _context.OfficeOrders
            .Include(x => x.Lines)
            .FirstOrDefaultAsync(x => x.RuleId == order.RuleId
                && x.LocationGuid == order.LocationGuid
                && x.CreationDateTime == creationDateTime);
        var isNew = existing == null;
        if (existing == null)
        {
            existing = new OfficeOrder
            {
                CreationDateTime = creationDateTime,
                LocationGuid = order.LocationGuid,
                RuleId = order.RuleId
            };
            _context.OfficeOrders.Add(existing);
        }

        existing.OfficeUserId = userId;
        var previousItemIds = existing.Lines.Select(x => x.ItemId).ToList();

        // строки, которых нет в запросе, удаляем; у оставшихся меняем количество; новые добавляем
        var quantities = order.Items.ToDictionary(x => x.Id, x => x.Quantity);
        foreach (var line in existing.Lines.ToList())
        {
            if (quantities.Remove(line.ItemId, out var quantity))
                line.Quantity = quantity;
            else
                _context.OfficeOrderLines.Remove(line);
        }

        foreach (var (itemId, quantity) in quantities)
            existing.Lines.Add(new OfficeOrderLine { ItemId = itemId, Quantity = quantity });

        await _context.SaveChangesAsync();

        if (legacy != null)
        {
            var user = await _context.OfficeUser.AsNoTracking()
                .Where(x => x.Id == userId)
                .Select(x => new { x.Surname, x.Name, x.Patronymic, x.Login })
                .FirstOrDefaultAsync();
            var userName = user == null ? "" : DisplayName(user.Surname, user.Name, user.Patronymic, user.Login);
            await _legacyOrders.ReplaceAsync(legacy, existing, previousItemIds, userName, isNew, CancellationToken.None);
        }

        if (transaction != null)
            await transaction.CommitAsync();
        return existing;
    }

    /// <summary>Заказы с тем, чего нет в таблице: кто оформил и когда отгрузка. Порядок заказов сохраняется.</summary>
    private async Task<List<OrderDto>> ToOrderDtosAsync(OfficeOrderRule? rule, List<OfficeOrder> orders)
    {
        var userIds = orders.Select(x => x.OfficeUserId).Distinct().ToList();
        var userNames = (await _context.OfficeUser.AsNoTracking()
                .Where(x => userIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Surname, x.Name, x.Patronymic, x.Login })
                .ToListAsync())
            .ToDictionary(x => x.Id, x => DisplayName(x.Surname, x.Name, x.Patronymic, x.Login));

        var locationGuids = orders.Select(x => x.LocationGuid).Distinct().ToList();
        var shipmentDayOffsets = rule == null
            ? []
            : await _context.OfficeOrderLocationRules.AsNoTracking()
                .Where(x => x.RuleId == rule.Id && locationGuids.Contains(x.LocationGuid))
                .ToDictionaryAsync(x => x.LocationGuid, x => x.ShipmentDayOffset);

        // у заказов разных локаций на одно закрытие отгрузка по крону общая, отличается только сдвиг
        var shipments = new Dictionary<DateTime, DateTime?>();
        DateTime? ShipmentOf(OfficeOrder order)
        {
            if (!shipments.TryGetValue(order.CreationDateTime, out var shipment))
            {
                try
                {
                    shipment = rule == null ? null : GetShipmentDateTime(rule, order.CreationDateTime);
                }
                catch (CronFormatException)
                {
                    shipment = null;
                }

                shipments[order.CreationDateTime] = shipment;
            }

            return shipment?.AddDays(shipmentDayOffsets.GetValueOrDefault(order.LocationGuid));
        }

        return orders
            .Select(order => new OrderDto
            {
                Id = order.Id,
                CreationDateTime = order.CreationDateTime,
                ShipmentDateTime = ShipmentOf(order),
                LocationGuid = order.LocationGuid,
                RuleId = order.RuleId,
                OfficeUserId = order.OfficeUserId,
                UserName = userNames.GetValueOrDefault(order.OfficeUserId, ""),
                Items = ToLineDtos(order.Lines)
            })
            .ToList();
    }

    private static List<OrderLineDto> ToLineDtos(IEnumerable<OfficeOrderLine> lines) => lines
        .Where(line => line.Item != null)
        .Select(line => new OrderLineDto
        {
            Id = line.Item!.Id,
            Rkcode = line.Item.Rkcode,
            Name = line.Item.Name,
            Step = line.Item.Step,
            GroupId = line.Item.GroupId,
            RuleId = line.Item.RuleId,
            AvaliableForNative = line.Item.AvaliableForNative,
            Actual = line.Item.Actual,
            Quantity = line.Quantity
        })
        .OrderBy(x => x.Name)
        .ToList();

    // Отгрузка в БД не хранится: это первое срабатывание крона отгрузки не раньше закрытия заказа
    // (совпадение с моментом закрытия считается) плюс сдвиг правила DefaultShipmentDayOffset.
    // Сдвиг локации, если он задан, прибавляет вызывающий код.
    private static DateTime? GetShipmentDateTime(OfficeOrderRule rule, DateTime creationDateTime) =>
        GlobalService.GetNextCronOccurrences(rule.ShipmentInterval, creationDateTime, 1) is [var shipment]
            ? shipment.AddDays(rule.DefaultShipmentDayOffset)
            : null;

    /// <summary>Ближайшая доставка без сдвига точки и наименьший сдвиг, при котором доставка не раньше закрытия заказа.</summary>
    private static (DateTime? Nearest, int MinOffset) GetShipmentLimits(OfficeOrderRule rule)
    {
        try
        {
            var shipments = GlobalService.GetNextCronOccurrences(rule.Interval, DateTime.Now, UpcomingCreationDateTimes)
                .Select(creation => (Creation: creation, Shipment: GetShipmentDateTime(rule, creation)))
                .ToList();
            // у ежемесячных правил запас между закрытием и доставкой от месяца к месяцу разный — берём наименьший
            var spareDays = shipments
                .Where(x => x.Shipment != null)
                .Select(x => (int)Math.Floor((x.Shipment!.Value - x.Creation).TotalDays))
                .DefaultIfEmpty(0)
                .Min();
            return (shipments.Select(x => x.Shipment).FirstOrDefault(), -Math.Clamp(spareDays, 0, MaxEarlierShipmentDays));
        }
        catch (CronFormatException)
        {
            return (null, 0);
        }
    }

    /// <summary>Точки, по которым оформляются заказы: без кода ТТ заказ не сохранить.</summary>
    private IQueryable<Location> OrderLocations() =>
        _context.Locations.AsNoTracking().Where(x => x.Actual == 1 && x.AggregatorsCode != null);

    private static string DisplayName(string? surname, string? name, string? patronymic, string login)
    {
        var fullName = string.Join(' ', new[] { surname, name, patronymic }
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!.Trim()));
        return string.IsNullOrWhiteSpace(fullName) ? login : fullName;
    }

    private bool CanUseAllItems => User.IsInRole(AdminRole) || User.IsInRole(OrderRoles.AllItems);

    // просмотру заказов видны все типы, но позиции он не заказывает
    private bool CanSeeAllItems => CanUseAllItems || User.IsInRole(OrderRoles.View);

    /// <summary>Позиции, которые видит пользователь: «Собственное управление» — только с AvaliableForNative = 1.</summary>
    private IQueryable<OfficeOrderItem> UsableItems(IQueryable<OfficeOrderItem> items) =>
        CanSeeAllItems ? items : items.Where(x => x.AvaliableForNative == 1);

    // Даты заказов — местное время сервера без смещения, как они лежат в БД.
    private static DateTime ToServerLocalTime(DateTime value) =>
        DateTime.SpecifyKind(value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value, DateTimeKind.Unspecified);

    private async Task<List<OrderItemGroupDto>> BuildItemGroupsAsync(IQueryable<OfficeOrderItem> query)
    {
        var items = await query.OrderBy(x => x.Name).ToListAsync();

        var groupIds = items.Select(x => x.GroupId).Distinct().ToList();
        var groups = await _context.OfficeOrderGroups.AsNoTracking()
            .Where(x => groupIds.Contains(x.Id))
            .OrderBy(x => x.Name)
            .ToListAsync();

        var itemsByGroup = items.ToLookup(x => x.GroupId);
        return groups
            .Select(group => new OrderItemGroupDto
            {
                Id = group.Id,
                Name = group.Name,
                Items = itemsByGroup[group.Id].ToList()
            })
            .ToList();
    }

    private async Task<ActionResult?> ValidateItemAsync(OfficeOrderItem item)
    {
        if (item.Rkcode is int rkcode
            && await _context.OfficeOrderItems.AnyAsync(x => x.Rkcode == rkcode && x.Id != item.Id))
            return Conflict(new { message = $"Позиция с кодом R-Keeper {rkcode} уже есть." });

        if (!await _context.OfficeOrderGroups.AnyAsync(x => x.Id == item.GroupId))
            return BadRequest(new { message = "Группа не найдена." });

        if (!await _context.OfficeOrderRules.AnyAsync(x => x.Id == item.RuleId))
            return BadRequest(new { message = "Правило заказа не найдено." });

        return null;
    }
}
public class OrdersDTO
{
    public string Location { get; set; } = "";
    public Guid LocationGUID { get; set; }
    public List<OfficeOrder>? OfficeOrders { get; set; }
}
