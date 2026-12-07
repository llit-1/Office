using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Office.Server.DbContexts.RKNETDB;
using Office.Server.DbContexts.RKNETDB.Models;

namespace Office.Server.StudyMenu;

public sealed record StudyMenuImportResult(int CategoriesAdded, int ItemsAdded, int ItemsSkipped, int ImagesFailed, int ThumbnailsAdded = 0);

public sealed class TildaUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Переносит учебное меню с school.ludilove.ru (каталог Tilda) в таблицы портала.
/// Повторный запуск добавляет только то, чего ещё нет: правки, сделанные в портале, он не трогает.
/// </summary>
public sealed class TildaStudyMenuImporter(
    RKNETDBContext db,
    IHttpClientFactory httpClientFactory,
    ILogger<TildaStudyMenuImporter> logger)
{
    public const string HttpClientName = "TildaStudyMenu";

    private const string StorePartUid = "592874715902";
    private const string RecordId = "4421009001";
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private const int ImageDownloadParallelism = 6;
    private const string ImageHost = "static.tildacdn.com";
    private const int FullWidth = 800;

    /// <summary>Карточка каталога шириной около 250 px, на экранах с двойной плотностью нужно вдвое больше.</summary>
    private const int ThumbnailWidth = 480;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public async Task<StudyMenuImportResult> ImportAsync(CancellationToken cancellationToken)
    {
        var catalog = await LoadCatalogAsync(cancellationToken);
        var categoriesAdded = await ImportCategoriesAsync(catalog.Parts, cancellationToken);
        var categoryIdsByUid = await db.OfficeStudyMenuCategories
            .Where(x => x.TildaUid != null)
            .ToDictionaryAsync(x => x.TildaUid!, x => x.Id, cancellationToken);

        var existingUids = (await db.OfficeStudyMenuItems
            .Where(x => x.TildaUid != null)
            .Select(x => x.TildaUid!)
            .ToListAsync(cancellationToken))
            .ToHashSet();
        var newProducts = catalog.Products
            .Where(x => !existingUids.Contains(x.Uid.ToString()))
            .ToList();
        var images = await DownloadImagesAsync(newProducts, withFullSize: true, cancellationToken);

        var nextSortOrder = (await db.OfficeStudyMenuItems.MaxAsync(x => (int?)x.SortOrder, cancellationToken) ?? 0) + 1;
        var now = DateTime.UtcNow;
        foreach (var product in newProducts.OrderBy(x => x.Sort))
        {
            var uid = product.Uid.ToString();
            var item = new OfficeStudyMenuItem
            {
                Title = Truncate(product.Title.Trim(), 200),
                Composition = StudyMenuMarkup.FromTildaHtml(product.Text),
                Mark = Truncate(product.Mark?.Trim() ?? string.Empty, 60),
                CharacteristicsJson = StudyMenuCharacteristics.Serialize(
                    (product.Characteristics ?? [])
                        .Select(x => new StudyMenuCharacteristicDto(x.Title ?? string.Empty, x.Value ?? string.Empty))),
                SortOrder = nextSortOrder++,
                UpdatedAtUtc = now,
                TildaUid = uid,
            };

            foreach (var partUid in ParsePartUids(product.PartUids).Distinct())
            {
                if (categoryIdsByUid.TryGetValue(partUid, out var categoryId))
                    item.Categories.Add(new OfficeStudyMenuItemCategory { CategoryId = categoryId });
            }

            if (images.TryGetValue(uid, out var image) && image.Full is not null)
            {
                item.Image = new OfficeStudyMenuImage
                {
                    ContentType = image.Full.ContentType,
                    Data = image.Full.Data,
                    ThumbnailContentType = image.Thumbnail?.ContentType,
                    ThumbnailData = image.Thumbnail?.Data,
                    UpdatedAtUtc = now,
                };
            }

            db.OfficeStudyMenuItems.Add(item);
        }

        await db.SaveChangesAsync(cancellationToken);
        var thumbnailsAdded = await AddMissingThumbnailsAsync(catalog.Products, existingUids, now, cancellationToken);

        var imagesFailed = newProducts.Count(x => images.GetValueOrDefault(x.Uid.ToString())?.Full is null);
        logger.LogInformation(
            "Study menu imported from Tilda: {Categories} categories, {Items} items, {Skipped} already present, {ImagesFailed} images failed, {Thumbnails} thumbnails added.",
            categoriesAdded, newProducts.Count, catalog.Products.Count - newProducts.Count, imagesFailed, thumbnailsAdded);
        return new StudyMenuImportResult(categoriesAdded, newProducts.Count, catalog.Products.Count - newProducts.Count, imagesFailed, thumbnailsAdded);
    }

    /// <summary>
    /// Позициям, перенесённым до появления превью, докачивает уменьшенную копию фото с сайта.
    /// Фото, загруженное в портале, приходит вместе со своим превью, поэтому без превью остаются только фото с сайта.
    /// </summary>
    private async Task<int> AddMissingThumbnailsAsync(
        IReadOnlyList<TildaProduct> products,
        IReadOnlySet<string> importedUids,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var pending = await db.OfficeStudyMenuImages
            .Where(x => x.ThumbnailData == null && x.Item.TildaUid != null)
            .Select(x => new { x.ItemId, TildaUid = x.Item.TildaUid! })
            .ToListAsync(cancellationToken);
        var pendingByUid = pending
            .Where(x => importedUids.Contains(x.TildaUid))
            .ToDictionary(x => x.TildaUid);
        if (pendingByUid.Count == 0)
            return 0;

        var downloaded = await DownloadImagesAsync(
            products.Where(x => pendingByUid.ContainsKey(x.Uid.ToString())).ToList(),
            withFullSize: false,
            cancellationToken);

        var added = 0;
        foreach (var (uid, images) in downloaded)
        {
            if (images.Thumbnail is null)
                continue;

            var itemId = pendingByUid[uid].ItemId;
            var image = await db.OfficeStudyMenuImages.FirstAsync(x => x.ItemId == itemId, cancellationToken);
            image.ThumbnailContentType = images.Thumbnail.ContentType;
            image.ThumbnailData = images.Thumbnail.Data;
            // Новая версия меняет адрес картинки: ответ без превью мог остаться в кэше браузера.
            image.UpdatedAtUtc = now;
            added++;
        }

        await db.SaveChangesAsync(cancellationToken);
        return added;
    }

    private async Task<TildaCatalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        var products = new List<TildaProduct>();
        List<TildaPart> parts = [];

        try
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var url = "https://store.tildaapi.com/api/getproductslist/"
                    + $"?storepartuid={StorePartUid}&recid={RecordId}&getcurrentpart={StorePartUid}"
                    + $"&getoptions=true&slice={page}&size={PageSize}";
                await using var stream = await client.GetStreamAsync(url, cancellationToken);
                var response = await JsonSerializer.DeserializeAsync<TildaProductsResponse>(stream, JsonOptions, cancellationToken)
                    ?? throw new TildaUnavailableException("Tilda вернула пустой ответ.");

                if (page == 1)
                    parts = response.Parts ?? [];
                products.AddRange(response.Products ?? []);
                if ((response.Products?.Count ?? 0) < PageSize || products.Count >= response.Total)
                    break;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            throw new TildaUnavailableException("Не удалось получить меню с сайта Tilda. Попробуйте позже.", ex);
        }

        return new TildaCatalog(parts, products.DistinctBy(x => x.Uid).ToList());
    }

    private async Task<int> ImportCategoriesAsync(List<TildaPart> parts, CancellationToken cancellationToken)
    {
        var existing = await db.OfficeStudyMenuCategories
            .Where(x => x.TildaUid != null)
            .ToDictionaryAsync(x => x.TildaUid!, cancellationToken);
        var nextSortOrder = (await db.OfficeStudyMenuCategories.MaxAsync(x => (int?)x.SortOrder, cancellationToken) ?? 0) + 1;
        var added = 0;

        // Корневой раздел каталога Tilda («Все») категорией не является.
        foreach (var part in parts.Where(x => !x.Root && !string.IsNullOrWhiteSpace(x.Title)).OrderBy(x => x.Sort))
        {
            var uid = part.Uid.ToString();
            if (!existing.TryGetValue(uid, out var parent))
            {
                parent = new OfficeStudyMenuCategory { Title = Truncate(part.Title!.Trim(), 100), SortOrder = nextSortOrder++, TildaUid = uid };
                db.OfficeStudyMenuCategories.Add(parent);
                existing[uid] = parent;
                added++;
            }

            // Id родителя нужен подкатегориям, поэтому каждый уровень сохраняется отдельно.
            await db.SaveChangesAsync(cancellationToken);

            var childSortOrder = 1;
            foreach (var subpart in (part.Subparts ?? []).Where(x => !string.IsNullOrWhiteSpace(x.Title)).OrderBy(x => x.Sort))
            {
                var childUid = subpart.Uid.ToString();
                if (existing.ContainsKey(childUid))
                    continue;

                var child = new OfficeStudyMenuCategory
                {
                    ParentId = parent.Id,
                    Title = Truncate(subpart.Title!.Trim(), 100),
                    SortOrder = childSortOrder++,
                    TildaUid = childUid,
                };
                db.OfficeStudyMenuCategories.Add(child);
                existing[childUid] = child;
                added++;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return added;
    }

    /// <summary>Скачивает превью и, если нужно, полное фото. Без превью карточка просто возьмёт полное фото.</summary>
    private async Task<Dictionary<string, ProductImages>> DownloadImagesAsync(
        IReadOnlyList<TildaProduct> products,
        bool withFullSize,
        CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        var result = new ConcurrentDictionary<string, ProductImages>();

        await Parallel.ForEachAsync(
            products,
            new ParallelOptions { MaxDegreeOfParallelism = ImageDownloadParallelism, CancellationToken = cancellationToken },
            async (product, token) =>
            {
                var source = FirstImageUrl(product.Gallery);
                if (source is null)
                    return;

                var full = withFullSize
                    ? await TryDownloadAsync(client, ResizedUrl(source, FullWidth), token) ?? await TryDownloadAsync(client, source, token)
                    : null;
                var thumbnail = await TryDownloadAsync(client, ResizedUrl(source, ThumbnailWidth), token);

                if (withFullSize && full is null)
                    logger.LogWarning("Study menu image for Tilda product {Uid} could not be downloaded.", product.Uid);
                if (full is not null || thumbnail is not null)
                    result[product.Uid.ToString()] = new ProductImages(full, thumbnail);
            });

        return new Dictionary<string, ProductImages>(result);
    }

    private static async Task<DownloadedImage?> TryDownloadAsync(HttpClient client, Uri? url, CancellationToken cancellationToken)
    {
        if (url is null)
            return null;

        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > StudyMenuImagePolicy.MaxBytes)
                return null;

            var data = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (data.Length is 0 or > StudyMenuImagePolicy.MaxBytes)
                return null;

            var contentType = StudyMenuImagePolicy.DetectContentType(data);
            return contentType is null ? null : new DownloadedImage(contentType, data);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static Uri? FirstImageUrl(string? galleryJson)
    {
        if (string.IsNullOrWhiteSpace(galleryJson))
            return null;

        try
        {
            var gallery = JsonSerializer.Deserialize<List<TildaGalleryImage>>(galleryJson, JsonOptions);
            var raw = gallery?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Img))?.Img;
            return Uri.TryCreate(raw, UriKind.Absolute, out var url)
                && url.Scheme == Uri.UriSchemeHttps
                && url.Host.Equals(ImageHost, StringComparison.OrdinalIgnoreCase)
                ? url
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Tilda сама отдаёт уменьшенную WebP-копию: оригиналы весят около 600 КБ, копия на 800 px около 90 КБ.</summary>
    private static Uri? ResizedUrl(Uri original, int width)
    {
        var segments = original.AbsolutePath.Trim('/').Split('/');
        if (segments.Length != 2)
            return null;

        return new Uri($"https://optim.tildacdn.com/{segments[0]}/-/resize/{width}x/-/format/webp/{segments[1]}.webp");
    }

    private static IEnumerable<string> ParsePartUids(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return (JsonSerializer.Deserialize<List<long>>(json, JsonOptions) ?? []).Select(x => x.ToString());
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength].TrimEnd();

    private sealed record DownloadedImage(string ContentType, byte[] Data);

    private sealed record ProductImages(DownloadedImage? Full, DownloadedImage? Thumbnail);

    private sealed record TildaCatalog(List<TildaPart> Parts, List<TildaProduct> Products);

    private sealed class TildaProductsResponse
    {
        public int Total { get; set; }
        public List<TildaProduct>? Products { get; set; }
        public List<TildaPart>? Parts { get; set; }
    }

    private sealed class TildaProduct
    {
        public long Uid { get; set; }
        public string Title { get; set; } = string.Empty;
        public string? Text { get; set; }
        public string? Mark { get; set; }
        public string? Gallery { get; set; }

        [JsonPropertyName("partuids")]
        public string? PartUids { get; set; }

        public long Sort { get; set; }

        public List<TildaCharacteristic>? Characteristics { get; set; }
    }

    private sealed class TildaCharacteristic
    {
        public string? Title { get; set; }
        public string? Value { get; set; }
    }

    private sealed class TildaPart
    {
        public long Uid { get; set; }
        public string? Title { get; set; }
        public bool Root { get; set; }

        public long Sort { get; set; }

        public List<TildaPart>? Subparts { get; set; }
    }

    private sealed class TildaGalleryImage
    {
        public string? Img { get; set; }
    }
}
