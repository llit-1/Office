using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Office.Server.Controllers;
using Office.Server.DbContexts.RKNETDB;
using Xunit;

namespace Office.Server.Tests;

public class TablePresetsControllerTests
{
    private const string Key = "genericTable:/Users:desktop:presets";

    private static RKNETDBContext NewDb() =>
        new(new DbContextOptionsBuilder<RKNETDBContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static TablePresetsController Controller(RKNETDBContext db, int userId) => new(db)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test")),
            },
        },
    };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string? Read(ActionResult<TablePresetsController.TablePresetsDto> result) =>
        Assert.IsType<TablePresetsController.TablePresetsDto>(Assert.IsType<OkObjectResult>(result.Result).Value).Presets?.GetRawText();

    [Fact]
    public async Task Saved_presets_are_returned_to_the_same_user_only()
    {
        var db = NewDb();
        var saved = """{"activePresetId":"a","presets":[{"id":"a","name":"Мой"}]}""";

        Assert.IsType<NoContentResult>(await Controller(db, 7).Save(new(Key, Json(saved)), default));

        Assert.Equal(saved, Read(await Controller(db, 7).Get(Key, default)));
        Assert.Null(Read(await Controller(db, 8).Get(Key, default)));
    }

    [Fact]
    public async Task Saving_again_replaces_the_previous_presets()
    {
        var db = NewDb();
        await Controller(db, 7).Save(new(Key, Json("""{"presets":[1]}""")), default);
        await Controller(db, 7).Save(new(Key, Json("""{"presets":[2]}""")), default);

        Assert.Equal("""{"presets":[2]}""", Read(await Controller(db, 7).Get(Key, default)));
        Assert.Equal(1, await db.OfficeTablePresets.CountAsync());
    }

    [Fact]
    public async Task Too_long_key_is_rejected()
    {
        var result = await Controller(NewDb(), 7).Save(new(new string('k', 201), Json("{}")), default);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void Any_signed_in_user_has_access()
    {
        var authorize = Assert.Single(typeof(TablePresetsController).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>());
        Assert.Null(authorize.Roles);
    }
}
