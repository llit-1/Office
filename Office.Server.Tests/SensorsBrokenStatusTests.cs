using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Office.Server.Controllers;
using Office.Server.DbContexts.PowerBi;
using Office.Server.DbContexts.PowerBi.Models;
using Xunit;

namespace Office.Server.Tests;

/// <summary>Датчик, который весь последний час присылает одни нули, помечается как неработающий.</summary>
public class SensorsBrokenStatusTests
{
    private const int RoomId = 5;

    [Fact]
    public async Task SensorSendingOnlyZerosIsBroken()
    {
        await using var db = await CreateDbAsync(Readings(60, temperature: 0, humidity: 0));

        Assert.Equal("Broken", await StateAsync(db));
    }

    [Fact]
    public async Task BrokenOverridesViolationOfTheRule()
    {
        // Морозилка с нормой не выше -12°: нули иначе считались бы нарушением.
        await using var db = await CreateDbAsync(Readings(60, temperature: 0, humidity: 0));
        db.SensorAlertSettings.Add(new SensorAlertSetting { RoomId = RoomId, MaxTemperature = -12, IsEnabled = true });
        await db.SaveChangesAsync();

        Assert.Equal("Broken", await StateAsync(db));
    }

    [Fact]
    public async Task ZeroDegreesWithRealHumidityIsNotBroken()
    {
        await using var db = await CreateDbAsync(Readings(60, temperature: 0, humidity: 850));

        Assert.Equal("OK", await StateAsync(db));
    }

    [Fact]
    public async Task OneRealReadingInTheLastHourMeansTheSensorWorks()
    {
        var points = Readings(60, temperature: 0, humidity: 0);
        points[^1].Temperature = 41;
        await using var db = await CreateDbAsync(points);

        Assert.Equal("OK", await StateAsync(db));
    }

    [Fact]
    public async Task ZerosOlderThanAnHourDoNotCount()
    {
        var old = Readings(60, temperature: 0, humidity: 0);
        old.ForEach(point => point.Date = point.Date.AddHours(-2));
        await using var db = await CreateDbAsync(old);

        Assert.Equal("OK", await StateAsync(db));
    }

    [Fact]
    public async Task DisabledSensorStaysInactiveRatherThanBroken()
    {
        await using var db = await CreateDbAsync(Readings(60, temperature: 0, humidity: 0), actual: 0);

        var room = await RoomAsync(db);

        Assert.Equal(0, room.GetProperty("actual").GetInt32());
        Assert.NotEqual("Broken", room.GetProperty("state").GetString());
    }

    /// <summary>Показания раз в 2 минуты за последние <paramref name="minutes"/> минут, в десятых долях.</summary>
    private static List<SensorDataPoint> Readings(int minutes, int temperature, int humidity) =>
        Enumerable.Range(0, minutes / 2)
            .Select(step => new SensorDataPoint
            {
                RoomId = RoomId,
                RoomName = "Холодильник",
                Temperature = temperature,
                Humidity = humidity,
                Date = DateTime.Now.AddMinutes(-step * 2 - 1),
            })
            .ToList();

    private static async Task<PowerBiContext> CreateDbAsync(List<SensorDataPoint> points, int actual = 1)
    {
        var db = new PowerBiContext(new DbContextOptionsBuilder<PowerBiContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.SensorRooms.Add(new SensorRoom { Id = RoomId, Name = "Холодильник", Ip = "10.0.0.5", Actual = actual });
        db.SensorData.AddRange(points);
        await db.SaveChangesAsync();
        return db;
    }

    private static async Task<string?> StateAsync(PowerBiContext db) =>
        (await RoomAsync(db)).GetProperty("state").GetString();

    private static async Task<JsonElement> RoomAsync(PowerBiContext db)
    {
        var controller = new SensorsController(db)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.Role, "SensorsViewAll"), new Claim(ClaimTypes.Name, "viewer")], "test")),
                },
            },
        };

        var rooms = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.GetRooms()).Value);
        return rooms.EnumerateArray().Single();
    }
}
