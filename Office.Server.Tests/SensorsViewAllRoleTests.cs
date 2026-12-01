using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Office.Server.Controllers;
using Office.Server.DbContexts.PowerBi;
using Office.Server.DbContexts.PowerBi.Models;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.Security;
using Xunit;

namespace Office.Server.Tests;

public class SensorsViewAllRoleTests
{
    [Fact]
    public async Task SeesEveryRoomAndItsHistoryWithoutChats()
    {
        await using var db = await CreateDbAsync();
        var controller = CreateController(db, "SensorsViewAll");

        var rooms = ToJson(await controller.GetRooms());
        var history = ToJson(await controller.GetRoomHistory(2));

        Assert.Equal([1, 2], rooms.EnumerateArray().Select(x => x.GetProperty("id").GetInt32()).Order());
        Assert.Equal(1, history.GetArrayLength());
    }

    [Fact]
    public async Task ViewRoleStillSeesOnlyRoomsOfItsChats()
    {
        await using var db = await CreateDbAsync();
        var controller = CreateController(db, "SensorsView");

        Assert.Equal(0, ToJson(await controller.GetRooms()).GetArrayLength());
        Assert.IsType<ForbidResult>(await controller.GetRoomHistory(2));
    }

    [Fact]
    public async Task GetsOnlyNormBoundsFromSettings()
    {
        await using var db = await CreateDbAsync();

        var settings = ToJson(await CreateController(db, "SensorsViewAll").GetRoomSettings(2));

        Assert.Equal(2, settings.GetProperty("minTemperature").GetDecimal());
        Assert.Equal(6, settings.GetProperty("maxTemperature").GetDecimal());
        Assert.False(settings.TryGetProperty("violationDelayMinutes", out _));
    }

    [Theory]
    [InlineData("SensorsViewAll")]
    // Старое сочетание ролей не должно открыть правку всех датчиков.
    [InlineData("SensorsViewAll", "SensorsEdit")]
    public async Task CannotChangeSettings(params string[] roles)
    {
        await using var db = await CreateDbAsync();
        var controller = CreateController(db, roles);

        var result = await controller.SaveRoomSettings(2, new SensorsController.SaveSensorAlertSettingsRequest
        {
            MinTemperature = 10,
            MaxTemperature = 20,
            ViolationDelayMinutes = 1,
            RepeatDelayMinutes = 1,
            RecoveryDelayMinutes = 1,
        });

        Assert.IsType<ForbidResult>(result);
        Assert.Equal(2, (await db.SensorAlertSettings.SingleAsync()).MinTemperature);
    }

    [Fact]
    public void RulesAreClosedForTheRole()
    {
        var attribute = typeof(SensorsController).GetMethod(nameof(SensorsController.GetRules))!
            .GetCustomAttribute<AuthorizeAttribute>();
        var controllerAttribute = typeof(SensorsController).GetCustomAttribute<AuthorizeAttribute>();

        Assert.DoesNotContain("SensorsViewAll", attribute!.Roles!.Split(','));
        Assert.Contains("SensorsViewAll", controllerAttribute!.Roles!.Split(','));
    }

    [Fact]
    public async Task InitializerAddsRoleOnce()
    {
        await using var db = new RKNETDBContext(new DbContextOptionsBuilder<RKNETDBContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        await new SensorsRoleInitializer(db).InitializeAsync();
        await new SensorsRoleInitializer(db).InitializeAsync();

        var role = await db.OfficeRole.SingleAsync();
        Assert.Equal("SensorsViewAll", role.Role);
        Assert.Equal("Датчики", role.Section);
        Assert.Equal("sensors", role.ExclusiveKey);
    }

    private static async Task<PowerBiContext> CreateDbAsync()
    {
        var db = new PowerBiContext(new DbContextOptionsBuilder<PowerBiContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.SensorRooms.AddRange(
            new SensorRoom { Id = 1, Name = "Первый", Ip = "10.0.0.1", Actual = 1 },
            new SensorRoom { Id = 2, Name = "Второй", Ip = "10.0.0.2", Actual = 1 });
        db.SensorAlertSettings.Add(new SensorAlertSetting
        {
            RoomId = 2, MinTemperature = 2, MaxTemperature = 6, ViolationDelayMinutes = 15, IsEnabled = true
        });
        db.SensorData.Add(new SensorDataPoint { RoomId = 2, RoomName = "Второй", Temperature = 4, Date = DateTime.Now.AddHours(-1) });
        await db.SaveChangesAsync();
        return db;
    }

    private static SensorsController CreateController(PowerBiContext db, params string[] roles) => new(db)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    roles.Select(role => new Claim(ClaimTypes.Role, role)).Append(new Claim(ClaimTypes.Name, "viewer")), "test"))
            }
        }
    };

    private static JsonElement ToJson(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);
}
