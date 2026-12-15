using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Security;
using System.DirectoryServices;
using System.DirectoryServices.AccountManagement;

namespace Office.Server.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    // AllowAnonymous is per action: on the class it would also switch off the role check of impersonate.
    public class AuthorizationController : ControllerBase
    {
        private static readonly TimeZoneInfo MoscowTimeZone = ResolveMoscowTimeZone();
        private readonly RKNETDBContext _rKNETDBContext;
        private readonly AuthTokenService _authTokenService;
        private readonly ClientInfoParser _clientInfoParser;
        private readonly ILogger<AuthorizationController> _logger;

        public AuthorizationController(
            RKNETDBContext rKNETDBContext,
            AuthTokenService authTokenService,
            ClientInfoParser clientInfoParser,
            ILogger<AuthorizationController> logger)
        {
            _rKNETDBContext = rKNETDBContext;
            _authTokenService = authTokenService;
            _clientInfoParser = clientInfoParser;
            _logger = logger;
        }

        [HttpPost("login")]
        [AllowAnonymous]
        public async Task<IActionResult> Login([FromBody] LoginModel loginModel)
        {
            if (loginModel is null)
            {
                return Unauthorized(new { message = "loginModel is null" });
            }

            var password = loginModel.Password;
            var login = loginModel.Login?.Trim();
            if (string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(login))
            {
                return Unauthorized(new { message = "Данные введены некорректно!" });
            }

            // Отдельный счётчик по адресу: иначе с одного места перебирают много логинов и блокируют учётки в AD.
            var addressKey = LoginAttempts.AddressKey(
                HttpContext?.Connection.RemoteIpAddress, HttpContext?.Request.Headers["X-Forwarded-For"].ToString());
            if (addressKey is not null && AddressAttempts.TryTake(addressKey, DateTime.UtcNow) is TimeSpan addressWait)
            {
                _logger.LogWarning("Login attempts from {Address} are paused: too many failures.", addressKey);
                return TooManyAttempts(addressWait);
            }

            if (Attempts.TryTake(login, DateTime.UtcNow) is TimeSpan wait)
            {
                if (addressKey is not null)
                    AddressAttempts.Release(addressKey);
                return TooManyAttempts(wait);
            }

            bool valid;
            try
            {
                valid = ValidateAdUser(login, password);
            }
            catch
            {
                // AD недоступен: пароль никто не проверял, попытка не считается.
                Attempts.Release(login);
                if (addressKey is not null)
                    AddressAttempts.Release(addressKey);
                throw;
            }

            if (!valid)
            {
                return Unauthorized(new { message = "Данные введены некорректно!" });
            }

            Attempts.Reset(login);
            if (addressKey is not null)
                AddressAttempts.Release(addressKey);

            var adUser = GetAdUserInfo(login);
            if (string.IsNullOrWhiteSpace(adUser?.Login))
            {
                return Unauthorized(new { message = "Пользователь не найден в AD" });
            }

            // The directory, not the spelling entered in the form, determines the login.
            var canonicalLogin = adUser.Login.Trim();
            var loginKey = canonicalLogin.ToUpperInvariant();
            var matches = await OfficeUsersWithRoles()
                .Where(x => x.Login.Trim().ToUpper() == loginKey).Take(2).ToListAsync();

            // Reuse a legacy UPN-only account without losing its ID, permissions or history.
            // Only use the UPN returned by AD; never infer identity by removing a suffix.
            if (matches.Count == 0 && !string.IsNullOrWhiteSpace(adUser.UserPrincipalName))
            {
                var upnKey = adUser.UserPrincipalName.Trim().ToUpperInvariant();
                matches = await OfficeUsersWithRoles()
                    .Where(x => x.Login.Trim().ToUpper() == upnKey).Take(2).ToListAsync();
            }

            if (matches.Count > 1)
            {
                return Conflict(new { message = "Найдено несколько аккаунтов с одинаковым логином. Обратитесь к администратору." });
            }

            var officeUser = matches.SingleOrDefault();
            if (officeUser == null)
            {
                officeUser = new OfficeUser
                {
                    Login = canonicalLogin,
                    Name = adUser.FirstName?.Trim(),
                    Surname = adUser.LastName?.Trim(),
                    Patronymic = adUser.MiddleName?.Trim(),
                    Position = adUser.Position?.Trim(),
                    DefaultLocations = 0
                };
                _rKNETDBContext.OfficeUser.Add(officeUser);

                var officeBid = new OfficeBid
                {
                    OfficeUser = officeUser,
                    Status = 0,
                    DateTime = DateTime.Now,
                    Comment = $"Требуется Активация учетной записи {officeUser.Surname} {officeUser.Name} {officeUser.Patronymic}"
                };
                _rKNETDBContext.OfficeBids.Add(officeBid);
                await _rKNETDBContext.SaveChangesAsync();

                var gods = await _rKNETDBContext.OfficeUser
                    .Where(x => x.OfficeGroup.Any(g => g.OfficeRole.Any(r => r.Role == "Users")))
                    .ToListAsync();

                foreach (var god in gods)
                {
                    _rKNETDBContext.OfficeNotifications.Add(new OfficeNotification
                    {
                        OfficeUserId = god.Id,
                        Status = 0,
                        DateTime = DateTime.Now,
                        RelatedEntity = officeBid.Id,
                        TypeId = 1
                    });
                }

                await _rKNETDBContext.SaveChangesAsync();
            }
            else
            {
                officeUser.Login = canonicalLogin;
                officeUser.Name = adUser.FirstName?.Trim();
                officeUser.Surname = adUser.LastName?.Trim();
                officeUser.Patronymic = adUser.MiddleName?.Trim();
                officeUser.Position = adUser.Position?.Trim();
                await _rKNETDBContext.SaveChangesAsync();
            }

            if (officeUser.Actual == 0)
            {
                return Ok(new AuthAnswer
                {
                    id = officeUser.Id,
                    responseCode = 0,
                    fullName = GetDisplayName(officeUser, adUser),
                    position = adUser?.Position?.Trim() ?? officeUser.Position?.Trim()
                });
            }

            if (officeUser.Actual == 1)
            {
                return Ok(await IssueTokensAsync(officeUser, adUser));
            }

            if (officeUser.Actual == 2)
            {
                return Ok(new AuthAnswer
                {
                    id = officeUser.Id,
                    responseCode = 2,
                    fullName = GetDisplayName(officeUser, adUser),
                    position = adUser?.Position?.Trim() ?? officeUser.Position?.Trim()
                });
            }

            return Unauthorized(new { message = "Ошибка БД" });
        }

        [HttpPost("refresh")]
        [AllowAnonymous]
        public async Task<IActionResult> Refresh()
        {
            var (officeUser, failure) = await LoadRefreshUserAsync();
            if (officeUser is null)
            {
                return failure!;
            }

            AppendRefreshCookie(officeUser);
            var target = await ResolveImpersonationTargetAsync(officeUser);
            if (target is not null)
            {
                return Ok(BuildImpersonatedAnswer(target, officeUser));
            }

            _logger.LogDebug("Session refreshed for user {OfficeUserId}.", officeUser.Id);
            return Ok(BuildAnswer(officeUser, null));
        }

        /// <summary>
        /// Вход админа под чужой учёткой. Кука обновления остаётся админской, а сеанс «под другим» живёт
        /// в отдельной куке: её читает refresh, поэтому сеанс переживает перезагрузку и общий для вкладок.
        /// </summary>
        [HttpPost("impersonate/{userId:int}")]
        [Authorize(Roles = AuthConstants.AdminRole)]
        public async Task<IActionResult> Impersonate(int userId)
        {
            var admin = await LoadCallerAsync();
            if (admin is null || admin.Actual != 1 || !AuthTokenService.HasAdminRole(admin))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "Нет прав на вход под другим пользователем" });
            }

            if (admin.Id == userId)
            {
                return Conflict(new { message = "Это ваша учётная запись" });
            }

            var target = await OfficeUsersWithRoles().FirstOrDefaultAsync(x => x.Id == userId);
            if (target is null)
            {
                return NotFound(new { message = "Пользователь не найден" });
            }

            if (AuthTokenService.HasAdminRole(target))
            {
                return Conflict(new { message = "Нельзя войти под учётной записью администратора" });
            }

            var issue = _authTokenService.CreateImpersonationToken(admin, target);
            Response.Cookies.Append(
                AuthConstants.ImpersonationCookieName,
                issue.RawToken,
                _authTokenService.BuildImpersonationCookie(issue.ExpiresAtUtc));

            await WriteSuccessfulLoginLogAsync(target);
            await _rKNETDBContext.SaveChangesAsync();

            return Ok(BuildImpersonatedAnswer(target, admin));
        }

        /// <summary>«Вернуться»: работает по куке обновления, токен в этот момент принадлежит другому.</summary>
        [HttpPost("impersonate/stop")]
        [AllowAnonymous]
        public async Task<IActionResult> StopImpersonation()
        {
            ClearImpersonationCookie();
            var (officeUser, failure) = await LoadRefreshUserAsync();
            if (officeUser is null)
            {
                return failure!;
            }

            AppendRefreshCookie(officeUser);
            return Ok(BuildAnswer(officeUser, null));
        }

        [HttpPost("logout")]
        [AllowAnonymous]
        public IActionResult Logout()
        {
            ClearRefreshCookie();
            ClearImpersonationCookie();
            return NoContent();
        }

        public class LoginModel
        {
            public string Login { get; set; } = string.Empty;
            public string Password { get; set; } = string.Empty;
        }

        private class AuthAnswer
        {
            public int id { get; set; }
            public string token { get; set; } = string.Empty;
            public int responseCode { get; set; }
            public string? fullName { get; set; }
            public string? position { get; set; }
            /// <summary>ФИО админа, вошедшего под этим пользователем; null — обычный вход.</summary>
            public string? impersonatedBy { get; set; }
        }

        protected virtual LoginAttempts Attempts => LoginAttempts.Shared;

        protected virtual LoginAttempts AddressAttempts => LoginAttempts.SharedByAddress;

        private ObjectResult TooManyAttempts(TimeSpan wait) =>
            StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                message = $"Слишком много неудачных попыток входа. Попробуйте через {Math.Max(1, Math.Ceiling(wait.TotalMinutes))} мин."
            });

        protected virtual bool ValidateAdUser(string login, string password)
        {
            using var context = new PrincipalContext(ContextType.Domain);
            return context.ValidateCredentials(login, password);
        }

        protected virtual AdUserInfo? GetAdUserInfo(string login)
        {
            using var ctx = new PrincipalContext(ContextType.Domain);
            using var user = UserPrincipal.FindByIdentity(ctx, login);
            if (user == null)
            {
                return null;
            }

            var de = (DirectoryEntry)user.GetUnderlyingObject();
            return new AdUserInfo
            {
                Login = user.SamAccountName,
                UserPrincipalName = user.UserPrincipalName,
                FirstName = de.Properties["givenName"]?.Value?.ToString(),
                LastName = de.Properties["sn"]?.Value?.ToString(),
                MiddleName = de.Properties["middleName"]?.Value?.ToString(),
                FullName = de.Properties["displayName"]?.Value?.ToString(),
                Position = de.Properties["title"]?.Value?.ToString()
            };
        }

        private async Task<AuthAnswer> IssueTokensAsync(OfficeUser officeUser, AdUserInfo? adUser)
        {
            await WriteSuccessfulLoginLogAsync(officeUser);
            await _rKNETDBContext.SaveChangesAsync();
            // A fresh sign-in must not revive an impersonation left over from an earlier session.
            ClearImpersonationCookie();
            AppendRefreshCookie(officeUser);
            return BuildAnswer(officeUser, adUser);
        }

        private void AppendRefreshCookie(OfficeUser officeUser)
        {
            var refreshToken = _authTokenService.CreateRefreshToken(officeUser);
            Response.Cookies.Append(
                AuthConstants.RefreshCookieName,
                refreshToken.RawToken,
                _authTokenService.BuildRefreshCookie(refreshToken.ExpiresAtUtc));
        }

        private AuthAnswer BuildAnswer(OfficeUser officeUser, AdUserInfo? adUser) => new()
        {
            id = officeUser.Id,
            token = _authTokenService.CreateAccessToken(officeUser),
            responseCode = 1,
            fullName = GetDisplayName(officeUser, adUser),
            position = adUser?.Position?.Trim() ?? officeUser.Position?.Trim(),
            impersonatedBy = null
        };

        private AuthAnswer BuildImpersonatedAnswer(OfficeUser target, OfficeUser admin) => new()
        {
            id = target.Id,
            token = _authTokenService.CreateAccessToken(
                target, TimeSpan.FromMinutes(AuthConstants.ImpersonatedAccessTokenLifetimeMinutes)),
            responseCode = 1,
            fullName = GetDisplayName(target, null),
            position = target.Position?.Trim(),
            impersonatedBy = GetDisplayName(admin, null) ?? admin.Login
        };

        /// <summary>
        /// Пользователь из куки обновления, как раньше в refresh. При отказе удаляет обе куки,
        /// кроме сбоя базы: тогда куки остаются для повтора.
        /// </summary>
        private async Task<(OfficeUser? User, IActionResult? Failure)> LoadRefreshUserAsync()
        {
            var rawRefreshToken = Request.Cookies[AuthConstants.RefreshCookieName];
            if (string.IsNullOrWhiteSpace(rawRefreshToken))
            {
                return Reject("missing_cookie", null, "Refresh token is missing");
            }

            if (!_authTokenService.TryReadRefreshToken(rawRefreshToken, out var refreshPayload, out var failureReason) ||
                refreshPayload is null)
            {
                return Reject(failureReason, null, "Refresh token is invalid");
            }

            if (refreshPayload.ExpiresAtUtc <= DateTime.UtcNow)
            {
                return Reject("expired", refreshPayload.OfficeUserId, "Refresh token expired");
            }

            OfficeUser? officeUser;
            try
            {
                officeUser = await OfficeUsersWithRoles().FirstOrDefaultAsync(x =>
                    x.Id == refreshPayload.OfficeUserId &&
                    x.Login == refreshPayload.Login);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Refresh token validation could not load user {OfficeUserId}. The cookie was preserved for retry.",
                    refreshPayload.OfficeUserId);
                return (null, StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    message = "Session validation is temporarily unavailable"
                }));
            }

            if (officeUser is null || officeUser.Actual != 1)
            {
                return Reject("user_inactive_or_missing", refreshPayload.OfficeUserId, "User is not active");
            }

            return (officeUser, null);

            (OfficeUser?, IActionResult?) Reject(string reason, int? officeUserId, string message)
            {
                LogRefreshRejection(reason, officeUserId);
                ClearRefreshCookie();
                ClearImpersonationCookie();
                return (null, Unauthorized(new { message }));
            }
        }

        /// <summary>
        /// Цель сеанса «под другим», если кука сеанса действительна для этого админа. Иначе удаляет куку
        /// и возвращает null: админ получает свой токен.
        /// </summary>
        private async Task<OfficeUser?> ResolveImpersonationTargetAsync(OfficeUser admin)
        {
            var raw = Request.Cookies[AuthConstants.ImpersonationCookieName];
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            OfficeUser? target = null;
            if (_authTokenService.TryReadImpersonationToken(raw, out var payload) &&
                payload is not null &&
                payload.AdminId == admin.Id &&
                payload.AdminLogin == admin.Login &&
                payload.ExpiresAtUtc > DateTime.UtcNow &&
                AuthTokenService.HasAdminRole(admin))
            {
                target = await OfficeUsersWithRoles().FirstOrDefaultAsync(x =>
                    x.Id == payload.TargetId && x.Login == payload.TargetLogin);
                if (target is not null && AuthTokenService.HasAdminRole(target))
                {
                    target = null;
                }
            }

            if (target is null)
            {
                ClearImpersonationCookie();
            }

            return target;
        }

        private async Task<OfficeUser?> LoadCallerAsync()
        {
            var raw = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            return int.TryParse(raw, out var id)
                ? await OfficeUsersWithRoles().FirstOrDefaultAsync(x => x.Id == id)
                : null;
        }

        private void ClearImpersonationCookie()
        {
            Response.Cookies.Append(
                AuthConstants.ImpersonationCookieName,
                string.Empty,
                _authTokenService.BuildExpiredImpersonationCookie());
        }

        private async Task WriteSuccessfulLoginLogAsync(OfficeUser officeUser)
        {
            var clientInfo = _clientInfoParser.Parse(GetUserAgent());
            _rKNETDBContext.OfficeAuthLogs.Add(new OfficeAuthLog
            {
                OfficeUserId = officeUser.Id,
                Login = officeUser.Login,
                LoggedDate = GetMoscowNow(),
                IpAddress = Truncate(GetRemoteIp(), 64),
                UserAgent = clientInfo.UserAgent,
                DeviceType = Truncate(clientInfo.DeviceType, 20),
                DeviceOs = Truncate(clientInfo.DeviceOs, 50),
                Browser = Truncate(clientInfo.Browser, 50),
                BrowserVersion = Truncate(clientInfo.BrowserVersion, 50),
                IsMobile = clientInfo.IsMobile,
                RequestScheme = Truncate(Request.Scheme, 10)
            });
            await Task.CompletedTask;
        }

        private void ClearRefreshCookie()
        {
            Response.Cookies.Append(
                AuthConstants.RefreshCookieName,
                string.Empty,
                _authTokenService.BuildExpiredRefreshCookie());
        }

        private IQueryable<OfficeUser> OfficeUsersWithRoles()
        {
            return _rKNETDBContext.OfficeUser
                .Include(user => user.OfficeGroup)
                .ThenInclude(group => group.OfficeRole);
        }

        private void LogRefreshRejection(string reason, int? officeUserId = null)
        {
            _logger.LogWarning(
                "Session refresh rejected. Reason={Reason}; OfficeUserId={OfficeUserId}; Scheme={Scheme}; Host={Host}; RemoteIp={RemoteIp}",
                reason,
                officeUserId,
                Request.Scheme,
                Request.Host.Value,
                GetRemoteIp());
        }

        private string? GetUserAgent()
        {
            var userAgent = Request.Headers.UserAgent.ToString();
            if (string.IsNullOrWhiteSpace(userAgent))
            {
                return null;
            }

            return userAgent.Length <= 512 ? userAgent : userAgent[..512];
        }

        private string? GetRemoteIp()
        {
            return HttpContext.Connection.RemoteIpAddress?.ToString();
        }

        private static string? Truncate(string? value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var trimmed = value.Trim();
            return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
        }

        private static string? GetDisplayName(OfficeUser officeUser, AdUserInfo? adUser)
        {
            if (!string.IsNullOrWhiteSpace(adUser?.FullName))
            {
                return adUser.FullName.Trim();
            }

            var parts = new[]
            {
                officeUser.Surname?.Trim(),
                officeUser.Name?.Trim(),
                officeUser.Patronymic?.Trim()
            }
            .Where(x => !string.IsNullOrWhiteSpace(x));

            var fullName = string.Join(" ", parts);
            return string.IsNullOrWhiteSpace(fullName) ? null : fullName;
        }

        private static DateTime GetMoscowNow()
        {
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, MoscowTimeZone);
        }

        private static TimeZoneInfo ResolveMoscowTimeZone()
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById("Russian Standard Time");
            }
            catch (TimeZoneNotFoundException)
            {
                return TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
            }
        }
    }

    public class AdUserInfo
    {
        public string? Login { get; set; }
        public string? UserPrincipalName { get; set; }
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
        public string? MiddleName { get; set; }
        public string? FullName { get; set; }
        public string? Position { get; set; }
    }
}
