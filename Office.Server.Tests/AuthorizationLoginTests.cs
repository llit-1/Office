using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Office.Server.Controllers;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Security;
using Xunit;

namespace Office.Server.Tests;

public class AuthorizationLoginTests
{
    private static RKNETDBContext CreateDb() => new(new DbContextOptionsBuilder<RKNETDBContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class Controller(RKNETDBContext db) : AuthorizationController(
        db, null!, null!, NullLogger<AuthorizationController>.Instance)
    {
        public bool Valid { get; set; } = true;
        public int AdChecks { get; private set; }
        private readonly LoginAttempts _attempts = new();
        protected override LoginAttempts Attempts => _attempts;
        private readonly LoginAttempts _addressAttempts = new(LoginAttempts.MaxFailuresPerAddress);
        protected override LoginAttempts AddressAttempts => _addressAttempts;
        public AdUserInfo? DirectoryUser { get; set; } = new()
        {
            Login = "adsmolkin", UserPrincipalName = "Adsmolkin@shzhleb.ru", FirstName = "Александр"
        };
        protected override bool ValidateAdUser(string login, string password) { AdChecks++; return Valid; }
        protected override AdUserInfo? GetAdUserInfo(string login) => DirectoryUser;
        public Task<IActionResult> SignIn(string login) => Login(new LoginModel { Login = login, Password = "test-password" });
    }

    [Theory]
    [InlineData("adsmolkin")]
    [InlineData("Adsmolkin@shzhleb.ru")]
    [InlineData("  ADSMOLKIN  ")]
    public async Task LoginUsesExistingCanonicalAccount(string input)
    {
        using var db = CreateDb();
        db.OfficeUser.Add(new OfficeUser { Id = 42, Login = "AdSmOlKiN", Actual = 2 });
        await db.SaveChangesAsync();
        var result = await new Controller(db).SignIn(input);
        Assert.IsType<OkObjectResult>(result);
        var user = Assert.Single(await db.OfficeUser.ToListAsync());
        Assert.Equal(42, user.Id);
        Assert.Equal("adsmolkin", user.Login);
        Assert.Equal(2, user.Actual); // An alias must not bypass a blocked account.
        Assert.Empty(db.OfficeBids);
    }

    [Fact]
    public async Task UpnOnlyAccountRetainsItsIdAndPermissions()
    {
        using var db = CreateDb();
        var group = new OfficeGroup { Name = "Existing access" };
        db.OfficeUser.Add(new OfficeUser { Id = 42, Login = "ADSMOLKIN@SHZHLEB.RU", OfficeGroup = [group] });
        await db.SaveChangesAsync();
        Assert.IsType<OkObjectResult>(await new Controller(db).SignIn("adsmolkin"));
        var user = Assert.Single(db.OfficeUser);
        Assert.Equal(42, user.Id);
        Assert.Equal("adsmolkin", user.Login);
        Assert.Single(user.OfficeGroup);
        Assert.Empty(db.OfficeBids);
    }

    [Fact]
    public async Task ExistingDuplicatesUseCanonicalAccountWithoutMergingRights()
    {
        using var db = CreateDb();
        db.OfficeUser.AddRange(
            new OfficeUser { Id = 1, Login = "adsmolkin", Actual = 2 },
            new OfficeUser { Id = 2, Login = "Adsmolkin@shzhleb.ru", Actual = 1 });
        await db.SaveChangesAsync();
        var result = Assert.IsType<OkObjectResult>(await new Controller(db).SignIn("Adsmolkin@shzhleb.ru"));
        Assert.Equal(1, result.Value!.GetType().GetProperty("id")!.GetValue(result.Value));
        Assert.Equal(2, db.OfficeUser.Count());
        Assert.Empty(db.OfficeBids);
    }

    [Fact]
    public async Task FirstLoginCreatesOnlyOneAccountAcrossBothForms()
    {
        using var db = CreateDb();
        var controller = new Controller(db);
        Assert.IsType<OkObjectResult>(await controller.SignIn("Adsmolkin@shzhleb.ru"));
        Assert.IsType<OkObjectResult>(await controller.SignIn("adsmolkin"));
        Assert.Equal("adsmolkin", Assert.Single(db.OfficeUser).Login);
        Assert.Single(db.OfficeBids);
    }

    [Fact]
    public async Task InvalidCredentialsOrMissingDirectoryIdentityCannotCreateAccount()
    {
        using var db = CreateDb();
        var controller = new Controller(db) { Valid = false };
        Assert.IsType<UnauthorizedObjectResult>(await controller.SignIn("adsmolkin"));
        controller.Valid = true;
        controller.DirectoryUser = null;
        Assert.IsType<UnauthorizedObjectResult>(await controller.SignIn("adsmolkin"));
        Assert.Empty(db.OfficeUser);
    }

    [Fact]
    public async Task RepeatedFailuresPauseLoginWithoutAskingAd()
    {
        using var db = CreateDb();
        var controller = new Controller(db) { Valid = false };
        for (var i = 0; i < LoginAttempts.MaxFailures; i++)
            Assert.IsType<UnauthorizedObjectResult>(await controller.SignIn(i % 2 == 0 ? "adsmolkin" : "ADSMOLKIN@shzhleb.ru"));

        controller.Valid = true;
        var blocked = Assert.IsType<ObjectResult>(await controller.SignIn("SHZHLEB\\adsmolkin"));
        Assert.Equal(429, blocked.StatusCode);
        Assert.Equal(LoginAttempts.MaxFailures, controller.AdChecks);
        Assert.Empty(db.OfficeUser);
    }

    [Fact]
    public void FailureWindowExpires()
    {
        var attempts = new LoginAttempts();
        var start = new DateTime(2026, 10, 26, 9, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < LoginAttempts.MaxFailures; i++)
            attempts.Fail("user", start);
        Assert.NotNull(attempts.BlockedFor("user", start.AddMinutes(1)));
        Assert.Null(attempts.BlockedFor("user", start + LoginAttempts.Window));
    }

    [Fact]
    public async Task AmbiguousCanonicalAccountsAreRejected()
    {
        using var db = CreateDb();
        db.OfficeUser.AddRange(new OfficeUser { Login = "adsmolkin" }, new OfficeUser { Login = "ADSMOLKIN" });
        await db.SaveChangesAsync();
        Assert.IsType<ConflictObjectResult>(await new Controller(db).SignIn("Adsmolkin@shzhleb.ru"));
        Assert.Empty(db.OfficeBids);
    }

    private static Controller CreateFrom(RKNETDBContext db, string address)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(address);
        return new Controller(db) { Valid = false, ControllerContext = new ControllerContext { HttpContext = http } };
    }

    [Fact]
    public async Task ManyLoginsFromOneAddressArePausedWithoutAskingAd()
    {
        using var db = CreateDb();
        var controller = CreateFrom(db, "203.0.113.7");
        for (var i = 0; i < LoginAttempts.MaxFailuresPerAddress; i++)
            Assert.IsType<UnauthorizedObjectResult>(await controller.SignIn($"user{i}"));

        Assert.Equal(429, Assert.IsType<ObjectResult>(await controller.SignIn("another")).StatusCode);
        Assert.Equal(LoginAttempts.MaxFailuresPerAddress, controller.AdChecks);

        // Другой адрес продолжает входить.
        controller.HttpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.8");
        Assert.IsType<UnauthorizedObjectResult>(await controller.SignIn("another"));
    }

    [Fact]
    public async Task SuccessfulLoginsDoNotUseUpTheAddressLimit()
    {
        using var db = CreateDb();
        db.OfficeUser.Add(new OfficeUser { Id = 42, Login = "adsmolkin", Actual = 2 });
        await db.SaveChangesAsync();
        var controller = CreateFrom(db, "203.0.113.7");
        controller.Valid = true;

        for (var i = 0; i <= LoginAttempts.MaxFailuresPerAddress; i++)
            Assert.IsType<OkObjectResult>(await controller.SignIn("adsmolkin"));
    }

    [Theory]
    [InlineData("127.0.0.1", null, null)]
    [InlineData("::ffff:10.140.0.175", "", null)]
    [InlineData("10.140.0.175", "мусор", null)]
    [InlineData("10.140.0.175", "203.0.113.7:51234", "203.0.113.7")]
    [InlineData("10.140.0.175", "198.51.100.1, 203.0.113.7", "203.0.113.7")] // начало заголовка подделал клиент
    [InlineData("10.140.0.175", "10.140.54.60", "10.140.54.60")]
    [InlineData("::ffff:203.0.113.7", "198.51.100.1", "203.0.113.7")] // пришёл не через прокси
    [InlineData("2001:db8:1:2:3:4:5:6", null, "20010DB800010002")]
    public void AddressKeyIsTheClientBehindTheProxy(string connection, string? forwardedFor, string? expected) =>
        Assert.Equal(expected, LoginAttempts.AddressKey(IPAddress.Parse(connection), forwardedFor));

    [Fact]
    public async Task FailuresOfOneClientDoNotPauseOthersBehindTheSameProxy()
    {
        using var db = CreateDb();
        var controller = CreateFrom(db, "10.140.0.175");
        var headers = controller.HttpContext.Request.Headers;
        headers["X-Forwarded-For"] = "203.0.113.7:50000";
        for (var i = 0; i < LoginAttempts.MaxFailuresPerAddress; i++)
            await controller.SignIn($"user{i}");
        Assert.Equal(429, Assert.IsType<ObjectResult>(await controller.SignIn("another")).StatusCode);

        headers["X-Forwarded-For"] = "203.0.113.8:50000";
        Assert.IsType<UnauthorizedObjectResult>(await controller.SignIn("another"));
    }

    [Fact]
    public void ParallelAttemptsCannotExceedTheLimit()
    {
        var attempts = new LoginAttempts();
        var allowed = 0;
        Parallel.For(0, 200, _ =>
        {
            if (attempts.TryTake("user", DateTime.UtcNow) is null)
                Interlocked.Increment(ref allowed);
        });
        Assert.Equal(LoginAttempts.MaxFailures, allowed);
    }

    [Fact]
    public void RefusedAttemptIsNotCounted()
    {
        var attempts = new LoginAttempts();
        var now = DateTime.UtcNow;
        for (var i = 0; i < LoginAttempts.MaxFailures; i++)
            Assert.Null(attempts.TryTake("user", now));
        Assert.NotNull(attempts.TryTake("user", now));

        // Последняя проверка оказалась удачной: неудач на одну меньше порога, пауза снимается.
        attempts.Release("user");

        Assert.Null(attempts.TryTake("user", now));
    }
}
