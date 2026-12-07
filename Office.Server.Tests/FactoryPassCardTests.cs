using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Office.Server.Controllers;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Xunit;

namespace Office.Server.Tests;

public class FactoryPassCardTests
{
    private readonly string _dbName = Guid.NewGuid().ToString();

    private RKNETDBContext CreateDb() =>
        new(new DbContextOptionsBuilder<RKNETDBContext>().UseInMemoryDatabase(_dbName).Options);

    private static FactoryPerson Person(int id, string? card, DateTime? dismissed = null) => new()
    {
        Id = id,
        Surname = "Иванов",
        Name = "Иван",
        Passport = $"P{id}",
        Birthdate = new DateTime(1990, 1, 1),
        HiringDate = DateTime.Today,
        PassCardNumber = card,
        DismissedDate = dismissed,
    };

    private async Task<string?> StoredCard(int id)
    {
        await using var db = CreateDb();
        return (await db.FactoryPerson.SingleAsync(x => x.Id == id)).PassCardNumber;
    }

    [Theory]
    [InlineData("1a2b3c", "1A2B3C")]
    [InlineData("ФИСВУА", "ABCDEF")]
    [InlineData("001A2B3C", "1A2B3C")]
    [InlineData(" 1A 2B-3C ", "1A2B3C")]
    [InlineData("   ", null)]
    public async Task NewPersonGetsCardInReaderFormat(string typed, string? stored)
    {
        await using (var db = CreateDb())
        {
            var result = await new PersonalityFactoryController(db).SaveNewPerson(Person(1, typed));
            Assert.IsType<OkObjectResult>(result);
        }

        Assert.Equal(stored, await StoredCard(1));
    }

    [Fact]
    public async Task EditedPersonGetsCardInReaderFormat()
    {
        await using (var db = CreateDb())
        {
            db.FactoryPerson.Add(Person(1, "111111"));
            await db.SaveChangesAsync();
        }

        await using (var db = CreateDb())
            Assert.IsType<OkObjectResult>(new PersonalityFactoryController(db).EditPerson(Person(1, "00ав12сф")));

        Assert.Equal("FD12CA", await StoredCard(1));
    }

    [Fact]
    public async Task RejectsCardOfWrongLength()
    {
        await using var db = CreateDb();
        var result = await new PersonalityFactoryController(db).SaveNewPerson(Person(1, "1A2B3"));
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task DismissalFreesTheCard()
    {
        await using (var db = CreateDb())
        {
            db.FactoryPerson.Add(Person(1, "1A2B3C"));
            await db.SaveChangesAsync();
        }

        await using (var db = CreateDb())
            Assert.IsType<OkObjectResult>(new PersonalityFactoryController(db).EditPerson(Person(1, "1A2B3C", DateTime.Today)));

        Assert.Null(await StoredCard(1));
    }
}
