using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.Orders;

namespace Office.Server.Security;

/// <summary>
/// Создаёт роль просмотра заказов, если её ещё нет, в разделе и группе исключения остальных ролей «Заказы ТТ».
/// Существующие роли и назначения не меняются.
/// </summary>
public sealed class OrdersRoleInitializer(RKNETDBContext db)
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (await db.OfficeRole.AnyAsync(x => x.Role == OrderRoles.View, cancellationToken))
        {
            return;
        }

        var sibling = await db.OfficeRole.AsNoTracking().FirstOrDefaultAsync(x => x.Role == OrderRoles.AllItems, cancellationToken);
        db.OfficeRole.Add(new OfficeRole
        {
            Role = OrderRoles.View,
            Name = "Заказы - Просмотр",
            Description = "Список заказов и их состав без оформления и правки",
            Section = RoleConflicts.Normalize(sibling?.Section) ?? "Заказы ТТ",
            ExclusiveKey = RoleConflicts.Normalize(sibling?.ExclusiveKey) ?? "orders",
        });
        await db.SaveChangesAsync(cancellationToken);
    }
}
