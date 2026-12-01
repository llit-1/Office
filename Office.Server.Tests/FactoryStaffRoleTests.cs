using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Office.Server.Controllers;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Security;
using Xunit;

namespace Office.Server.Tests;

public class FactoryStaffRoleTests
{
    [Theory]
    [InlineData(typeof(PersonalityFactoryController), true)]
    [InlineData(typeof(FactoryStructureController), true)]
    [InlineData(typeof(FactoryDictionariesController), false)]
    [InlineData(typeof(FactorySkudSettingsController), false)]
    public void OpensOnlyStaffAndStructure(Type controller, bool allowed)
    {
        var roles = controller.GetCustomAttribute<AuthorizeAttribute>()!.Roles!.Split(',');

        Assert.Contains("FactoryPerson", roles);
        Assert.Equal(allowed, roles.Contains("FactoryPersonStaff"));
    }

    [Fact]
    public async Task InitializerAddsRoleExclusiveWithFullOne()
    {
        await using var db = CreateDb();
        db.OfficeRole.Add(new OfficeRole { Role = "FactoryPerson", Name = "Сотрудники завода", Description = "" });
        await db.SaveChangesAsync();

        await new FactoryRoleInitializer(db).InitializeAsync();
        await new FactoryRoleInitializer(db).InitializeAsync();

        var roles = await db.OfficeRole.ToListAsync();
        Assert.Equal(["FactoryPerson", "FactoryPersonStaff"], roles.Select(x => x.Role).Order());
        Assert.All(roles, role => Assert.Equal("Сотрудники завода", role.Section));
        Assert.NotNull(RoleConflicts.FindInGroup(roles, "Завод"));
    }

    [Fact]
    public async Task InitializerKeepsExistingKey()
    {
        await using var db = CreateDb();
        db.OfficeRole.Add(new OfficeRole
        {
            Role = "FactoryPerson", Name = "Завод", Description = "", Section = "Завод", ExclusiveKey = "завод"
        });
        await db.SaveChangesAsync();

        await new FactoryRoleInitializer(db).InitializeAsync();

        Assert.All(await db.OfficeRole.ToListAsync(), role =>
        {
            Assert.Equal("Завод", role.Section);
            Assert.Equal("завод", role.ExclusiveKey);
        });
    }

    private static RKNETDBContext CreateDb() => new(new DbContextOptionsBuilder<RKNETDBContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
}
