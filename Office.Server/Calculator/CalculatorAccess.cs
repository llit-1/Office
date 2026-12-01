using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;

namespace Office.Server.Calculator;

public static class CalculatorRoles
{
    /// <summary>Расчёт на своей точке.</summary>
    public const string User = "Calculator";
    /// <summary>Настройки: позиции, коэффициенты, спецдни, замены и блокировки.</summary>
    public const string Admin = "CalculatorAdmin";
}

public static class CalculatorUsers
{
    /// <summary>Имя для логов и журналов калькулятора: ФИО, а без него логин.</summary>
    public static async Task<string> DisplayNameAsync(RKNETDBContext db, int userId, CancellationToken ct = default)
    {
        var user = await db.OfficeUser.AsNoTracking().FirstOrDefaultAsync(x => x.Id == userId, ct);
        if (user is null)
            return "";
        var name = string.Join(" ", new[] { user.Surname, user.Name, user.Patronymic }
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!.Trim()));
        return string.IsNullOrWhiteSpace(name) ? user.Login : name;
    }
}

/// <summary>Создаёт роль настроек калькулятора, если её ещё нет. Существующая роль не меняется.</summary>
public sealed class CalculatorRoleInitializer(RKNETDBContext db)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (await db.OfficeRole.AnyAsync(x => x.Role == CalculatorRoles.Admin, cancellationToken))
        {
            return;
        }

        db.OfficeRole.Add(new OfficeRole
        {
            Role = CalculatorRoles.Admin,
            Name = "Калькулятор - Настройки",
            Description = "Позиции, коэффициенты, спецдни, замены и блокировки. Страниц настроек на портале пока нет, расчёт роль не открывает",
            Section = "Калькулятор",
        });
        await db.SaveChangesAsync(cancellationToken);
    }
}
