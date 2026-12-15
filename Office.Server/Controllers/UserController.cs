using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Nx;
using Office.Server.Reports;
using Office.Server.Security;
using System.DirectoryServices;
using System.DirectoryServices.AccountManagement;

namespace Office.Server.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize(Roles = "Users")]
    public class UserController : ControllerBase
    {
        private readonly RKNETDBContext _context;
        private readonly NxUserSyncService _nxUserSync;

        public UserController(RKNETDBContext context, NxUserSyncService nxUserSync)
        {
            _context = context;
            _nxUserSync = nxUserSync;
        }

        // 1) Получение всех пользователей
        [HttpGet("users")]
        public async Task<ActionResult<IEnumerable<OfficeUser>>> GetAllUsers()
        {
            await SyncUsersWithAdAsync();
            // Groups and points come along for the counts in the list (roles and location details are not loaded).
            return await _context.OfficeUser.AsNoTracking()
                .Include(x => x.OfficeGroup)
                .Include(x => x.Locations)
                .ToListAsync();
        }

        /// <summary>
        /// Сверка с AD при открытии списка. ФИО и должность берутся из AD у всех найденных там учёток — так же,
        /// как при входе, только не дожидаясь входа. Активные учётки, которые в AD отключены или удалены,
        /// выключаются (Actual = 0) вместе с доступом в NX: портал сверяется с AD только при вводе пароля,
        /// а сессия продлевается по куке. Если AD не ответил или не нашёл никого, ничего не меняем.
        /// Если не нашлось подозрительно много активных учёток, ненайденных не трогаем: похоже на неполный ответ AD.
        /// </summary>
        private async Task SyncUsersWithAdAsync()
        {
            var users = await _context.OfficeUser
                .Include(x => x.OfficeGroup).ThenInclude(x => x.OfficeRole)
                .Include(x => x.Locations)
                .ToListAsync();
            if (users.Count == 0)
                return;

            var accounts = LoadAdAccounts(users.Select(x => x.Login.Trim()).ToList());
            // Nobody found at all looks like a directory failure, not a mass dismissal.
            if (accounts is null || accounts.Count == 0)
                return;

            var logger = HttpContext?.RequestServices?.GetService<ILogger<UserController>>();
            var active = users.Where(x => x.Actual == 1).ToList();
            var missing = active.Count(x => !accounts.ContainsKey(x.Login.Trim()));
            var trustMissing = missing < active.Count && missing <= Math.Max(MaxMissingAccounts, active.Count / 20);
            if (!trustMissing)
                logger?.LogWarning("AD did not return {Missing} of {Active} active users; the missing ones were left as they are.", missing, active.Count);

            foreach (var user in users)
            {
                if (accounts.TryGetValue(user.Login.Trim(), out var account))
                {
                    // Same mapping as the login: an attribute missing in AD becomes null here too.
                    user.Surname = account.Surname?.Trim();
                    user.Name = account.Name?.Trim();
                    user.Patronymic = account.Patronymic?.Trim();
                    user.Position = account.Position?.Trim();
                }

                if (user.Actual != 1 || account is { Enabled: true } || (account is null && !trustMissing))
                    continue;

                user.Actual = 0;
                logger?.LogInformation("User {OfficeUserId} is disabled or missing in AD and was deactivated.", user.Id);
                if (!NxUserSyncService.HasNxRole(user))
                    continue;
                try
                {
                    await _nxUserSync.SyncUserAsync(user);
                }
                catch (NxException ex)
                {
                    // The portal switch-off matters more than NX: keep it and leave a trace to fix NX by hand.
                    logger?.LogWarning(ex, "NX access of deactivated user {OfficeUserId} was not removed.", user.Id);
                }
            }

            // Only what actually differs from the database is written.
            await _context.SaveChangesAsync();
        }

        /// <summary>Столько активных учёток (или 5%, если это больше) могут разом пропасть из AD на самом деле.</summary>
        private const int MaxMissingAccounts = 5;

        public sealed record AdAccount(bool Enabled, string? Surname, string? Name, string? Patronymic, string? Position);

        /// <summary>
        /// Учётки в AD по логинам: включена ли и ФИО с должностью. Логина нет в словаре — учётки в AD нет.
        /// Логин с «@» ищется по UPN (старые учётки). null — AD недоступен.
        /// </summary>
        protected virtual IReadOnlyDictionary<string, AdAccount>? LoadAdAccounts(IReadOnlyCollection<string> logins)
        {
            var accounts = new Dictionary<string, AdAccount>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var root = new DirectoryEntry();
                foreach (var chunk in logins.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(100))
                {
                    var terms = string.Concat(chunk.Select(login =>
                        login.Contains('@')
                            ? $"(userPrincipalName={EscapeLdap(login)})"
                            : $"(sAMAccountName={EscapeLdap(login)})"));
                    using var searcher = new DirectorySearcher(root, $"(&(objectCategory=person)(objectClass=user)(|{terms}))")
                    {
                        PageSize = 500
                    };
                    searcher.PropertiesToLoad.AddRange(
                        ["sAMAccountName", "userPrincipalName", "userAccountControl", "sn", "givenName", "middleName", "title"]);

                    using var results = searcher.FindAll();
                    foreach (SearchResult result in results)
                    {
                        var flags = result.Properties["userAccountControl"] is { Count: > 0 } uac ? Convert.ToInt32(uac[0]) : 0;
                        var account = new AdAccount(
                            (flags & 2) == 0, // ACCOUNTDISABLE
                            Read(result, "sn"),
                            Read(result, "givenName"),
                            Read(result, "middleName"),
                            Read(result, "title"));
                        foreach (var property in new[] { "sAMAccountName", "userPrincipalName" })
                        {
                            if (Read(result, property) is { Length: > 0 } key)
                                accounts[key] = account;
                        }
                    }
                }

                return accounts;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                HttpContext?.RequestServices?.GetService<ILogger<UserController>>()
                    ?.LogWarning(ex, "AD accounts could not be read; users were left as they are.");
                return null;
            }

            static string? Read(SearchResult result, string property) =>
                result.Properties[property] is { Count: > 0 } values ? values[0]?.ToString() : null;
        }

        private static string EscapeLdap(string value) =>
            string.Concat(value.Select(ch => ch switch
            {
                '\\' => "\\5c",
                '*' => "\\2a",
                '(' => "\\28",
                ')' => "\\29",
                '\0' => "\\00",
                _ => ch.ToString()
            }));

        [HttpGet("ad-users")]
        public ActionResult<IEnumerable<AdDirectoryUserModel>> GetAdUsers()
        {
            using var context = new PrincipalContext(ContextType.Domain);
            using var queryFilter = new UserPrincipal(context)
            {
                Enabled = true
            };
            using var searcher = new PrincipalSearcher(queryFilter);

            var users = searcher.FindAll()
                .OfType<UserPrincipal>()
                .Select(user =>
                {
                    var entry = user.GetUnderlyingObject() as DirectoryEntry;
                    var login = user.SamAccountName?.Trim();
                    if (string.IsNullOrWhiteSpace(login))
                    {
                        return null;
                    }

                    var firstName = entry?.Properties["givenName"]?.Value?.ToString()?.Trim();
                    var lastName = entry?.Properties["sn"]?.Value?.ToString()?.Trim();
                    var middleName = entry?.Properties["middleName"]?.Value?.ToString()?.Trim();
                    var displayName = entry?.Properties["displayName"]?.Value?.ToString()?.Trim();
                    var position = entry?.Properties["title"]?.Value?.ToString()?.Trim();

                    if (string.IsNullOrWhiteSpace(displayName))
                    {
                        var nameParts = new[] { lastName, firstName, middleName }
                            .Where(value => !string.IsNullOrWhiteSpace(value));

                        displayName = string.Join(" ", nameParts);
                    }

                    return new AdDirectoryUserModel
                    {
                        Login = login,
                        FullName = string.IsNullOrWhiteSpace(displayName) ? login : displayName,
                        Position = position
                    };
                })
                .Where(user => user != null)
                .DistinctBy(user => user!.Login, StringComparer.OrdinalIgnoreCase)
                .OrderBy(user => user!.FullName, StringComparer.CurrentCultureIgnoreCase)
                .Select(user => user!)
                .ToList();

            return Ok(users);
        }

        // 2) Получение пользователя по Id (развёрнуто)
        [HttpGet("users/{id}")]
        public async Task<ActionResult<OfficeUserModel>> GetUserById(int id)
        {
            var user = await _context.OfficeUser
                .Include(u => u.Locations)
                .Include(u => u.OfficeGroup)
                .FirstOrDefaultAsync(u => u.Id == id);
            if (user == null)
                return NotFound();
            OfficeUserModel officeUserModel = new(user);
            officeUserModel.Locations = _context.Locations.Include(x => x.LocationType).ToList();
            officeUserModel.officeGroups = _context.OfficeGroup.Include(x => x.OfficeRole).ToList();
            officeUserModel.officeBids = _context.OfficeBids.Where(x => x.OfficeUser.Id == id && x.Status == 0).ToList();

            var reportLinks = await _context.OfficeReportSettings.AsNoTracking()
                .Where(x => x.OfficeUserId == id && (x.ReportCode == ReportCatalog.Profit || x.ReportCode == ReportCatalog.ProfitPro))
                .ToListAsync();
            officeUserModel.ReportLinks = new UserReportLinksModel
            {
                Profit = reportLinks.FirstOrDefault(x => x.ReportCode == ReportCatalog.Profit)?.Value,
                ProfitPro = reportLinks.FirstOrDefault(x => x.ReportCode == ReportCatalog.ProfitPro)?.Value,
            };
            return officeUserModel;
        }

        // 3) Изменение пользователя
        [HttpPut("users")]
        public async Task<IActionResult> UpdateUser([FromBody] OfficeUserUpdateModel model)
        {
            var user = await _context.OfficeUser
                .Include(u => u.Locations)
                .Include(u => u.OfficeGroup)
                    .ThenInclude(g => g.OfficeRole)
                .FirstOrDefaultAsync(u => u.Id == model.Id);
            if (user == null)
                return NotFound();

            // Ссылки проверяются до изменения пользователя, чтобы ошибка не сохранила остальные поля частично.
            if (model.ReportLinks is not null)
            {
                foreach (var (link, title) in new[] { (model.ReportLinks.Profit, "«Выручка»"), (model.ReportLinks.ProfitPro, "«Выручка Pro»") })
                {
                    if (ReportSettingsWriter.Clean(link) is string value && ReportSettingsWriter.Validate(ReportKind.PowerBi, value) is string error)
                        return BadRequest(new { message = $"Ссылка на отчёт {title}: {error}" });
                }
            }

            if (string.IsNullOrWhiteSpace(model.Login))
                return BadRequest(new { message = "Укажите логин пользователя." });

            // Правка не должна добавить пользователю противоречащих ролей — проверяем до любых изменений.
            var selectedGroups = model.OfficeGroup is { Count: > 0 }
                ? await _context.OfficeGroup.Include(g => g.OfficeRole).Where(g => model.OfficeGroup.Contains(g.ID)).ToListAsync()
                : [];
            if (RoleConflicts.FindNewForUser(user.OfficeGroup, selectedGroups) is RoleConflicts.Conflict userConflict)
                return BadRequest(new { message = RoleConflicts.Describe(userConflict) });

            // Доступы в Nx зависят от набора ТТ, роли NX и активности — запоминаем состояние до правок,
            // чтобы не дёргать Nx, когда меняли только ФИО, должность или ссылки на отчёты.
            var nxStateBefore = GetNxRelevantState(user);

            // Preserve editing of existing users while AD is unavailable unless the login changes.
            if (!string.Equals(user.Login, model.Login.Trim(), StringComparison.Ordinal))
            {
                using var directory = new PrincipalContext(ContextType.Domain);
                using var adUser = UserPrincipal.FindByIdentity(directory, model.Login.Trim());
                var canonicalLogin = adUser?.SamAccountName?.Trim();
                if (string.IsNullOrWhiteSpace(canonicalLogin))
                    return BadRequest(new { message = "Пользователь не найден в AD." });

                var loginKey = canonicalLogin.ToUpperInvariant();
                var upnKey = adUser!.UserPrincipalName?.Trim().ToUpperInvariant();
                if (await _context.OfficeUser.AnyAsync(x =>
                    x.Id != user.Id && (x.Login.Trim().ToUpper() == loginKey ||
                        (upnKey != null && x.Login.Trim().ToUpper() == upnKey))))
                    return Conflict(new { message = "Пользователь с этим логином уже существует." });

                user.Login = canonicalLogin;
            }
            // ФИО и должность не редактируются: их источник — AD (вход и открытие списка пользователей).
            user.Actual = model.Actual;
            user.DefaultLocations = model.DefaultLocations;
            user.OfficeGroup.Clear();

            foreach (var g in selectedGroups)
                user.OfficeGroup.Add(g);

            // ===== Locations (Guid IDs) =====
            user.Locations.Clear();

            if (model.Locations != null && model.Locations.Count > 0)
            {
                var locations = await _context.Locations
                    .Where(l => model.Locations.Contains(l.Guid))
                    .ToListAsync();

                foreach (var l in locations)
                    user.Locations.Add(l);
            }

            if (model.ReportLinks is not null)
            {
                await ReportSettingsWriter.StageAsync(_context, ReportCatalog.Profit, user.Id, model.ReportLinks.Profit, User?.Identity?.Name);
                await ReportSettingsWriter.StageAsync(_context, ReportCatalog.ProfitPro, user.Id, model.ReportLinks.ProfitPro, User?.Identity?.Name);
            }

            var nxWarnings = new List<string>();

            var nxStateAfter = GetNxRelevantState(user);
            // Without the NX role before and after the edit the user has no cameras: there is nothing to sync,
            // and a round of Nx requests is what made saving slow.
            if ((nxStateBefore.HasNxRole || nxStateAfter.HasNxRole) && !nxStateAfter.Equals(nxStateBefore))
            {
                try
                {
                    nxWarnings = await _nxUserSync.SyncUserAsync(user);
                }
                catch (NxException ex)
                {
                    // Синхронизация не прошла — сохранять доступы только на портале нельзя, иначе они разъедутся.
                    return BadRequest(new { message = $"Не удалось применить изменения в NX: {ex.Message}" });
                }
            }

            await _context.SaveChangesAsync();
            return Ok(new { user, nxWarnings });
        }

        /// <summary>Поля пользователя, от которых зависят его группы в Nx.</summary>
        private static NxRelevantState GetNxRelevantState(OfficeUser user) => new(
            user.Actual,
            user.DefaultLocations,
            NxUserSyncService.HasNxRole(user),
            string.Join(",", user.Locations.Select(l => l.Guid).OrderBy(guid => guid)));

        private readonly record struct NxRelevantState(int Actual, int DefaultLocations, bool HasNxRole, string LocationGuids);

        [HttpPost("users/bids/{bidId:int}/close")]
        public async Task<IActionResult> CloseUserBid(int bidId)
        {
            var officeBid = await _context.OfficeBids.FirstOrDefaultAsync(x => x.Id == bidId);
            if (officeBid == null)
                return NotFound();

            officeBid.Status = 1;
            await _context.SaveChangesAsync();

            return Ok();
        }

        // 4) Получение всех групп
        [HttpGet("groups")]
        public async Task<ActionResult<List<GroupListItemDto>>> GetAllGroups()
        {
            var groups = await _context.OfficeGroup.AsNoTracking().Include(x => x.OfficeRole).ToListAsync();
            // уволенные остаются в группах, но доступа не имеют: в числе участников их нет
            var counts = await _context.OfficeUser.AsNoTracking()
                .Where(u => u.Actual == 1)
                .SelectMany(u => u.OfficeGroup.Select(g => g.ID))
                .GroupBy(id => id)
                .Select(g => new { Id = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Id, x => x.Count);

            return groups.Select(g => new GroupListItemDto(g.ID, g.Name, g.OfficeRole, counts.GetValueOrDefault(g.ID))).ToList();
        }

        // 5) Получение группы по Id
        [HttpGet("groups/{id}")]
        public async Task<ActionResult<OfficeGroup>> GetGroupById(int id)
        {
            var group = await _context.OfficeGroup
                .Include(g => g.OfficeRole)
                .FirstOrDefaultAsync(g => g.ID == id);
            if (group == null)
                return NotFound();
            OfficeGroupModel officeGroupModel = new OfficeGroupModel();
            officeGroupModel.OfficeGroup = group;
            officeGroupModel.OfficeRoles = _context.OfficeRole.ToList();
            var members = await _context.OfficeUser.AsNoTracking()
                .Where(u => u.OfficeGroup.Any(g => g.ID == id))
                .Select(u => new { u.Id, u.Surname, u.Name, u.Patronymic, u.Position, u.Login, u.Actual })
                .ToListAsync();
            officeGroupModel.Members = members
                .Select(u => new GroupMemberDto(
                    u.Id,
                    string.Join(" ", new[] { u.Surname, u.Name, u.Patronymic }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim())) is { Length: > 0 } fio ? fio : u.Login,
                    u.Position,
                    u.Actual == 1))
                .OrderByDescending(x => x.Active)
                .ThenBy(x => x.FullName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            return Ok(officeGroupModel);
        }


        // 6) Создание группы
        [HttpPost("groups")]
        public async Task<ActionResult<OfficeGroup>> CreateGroup([FromBody] OfficeGroup model)
        {
            var group = new OfficeGroup
            {
                Name = model.Name
            };

            var roles = await LoadRolesAsync(model.OfficeRole);
            if (RoleConflicts.FindInGroup(roles, group.Name) is RoleConflicts.Conflict conflict)
                return BadRequest(new { message = RoleConflicts.Describe(conflict) });

            foreach (var role in roles)
                group.OfficeRole.Add(role);

            _context.OfficeGroup.Add(group);
            await _context.SaveChangesAsync();

            return Ok(group);
        }

        // 7) Изменение группы
        [HttpPut("groups")]
        public async Task<IActionResult> UpdateGroup([FromBody] OfficeGroup model)
        {
            var group = await _context.OfficeGroup
                .Include(g => g.OfficeRole)
                .FirstOrDefaultAsync(g => g.ID == model.ID);

            if (group == null)
                return NotFound();

            // Проверки — до изменений группы: и внутри неё, и у каждого её участника вместе с его другими группами.
            var roles = await LoadRolesAsync(model.OfficeRole);
            if (RoleConflicts.FindInGroup(roles, model.Name) is RoleConflicts.Conflict conflict)
                return BadRequest(new { message = RoleConflicts.Describe(conflict) });

            var members = await _context.OfficeUser.AsNoTracking()
                .Where(u => u.Actual == 1 && u.OfficeGroup.Any(g => g.ID == group.ID))
                .Include(u => u.OfficeGroup).ThenInclude(g => g.OfficeRole)
                .ToListAsync();
            foreach (var member in members)
            {
                var memberGroups = member.OfficeGroup
                    .Where(g => g.ID != group.ID)
                    .Append(new OfficeGroup { ID = group.ID, Name = model.Name, OfficeRole = roles });
                if (RoleConflicts.FindNewForUser(member.OfficeGroup, memberGroups) is RoleConflicts.Conflict memberConflict)
                    return BadRequest(new { message = $"Пользователь {member.Login}: {RoleConflicts.Describe(memberConflict)}" });
            }

            // Members gain or lose cameras when the NX role enters or leaves the group: remember who had it.
            var nxRoleToggled = group.OfficeRole.Any(NxUserSyncService.IsNxRole) != roles.Any(NxUserSyncService.IsNxRole);
            var nxBefore = nxRoleToggled
                ? members.ToDictionary(member => member.Id, NxUserSyncService.HasNxRole)
                : [];

            group.Name = model.Name;
            group.OfficeRole.Clear();
            foreach (var role in roles)
                group.OfficeRole.Add(role);

            await _context.SaveChangesAsync();
            var nxWarnings = await SyncNxRoleChangesAsync(nxBefore);
            return Ok(new { group, nxWarnings });
        }

        // 8) Удаление группы (если нет связей)
        [HttpDelete("groups/{id}")]
        public async Task<IActionResult> DeleteGroup(int id)
        {
            var group = await _context.OfficeGroup
                .FirstOrDefaultAsync(g => g.ID == id);

            if (group == null)
                return NotFound();
            var user = _context.OfficeUser.FirstOrDefault(r => r.OfficeGroup.Any(group => group.ID == id));
            if (user != null)
                return BadRequest("Группа имеет связанные записи");
            _context.OfficeGroup.Remove(group);
            await _context.SaveChangesAsync();
            return Ok();
        }

        // 9) Получение всех ролей
        [HttpGet("roles")]
        public async Task<ActionResult<IEnumerable<OfficeRole>>> GetAllRoles()
        {
            return await _context.OfficeRole
                .ToListAsync();
        }

        // 10) Получение роли по Id
        [HttpGet("roles/{id}")]
        public async Task<ActionResult<OfficeRole>> GetRoleById(int id)
        {
            var role = await _context.OfficeRole
                .FirstOrDefaultAsync(r => r.ID == id);

            if (role == null)
                return NotFound();

            return Ok(role);
        }

        // 11) Создание роли
        [HttpPost("roles")]
        public async Task<ActionResult<OfficeRole>> CreateRole([FromBody] OfficeRole model)
        {
            var role = new OfficeRole
            {
                Name = model.Name,
                Description = model.Description,
                Role = model.Role,
                Section = RoleConflicts.Normalize(model.Section),
                ExclusiveKey = RoleConflicts.Normalize(model.ExclusiveKey)
            };

            _context.OfficeRole.Add(role);
            await _context.SaveChangesAsync();

            return Ok(role);
        }

        // 12) Изменение роли
        [HttpPut("roles")]
        public async Task<IActionResult> UpdateRole([FromBody] OfficeRole model)
        {
            var role = await _context.OfficeRole
                .FirstOrDefaultAsync(r => r.ID == model.ID);
            if (role == null)
                return NotFound();

            // Новый ключ не должен сделать противоречивыми уже настроенные группы и пользователей.
            var exclusiveKey = RoleConflicts.Normalize(model.ExclusiveKey);
            if (exclusiveKey != null && !string.Equals(exclusiveKey, RoleConflicts.Normalize(role.ExclusiveKey), StringComparison.OrdinalIgnoreCase))
            {
                var updated = new OfficeRole { ID = role.ID, Name = model.Name, ExclusiveKey = exclusiveKey };
                var groups = await _context.OfficeGroup.AsNoTracking()
                    .Where(g => g.OfficeRole.Any(r => r.ID == role.ID))
                    .Include(g => g.OfficeRole)
                    .ToListAsync();
                foreach (var group in groups)
                {
                    var groupRoles = group.OfficeRole.Where(r => r.ID != role.ID).Append(updated);
                    if (RoleConflicts.FindNewInGroup(group.OfficeRole, groupRoles, group.Name) is RoleConflicts.Conflict conflict)
                        return BadRequest(new { message = RoleConflicts.Describe(conflict) });
                }

                var users = await _context.OfficeUser.AsNoTracking()
                    .Where(u => u.Actual == 1 && u.OfficeGroup.Any(g => g.OfficeRole.Any(r => r.ID == role.ID)))
                    .Include(u => u.OfficeGroup).ThenInclude(g => g.OfficeRole)
                    .ToListAsync();
                foreach (var user in users)
                {
                    var userGroups = user.OfficeGroup.Select(g => new OfficeGroup
                    {
                        ID = g.ID,
                        Name = g.Name,
                        OfficeRole = g.OfficeRole.Select(r => r.ID == role.ID ? updated : r).ToList()
                    });
                    if (RoleConflicts.FindNewForUser(user.OfficeGroup, userGroups) is RoleConflicts.Conflict conflict)
                        return BadRequest(new { message = $"Пользователь {user.Login}: {RoleConflicts.Describe(conflict)}" });
                }
            }

            // A role that becomes or stops being NX changes camera access of everyone who has it through a group.
            var nxRoleToggled = NxUserSyncService.IsNxRole(role)
                != NxUserSyncService.IsNxRole(new OfficeRole { Name = model.Name, Role = model.Role });
            var nxBefore = nxRoleToggled
                ? (await _context.OfficeUser.AsNoTracking()
                    .Where(u => u.Actual == 1 && u.OfficeGroup.Any(g => g.OfficeRole.Any(r => r.ID == role.ID)))
                    .Include(u => u.OfficeGroup).ThenInclude(g => g.OfficeRole)
                    .ToListAsync())
                    .ToDictionary(user => user.Id, NxUserSyncService.HasNxRole)
                : [];

            role.Name = model.Name;
            role.Description = model.Description;
            role.Role = model.Role;
            role.Section = RoleConflicts.Normalize(model.Section);
            role.ExclusiveKey = exclusiveKey;

            await _context.SaveChangesAsync();
            var nxWarnings = await SyncNxRoleChangesAsync(nxBefore);
            return Ok(new { role, nxWarnings });
        }

        // 13) Удаление роли (если нет связей)
        [HttpDelete("roles/{id}")]
        public async Task<IActionResult> DeleteRole(int id)
        {
            OfficeRole? role = _context.OfficeRole.FirstOrDefault(r => r.ID == id);
            if (role == null)
                return NotFound();
            var group = _context.OfficeGroup.FirstOrDefault(r => r.OfficeRole.Any(role=> role.ID == id));           
            if (group != null)
                return BadRequest("Роль используется в группах");
            _context.OfficeRole.Remove(role);
            await _context.SaveChangesAsync();
            return Ok();
        }

        /// <summary>
        /// Синхронизирует с Nx тех, у кого после правки группы или роли роль NX появилась или пропала.
        /// Группа или роль к этому моменту уже сохранены, поэтому сбой Nx не отменяет правку, а возвращается
        /// предупреждением с логином: доступ этого пользователя в Nx надо поправить вручную.
        /// </summary>
        private async Task<List<string>> SyncNxRoleChangesAsync(IReadOnlyDictionary<int, bool> hadNxRole)
        {
            var warnings = new List<string>();
            if (hadNxRole.Count == 0)
                return warnings;

            var ids = hadNxRole.Keys.ToList();
            var users = await _context.OfficeUser
                .Include(u => u.OfficeGroup).ThenInclude(g => g.OfficeRole)
                .Include(u => u.Locations)
                .Where(u => ids.Contains(u.Id))
                .ToListAsync();

            foreach (var user in users.Where(user => NxUserSyncService.HasNxRole(user) != hadNxRole[user.Id]))
            {
                try
                {
                    warnings.AddRange(await _nxUserSync.SyncUserAsync(user));
                }
                catch (NxException ex)
                {
                    warnings.Add($"Пользователь «{user.Login}»: не удалось применить изменения в NX: {ex.Message}");
                }
            }

            return warnings;
        }

        /// <summary>Роли из базы по Id из запроса; несуществующие пропускаются.</summary>
        private async Task<List<OfficeRole>> LoadRolesAsync(IEnumerable<OfficeRole>? requested)
        {
            var ids = (requested ?? []).Select(r => r.ID).Distinct().ToList();
            return ids.Count == 0 ? [] : await _context.OfficeRole.Where(r => ids.Contains(r.ID)).ToListAsync();
        }

        public class OfficeGroupModel
        {
            public OfficeGroup OfficeGroup { get; set; } = null!;
            public List<OfficeRole> OfficeRoles { get; set; } = new List<OfficeRole>();
            /// <summary>Кому выдана группа: только для просмотра, выдаётся она в карточке пользователя.</summary>
            public List<GroupMemberDto> Members { get; set; } = new List<GroupMemberDto>();
        }

        public sealed record GroupMemberDto(int Id, string FullName, string? Position, bool Active);

        public sealed record GroupListItemDto(int Id, string Name, List<OfficeRole> OfficeRole, int MemberCount);

        public class OfficeUserModel
        {
            public OfficeUser OfficeUser { get; set; } = null!;
            public List<Location> Locations { get; set; } = new();
            public List<OfficeGroup> officeGroups { get; set; } = new();
            public List<OfficeBid> officeBids { get; set; } = new List<OfficeBid>();
            public UserReportLinksModel ReportLinks { get; set; } = new();
            public OfficeUserModel(OfficeUser officeUser)
            {
                OfficeUser = officeUser;
            }

        }

        public class OfficeUserUpdateModel
        {
            public int Id { get; set; }
            public string Login { get; set; } = string.Empty;
            public string? Name { get; set; }
            public string? Surname { get; set; }
            public string? Patronymic { get; set; }
            public string? Position { get; set; }
            public int Actual { get; set; }
            public int? FactoryPerson { get; set; }
            public int? OfficePerson { get; set; }
            public List<int> OfficeGroup { get; set; } = new List<int>();
            public List<Guid> Locations { get; set; } = new List<Guid>();
            public int DefaultLocations { get; set; }

            /// <summary>Персональные ссылки «Выручки». null — не менять, пустая строка — удалить ссылку.</summary>
            public UserReportLinksModel? ReportLinks { get; set; }
        }

        public class UserReportLinksModel
        {
            public string? Profit { get; set; }
            public string? ProfitPro { get; set; }
        }

        public class AdDirectoryUserModel
        {
            public string Login { get; set; } = string.Empty;
            public string FullName { get; set; } = string.Empty;
            public string? Position { get; set; }
        }

        // DefaultLocations: 0 - Ничего, 1 - Все ТТ.
    }
}
