using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Office.Server.Controllers;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.KnowledgeLibrary;
using Xunit;

namespace Office.Server.Tests;

public class KnowledgeLibrarySectionRolesTests
{
    private const string RootPath = @"\\files\library\passports";

    private sealed class TestController(RKNETDBContext db)
        : KnowledgeLibraryController(db, new KnowledgeLibraryIndexQueue(), new KnowledgeLibraryFileTickets(), NullLogger<KnowledgeLibraryController>.Instance)
    {
        protected override bool FolderExists(string path) => true;
    }

    private static RKNETDBContext CreateDb() =>
        new(new DbContextOptionsBuilder<RKNETDBContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static KnowledgeLibraryController Controller(RKNETDBContext db, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "7"), new(ClaimTypes.Name, "ivanov") };
        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
        return new TestController(db)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) },
            },
        };
    }

    private static KnowledgeSectionForm Form(string title) => new() { Title = title, RootPath = RootPath, IsActive = true };

    private static async Task<Guid> CreateSection(RKNETDBContext db, string title)
    {
        var result = await Controller(db, KnowledgeLibraryRoles.AdminRole).CreateSection(Form(title), CancellationToken.None);
        var created = Assert.IsType<CreatedAtActionResult>(result.Result);
        return Assert.IsType<KnowledgeSectionAdminDto>(created.Value).Id;
    }

    private static async Task<string[]> VisibleTitles(RKNETDBContext db, params string[] roles)
    {
        var result = await Controller(db, roles).GetSections(CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        return Assert.IsAssignableFrom<IEnumerable<KnowledgeSectionDto>>(ok.Value).Select(x => x.Title).ToArray();
    }

    [Fact]
    public async Task CreatingSectionCreatesItsOwnRoleInLibrarySection()
    {
        await using var db = CreateDb();

        var sectionId = await CreateSection(db, "Паспорта качества");

        var role = await db.OfficeRole.SingleAsync();
        Assert.Equal("KnowledgeLibrary_" + sectionId.ToString("N").ToUpperInvariant(), role.Role);
        Assert.Equal("Библиотека знаний - Паспорта качества", role.Name);
        Assert.Equal("Библиотека знаний", role.Section);
        var link = await db.OfficeKnowledgeSectionRoles.SingleAsync();
        Assert.Equal((sectionId, role.ID), (link.SectionId, link.OfficeRoleId));
    }

    [Fact]
    public async Task SectionIsVisibleOnlyThroughItsOwnRoleOrAdmin()
    {
        await using var db = CreateDb();
        var passports = await CreateSection(db, "Паспорта качества");
        await CreateSection(db, "Справочник франчайзи");

        Assert.Equal(["Паспорта качества"], await VisibleTitles(db, KnowledgeLibraryRoles.CodeFor(passports)));
        Assert.Empty(await VisibleTitles(db, "KnowledgeLibrary"));
        Assert.Equal(2, (await VisibleTitles(db, KnowledgeLibraryRoles.AdminRole)).Length);
    }

    [Fact]
    public async Task RenamingSectionRenamesRoleAndKeepsItsCode()
    {
        await using var db = CreateDb();
        var sectionId = await CreateSection(db, "Паспорта");

        var result = await Controller(db, KnowledgeLibraryRoles.AdminRole)
            .UpdateSection(sectionId, Form("Паспорта качества"), CancellationToken.None);

        Assert.IsType<OkObjectResult>(result.Result);
        var role = await db.OfficeRole.SingleAsync();
        Assert.Equal(KnowledgeLibraryRoles.CodeFor(sectionId), role.Role);
        Assert.Equal("Библиотека знаний - Паспорта качества", role.Name);
        Assert.Single(db.OfficeKnowledgeSectionRoles);
    }

    [Fact]
    public async Task SavingSectionDropsForeignRolesAndRestoresItsOwn()
    {
        await using var db = CreateDb();
        var calculator = new OfficeRole { Name = "Калькулятор", Role = "Calculator" };
        var section = new OfficeKnowledgeSection
        {
            Id = Guid.NewGuid(), Title = "Старый раздел", RootPath = RootPath, IsActive = true,
            Roles = [new OfficeKnowledgeSectionRole { OfficeRole = calculator }],
        };
        db.OfficeKnowledgeSections.Add(section);
        await db.SaveChangesAsync();
        Assert.Equal(["Старый раздел"], await VisibleTitles(db, "Calculator"));

        await Controller(db, KnowledgeLibraryRoles.AdminRole)
            .UpdateSection(section.Id, Form("Старый раздел"), CancellationToken.None);

        Assert.Empty(await VisibleTitles(db, "Calculator"));
        Assert.Equal(["Старый раздел"], await VisibleTitles(db, KnowledgeLibraryRoles.CodeFor(section.Id)));
        Assert.Contains(db.OfficeRole, x => x.Role == "Calculator");
    }

    [Fact]
    public async Task DeletingSectionDeletesItsRoleFromGroups()
    {
        await using var db = CreateDb();
        var sectionId = await CreateSection(db, "Паспорта качества");
        var calculator = new OfficeRole { Name = "Калькулятор", Role = "Calculator" };
        db.OfficeGroup.Add(new OfficeGroup { Name = "Планирование", OfficeRole = [await db.OfficeRole.SingleAsync(), calculator] });
        await db.SaveChangesAsync();

        var result = await Controller(db, KnowledgeLibraryRoles.AdminRole).DeleteSection(sectionId, CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(["Calculator"], db.OfficeRole.Select(x => x.Role).ToArray());
        var group = await db.OfficeGroup.Include(x => x.OfficeRole).SingleAsync();
        Assert.Equal(["Calculator"], group.OfficeRole.Select(x => x.Role).ToArray());
    }

    [Fact]
    public void LongTitleIsCutToRoleNameLimit()
    {
        var name = KnowledgeLibraryRoles.NameFor(new string('я', 160));

        Assert.Equal(50, name.Length);
        Assert.StartsWith("Библиотека знаний - я", name);
    }

    [Theory]
    [InlineData("KnowledgeLibraryAdmin", true)]
    [InlineData("KnowledgeLibrary_15168CADD44D4D4EAB721AF1F654C87A", true)]
    [InlineData("KnowledgeLibrary", false)]
    [InlineData("Calculator", false)]
    public void LibraryIsOpenToAdminOrAnySectionRole(string role, bool expected)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "Test"));

        Assert.Equal(expected, KnowledgeLibraryRoles.IsReader(user));
    }

    [Fact]
    public void ControllerIsGuardedByReaderPolicy()
    {
        var attribute = Assert.Single(typeof(KnowledgeLibraryController).GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>());

        Assert.Equal(KnowledgeLibraryRoles.ReaderPolicy, attribute.Policy);
        Assert.Null(attribute.Roles);
    }
}
