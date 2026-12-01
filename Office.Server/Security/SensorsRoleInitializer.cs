using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Sensors;

namespace Office.Server.Security;

/// <summary>Создаёт роль просмотра графиков всех датчиков, если её ещё нет. Существующие назначения не меняются.</summary>
public sealed class SensorsRoleInitializer(RKNETDBContext db)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (await db.OfficeRole.AnyAsync(x => x.Role == SensorRoles.ViewAll, cancellationToken))
        {
            return;
        }

        db.OfficeRole.Add(new OfficeRole
        {
            Role = SensorRoles.ViewAll,
            Name = "Датчики - Все графики",
            Description = "Графики всех датчиков без правил и чатов",
            Section = "Датчики",
            ExclusiveKey = "sensors",
        });
        await db.SaveChangesAsync(cancellationToken);
    }
}
