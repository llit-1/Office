using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Office.Server.DbContexts.RKNETDB.Models;

/// <summary>Категория учебного меню. ParentId задаёт подкатегорию, вложенность одна.</summary>
[Table("OfficeStudyMenuCategories")]
public class OfficeStudyMenuCategory
{
    [Key]
    public int Id { get; set; }

    public int? ParentId { get; set; }

    [MaxLength(100)]
    public string Title { get; set; } = string.Empty;

    public int SortOrder { get; set; }

    /// <summary>Uid раздела в Tilda, откуда категория импортирована: повторный импорт её не дублирует.</summary>
    [MaxLength(32)]
    public string? TildaUid { get; set; }
}

[Table("OfficeStudyMenuItems")]
public class OfficeStudyMenuItem
{
    [Key]
    public int Id { get; set; }

    [MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    /// <summary>Состав и описание: текст с разметкой **жирный** и ==выделение==, переносы строк сохраняются.</summary>
    public string Composition { get; set; } = string.Empty;

    /// <summary>Метка на плитке: «Без сахара», «Постный продукт».</summary>
    [MaxLength(60)]
    public string Mark { get; set; } = string.Empty;

    /// <summary>Пары «название — значение» в JSON.</summary>
    public string CharacteristicsJson { get; set; } = "[]";

    public bool IsHidden { get; set; }
    public int SortOrder { get; set; }
    public DateTime UpdatedAtUtc { get; set; }

    [MaxLength(32)]
    public string? TildaUid { get; set; }

    public ICollection<OfficeStudyMenuItemCategory> Categories { get; set; } = new List<OfficeStudyMenuItemCategory>();
    public OfficeStudyMenuImage? Image { get; set; }
}

[Table("OfficeStudyMenuItemCategories")]
public class OfficeStudyMenuItemCategory
{
    public int ItemId { get; set; }
    public int CategoryId { get; set; }
    public OfficeStudyMenuItem Item { get; set; } = null!;
}

[Table("OfficeStudyMenuImages")]
public class OfficeStudyMenuImage
{
    [Key]
    public int ItemId { get; set; }

    [MaxLength(40)]
    public string ContentType { get; set; } = string.Empty;

    public byte[] Data { get; set; } = [];

    /// <summary>Уменьшенная копия для карточки каталога. Нет копии, значит карточка берёт полное фото.</summary>
    [MaxLength(40)]
    public string? ThumbnailContentType { get; set; }

    public byte[]? ThumbnailData { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
    public OfficeStudyMenuItem Item { get; set; } = null!;
}
