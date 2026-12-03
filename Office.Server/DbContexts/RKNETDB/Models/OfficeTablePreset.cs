using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Office.Server.DbContexts.RKNETDB.Models;

/// <summary>Пресеты таблицы пользователя: JSON, который целиком хранит клиент. Таблицу создаёт TablePresetSchemaInitializer.</summary>
[Table("OfficeTablePresets")]
[PrimaryKey(nameof(UserId), nameof(TableKey))]
public class OfficeTablePreset
{
    public int UserId { get; set; }

    [MaxLength(200)]
    public string TableKey { get; set; } = string.Empty;

    public string Data { get; set; } = string.Empty;

    public DateTime UpdatedUtc { get; set; }
}
