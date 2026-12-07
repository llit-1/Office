using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Office.Server.Controllers;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.StudyMenu;
using Xunit;

namespace Office.Server.Tests;

public class StudyMenuTests
{
    private static readonly byte[] Webp = [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8, 1, 2, 3];
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

    private sealed class FakeTilda : HttpMessageHandler
    {
        public string ProductsJson { get; set; } = "";
        public Dictionary<string, (HttpStatusCode Status, byte[] Body)> Files { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url.StartsWith("https://store.tildaapi.com/api/getproductslist/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ProductsJson, Encoding.UTF8, "application/json") });

            var (status, body) = Files.TryGetValue(url, out var file) ? file : (HttpStatusCode.NotFound, []);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent(body) });
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static RKNETDBContext CreateDb() =>
        new(new DbContextOptionsBuilder<RKNETDBContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static StudyMenuController CreateController(
        RKNETDBContext db,
        FakeTilda? tilda = null,
        StudyMenuPublicCache? cache = null,
        ClaimsPrincipal? user = null) =>
        new(db, new TildaStudyMenuImporter(db, new FakeHttpClientFactory(tilda ?? new FakeTilda()), NullLogger<TildaStudyMenuImporter>.Instance),
            cache ?? NewCache(),
            NullLogger<StudyMenuController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user ?? new ClaimsPrincipal() } },
        };

    private static StudyMenuPublicCache NewCache() => new(new MemoryCache(new MemoryCacheOptions()));

    private static ClaimsPrincipal Editor() =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Role, StudyMenuRoles.Editor)], authenticationType: "Test"));

    private static StudyMenuItemForm Form(string title, params int[] categoryIds) =>
        new(title, "**Основа:** тесто", "Без сахара", [new("Мука", "Пшеничная")], [.. categoryIds], IsHidden: false);

    [Fact]
    public void OnlyMenuAndImagesAreOpenWithoutLogin()
    {
        var classRoles = typeof(StudyMenuController).GetCustomAttributes<AuthorizeAttribute>().Select(x => x.Roles).ToList();
        Assert.Equal([StudyMenuRoles.Editor], classRoles);

        var anonymous = typeof(StudyMenuController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(x => x.GetCustomAttributes<HttpMethodAttribute>().Any())
            .Where(x => x.GetCustomAttributes<AllowAnonymousAttribute>().Any())
            .Select(x => x.Name)
            .OrderBy(x => x)
            .ToList();
        Assert.Equal([nameof(StudyMenuController.GetImage), nameof(StudyMenuController.GetMenu)], anonymous);
    }

    [Fact]
    public async Task PublicMenuLeavesOutHiddenItemsButEditorSeesThem()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var category = Assert.IsType<OkObjectResult>((await controller.CreateCategory(new("Хлеб", null), default)).Result).Value as StudyMenuCategoryDto;
        await controller.CreateItem(Form("Батон", category!.Id), default);
        await controller.CreateItem(Form("Черновик", category.Id) with { IsHidden = true }, default);

        var publicMenu = (await controller.GetMenu(default)).Value!;
        var editorMenu = (await controller.GetEditorMenu(default)).Value!;

        var visible = Assert.Single(publicMenu.Items);
        Assert.Equal("Батон", visible.Title);
        Assert.Equal([category.Id], visible.CategoryIds);
        Assert.Equal([new StudyMenuCharacteristicDto("Мука", "Пшеничная")], visible.Characteristics);
        Assert.Null(visible.ImageVersion);
        Assert.Equal(["Батон", "Черновик"], editorMenu.Items.Select(x => x.Title));
    }

    [Fact]
    public async Task PhotoOfHiddenItemIsGivenOnlyToEditorAndNeverToSharedCaches()
    {
        await using var db = CreateDb();
        var editor = CreateController(db, user: Editor());
        var item = ((OkObjectResult)(await editor.CreateItem(Form("Черновик") with { IsHidden = true }, default)).Result!).Value as StudyMenuItemDto;
        await editor.UploadImage(item!.Id, Upload(Webp), Upload(Jpeg), default);
        var guest = CreateController(db);

        Assert.IsType<NotFoundResult>(await guest.GetImage(item.Id, size: null, default));
        Assert.IsType<NotFoundResult>(await guest.GetImage(item.Id, size: "thumb", default));

        Assert.Equal(Webp, Assert.IsType<FileContentResult>(await editor.GetImage(item.Id, size: null, default)).FileContents);
        Assert.Equal("private, no-store", editor.Response.Headers.CacheControl.ToString());

        await editor.UpdateItem(item.Id, Form("Черновик"), default);
        Assert.IsType<FileContentResult>(await guest.GetImage(item.Id, size: null, default));
        Assert.Equal("public, max-age=2592000", guest.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task PublicMenuIsServedFromMemoryUntilTheEditorChangesSomething()
    {
        await using var db = CreateDb();
        var cache = NewCache();
        var editor = CreateController(db, cache: cache);
        var item = ((OkObjectResult)(await editor.CreateItem(Form("Батон"), default)).Result!).Value as StudyMenuItemDto;
        Assert.Equal(["Батон"], (await CreateController(db, cache: cache).GetMenu(default)).Value!.Items.Select(x => x.Title));

        // Правка мимо портала не видна, пока кэш жив: значит, второй заход не читал базу.
        (await db.OfficeStudyMenuItems.SingleAsync()).Title = "Батон из базы";
        await db.SaveChangesAsync();
        Assert.Equal(["Батон"], (await CreateController(db, cache: cache).GetMenu(default)).Value!.Items.Select(x => x.Title));

        await editor.UpdateItem(item!.Id, Form("Батон нарезной"), default);
        Assert.Equal(["Батон нарезной"], (await CreateController(db, cache: cache).GetMenu(default)).Value!.Items.Select(x => x.Title));
    }

    [Fact]
    public async Task UpdateReplacesCategoriesOfItem()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var bread = ((OkObjectResult)(await controller.CreateCategory(new("Хлеб", null), default)).Result!).Value as StudyMenuCategoryDto;
        var cakes = ((OkObjectResult)(await controller.CreateCategory(new("Торты", null), default)).Result!).Value as StudyMenuCategoryDto;
        var created = ((OkObjectResult)(await controller.CreateItem(Form("Медовик", bread!.Id), default)).Result!).Value as StudyMenuItemDto;

        var result = await controller.UpdateItem(created!.Id, Form("Медовик", cakes!.Id), default);

        Assert.IsType<OkObjectResult>(result.Result);
        var links = await db.OfficeStudyMenuItemCategories.Select(x => x.CategoryId).ToListAsync();
        Assert.Equal([cakes.Id], links);
    }

    [Fact]
    public async Task UnknownCategoryIsRejected()
    {
        await using var db = CreateDb();
        var result = await CreateController(db).CreateItem(Form("Батон", 999), default);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Empty(db.OfficeStudyMenuItems);
    }

    [Fact]
    public async Task DeletingCategoryRemovesSubcategoriesAndLinksButKeepsItems()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var bread = ((OkObjectResult)(await controller.CreateCategory(new("Хлеб", null), default)).Result!).Value as StudyMenuCategoryDto;
        var rye = ((OkObjectResult)(await controller.CreateCategory(new("Ржаные", bread!.Id), default)).Result!).Value as StudyMenuCategoryDto;
        await controller.CreateItem(Form("Бородинский", bread.Id, rye!.Id), default);

        Assert.IsType<NoContentResult>(await controller.DeleteCategory(bread.Id, default));

        Assert.Empty(db.OfficeStudyMenuCategories);
        Assert.Empty(db.OfficeStudyMenuItemCategories);
        Assert.Single(db.OfficeStudyMenuItems);
    }

    [Fact]
    public async Task SubcategoryCannotHaveItsOwnSubcategories()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var bread = ((OkObjectResult)(await controller.CreateCategory(new("Хлеб", null), default)).Result!).Value as StudyMenuCategoryDto;
        var rye = ((OkObjectResult)(await controller.CreateCategory(new("Ржаные", bread!.Id), default)).Result!).Value as StudyMenuCategoryDto;

        var result = await controller.CreateCategory(new("Ещё глубже", rye!.Id), default);

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task ReorderWithStaleListIsRejectedAndValidOrderIsSaved()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var first = ((OkObjectResult)(await controller.CreateItem(Form("Первый"), default)).Result!).Value as StudyMenuItemDto;
        var second = ((OkObjectResult)(await controller.CreateItem(Form("Второй"), default)).Result!).Value as StudyMenuItemDto;

        Assert.IsType<BadRequestObjectResult>(await controller.ReorderItems(new([second!.Id]), default));
        Assert.IsType<NoContentResult>(await controller.ReorderItems(new([second.Id, first!.Id]), default));

        var menu = (await controller.GetMenu(default)).Value!;
        Assert.Equal(["Второй", "Первый"], menu.Items.Select(x => x.Title));
    }

    [Fact]
    public async Task UploadAcceptsRealImageAndRejectsDisguisedFile()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var item = ((OkObjectResult)(await controller.CreateItem(Form("Батон"), default)).Result!).Value as StudyMenuItemDto;

        var svg = Encoding.UTF8.GetBytes("<svg onload=\"alert(1)\"></svg>");
        var rejected = await controller.UploadImage(item!.Id, Upload(svg), thumbnail: null, default);
        Assert.IsType<BadRequestObjectResult>(rejected.Result);
        var disguisedThumbnail = await controller.UploadImage(item.Id, Upload(Webp), Upload(svg), default);
        Assert.IsType<BadRequestObjectResult>(disguisedThumbnail.Result);

        var accepted = await controller.UploadImage(item.Id, Upload(Webp), thumbnail: null, default);
        var dto = Assert.IsType<StudyMenuItemDto>(Assert.IsType<OkObjectResult>(accepted.Result).Value);
        Assert.NotNull(dto.ImageVersion);
        Assert.False(dto.HasThumbnail);

        var image = Assert.IsType<FileContentResult>(await controller.GetImage(item.Id, size: null, default));
        Assert.Equal("image/webp", image.ContentType);
        Assert.Equal(Webp, image.FileContents);
        var fallback = Assert.IsType<FileContentResult>(await controller.GetImage(item.Id, size: "thumb", default));
        Assert.Equal(Webp, fallback.FileContents);
    }

    [Fact]
    public async Task CardGetsTheSmallCopyWhileTheItemWindowKeepsTheFullPhoto()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var item = ((OkObjectResult)(await controller.CreateItem(Form("Батон"), default)).Result!).Value as StudyMenuItemDto;

        var uploaded = await controller.UploadImage(item!.Id, Upload(Webp), Upload(Jpeg), default);

        Assert.True(Assert.IsType<StudyMenuItemDto>(Assert.IsType<OkObjectResult>(uploaded.Result).Value).HasThumbnail);
        var thumbnail = Assert.IsType<FileContentResult>(await controller.GetImage(item.Id, size: "thumb", default));
        Assert.Equal("image/jpeg", thumbnail.ContentType);
        Assert.Equal(Jpeg, thumbnail.FileContents);
        Assert.Equal(Webp, Assert.IsType<FileContentResult>(await controller.GetImage(item.Id, size: null, default)).FileContents);
        Assert.True((await controller.GetMenu(default)).Value!.Items.Single().HasThumbnail);
    }

    private static FormFile Upload(byte[] data) => new(new MemoryStream(data), 0, data.Length, "file", "photo.webp");

    [Theory]
    [InlineData("<strong>Основа:</strong> Мука.<br /><br />Мякиш.", "**Основа:** Мука.\n\nМякиш.")]
    [InlineData("<strong style=\"color: rgb(241, 130, 11);\">В ПРОДАЖЕ ЦЕЛИКОМ</strong>", "==В ПРОДАЖЕ ЦЕЛИКОМ==")]
    [InlineData("<strong>Корочка: </strong>тонкая", "**Корочка:** тонкая")]
    [InlineData("Сыр&nbsp;и&amp;зелень<script>x</script>", "Сыр и&зеленьx")]
    [InlineData("<div style=\"font-size: 18px;\" data-customstyle=\"yes\"></div>", "")]
    public void TildaHtmlBecomesSafeMarkup(string html, string expected)
    {
        Assert.Equal(expected, StudyMenuMarkup.FromTildaHtml(html));
    }

    private const string Catalog = """
        {
          "total": 3,
          "parts": [
            { "uid": 1, "title": "", "root": true, "sort": 1 },
            { "uid": 10, "title": "Хлеб", "root": false, "sort": 2,
              "subparts": [ { "uid": 11, "title": "Ржаные", "root": false, "sort": 1 } ] },
            { "uid": 20, "title": "Напитки", "root": false, "sort": 3 }
          ],
          "products": [
            { "uid": 101, "title": "Бородинский", "text": "<strong>Основа:</strong> рожь", "mark": "Без дрожжей", "sort": 2,
              "partuids": "[10,11]", "gallery": "[{\"img\":\"https://static.tildacdn.com/stor1/a.jpg\"}]",
              "characteristics": [ { "title": "Мука", "value": "Ржаная" } ] },
            { "uid": 102, "title": "Батон", "text": "", "mark": "", "sort": 1,
              "partuids": "[10]", "gallery": "[{\"img\":\"https://static.tildacdn.com/stor2/b.jpg\"}]" },
            { "uid": 103, "title": "Морс", "text": "", "mark": "", "sort": "3",
              "partuids": "[20]", "gallery": "[{\"img\":\"https://evil.example/c.jpg\"}]" }
          ]
        }
        """;

    [Fact]
    public async Task ImportBringsCategoriesItemsAndImagesOnceAndKeepsLocalEdits()
    {
        await using var db = CreateDb();
        var tilda = new FakeTilda { ProductsJson = Catalog };
        tilda.Files["https://optim.tildacdn.com/stor1/-/resize/800x/-/format/webp/a.jpg.webp"] = (HttpStatusCode.OK, Webp);
        tilda.Files["https://optim.tildacdn.com/stor1/-/resize/480x/-/format/webp/a.jpg.webp"] = (HttpStatusCode.OK, Jpeg);
        tilda.Files["https://static.tildacdn.com/stor2/b.jpg"] = (HttpStatusCode.OK, Jpeg);
        var controller = CreateController(db, tilda);

        var first = Assert.IsType<StudyMenuImportResult>(Assert.IsType<OkObjectResult>((await controller.ImportFromTilda(default)).Result).Value);

        Assert.Equal(new StudyMenuImportResult(CategoriesAdded: 3, ItemsAdded: 3, ItemsSkipped: 0, ImagesFailed: 1), first);
        var menu = (await controller.GetMenu(default)).Value!;
        Assert.Equal(["Батон", "Бородинский", "Морс"], menu.Items.Select(x => x.Title));
        var rye = menu.Categories.Single(x => x.Title == "Ржаные");
        var bread = menu.Categories.Single(x => x.Title == "Хлеб");
        Assert.Equal(bread.Id, rye.ParentId);

        var borodinsky = menu.Items.Single(x => x.Title == "Бородинский");
        Assert.Equal("**Основа:** рожь", borodinsky.Composition);
        Assert.Equal("Без дрожжей", borodinsky.Mark);
        Assert.Equal([bread.Id, rye.Id], borodinsky.CategoryIds.Order());
        Assert.Equal("image/webp", (await db.OfficeStudyMenuImages.SingleAsync(x => x.ItemId == borodinsky.Id)).ContentType);
        Assert.True(borodinsky.HasThumbnail);
        var baton = menu.Items.Single(x => x.Title == "Батон");
        Assert.Equal("image/jpeg", (await db.OfficeStudyMenuImages.SingleAsync(x => x.ItemId == baton.Id)).ContentType);
        Assert.False(baton.HasThumbnail);
        Assert.Null(menu.Items.Single(x => x.Title == "Морс").ImageVersion);

        // Превью для батона появилось на сайте позже: повторный перенос докачивает только его.
        tilda.Files["https://optim.tildacdn.com/stor2/-/resize/480x/-/format/webp/b.jpg.webp"] = (HttpStatusCode.OK, Webp);
        await controller.UpdateItem(borodinsky.Id, Form("Бородинский новый", bread.Id), default);
        var second = Assert.IsType<StudyMenuImportResult>(Assert.IsType<OkObjectResult>((await controller.ImportFromTilda(default)).Result).Value);

        Assert.Equal(new StudyMenuImportResult(0, 0, 3, 0, ThumbnailsAdded: 1), second);
        var refreshed = (await controller.GetMenu(default)).Value!.Items.Single(x => x.Id == baton.Id);
        Assert.True(refreshed.HasThumbnail);
        Assert.NotEqual(baton.ImageVersion, refreshed.ImageVersion);
        Assert.Equal(3, await db.OfficeStudyMenuItems.CountAsync());
        Assert.Equal(3, await db.OfficeStudyMenuCategories.CountAsync());
        Assert.True(await db.OfficeStudyMenuItems.AnyAsync(x => x.Title == "Бородинский новый"));
    }

    [Fact]
    public async Task ImportReportsUnavailableTildaAsServiceUnavailable()
    {
        await using var db = CreateDb();
        var controller = CreateController(db, new FakeTilda { ProductsJson = "<html>maintenance</html>" });

        var result = await controller.ImportFromTilda(default);

        var error = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, error.StatusCode);
        Assert.Empty(db.OfficeStudyMenuItems);
    }
}
