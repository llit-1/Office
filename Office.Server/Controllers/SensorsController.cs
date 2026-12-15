using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.PowerBi;
using Office.Server.DbContexts.PowerBi.Models;
using Office.Server.Sensors;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace Office.Server.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize(Roles = SensorRoles.Any)]
    public class SensorsController : ControllerBase
    {
        private static readonly HashSet<string> AllowedScheduleTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "daily",
            "weekly",
            "one_time",
        };

        private const string SensorRulesSchemaMessage =
            "Не найдены таблицы правил датчиков. Выполните скрипт Office.Server/Sql/SensorRulesSchema.sql в базе POWER_BI.";

        private const string SensorChatsSchemaMessage =
            "Не найдены таблицы чатов датчиков. Выполните скрипт Office.Server/Sql/SensorRulesSchema.sql в базе POWER_BI.";

        private readonly PowerBiContext _powerBiContext;

        public SensorsController(PowerBiContext powerBiContext)
        {
            _powerBiContext = powerBiContext;
        }

        public class SaveSensorRoomRequest
        {
            public string? Name { get; set; }
            public string? Ip { get; set; }
            public int? Actual { get; set; }
        }

        public class SaveSensorAlertSettingsRequest
        {
            public decimal? MinTemperature { get; set; }
            public decimal? MaxTemperature { get; set; }
            public int ViolationDelayMinutes { get; set; }
            public int RepeatDelayMinutes { get; set; }
            public int RecoveryDelayMinutes { get; set; }
            public bool IsEnabled { get; set; }
        }

        public class SaveSensorMaintenanceWindowRequest
        {
            public string? Name { get; set; }
            public string? ScheduleType { get; set; }
            public int? DaysOfWeekMask { get; set; }
            public TimeSpan? StartTime { get; set; }
            public TimeSpan? EndTime { get; set; }
            public DateTime? StartDate { get; set; }
            public DateTime? EndDate { get; set; }
            public bool IsEnabled { get; set; }
        }

        public class SaveSensorChatRequest
        {
            public string? Name { get; set; }
            public List<int>? RoomIds { get; set; }
            public List<string>? UserLogins { get; set; }
            public Dictionary<string, string>? UserDisplayNames { get; set; }
        }

        [HttpGet("rooms")]
        public async Task<IActionResult> GetRooms()
        {
            var allowedRoomIds = await GetViewableRoomIdsAsync();

            var settingsByRoom = await _powerBiContext.SensorAlertSettings
                .AsNoTracking()
                .ToDictionaryAsync(x => x.RoomId);

            var rooms = await _powerBiContext.SensorRooms
                .AsNoTracking()
                .Where(x => allowedRoomIds == null || allowedRoomIds.Contains(x.Id))
                .OrderBy(x => x.Name)
                .ToListAsync();

            var states = await CalculateRoomStatesAsync(rooms, settingsByRoom);
            // Сломанный датчик перекрывает нарушение: нули в камере -18 иначе выглядят как «Нарушение».
            foreach (var roomId in await FindBrokenRoomIdsAsync(rooms))
                states[roomId] = SensorStatusCalculator.Broken;

            return Ok(rooms.Select(x => new
            {
                id = x.Id,
                name = x.Name,
                ip = x.Ip,
                temp = x.Temp,
                actual = x.Actual,
                state = states.GetValueOrDefault(x.Id, SensorStatusCalculator.Ok),
                hasAlertSettings = settingsByRoom.ContainsKey(x.Id)
            }));
        }

        [HttpGet("rooms/ping/stream")]
        public async Task StreamRoomPings()
        {
            var allowedRoomIds = await GetViewableRoomIdsAsync();
            var rooms = await _powerBiContext.SensorRooms
                .AsNoTracking()
                .Where(x => allowedRoomIds == null || allowedRoomIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Ip })
                .ToListAsync();

            Response.ContentType = "application/x-ndjson; charset=utf-8";
            Response.Headers.CacheControl = "no-store";

            var remaining = new Queue<(int Id, string Ip)>(rooms.Select(x => (x.Id, x.Ip)));
            var running = new List<Task<(int Id, string Status)>>();
            const int maxParallelPings = 12;

            while (running.Count < maxParallelPings && remaining.Count > 0)
            {
                var room = remaining.Dequeue();
                running.Add(PingRoomAsync(room.Id, room.Ip));
            }

            while (running.Count > 0 && !HttpContext.RequestAborted.IsCancellationRequested)
            {
                var finished = await Task.WhenAny(running);
                running.Remove(finished);
                var result = await finished;

                try
                {
                    await Response.WriteAsync(JsonSerializer.Serialize(new { id = result.Id, status = result.Status }) + "\n", HttpContext.RequestAborted);
                    await Response.Body.FlushAsync(HttpContext.RequestAborted);
                }
                catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
                {
                    return;
                }

                if (remaining.Count > 0)
                {
                    var room = remaining.Dequeue();
                    running.Add(PingRoomAsync(room.Id, room.Ip));
                }
            }
        }

        private static async Task<(int Id, string Status)> PingRoomAsync(int id, string ip)
        {
            if (!IPAddress.TryParse(ip?.Trim(), out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            {
                return (id, "unknown");
            }

            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(address, 2000);
                return (id, reply.Status == IPStatus.Success ? "online" : "offline");
            }
            catch
            {
                return (id, "unknown");
            }
        }

        [HttpGet("{roomId:int}/history")]
        public async Task<IActionResult> GetRoomHistory(int roomId, [FromQuery] int hours = 24)
        {
            var allowedRoomIds = await GetViewableRoomIdsAsync();
            if (allowedRoomIds != null && !allowedRoomIds.Contains(roomId))
            {
                return Forbid();
            }

            var normalizedHours = hours switch
            {
                24 => 24,
                72 => 72,
                168 => 168,
                720 => 720,
                _ => 24
            };

            var fromDate = DateTime.Now.AddHours(-normalizedHours);

            var points = await _powerBiContext.SensorData
                .AsNoTracking()
                .Where(x => x.RoomId == roomId && x.Date >= fromDate)
                .OrderBy(x => x.Date)
                .Select(x => new
                {
                    id = x.Id,
                    roomId = x.RoomId,
                    roomName = x.RoomName,
                    temperature = x.Temperature,
                    humidity = x.Humidity,
                    date = x.Date
                })
                .ToListAsync();

            return Ok(points);
        }

        [HttpGet("rules")]
        [Authorize(Roles = SensorRoles.RuleReaders)]
        public async Task<IActionResult> GetRules()
        {
            var allowedRoomIds = await GetAllowedRoomIdsAsync();

            try
            {
                var rooms = await _powerBiContext.SensorRooms
                    .AsNoTracking()
                    .Where(x => allowedRoomIds == null || allowedRoomIds.Contains(x.Id))
                    .Select(x => new
                    {
                        x.Id,
                        x.Name,
                        x.Ip
                    })
                    .ToListAsync();

                var settings = await _powerBiContext.SensorAlertSettings
                    .AsNoTracking()
                    .ToListAsync();

                var windows = await _powerBiContext.SensorMaintenanceWindows
                    .AsNoTracking()
                    .Where(x => !x.IsDeleted)
                    .OrderBy(x => x.Name)
                    .ThenBy(x => x.StartTime)
                    .ToListAsync();

                var roomMap = rooms.ToDictionary(x => x.Id);
                var settingsByRoomId = settings.ToDictionary(x => x.RoomId);
                var windowsByRoomId = windows
                    .GroupBy(x => x.RoomId)
                    .ToDictionary(x => x.Key, x => x.ToList());

                var roomIds = settingsByRoomId.Keys
                    .Union(windowsByRoomId.Keys)
                    .OrderBy(x => x)
                    .ToList();

                var result = roomIds
                    .Where(roomMap.ContainsKey)
                    .Select(roomId =>
                    {
                        var room = roomMap[roomId];
                        var hasSettings = settingsByRoomId.TryGetValue(roomId, out var setting);
                        var roomWindows = windowsByRoomId.TryGetValue(roomId, out var roomWindowsValue)
                            ? roomWindowsValue
                            : new List<SensorMaintenanceWindow>();
                        var firstWindow = roomWindows.FirstOrDefault();

                        return new
                        {
                            id = roomId,
                            roomId,
                            sensorName = room.Name,
                            ip = room.Ip,
                            hasSettings,
                            minTemperature = setting?.MinTemperature,
                            maxTemperature = setting?.MaxTemperature,
                            violationDelayMinutes = setting?.ViolationDelayMinutes,
                            repeatDelayMinutes = setting?.RepeatDelayMinutes,
                            recoveryDelayMinutes = setting?.RecoveryDelayMinutes,
                            isEnabled = setting?.IsEnabled ?? true,
                            maintenanceWindowsCount = roomWindows.Count,
                            maintenanceSummary = firstWindow == null ? null : MapMaintenanceSummary(firstWindow),
                            hasMaintenanceWindows = roomWindows.Count > 0
                        };
                    })
                    .ToList();

                return Ok(result);
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return Ok(Array.Empty<object>());
            }
        }

        [HttpGet("{roomId:int}/settings")]
        public async Task<IActionResult> GetRoomSettings(int roomId)
        {
            var allowedRoomIds = await GetViewableRoomIdsAsync();
            if (allowedRoomIds != null && !allowedRoomIds.Contains(roomId))
            {
                return Forbid();
            }

            var roomExists = await _powerBiContext.SensorRooms.AsNoTracking().AnyAsync(x => x.Id == roomId);
            if (!roomExists)
            {
                return NotFound(new { message = "Датчик не найден." });
            }

            try
            {
                var settings = await _powerBiContext.SensorAlertSettings
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.RoomId == roomId);

                if (settings == null)
                {
                    return Ok(new
                    {
                        roomId,
                        minTemperature = (decimal?)null,
                        maxTemperature = (decimal?)null,
                        violationDelayMinutes = 15,
                        repeatDelayMinutes = 60,
                        recoveryDelayMinutes = 5,
                        isEnabled = true,
                        schemaMissing = false
                    });
                }

                // Графику нужны только границы нормы, остальное правило без доступа к настройкам не отдаём.
                if (!CanViewRules)
                {
                    return Ok(new
                    {
                        roomId,
                        minTemperature = settings.MinTemperature,
                        maxTemperature = settings.MaxTemperature,
                        isEnabled = settings.IsEnabled
                    });
                }

                return Ok(MapAlertSettings(settings));
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return Ok(new
                {
                    roomId,
                    minTemperature = (decimal?)null,
                    maxTemperature = (decimal?)null,
                    violationDelayMinutes = 15,
                    repeatDelayMinutes = 60,
                    recoveryDelayMinutes = 5,
                    isEnabled = true,
                    schemaMissing = true,
                    schemaMessage = SensorRulesSchemaMessage
                });
            }
        }

        [HttpPut("{roomId:int}/settings")]
        public async Task<IActionResult> SaveRoomSettings(int roomId, [FromBody] SaveSensorAlertSettingsRequest request)
        {
            if (!CanEditRules)
            {
                return Forbid();
            }

            var allowedRoomIds = await GetAllowedRoomIdsAsync();
            if (allowedRoomIds != null && !allowedRoomIds.Contains(roomId))
            {
                return Forbid();
            }

            var roomExists = await _powerBiContext.SensorRooms.AsNoTracking().AnyAsync(x => x.Id == roomId);
            if (!roomExists)
            {
                return NotFound(new { message = "Датчик не найден." });
            }

            var validationError = ValidateAlertSettingsRequest(request);
            if (validationError != null)
            {
                return validationError;
            }

            SensorAlertSetting? settings;
            try
            {
                settings = await _powerBiContext.SensorAlertSettings.FirstOrDefaultAsync(x => x.RoomId == roomId);
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorRulesSchemaMessage });
            }

            if (settings == null)
            {
                settings = new SensorAlertSetting
                {
                    RoomId = roomId
                };
                _powerBiContext.SensorAlertSettings.Add(settings);
            }

            settings.MinTemperature = request.MinTemperature;
            settings.MaxTemperature = request.MaxTemperature;
            settings.ViolationDelayMinutes = request.ViolationDelayMinutes;
            settings.RepeatDelayMinutes = request.RepeatDelayMinutes;
            settings.RecoveryDelayMinutes = request.RecoveryDelayMinutes;
            settings.IsEnabled = request.IsEnabled;

            try
            {
                await _powerBiContext.SaveChangesAsync();
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorRulesSchemaMessage });
            }

            return Ok(MapAlertSettings(settings));
        }

        [HttpDelete("{roomId:int}/settings")]
        public async Task<IActionResult> DeleteRoomSettings(int roomId)
        {
            if (!CanEditRules)
            {
                return Forbid();
            }

            var allowedRoomIds = await GetAllowedRoomIdsAsync();
            if (allowedRoomIds != null && !allowedRoomIds.Contains(roomId))
            {
                return Forbid();
            }

            var roomExists = await _powerBiContext.SensorRooms.AsNoTracking().AnyAsync(x => x.Id == roomId);
            if (!roomExists)
            {
                return NotFound(new { message = "Датчик не найден." });
            }

            try
            {
                var settings = await _powerBiContext.SensorAlertSettings.FirstOrDefaultAsync(x => x.RoomId == roomId);
                var maintenanceWindows = await _powerBiContext.SensorMaintenanceWindows
                    .Where(x => x.RoomId == roomId && !x.IsDeleted)
                    .ToListAsync();

                if (settings == null && maintenanceWindows.Count == 0)
                {
                    return NotFound(new { message = "Правило для этого датчика не найдено." });
                }

                var deletedAt = DateTime.UtcNow;
                foreach (var window in maintenanceWindows)
                {
                    window.IsDeleted = true;
                    window.DeletedAt = deletedAt;
                }

                if (settings != null)
                {
                    _powerBiContext.SensorAlertSettings.Remove(settings);
                }

                await _powerBiContext.SaveChangesAsync();
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorRulesSchemaMessage });
            }

            return NoContent();
        }

        [HttpGet("{roomId:int}/maintenance-windows")]
        public async Task<IActionResult> GetMaintenanceWindows(int roomId, [FromQuery] bool includeDeleted = false)
        {
            var allowedRoomIds = await GetViewableRoomIdsAsync();
            if (allowedRoomIds != null && !allowedRoomIds.Contains(roomId))
            {
                return Forbid();
            }

            var roomExists = await _powerBiContext.SensorRooms.AsNoTracking().AnyAsync(x => x.Id == roomId);
            if (!roomExists)
            {
                return NotFound(new { message = "Датчик не найден." });
            }

            try
            {
                var windows = await _powerBiContext.SensorMaintenanceWindows
                    .AsNoTracking()
                    .Where(x => x.RoomId == roomId && (includeDeleted || !x.IsDeleted))
                    .OrderBy(x => x.Name)
                    .ThenBy(x => x.StartTime)
                    .ToListAsync();

                return Ok(windows.Select(MapMaintenanceWindow));
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return Ok(Array.Empty<object>());
            }
        }

        [HttpPost("{roomId:int}/maintenance-windows")]
        public async Task<IActionResult> CreateMaintenanceWindow(int roomId, [FromBody] SaveSensorMaintenanceWindowRequest request)
        {
            if (!CanEditRules)
            {
                return Forbid();
            }

            var allowedRoomIds = await GetAllowedRoomIdsAsync();
            if (allowedRoomIds != null && !allowedRoomIds.Contains(roomId))
            {
                return Forbid();
            }

            var roomExists = await _powerBiContext.SensorRooms.AsNoTracking().AnyAsync(x => x.Id == roomId);
            if (!roomExists)
            {
                return NotFound(new { message = "Датчик не найден." });
            }

            var validationError = ValidateMaintenanceWindowRequest(request);
            if (validationError != null)
            {
                return validationError;
            }

            if (NormalizeScheduleType(request.ScheduleType) == "one_time" && !IsOneTimeStartInFuture(request))
            {
                return BadRequest(new { message = "Дата и время начала не могут быть в прошлом." });
            }

            var window = new SensorMaintenanceWindow
            {
                RoomId = roomId,
                Name = request.Name!.Trim(),
                ScheduleType = NormalizeScheduleType(request.ScheduleType!),
                DaysOfWeekMask = request.DaysOfWeekMask,
                StartTime = request.StartTime!.Value,
                EndTime = request.EndTime!.Value,
                StartDate = request.StartDate?.Date,
                EndDate = request.EndDate?.Date,
                IsEnabled = request.IsEnabled,
                CreatedAt = DateTime.UtcNow
            };

            _powerBiContext.SensorMaintenanceWindows.Add(window);

            try
            {
                await _powerBiContext.SaveChangesAsync();
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorRulesSchemaMessage });
            }

            return Ok(MapMaintenanceWindow(window));
        }

        [HttpPut("maintenance-windows/{windowId:int}")]
        public async Task<IActionResult> UpdateMaintenanceWindow(int windowId, [FromBody] SaveSensorMaintenanceWindowRequest request)
        {
            if (!CanEditRules)
            {
                return Forbid();
            }

            SensorMaintenanceWindow? window;
            try
            {
                window = await _powerBiContext.SensorMaintenanceWindows.FirstOrDefaultAsync(x => x.Id == windowId);
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorRulesSchemaMessage });
            }

            if (window == null)
            {
                return NotFound(new { message = "Окно техработ не найдено." });
            }

            var allowedRoomIds = await GetAllowedRoomIdsAsync();
            if (allowedRoomIds != null && !allowedRoomIds.Contains(window.RoomId))
            {
                return Forbid();
            }

            var validationError = ValidateMaintenanceWindowRequest(request);
            if (validationError != null)
            {
                return validationError;
            }

            var updateGuardError = ValidateMaintenanceWindowUpdate(window, request);
            if (updateGuardError != null)
            {
                return updateGuardError;
            }

            window.Name = request.Name!.Trim();
            window.ScheduleType = NormalizeScheduleType(request.ScheduleType!);
            window.DaysOfWeekMask = request.DaysOfWeekMask;
            window.StartTime = request.StartTime!.Value;
            window.EndTime = request.EndTime!.Value;
            window.StartDate = request.StartDate?.Date;
            window.EndDate = request.EndDate?.Date;
            window.IsEnabled = request.IsEnabled;

            try
            {
                await _powerBiContext.SaveChangesAsync();
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorRulesSchemaMessage });
            }

            return Ok(MapMaintenanceWindow(window));
        }

        [HttpDelete("maintenance-windows/{windowId:int}")]
        public async Task<IActionResult> DeleteMaintenanceWindow(int windowId)
        {
            if (!CanEditRules)
            {
                return Forbid();
            }

            SensorMaintenanceWindow? window;
            try
            {
                window = await _powerBiContext.SensorMaintenanceWindows.FirstOrDefaultAsync(x => x.Id == windowId);
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorRulesSchemaMessage });
            }

            if (window == null)
            {
                return NotFound(new { message = "Окно техработ не найдено." });
            }

            var allowedRoomIds = await GetAllowedRoomIdsAsync();
            if (allowedRoomIds != null && !allowedRoomIds.Contains(window.RoomId))
            {
                return Forbid();
            }

            window.IsDeleted = true;
            window.DeletedAt = DateTime.UtcNow;

            try
            {
                await _powerBiContext.SaveChangesAsync();
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorRulesSchemaMessage });
            }

            return NoContent();
        }

        [HttpGet("chats")]
        [Authorize(Roles = SensorRoles.Full)]
        public async Task<IActionResult> GetChats()
        {
            try
            {
                var chats = await _powerBiContext.SensorChats
                    .AsNoTracking()
                    .Where(x => x.Actual == 1)
                    .OrderBy(x => x.Name)
                    .ToListAsync();

                var chatRooms = await _powerBiContext.SensorChatRooms
                    .AsNoTracking()
                    .ToListAsync();

                var chatUsers = await _powerBiContext.SensorChatUsers
                    .AsNoTracking()
                    .ToListAsync();

                var roomNames = await _powerBiContext.SensorRooms
                    .AsNoTracking()
                    .Select(x => new { x.Id, x.Name })
                    .ToDictionaryAsync(x => x.Id, x => x.Name);

                var result = chats.Select(chat =>
                {
                    var roomIds = chatRooms
                        .Where(x => x.ChatId == chat.Id)
                        .Select(x => x.RoomId)
                        .Distinct()
                        .ToList();

                    var visibleRoomNames = roomIds
                        .Where(roomNames.ContainsKey)
                        .Select(roomId => roomNames[roomId])
                        .OrderBy(name => name)
                        .ToList();

                    var userCount = chatUsers
                        .Where(x => x.ChatId == chat.Id)
                        .Select(x => x.UserLogin)
                        .Distinct()
                        .Count();

                    return new
                    {
                        id = chat.Id,
                        name = chat.Name,
                        sensorsCount = roomIds.Count,
                        usersCount = userCount,
                        sensorsSummary = visibleRoomNames.Count == 0 ? null : string.Join(", ", visibleRoomNames.Take(3)),
                        hasMoreSensors = visibleRoomNames.Count > 3
                    };
                });

                return Ok(result);
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return Ok(Array.Empty<object>());
            }
        }

        [HttpGet("chats/{chatId:int}")]
        [Authorize(Roles = SensorRoles.Full)]
        public async Task<IActionResult> GetChatById(int chatId)
        {
            try
            {
                var chat = await _powerBiContext.SensorChats
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == chatId && x.Actual == 1);

                if (chat == null)
                {
                    return NotFound(new { message = "Чат не найден." });
                }

                var roomIds = await _powerBiContext.SensorChatRooms
                    .AsNoTracking()
                    .Where(x => x.ChatId == chatId)
                    .Select(x => x.RoomId)
                    .ToListAsync();

                var userIds = await _powerBiContext.SensorChatUsers
                    .AsNoTracking()
                    .Where(x => x.ChatId == chatId)
                    .Select(x => x.UserLogin)
                    .ToListAsync();

                return Ok(new
                {
                    id = chat.Id,
                    name = chat.Name,
                    roomIds,
                    userLogins = userIds
                });
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorChatsSchemaMessage });
            }
        }

        [HttpPost("chats")]
        [Authorize(Roles = SensorRoles.Full)]
        public async Task<IActionResult> CreateChat([FromBody] SaveSensorChatRequest request)
        {
            var validationError = await ValidateSensorChatRequest(request);
            if (validationError != null)
            {
                return validationError;
            }

            var roomIds = request.RoomIds!.Where(x => x > 0).Distinct().ToList();
            var userLogins = request.UserLogins!
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var chat = new SensorChat
            {
                Name = request.Name!.Trim(),
                Actual = 1
            };

            _powerBiContext.SensorChats.Add(chat);

            try
            {
                await _powerBiContext.SaveChangesAsync();

                _powerBiContext.SensorChatRooms.AddRange(roomIds.Select(roomId => new SensorChatRoom
                {
                    ChatId = chat.Id,
                    RoomId = roomId
                }));

                _powerBiContext.SensorChatUsers.AddRange(userLogins.Select(userLogin => new SensorChatUser
                {
                    ChatId = chat.Id,
                    UserLogin = userLogin,
                    DisplayName = request.UserDisplayNames?.GetValueOrDefault(userLogin)
                }));

                await _powerBiContext.SaveChangesAsync();
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorChatsSchemaMessage });
            }

            return Ok(new
            {
                id = chat.Id,
                name = chat.Name,
                roomIds,
                userLogins
            });
        }

        [HttpPut("chats/{chatId:int}")]
        [Authorize(Roles = SensorRoles.Full)]
        public async Task<IActionResult> UpdateChat(int chatId, [FromBody] SaveSensorChatRequest request)
        {
            var validationError = await ValidateSensorChatRequest(request);
            if (validationError != null)
            {
                return validationError;
            }

            SensorChat? chat;
            try
            {
                chat = await _powerBiContext.SensorChats.FirstOrDefaultAsync(x => x.Id == chatId && x.Actual == 1);
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorChatsSchemaMessage });
            }

            if (chat == null)
            {
                return NotFound(new { message = "Чат не найден." });
            }

            var roomIds = request.RoomIds!.Where(x => x > 0).Distinct().ToList();
            var userLogins = request.UserLogins!
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            chat.Name = request.Name!.Trim();

            try
            {
                var currentRooms = await _powerBiContext.SensorChatRooms
                    .Where(x => x.ChatId == chatId)
                    .ToListAsync();

                var currentUsers = await _powerBiContext.SensorChatUsers
                    .Where(x => x.ChatId == chatId)
                    .ToListAsync();

                if (currentRooms.Count > 0)
                {
                    _powerBiContext.SensorChatRooms.RemoveRange(currentRooms);
                }

                if (currentUsers.Count > 0)
                {
                    _powerBiContext.SensorChatUsers.RemoveRange(currentUsers);
                }

                _powerBiContext.SensorChatRooms.AddRange(roomIds.Select(roomId => new SensorChatRoom
                {
                    ChatId = chatId,
                    RoomId = roomId
                }));

                _powerBiContext.SensorChatUsers.AddRange(userLogins.Select(userLogin => new SensorChatUser
                {
                    ChatId = chatId,
                    UserLogin = userLogin,
                    DisplayName = request.UserDisplayNames?.GetValueOrDefault(userLogin)
                }));

                await _powerBiContext.SaveChangesAsync();
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorChatsSchemaMessage });
            }

            return Ok(new
            {
                id = chat.Id,
                name = chat.Name,
                roomIds,
                userLogins
            });
        }

        [HttpDelete("chats/{chatId:int}")]
        [Authorize(Roles = SensorRoles.Full)]
        public async Task<IActionResult> DeleteChat(int chatId)
        {
            SensorChat? chat;
            try
            {
                chat = await _powerBiContext.SensorChats.FirstOrDefaultAsync(x => x.Id == chatId && x.Actual == 1);
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorChatsSchemaMessage });
            }

            if (chat == null)
            {
                return NotFound(new { message = "Чат не найден." });
            }

            try
            {
                chat.Actual = 0;
                await _powerBiContext.SaveChangesAsync();
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorChatsSchemaMessage });
            }

            return NoContent();
        }

        [HttpPost]
        [Authorize(Roles = SensorRoles.Full)]
        public async Task<IActionResult> CreateRoom([FromBody] SaveSensorRoomRequest request)
        {
            var validationError = ValidateSensorRoomRequest(request);
            if (validationError != null)
            {
                return validationError;
            }

            var room = new SensorRoom
            {
                Name = request.Name!.Trim(),
                Ip = request.Ip!.Trim(),
                Actual = request.Actual ?? 1,
                State = "OK"
            };

            _powerBiContext.SensorRooms.Add(room);
            await _powerBiContext.SaveChangesAsync();

            return Ok(MapRoom(room));
        }

        [HttpPut("{roomId:int}")]
        [Authorize(Roles = SensorRoles.Full)]
        public async Task<IActionResult> UpdateRoom(int roomId, [FromBody] SaveSensorRoomRequest request)
        {
            var room = await _powerBiContext.SensorRooms.FirstOrDefaultAsync(x => x.Id == roomId);
            if (room == null)
            {
                return NotFound(new { message = "Датчик не найден." });
            }

            var validationError = ValidateSensorRoomRequest(request);
            if (validationError != null)
            {
                return validationError;
            }

            room.Name = request.Name!.Trim();
            room.Ip = request.Ip!.Trim();
            room.Actual = request.Actual ?? room.Actual;

            await _powerBiContext.SaveChangesAsync();

            return Ok(MapRoom(room));
        }

        private IActionResult? ValidateSensorRoomRequest(SaveSensorRoomRequest request)
        {
            var name = request.Name?.Trim();
            var ip = request.Ip?.Trim();

            if (string.IsNullOrWhiteSpace(name))
            {
                return BadRequest(new { message = "Название датчика обязательно." });
            }

            if (string.IsNullOrWhiteSpace(ip))
            {
                return BadRequest(new { message = "IP датчика обязателен." });
            }

            if (name.Length > 60)
            {
                return BadRequest(new { message = "Название датчика не должно превышать 60 символов." });
            }

            if (ip.Length > 20)
            {
                return BadRequest(new { message = "IP датчика не должен превышать 20 символов." });
            }

            if (request.Actual is not null && request.Actual is not (0 or 1))
            {
                return BadRequest(new { message = "Активность датчика может быть только 0 или 1." });
            }

            return null;
        }

        private IActionResult? ValidateAlertSettingsRequest(SaveSensorAlertSettingsRequest request)
        {
            if (request.MinTemperature.HasValue && request.MaxTemperature.HasValue && request.MinTemperature > request.MaxTemperature)
            {
                return BadRequest(new { message = "Минимальная температура не может быть больше максимальной." });
            }

            if (request.ViolationDelayMinutes < 1 || request.RepeatDelayMinutes < 1 || request.RecoveryDelayMinutes < 1)
            {
                return BadRequest(new { message = "Все интервалы уведомлений должны быть не меньше 1 минуты." });
            }

            return null;
        }

        private IActionResult? ValidateMaintenanceWindowRequest(SaveSensorMaintenanceWindowRequest request)
        {
            var name = request.Name?.Trim();
            var scheduleType = NormalizeScheduleType(request.ScheduleType);

            if (string.IsNullOrWhiteSpace(name))
            {
                return BadRequest(new { message = "Название окна техработ обязательно." });
            }

            if (name.Length > 120)
            {
                return BadRequest(new { message = "Название окна техработ не должно превышать 120 символов." });
            }

            if (!AllowedScheduleTypes.Contains(scheduleType))
            {
                return BadRequest(new { message = "Неизвестный тип расписания." });
            }

            if (request.StartTime == null || request.EndTime == null)
            {
                return BadRequest(new { message = "Для окна техработ нужно указать время начала и окончания." });
            }

            if (scheduleType == "weekly" && (!request.DaysOfWeekMask.HasValue || request.DaysOfWeekMask.Value < 1 || request.DaysOfWeekMask.Value > 127))
            {
                return BadRequest(new { message = "Для еженедельного расписания нужно выбрать хотя бы один день недели." });
            }

            if (scheduleType == "daily")
            {
                request.DaysOfWeekMask = null;
                request.StartDate = null;
                request.EndDate = null;
            }

            if (scheduleType == "weekly")
            {
                request.StartDate = null;
                request.EndDate = null;
            }

            if (scheduleType == "one_time")
            {
                if (!request.StartDate.HasValue || !request.EndDate.HasValue)
                {
                    return BadRequest(new { message = "Для разового окна техработ нужно указать даты начала и окончания." });
                }

                if (request.StartDate.Value.Date > request.EndDate.Value.Date)
                {
                    return BadRequest(new { message = "Дата начала не может быть позже даты окончания." });
                }

                request.DaysOfWeekMask = null;
            }

            return null;
        }

        /// <summary>
        /// Whether a one_time window's configured start date+time is not before now.
        /// Only meaningful when the caller is actually setting/moving the start
        /// (a fresh create, or an update of a window that hasn't started yet) —
        /// re-saving an already-started window's unchanged start must not be
        /// re-validated against "now" or it would reject every such save.
        /// </summary>
        private static bool IsOneTimeStartInFuture(SaveSensorMaintenanceWindowRequest request)
        {
            var startsAt = request.StartDate!.Value.Date + request.StartTime!.Value;
            return startsAt >= DateTime.Now;
        }

        private static IActionResult? ValidateMaintenanceWindowUpdate(SensorMaintenanceWindow existing, SaveSensorMaintenanceWindowRequest request)
        {
            var newScheduleType = NormalizeScheduleType(request.ScheduleType);

            if (existing.ScheduleType != newScheduleType)
            {
                return new BadRequestObjectResult(new { message = "Тип расписания нельзя менять после создания. Удалите окно и создайте новое." });
            }

            if (existing.ScheduleType is "daily" or "weekly")
            {
                var scheduleChanged =
                    existing.StartTime != request.StartTime ||
                    existing.EndTime != request.EndTime ||
                    existing.DaysOfWeekMask != request.DaysOfWeekMask;

                if (scheduleChanged)
                {
                    return new BadRequestObjectResult(new
                    {
                        message = "Расписание повторяющегося окна техработ нельзя менять после создания. Удалите окно и создайте новое с нужным временем."
                    });
                }
            }

            if (existing.ScheduleType == "one_time" && existing.StartDate.HasValue)
            {
                var existingStartsAt = existing.StartDate.Value.Date + existing.StartTime;

                if (existingStartsAt <= DateTime.Now)
                {
                    // Already started: the start moment is a fact now, not a plan —
                    // neither the date nor the time-of-day may move.
                    if (request.StartDate?.Date != existing.StartDate.Value.Date || request.StartTime != existing.StartTime)
                    {
                        return new BadRequestObjectResult(new { message = "Время начала уже наступило, его нельзя изменить." });
                    }
                }
                else if (!IsOneTimeStartInFuture(request))
                {
                    // Not started yet, but the caller is moving it — still can't land in the past.
                    return new BadRequestObjectResult(new { message = "Дата и время начала не могут быть в прошлом." });
                }
            }

            return null;
        }

        private async Task<IActionResult?> ValidateSensorChatRequest(SaveSensorChatRequest request)
        {
            var name = request.Name?.Trim();

            if (string.IsNullOrWhiteSpace(name))
            {
                return BadRequest(new { message = "Название чата обязательно." });
            }

            if (name.Length > 120)
            {
                return BadRequest(new { message = "Название чата не должно превышать 120 символов." });
            }

            var roomIds = request.RoomIds?
                .Where(x => x > 0)
                .Distinct()
                .ToList() ?? new List<int>();

            if (roomIds.Count == 0)
            {
                return BadRequest(new { message = "Выберите хотя бы один датчик." });
            }

            var userLogins = request.UserLogins?
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList() ?? new List<string>();

            if (userLogins.Count == 0)
            {
                return BadRequest(new { message = "Выберите хотя бы одного пользователя." });
            }

            try
            {
                var existingRoomIds = await _powerBiContext.SensorRooms
                    .AsNoTracking()
                    .Where(x => roomIds.Contains(x.Id))
                    .Select(x => x.Id)
                    .ToListAsync();

                if (existingRoomIds.Count != roomIds.Count)
                {
                    return BadRequest(new { message = "Часть выбранных датчиков не найдена." });
                }
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new { message = SensorChatsSchemaMessage });
            }

            return null;
        }

        /// <summary>
        /// Статус считается по показаниям, а не по SensorRooms.State: внешний сервис уведомлений это поле не обновляет.
        /// Показания и окна техработ читаются одним запросом на все датчики с включённым правилом.
        /// </summary>
        private async Task<Dictionary<int, string>> CalculateRoomStatesAsync(
            List<SensorRoom> rooms,
            Dictionary<int, SensorAlertSetting> settingsByRoom)
        {
            var now = DateTime.Now;
            var ruledRooms = rooms
                .Where(room => room.Actual != 0
                    && settingsByRoom.TryGetValue(room.Id, out var settings)
                    && settings.IsEnabled
                    && (settings.MinTemperature is not null || settings.MaxTemperature is not null))
                .Select(room => room.Id)
                .ToList();
            if (ruledRooms.Count == 0)
                return new Dictionary<int, string>();

            var lookBack = ruledRooms.Max(roomId => SensorStatusCalculator.LookBack(settingsByRoom[roomId]));
            var from = now - lookBack;

            var points = await _powerBiContext.SensorData
                .AsNoTracking()
                .Where(x => ruledRooms.Contains(x.RoomId) && x.Date >= from)
                .Select(x => new SensorDataPoint { RoomId = x.RoomId, Temperature = x.Temperature, Date = x.Date })
                .ToListAsync();

            List<SensorMaintenanceWindow> windows;
            try
            {
                windows = await _powerBiContext.SensorMaintenanceWindows
                    .AsNoTracking()
                    .Where(x => ruledRooms.Contains(x.RoomId) && !x.IsDeleted)
                    .ToListAsync();
            }
            catch (SqlException ex) when (IsMissingObjectError(ex))
            {
                windows = new List<SensorMaintenanceWindow>();
            }

            var pointsByRoom = points.ToLookup(x => x.RoomId);
            var windowsByRoom = windows.ToLookup(x => x.RoomId);

            return ruledRooms.ToDictionary(
                roomId => roomId,
                roomId =>
                {
                    var settings = settingsByRoom[roomId];
                    var roomFrom = now - SensorStatusCalculator.LookBack(settings);
                    return SensorStatusCalculator.Calculate(
                        settings,
                        pointsByRoom[roomId].Where(point => point.Date >= roomFrom),
                        windowsByRoom[roomId].ToList(),
                        now);
                });
        }

        /// <summary>Включённые датчики, которые весь последний час присылают только нули.</summary>
        private async Task<List<int>> FindBrokenRoomIdsAsync(List<SensorRoom> rooms)
        {
            var activeRoomIds = rooms.Where(room => room.Actual != 0).Select(room => room.Id).ToList();
            if (activeRoomIds.Count == 0)
                return new List<int>();

            var from = DateTime.Now - SensorStatusCalculator.BrokenLookBack;
            var points = await _powerBiContext.SensorData
                .AsNoTracking()
                .Where(x => activeRoomIds.Contains(x.RoomId) && x.Date >= from)
                .Select(x => new SensorDataPoint { RoomId = x.RoomId, Temperature = x.Temperature, Humidity = x.Humidity })
                .ToListAsync();

            return points
                .GroupBy(x => x.RoomId)
                .Where(group => SensorStatusCalculator.SendsOnlyZeros(group))
                .Select(group => group.Key)
                .ToList();
        }

        private static string NormalizeScheduleType(string? value) => value?.Trim().ToLowerInvariant() ?? string.Empty;

        private static object MapRoom(SensorRoom room) => new
        {
            id = room.Id,
            name = room.Name,
            ip = room.Ip,
            temp = room.Temp,
            actual = room.Actual,
            state = room.State,
            hasAlertSettings = false
        };

        private static object MapAlertSettings(SensorAlertSetting settings) => new
        {
            roomId = settings.RoomId,
            minTemperature = settings.MinTemperature,
            maxTemperature = settings.MaxTemperature,
            violationDelayMinutes = settings.ViolationDelayMinutes,
            repeatDelayMinutes = settings.RepeatDelayMinutes,
            recoveryDelayMinutes = settings.RecoveryDelayMinutes,
            isEnabled = settings.IsEnabled,
            schemaMissing = false
        };

        private static object MapMaintenanceWindow(SensorMaintenanceWindow window) => new
        {
            id = window.Id,
            roomId = window.RoomId,
            name = window.Name,
            scheduleType = window.ScheduleType,
            daysOfWeekMask = window.DaysOfWeekMask,
            startTime = window.StartTime.ToString(@"hh\:mm"),
            endTime = window.EndTime.ToString(@"hh\:mm"),
            startDate = window.StartDate?.ToString("yyyy-MM-dd"),
            endDate = window.EndDate?.ToString("yyyy-MM-dd"),
            isEnabled = window.IsEnabled,
            createdAt = window.CreatedAt.ToString("o"),
            deletedAt = window.DeletedAt?.ToString("o")
        };

        private static string MapMaintenanceSummary(SensorMaintenanceWindow window)
        {
            var timePart = $"{window.StartTime:hh\\:mm} - {window.EndTime:hh\\:mm}";

            return window.ScheduleType switch
            {
                "daily" => $"Каждый день, {timePart}",
                "weekly" => $"Еженедельно, {timePart}",
                "one_time" => $"{window.StartDate:yyyy-MM-dd} - {window.EndDate:yyyy-MM-dd}, {timePart}",
                _ => timePart
            };
        }

        private static bool IsMissingObjectError(SqlException ex) => ex.Number == 208;

        private bool HasFullAccess => User.IsInRole(SensorRoles.Full);

        private bool CanEditRules => User.IsInRole(SensorRoles.Full) || User.IsInRole(SensorRoles.Edit);

        private bool CanViewRules => CanEditRules || User.IsInRole(SensorRoles.View);

        /// <summary>
        /// Датчики для списка и графиков. Роль просмотра всех графиков видит все датчики, но на правила
        /// и их правку это не распространяется: там действует <see cref="GetAllowedRoomIdsAsync"/>.
        /// </summary>
        private async Task<HashSet<int>?> GetViewableRoomIdsAsync() =>
            User.IsInRole(SensorRoles.ViewAll) ? null : await GetAllowedRoomIdsAsync();

        /// <summary>
        /// Null means unrestricted (full access). An empty set means the user
        /// has no chats bound to any sensor, so nothing is visible to them.
        /// </summary>
        private async Task<HashSet<int>?> GetAllowedRoomIdsAsync()
        {
            if (HasFullAccess)
            {
                return null;
            }

            var login = User.Identity?.Name;
            if (string.IsNullOrEmpty(login))
            {
                return new HashSet<int>();
            }

            var chatIds = await _powerBiContext.SensorChatUsers
                .AsNoTracking()
                .Where(x => x.UserLogin.ToLower() == login.ToLower())
                .Select(x => x.ChatId)
                .ToListAsync();

            if (chatIds.Count == 0)
            {
                return new HashSet<int>();
            }

            var activeChatIds = await _powerBiContext.SensorChats
                .AsNoTracking()
                .Where(x => chatIds.Contains(x.Id) && x.Actual == 1)
                .Select(x => x.Id)
                .ToListAsync();

            var roomIds = await _powerBiContext.SensorChatRooms
                .AsNoTracking()
                .Where(x => activeChatIds.Contains(x.ChatId))
                .Select(x => x.RoomId)
                .Distinct()
                .ToListAsync();

            return roomIds.ToHashSet();
        }
    }
}
