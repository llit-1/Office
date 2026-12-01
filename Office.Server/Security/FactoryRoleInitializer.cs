using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Factory;

namespace Office.Server.Security;

/// <summary>
/// Создаёт роль «Сотрудники и структура» раздела «Сотрудники завода», если её ещё нет, и делает её
/// взаимоисключающей с полной ролью раздела. Существующие назначения не меняются.
/// </summary>
public sealed class FactoryRoleInitializer(RKNETDBContext db)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (await db.OfficeRole.AnyAsync(x => x.Role == FactoryRoles.Staff, cancellationToken))
        {
            return;
        }

        var full = await db.OfficeRole.FirstOrDefaultAsync(x => x.Role == FactoryRoles.Full, cancellationToken);
        var section = RoleConflicts.Normalize(full?.Section) ?? "Сотрудники завода";
        var key = RoleConflicts.Normalize(full?.ExclusiveKey) ?? "factory-person";
        if (full is not null)
        {
            full.Section = section;
            full.ExclusiveKey = key;
        }

        db.OfficeRole.Add(new OfficeRole
        {
            Role = FactoryRoles.Staff,
            Name = "Сотрудники завода - Сотрудники и структура",
            Description = "Вкладки «Сотрудники» и «Структура» без справочников и СКУД",
            Section = section,
            ExclusiveKey = key,
        });
        await db.SaveChangesAsync(cancellationToken);
    }
}
