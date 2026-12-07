using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Office.Server.Controllers;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Nx;
using Xunit;

namespace Office.Server.Tests;

/// <summary>Участники группы видны в её карточке и числом в списке групп; уволенные не считаются.</summary>
public class UserControllerGroupMembersTests
{
    private sealed class UnusedHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("NX не нужен в тесте.");
    }

    private static UserController Create(RKNETDBContext db) =>
        new(db, new NxUserSyncService(new NxRestClient(new UnusedHttpClientFactory(), new ConfigurationBuilder().Build()), db, NullLogger<NxUserSyncService>.Instance));

    private static RKNETDBContext Seed()
    {
        var db = new RKNETDBContext(new DbContextOptionsBuilder<RKNETDBContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var admins = new OfficeGroup { ID = 5, Name = "Админ" };
        var shops = new OfficeGroup { ID = 6, Name = "ТТ" };
        db.OfficeGroup.AddRange(admins, shops);

        var smolkin = new OfficeUser { Id = 9, Login = "ADSmolkin", Surname = "Смолкин", Name = "Андрей", Position = "Руководитель", Actual = 1 };
        smolkin.OfficeGroup.Add(admins);
        var abramov = new OfficeUser { Id = 19, Login = "VVAbramov", Surname = "Абрамов", Name = "Василий", Patronymic = "Петрович", Actual = 1 };
        abramov.OfficeGroup.Add(admins);
        abramov.OfficeGroup.Add(shops);
        var retired = new OfficeUser { Id = 30, Login = "AAAgeev", Surname = "Агеев", Name = "Антон", Actual = 0 };
        retired.OfficeGroup.Add(admins);
        db.OfficeUser.AddRange(smolkin, abramov, retired);
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return db;
    }

    [Fact]
    public async Task Group_card_lists_members_active_first_by_surname()
    {
        var result = await Create(Seed()).GetGroupById(5);

        var model = Assert.IsType<UserController.OfficeGroupModel>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(
            [(19, "Абрамов Василий Петрович", true), (9, "Смолкин Андрей", true), (30, "Агеев Антон", false)],
            model.Members.Select(x => (x.Id, x.FullName, x.Active)));
        Assert.Equal("Руководитель", model.Members[1].Position);
    }

    [Fact]
    public async Task Group_list_counts_only_active_members()
    {
        var groups = (await Create(Seed()).GetAllGroups()).Value!;

        Assert.Equal([(5, 2), (6, 1)], groups.OrderBy(x => x.Id).Select(x => (x.Id, x.MemberCount)));
    }
}
