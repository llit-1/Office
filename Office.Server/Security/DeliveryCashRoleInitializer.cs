using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;

namespace Office.Server.Security;

/// <summary>Создаёт роли доставки и касс, которых ещё нет. Существующие роли не меняются: их названия правят в портале.</summary>
public sealed class DeliveryCashRoleInitializer(RKNETDBContext db)
{
    private static readonly (string Code, string Name, string Description, string Section, string? ExclusiveKey)[] Definitions =
    [
        ("MenuMarketing", "Доставка - Меню", "Вкладка «Меню доставки»: категории, позиции и декларации", "Доставка", "delivery"),
        ("DeliveryRequests", "Доставка - Запросы", "Вкладка «Запросы»: запросы доставки к Яндексу, блокировка точек, история заказов", "Доставка", "delivery"),
        ("MenuAdmin", "Доставка - Меню и запросы", "Обе вкладки раздела: «Меню доставки» и «Запросы»", "Доставка", "delivery"),
        ("MenuAuditor", "Касса - Стопы и сообщения", "Вкладки «Стопы (Аудит)» и «Сообщения на кассы»: стопы и блокировки по всем точкам касс", "Касса", null),
        ("CashUpdate", "Касса - Обновление касс", "Вкладка «Обновление»: версии кассового клиента, установка, откат и удаление с касс", "Касса", null),
        ("Menu", "Касса - Быстрые стопы", "Вкладка «Стопы (Яндекс)»: быстрые стопы позиций до конца дня на доступных точках", "Касса", null),
    ];

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var existing = await db.OfficeRole.Select(x => x.Role).ToListAsync(cancellationToken);
        foreach (var definition in Definitions.Where(x => !existing.Any(code => code.Trim() == x.Code)))
        {
            db.OfficeRole.Add(new OfficeRole
            {
                Role = definition.Code,
                Name = definition.Name,
                Description = definition.Description,
                Section = definition.Section,
                ExclusiveKey = definition.ExclusiveKey,
            });
        }
        await db.SaveChangesAsync(cancellationToken);
    }
}
