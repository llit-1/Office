using Microsoft.EntityFrameworkCore;
using Office.Server.Calculator;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Security;
using Xunit;

namespace Office.Server.Tests;

public class RoleInitializersTests
{
    [Fact]
    public async Task EditedRolesAreNotOverwrittenOnStart()
    {
        await using var db = CreateDb();
        string[] codes = ["MenuMarketing", "DeliveryRequests", "MenuAdmin", "MenuAuditor", "CashUpdate", "Menu", "CalculatorAdmin"];
        foreach (var code in codes)
            db.OfficeRole.Add(new OfficeRole { Role = code, Name = "Своё имя", Description = "Своё описание", Section = "Свой раздел" });
        await db.SaveChangesAsync();

        await new DeliveryCashRoleInitializer(db).InitializeAsync();
        await new CalculatorRoleInitializer(db).InitializeAsync();

        var roles = await db.OfficeRole.AsNoTracking().ToListAsync();
        Assert.Equal(codes.Order(), roles.Select(x => x.Role).Order());
        Assert.All(roles, role => Assert.Equal(
            ("Своё имя", "Своё описание", "Свой раздел", null),
            (role.Name, role.Description, role.Section, role.ExclusiveKey)));
    }

    [Fact]
    public async Task DeliveryRolesExcludeEachOtherAndCashRolesDoNot()
    {
        await using var db = CreateDb();

        await new DeliveryCashRoleInitializer(db).InitializeAsync();

        var roles = await db.OfficeRole.ToListAsync();
        var delivery = roles.Where(x => x.Section == "Доставка").ToList();
        Assert.Equal(3, delivery.Count);
        Assert.All(delivery, role => Assert.Equal("delivery", role.ExclusiveKey));
        Assert.Null(RoleConflicts.FindInGroup(roles.Where(x => x.Section == "Касса"), "Касса"));
    }

    private static RKNETDBContext CreateDb() => new(new DbContextOptionsBuilder<RKNETDBContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
}
