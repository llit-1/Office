using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;
using Office.Server.StudyMenu;

namespace Office.Server.Controllers;

/// <summary>
/// Учебное меню. Чтение открыто без входа: ссылку сканируют QR-кодом сотрудники точек,
/// у которых нет учётной записи портала. Всё остальное только для редактора.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = StudyMenuRoles.Editor)]
public class StudyMenuController(
    RKNETDBContext db,
    TildaStudyMenuImporter importer,
    StudyMenuPublicCache publicCache,
    ILogger<StudyMenuController> logger) : ControllerBase
{
    private const int CompositionMaxLength = 4000;
    private const int CharacteristicsMaxCount = 20;
    private const string ThumbnailSize = "thumb";

    [AllowAnonymous]
    [HttpGet("menu")]
    public async Task<ActionResult<StudyMenuDto>> GetMenu(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-cache";
        if (publicCache.TryGet(out var cached))
            return cached;

        var menu = await LoadMenuAsync(includeHidden: false, cancellationToken);
        publicCache.Set(menu);
        return menu;
    }

    [AllowAnonymous]
    [HttpGet("items/{itemId:int}/image")]
    public async Task<IActionResult> GetImage(int itemId, [FromQuery] string? size, CancellationToken cancellationToken)
    {
        var wantsThumbnail = string.Equals(size, ThumbnailSize, StringComparison.Ordinal);

        // Фото скрытой позиции видит только редактор: его токен приходит и на открытый адрес.
        var canSeeHidden = User.IsInRole(StudyMenuRoles.Editor);

        // Читается только нужная колонка: превью на карточку весит в разы меньше полного фото.
        var images = db.OfficeStudyMenuImages
            .AsNoTracking()
            .Where(x => x.ItemId == itemId && (canSeeHidden || !x.Item.IsHidden));
        var image = wantsThumbnail
            ? await images
                .Select(x => new
                {
                    ContentType = x.ThumbnailData != null ? x.ThumbnailContentType! : x.ContentType,
                    Data = x.ThumbnailData ?? x.Data,
                    x.UpdatedAtUtc,
                    x.Item.IsHidden,
                })
                .FirstOrDefaultAsync(cancellationToken)
            : await images
                .Select(x => new { x.ContentType, x.Data, x.UpdatedAtUtc, x.Item.IsHidden })
                .FirstOrDefaultAsync(cancellationToken);
        if (image is null || image.Data.Length == 0)
            return NotFound();

        var etag = $"\"{itemId}-{image.UpdatedAtUtc.Ticks:x}{(wantsThumbnail ? "-t" : "")}\"";
        if (Request.Headers.IfNoneMatch.Any(x => string.Equals(x, etag, StringComparison.Ordinal)))
            return StatusCode(StatusCodes.Status304NotModified);

        // Адрес картинки содержит версию (?v=), поэтому её можно кэшировать надолго.
        // Фото скрытой позиции отдаётся только редактору и в общих кэшах оседать не должно.
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = image.IsHidden ? "private, no-store" : "public, max-age=2592000";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(image.Data, image.ContentType);
    }

    [HttpGet("editor")]
    public async Task<ActionResult<StudyMenuDto>> GetEditorMenu(CancellationToken cancellationToken) =>
        await LoadMenuAsync(includeHidden: true, cancellationToken);

    [HttpPost("items")]
    public async Task<ActionResult<StudyMenuItemDto>> CreateItem(StudyMenuItemForm form, CancellationToken cancellationToken)
    {
        var error = await ValidateItemAsync(form, cancellationToken);
        if (error is not null)
            return BadRequest(new { message = error });

        var item = new OfficeStudyMenuItem
        {
            SortOrder = (await db.OfficeStudyMenuItems.MaxAsync(x => (int?)x.SortOrder, cancellationToken) ?? 0) + 1,
        };
        ApplyForm(item, form);
        db.OfficeStudyMenuItems.Add(item);
        await SaveAsync(cancellationToken);
        return Ok(ToItemDto(item, imageUpdatedAtUtc: null));
    }

    [HttpPut("items/{itemId:int}")]
    public async Task<ActionResult<StudyMenuItemDto>> UpdateItem(int itemId, StudyMenuItemForm form, CancellationToken cancellationToken)
    {
        var item = await db.OfficeStudyMenuItems
            .Include(x => x.Categories)
            .FirstOrDefaultAsync(x => x.Id == itemId, cancellationToken);
        if (item is null)
            return NotFound(new { message = "Позиция не найдена." });

        var error = await ValidateItemAsync(form, cancellationToken);
        if (error is not null)
            return BadRequest(new { message = error });

        ApplyForm(item, form);
        await SaveAsync(cancellationToken);

        var image = await db.OfficeStudyMenuImages
            .AsNoTracking()
            .Where(x => x.ItemId == itemId)
            .Select(x => new { x.UpdatedAtUtc, HasThumbnail = x.ThumbnailData != null })
            .FirstOrDefaultAsync(cancellationToken);
        return Ok(ToItemDto(item, image?.UpdatedAtUtc, image?.HasThumbnail ?? false));
    }

    [HttpDelete("items/{itemId:int}")]
    public async Task<IActionResult> DeleteItem(int itemId, CancellationToken cancellationToken)
    {
        var item = await db.OfficeStudyMenuItems
            .Include(x => x.Categories)
            .Include(x => x.Image)
            .FirstOrDefaultAsync(x => x.Id == itemId, cancellationToken);
        if (item is null)
            return NotFound(new { message = "Позиция не найдена." });

        db.OfficeStudyMenuItems.Remove(item);
        await SaveAsync(cancellationToken);
        return NoContent();
    }

    [HttpPut("items/{itemId:int}/image")]
    [RequestSizeLimit(StudyMenuImagePolicy.MaxBytes * 2 + 64 * 1024)]
    public async Task<ActionResult<StudyMenuItemDto>> UploadImage(int itemId, IFormFile? file, IFormFile? thumbnail, CancellationToken cancellationToken)
    {
        var item = await db.OfficeStudyMenuItems
            .Include(x => x.Categories)
            .Include(x => x.Image)
            .FirstOrDefaultAsync(x => x.Id == itemId, cancellationToken);
        if (item is null)
            return NotFound(new { message = "Позиция не найдена." });
        if (file is null || file.Length == 0)
            return BadRequest(new { message = "Выберите фото." });
        if (file.Length > StudyMenuImagePolicy.MaxBytes)
            return BadRequest(new { message = "Фото не должно быть больше 3 МБ." });

        if (thumbnail is not null && thumbnail.Length > StudyMenuImagePolicy.MaxBytes)
            return BadRequest(new { message = "Фото не должно быть больше 3 МБ." });

        var data = await ReadAllAsync(file, cancellationToken);
        var contentType = StudyMenuImagePolicy.DetectContentType(data);
        var thumbnailData = thumbnail is null || thumbnail.Length == 0 ? null : await ReadAllAsync(thumbnail, cancellationToken);
        var thumbnailContentType = thumbnailData is null ? null : StudyMenuImagePolicy.DetectContentType(thumbnailData);
        if (contentType is null || (thumbnailData is not null && thumbnailContentType is null))
            return BadRequest(new { message = "Для фото подходят JPG, PNG и WEBP." });

        var now = DateTime.UtcNow;
        item.Image ??= new OfficeStudyMenuImage { ItemId = item.Id };
        item.Image.ContentType = contentType;
        item.Image.Data = data;
        item.Image.ThumbnailContentType = thumbnailContentType;
        item.Image.ThumbnailData = thumbnailData;
        item.Image.UpdatedAtUtc = now;
        item.UpdatedAtUtc = now;
        await SaveAsync(cancellationToken);
        return Ok(ToItemDto(item, now, hasThumbnail: thumbnailData is not null));
    }

    private static async Task<byte[]> ReadAllAsync(IFormFile file, CancellationToken cancellationToken)
    {
        await using var stream = new MemoryStream((int)file.Length);
        await file.CopyToAsync(stream, cancellationToken);
        return stream.ToArray();
    }

    [HttpDelete("items/{itemId:int}/image")]
    public async Task<ActionResult<StudyMenuItemDto>> DeleteImage(int itemId, CancellationToken cancellationToken)
    {
        var item = await db.OfficeStudyMenuItems
            .Include(x => x.Categories)
            .Include(x => x.Image)
            .FirstOrDefaultAsync(x => x.Id == itemId, cancellationToken);
        if (item is null)
            return NotFound(new { message = "Позиция не найдена." });

        if (item.Image is not null)
        {
            db.OfficeStudyMenuImages.Remove(item.Image);
            item.Image = null;
            item.UpdatedAtUtc = DateTime.UtcNow;
            await SaveAsync(cancellationToken);
        }
        return Ok(ToItemDto(item, imageUpdatedAtUtc: null));
    }

    [HttpPut("items/order")]
    public async Task<IActionResult> ReorderItems(StudyMenuOrderForm form, CancellationToken cancellationToken)
    {
        var items = await db.OfficeStudyMenuItems.ToListAsync(cancellationToken);
        if (!IsPermutation(form.Ids, items.Select(x => x.Id)))
            return BadRequest(new { message = "Список позиций устарел. Обновите страницу." });

        var positions = form.Ids.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index + 1);
        foreach (var item in items)
            item.SortOrder = positions[item.Id];
        await SaveAsync(cancellationToken);
        return NoContent();
    }

    [HttpPost("categories")]
    public async Task<ActionResult<StudyMenuCategoryDto>> CreateCategory(StudyMenuCategoryForm form, CancellationToken cancellationToken)
    {
        var error = await ValidateCategoryAsync(form, categoryId: null, cancellationToken);
        if (error is not null)
            return BadRequest(new { message = error });

        var category = new OfficeStudyMenuCategory
        {
            ParentId = form.ParentId,
            Title = form.Title.Trim(),
            SortOrder = (await db.OfficeStudyMenuCategories
                .Where(x => x.ParentId == form.ParentId)
                .MaxAsync(x => (int?)x.SortOrder, cancellationToken) ?? 0) + 1,
        };
        db.OfficeStudyMenuCategories.Add(category);
        await SaveAsync(cancellationToken);
        return Ok(ToCategoryDto(category));
    }

    [HttpPut("categories/{categoryId:int}")]
    public async Task<ActionResult<StudyMenuCategoryDto>> RenameCategory(int categoryId, StudyMenuCategoryForm form, CancellationToken cancellationToken)
    {
        var category = await db.OfficeStudyMenuCategories.FirstOrDefaultAsync(x => x.Id == categoryId, cancellationToken);
        if (category is null)
            return NotFound(new { message = "Категория не найдена." });

        var error = await ValidateCategoryAsync(form with { ParentId = category.ParentId }, categoryId, cancellationToken);
        if (error is not null)
            return BadRequest(new { message = error });

        category.Title = form.Title.Trim();
        await SaveAsync(cancellationToken);
        return Ok(ToCategoryDto(category));
    }

    /// <summary>Удаляет категорию вместе с подкатегориями. Позиции остаются, у них пропадает только привязка.</summary>
    [HttpDelete("categories/{categoryId:int}")]
    public async Task<IActionResult> DeleteCategory(int categoryId, CancellationToken cancellationToken)
    {
        var category = await db.OfficeStudyMenuCategories.FirstOrDefaultAsync(x => x.Id == categoryId, cancellationToken);
        if (category is null)
            return NotFound(new { message = "Категория не найдена." });

        var children = await db.OfficeStudyMenuCategories.Where(x => x.ParentId == categoryId).ToListAsync(cancellationToken);
        var removedIds = children.Select(x => x.Id).Append(categoryId).ToList();
        var links = await db.OfficeStudyMenuItemCategories
            .Where(x => removedIds.Contains(x.CategoryId))
            .ToListAsync(cancellationToken);

        db.OfficeStudyMenuItemCategories.RemoveRange(links);
        db.OfficeStudyMenuCategories.RemoveRange(children);
        await SaveAsync(cancellationToken);
        db.OfficeStudyMenuCategories.Remove(category);
        await SaveAsync(cancellationToken);
        return NoContent();
    }

    [HttpPut("categories/order")]
    public async Task<IActionResult> ReorderCategories(StudyMenuCategoryOrderForm form, CancellationToken cancellationToken)
    {
        var siblings = await db.OfficeStudyMenuCategories
            .Where(x => x.ParentId == form.ParentId)
            .ToListAsync(cancellationToken);
        if (!IsPermutation(form.Ids, siblings.Select(x => x.Id)))
            return BadRequest(new { message = "Список категорий устарел. Обновите страницу." });

        var positions = form.Ids.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index + 1);
        foreach (var category in siblings)
            category.SortOrder = positions[category.Id];
        await SaveAsync(cancellationToken);
        return NoContent();
    }

    [HttpPost("import/tilda")]
    public async Task<ActionResult<StudyMenuImportResult>> ImportFromTilda(CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await importer.ImportAsync(cancellationToken));
        }
        catch (TildaUnavailableException ex)
        {
            logger.LogWarning(ex, "Study menu import from Tilda failed.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = ex.Message });
        }
        finally
        {
            // Перенос пишет базу сам и мог успеть сохранить часть данных до сбоя.
            publicCache.Invalidate();
        }
    }

    /// <summary>Каждая запись из редактора меняет то, что видят по QR, поэтому сразу сбрасывает кэш публичного меню.</summary>
    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        await db.SaveChangesAsync(cancellationToken);
        publicCache.Invalidate();
    }

    private async Task<StudyMenuDto> LoadMenuAsync(bool includeHidden, CancellationToken cancellationToken)
    {
        var categories = await db.OfficeStudyMenuCategories
            .AsNoTracking()
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        var items = await db.OfficeStudyMenuItems
            .AsNoTracking()
            .Where(x => includeHidden || !x.IsHidden)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Id)
            .Select(x => new
            {
                Item = x,
                CategoryIds = x.Categories.Select(link => link.CategoryId).ToList(),
                ImageUpdatedAtUtc = x.Image == null ? (DateTime?)null : x.Image.UpdatedAtUtc,
                HasThumbnail = x.Image != null && x.Image.ThumbnailData != null,
            })
            .ToListAsync(cancellationToken);

        return new StudyMenuDto(
            categories.Select(ToCategoryDto).ToList(),
            items.Select(x => ToItemDto(x.Item, x.ImageUpdatedAtUtc, x.HasThumbnail, x.CategoryIds)).ToList());
    }

    private async Task<string?> ValidateItemAsync(StudyMenuItemForm form, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(form.Title))
            return "Укажите название.";
        if (form.Title.Trim().Length > 200)
            return "Название должно быть короче 200 символов.";
        if ((form.Composition?.Length ?? 0) > CompositionMaxLength)
            return $"Описание должно быть короче {CompositionMaxLength} символов.";
        if ((form.Mark?.Trim().Length ?? 0) > 60)
            return "Метка должна быть короче 60 символов.";

        var characteristics = form.Characteristics ?? [];
        if (characteristics.Count > CharacteristicsMaxCount)
            return $"Характеристик может быть не больше {CharacteristicsMaxCount}.";
        if (characteristics.Any(x => (x.Title?.Trim().Length ?? 0) > 60 || (x.Value?.Trim().Length ?? 0) > 200))
            return "Название характеристики должно быть короче 60 символов, значение короче 200.";

        var categoryIds = (form.CategoryIds ?? []).Distinct().ToList();
        if (categoryIds.Count == 0)
            return null;

        var known = await db.OfficeStudyMenuCategories
            .CountAsync(x => categoryIds.Contains(x.Id), cancellationToken);
        return known == categoryIds.Count ? null : "Одна из категорий уже удалена. Обновите страницу.";
    }

    private async Task<string?> ValidateCategoryAsync(StudyMenuCategoryForm form, int? categoryId, CancellationToken cancellationToken)
    {
        var title = form.Title?.Trim() ?? string.Empty;
        if (title.Length == 0)
            return "Укажите название категории.";
        if (title.Length > 100)
            return "Название категории должно быть короче 100 символов.";

        if (form.ParentId is { } parentId)
        {
            var parent = await db.OfficeStudyMenuCategories.AsNoTracking().FirstOrDefaultAsync(x => x.Id == parentId, cancellationToken);
            if (parent is null)
                return "Родительская категория не найдена.";
            if (parent.ParentId is not null)
                return "Подкатегория не может содержать свои подкатегории.";
        }

        var duplicate = await db.OfficeStudyMenuCategories.AnyAsync(
            x => x.ParentId == form.ParentId && x.Id != categoryId && x.Title == title,
            cancellationToken);
        return duplicate ? "Категория с таким названием уже есть." : null;
    }

    private static void ApplyForm(OfficeStudyMenuItem item, StudyMenuItemForm form)
    {
        item.Title = form.Title.Trim();
        item.Composition = (form.Composition ?? string.Empty).Replace("\r\n", "\n").Trim();
        item.Mark = form.Mark?.Trim() ?? string.Empty;
        item.CharacteristicsJson = StudyMenuCharacteristics.Serialize(
            (form.Characteristics ?? []).Select(x => new StudyMenuCharacteristicDto(x.Title ?? string.Empty, x.Value ?? string.Empty)));
        item.IsHidden = form.IsHidden;
        item.UpdatedAtUtc = DateTime.UtcNow;

        var categoryIds = (form.CategoryIds ?? []).ToHashSet();
        foreach (var link in item.Categories.Where(x => !categoryIds.Contains(x.CategoryId)).ToList())
            item.Categories.Remove(link);
        foreach (var categoryId in categoryIds.Where(id => item.Categories.All(x => x.CategoryId != id)))
            item.Categories.Add(new OfficeStudyMenuItemCategory { CategoryId = categoryId });
    }


    private static bool IsPermutation(IReadOnlyCollection<int>? ids, IEnumerable<int> existing)
    {
        if (ids is null)
            return false;

        var expected = existing.ToHashSet();
        return ids.Count == expected.Count && ids.ToHashSet().SetEquals(expected);
    }

    private static StudyMenuCategoryDto ToCategoryDto(OfficeStudyMenuCategory x) => new(x.Id, x.ParentId, x.Title);

    private static StudyMenuItemDto ToItemDto(OfficeStudyMenuItem x, DateTime? imageUpdatedAtUtc, bool hasThumbnail = false, IReadOnlyList<int>? categoryIds = null) => new(
        x.Id,
        x.Title,
        x.Composition,
        x.Mark,
        StudyMenuCharacteristics.Parse(x.CharacteristicsJson),
        categoryIds ?? x.Categories.Select(link => link.CategoryId).ToList(),
        x.IsHidden,
        imageUpdatedAtUtc?.Ticks.ToString("x"),
        imageUpdatedAtUtc is not null && hasThumbnail);
}

public sealed record StudyMenuDto(IReadOnlyList<StudyMenuCategoryDto> Categories, IReadOnlyList<StudyMenuItemDto> Items);

public sealed record StudyMenuCategoryDto(int Id, int? ParentId, string Title);

/// <summary>ImageVersion меняется при каждой замене фото и входит в адрес картинки, пустой значит фото нет.</summary>
public sealed record StudyMenuItemDto(
    int Id,
    string Title,
    string Composition,
    string Mark,
    IReadOnlyList<StudyMenuCharacteristicDto> Characteristics,
    IReadOnlyList<int> CategoryIds,
    bool IsHidden,
    string? ImageVersion,
    bool HasThumbnail);

public sealed record StudyMenuCharacteristicForm(string? Title, string? Value);

public sealed record StudyMenuItemForm(
    string Title,
    string? Composition,
    string? Mark,
    List<StudyMenuCharacteristicForm>? Characteristics,
    List<int>? CategoryIds,
    bool IsHidden);

public sealed record StudyMenuOrderForm(List<int>? Ids);

public sealed record StudyMenuCategoryForm(string Title, int? ParentId);

public sealed record StudyMenuCategoryOrderForm(int? ParentId, List<int>? Ids);
