using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Nx;

namespace Office.Server.Security;

/// <summary>Создаёт роль доступа к Nx Witness, если её ещё нет. Существующие назначения не меняются.</summary>
public sealed class NxRoleInitializer(RKNETDBContext db)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (await db.OfficeRole.AnyAsync(x => x.Role == NxUserSyncService.RoleCode, cancellationToken))
        {
            return;
        }

        db.OfficeRole.Add(new OfficeRole
        {
            Role = NxUserSyncService.RoleCode,
            Name = "Видеонаблюдение - Камеры своих ТТ (Nx)",
            Description = "Доступ к камерам своих ТТ в программе Nx Witness. Разделов портала не открывает",
            Section = "Видеонаблюдение",
        });
        await db.SaveChangesAsync(cancellationToken);
    }
}
