using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The product picture writes of the catalogue endpoints (ARC-004): upload, link by URL, clear, delete one or many, the
// family reorder and Kaydet's reconcile. It runs on the request's own context (the idempotency record of the same request
// is saved with the rows) and keeps what the endpoints did, in the same order: checks first, the stored file before its
// file row, the file row before the picture rows, the picture rows with the card's version in one save, and where an
// endpoint opened a transaction, the same transaction around the same saves. Every query and write is filtered by the tenant
// id it is given. The endpoints keep the request itself (the form, the headers) and the answer.
public sealed partial class ProductMediaWriteService(AppDbContext db, IPrivateFileStorage storage, ProductMediaRenditions renditions, TimeProvider timeProvider)
{
    public const long MaxUploadBytes = 6 * 1024 * 1024;

    public sealed record RegisteredMedia(ProductMedia Media, string Url);

    public sealed record ItemDeletion(int DeletedCount, long Version, IReadOnlyDictionary<string, long> ProductVersions);

    // Oldest active upload with this content. The unique index keeps it to one (K11); FirstOrDefault stays so a
    // database restored from before the index cannot make the lookup throw.
    private Task<FileAsset?> FindUploadedAssetAsync(Guid tenantId, string hash, CancellationToken cancellationToken) =>
        db.FileAssets.Where(x => x.TenantId == tenantId && x.Classification == "PRODUCT_MEDIA" && x.Sha256 == hash && x.ArchivedAt == null)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);

    // The card, and the variant when one is named, belong to the tenant.
    public async Task<bool> ProductAndVariantExistAsync(Guid tenantId, Guid productId, Guid? variantId, CancellationToken cancellationToken)
    {
        if (!await db.Products.AnyAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken)) return false;
        return variantId is not Guid variant
            || await db.ProductVariants.AnyAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.Id == variant, cancellationToken);
    }

    // The upload, after the endpoint has read the form and checked the file: the bytes become a PRODUCT_MEDIA file (the stored
    // file is committed only once its row is saved; a parallel upload of the same image that won the unique index is reused)
    // and one picture row of the card, saved with the card's new version.
    public async Task<ServiceResult<ProductMedia>> AddUploadAsync(Guid tenantId, Guid productId, Guid? variantId, byte[] bytes, string contentType, string fileName,
        int sortOrder, string? requestedRole, string? altText, CancellationToken cancellationToken)
    {
        // Before anything is stored: no copy is made of a picture over the pixel limit, so it is refused here.
        if (ProductMediaRenditions.OversizeOf(bytes) is { } size)
            return ServiceResult<ProductMedia>.Fail("PRODUCT_MEDIA_TOO_MANY_PIXELS", $"Görsel çok büyük: {size.Width}x{size.Height} piksel. En fazla 50 milyon piksel (yaklaşık 8600x5800) olabilir, "
                + "16 bit renkli görselde bunun yarısı. Görseli küçültüp yeniden yükleyin.", 422);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var asset = await FindUploadedAssetAsync(tenantId, hash, cancellationToken);
        if (asset is null)
        {
            if (await TenantQuotas.RefusalAsync(db, tenantId, TenantQuotaKind.Storage, bytes.Length, cancellationToken) is { } full) return ServiceResult<ProductMedia>.Fail(TenantQuotas.ReachedCode, full, 409);
            await using var buffer = new MemoryStream(bytes);
            var id = Guid.CreateVersion7();
            // The file gets its final name only after its row is saved (disposing it uncommitted removes it).
            await using var staged = await storage.StageAsync(tenantId, $"{id:N}{(contentType == "image/jpeg" ? ".jpg" : ".png")}", contentType, buffer, MaxUploadBytes, cancellationToken);
            asset = new FileAsset
            {
                Id = id,
                TenantId = tenantId,
                Classification = "PRODUCT_MEDIA",
                RelativePath = staged.RelativePath,
                OriginalNameSafe = Path.GetFileName(fileName),
                MimeType = contentType,
                SizeBytes = bytes.Length,
                Sha256 = hash,
                Status = "ACTIVE",
                CreatedAt = timeProvider.GetUtcNow()
            };
            db.FileAssets.Add(asset);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                staged.Commit();
            }
            catch (DbUpdateException)
            {
                // K11: a parallel upload of the same image may have stored it first (the partial unique index
                // UX_file_assets_active_product_media_sha256 refuses the second); reuse that asset. The file
                // written here is never committed and goes when the stage is disposed.
                db.ChangeTracker.Clear();
                asset = await FindUploadedAssetAsync(tenantId, hash, cancellationToken);
                if (asset is null) throw;
            }
        }
        // The thumbnails the panel shows (168 and 480 px WebP) and Hepsiburada's plain JPEG copy (an upload is a JPEG or a
        // PNG), so its first fetch does not wait for a render. A failure is logged and does not refuse the upload: the first
        // request for a missing copy makes it, and the Hepsiburada composer stops on a picture whose copy cannot be made.
        await renditions.TryEnsureEveryAsync(tenantId, asset.Id, _ => Task.FromResult(bytes), marketplace: true, cancellationToken);
        var isCustomProductGallery = variantId is null
            && await db.ProductMedia.AnyAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.VariantId == null
                && x.Status == "ACTIVE" && x.MediaRole.StartsWith("ORDERED_"), cancellationToken);
        // A new picture never takes the place of a live one (another colour's included): it goes after the gallery then.
        var requestedSortOrder = sortOrder;
        sortOrder = ProductFamilyMediaOrdering.UploadSortOrder(sortOrder, (await db.ProductMedia.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == productId && x.VariantId == variantId)
            .Select(x => new { x.SortOrder, x.Status, x.FileAssetId }).ToListAsync(cancellationToken))
            .Select(x => (x.SortOrder, x.Status == "ACTIVE", x.FileAssetId)), asset.Id);
        var mediaRole = isCustomProductGallery
            ? sortOrder == 0 ? "ORDERED_PRIMARY" : "ORDERED_GALLERY"
            : ProductMediaRules.MediaRole(sortOrder == requestedSortOrder ? requestedRole : "GALLERY");
        var media = await db.ProductMedia.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.VariantId == variantId && x.SortOrder == sortOrder, cancellationToken);
        if (media is null)
        {
            media = new ProductMedia
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ProductId = productId,
                VariantId = variantId,
                FileAssetId = asset.Id,
                MediaRole = mediaRole,
                SortOrder = sortOrder,
                AltText = altText,
                Status = "ACTIVE"
            };
            db.ProductMedia.Add(media);
        }
        else
        {
            media.FileAssetId = asset.Id;
            media.MediaRole = mediaRole;
            media.AltText = altText;
            media.Status = "ACTIVE";
        }
        await CatalogLocalEdits.MarkMediaEditedAsync(db, tenantId, [productId], timeProvider.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<ProductMedia>.Ok(media);
    }

    // Links a public https address as a picture of the card (or of one variant).
    public async Task<ServiceResult<RegisteredMedia>> RegisterUrlAsync(Guid tenantId, Guid productId, Guid? variantId, string? rawUrl, string? requestedRole, int requestedSortOrder, string? rawAltText, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(rawUrl?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsoluteUri.Length > 512)
            return ServiceResult<RegisteredMedia>.Fail("PRODUCT_MEDIA_URL_INVALID", "Kalıcı, kullanıcı bilgisi içermeyen ve en fazla 512 karakterlik HTTPS görsel URL'si gereklidir.",
                422, new Dictionary<string, string[]> { ["url"] = ["Geçerli bir HTTPS görsel URL'si girin."] });
        if (uri.IsLoopback || !ProductMediaRules.IsPublicHost(uri.Host) || System.Net.IPAddress.TryParse(uri.Host, out var address) && !Security.PublicNetwork.IsPublic(address))
            return ServiceResult<RegisteredMedia>.Fail("PRODUCT_MEDIA_URL_INVALID", "Yerel, özel ağ veya loopback görsel adresi kullanılamaz.", 422,
                new Dictionary<string, string[]> { ["url"] = ["Trendyol tarafından internet üzerinden erişilebilen bir adres girin."] });
        if (requestedSortOrder is < 0 or > 999) return ServiceResult<RegisteredMedia>.Fail("PRODUCT_MEDIA_SORT_INVALID", "sortOrder 0-999 arasında olmalıdır.", 422);
        if (!await ProductAndVariantExistAsync(tenantId, productId, variantId, cancellationToken))
            return ServiceResult<RegisteredMedia>.Fail("RESOURCE_NOT_FOUND", "Ürün veya varyant bulunamadı.", 404);

        var url = uri.AbsoluteUri;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
        var asset = await db.FileAssets.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.RelativePath == url, cancellationToken);
        if (asset is not null && asset.Classification != "PRODUCT_MEDIA_URL") return ServiceResult<RegisteredMedia>.Fail("PRODUCT_MEDIA_URL_CONFLICT", "Bu URL farklı bir dosya sınıfında kayıtlı.", 409);
        if (asset is null)
        {
            var originalName = Path.GetFileName(uri.AbsolutePath);
            asset = new FileAsset
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                Classification = "PRODUCT_MEDIA_URL",
                RelativePath = url,
                OriginalNameSafe = string.IsNullOrWhiteSpace(originalName) ? null : originalName[..Math.Min(originalName.Length, 256)],
                MimeType = "image/remote",
                SizeBytes = 0,
                Sha256 = hash,
                Status = "ACTIVE",
                CreatedAt = timeProvider.GetUtcNow()
            };
            db.FileAssets.Add(asset);
        }
        else
        {
            asset.Status = "ACTIVE";
            asset.ArchivedAt = null;
        }

        // K27: a product gallery the user has ordered keeps its ORDERED_* roles for URL images too, the same
        // rule the upload path applies.
        var isCustomProductGallery = variantId is null
            && await db.ProductMedia.AnyAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.VariantId == null
                && x.Status == "ACTIVE" && x.MediaRole.StartsWith("ORDERED_"), cancellationToken);
        // Like an upload: a new link never takes the place of a live picture; it goes after the gallery then.
        var sortOrder = ProductFamilyMediaOrdering.UploadSortOrder(requestedSortOrder, (await db.ProductMedia.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == productId && x.VariantId == variantId)
            .Select(x => new { x.SortOrder, x.Status, x.FileAssetId }).ToListAsync(cancellationToken))
            .Select(x => (x.SortOrder, x.Status == "ACTIVE", x.FileAssetId)), asset.Id);
        var mediaRole = isCustomProductGallery
            ? sortOrder == 0 ? "ORDERED_PRIMARY" : "ORDERED_GALLERY"
            : ProductMediaRules.MediaRole(sortOrder == requestedSortOrder ? requestedRole : "GALLERY");
        var media = await db.ProductMedia.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.VariantId == variantId && x.SortOrder == sortOrder, cancellationToken);
        if (media is null)
        {
            media = new ProductMedia
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ProductId = productId,
                VariantId = variantId,
                FileAssetId = asset.Id,
                MediaRole = mediaRole,
                SortOrder = sortOrder,
                AltText = ProductMediaRules.SafeAltText(rawAltText),
                Status = "ACTIVE"
            };
            db.ProductMedia.Add(media);
        }
        else
        {
            media.FileAssetId = asset.Id;
            media.MediaRole = mediaRole;
            media.AltText = ProductMediaRules.SafeAltText(rawAltText);
            media.Status = "ACTIVE";
        }
        await CatalogLocalEdits.MarkMediaEditedAsync(db, tenantId, [productId], timeProvider.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<RegisteredMedia>.Ok(new(media, url));
    }

    // Archives the card's own gallery (the variant pictures stay), and drops a size chart whose picture left the card.
    public async Task<ServiceResult<bool>> ClearAsync(Guid tenantId, Guid productId, CancellationToken cancellationToken)
    {
        // The card check has never carried the request's token; kept as it was.
        if (!await db.Products.AnyAsync(x => x.TenantId == tenantId && x.Id == productId))
            return ServiceResult<bool>.Fail("RESOURCE_NOT_FOUND", "Ürün bulunamadı.", 404);

        var media = await db.ProductMedia
            .Where(x => x.TenantId == tenantId && x.ProductId == productId && x.VariantId == null && x.Status == "ACTIVE")
            .ToListAsync(cancellationToken);
        foreach (var item in media) item.Status = "ARCHIVED";
        await ClearLeftSizeChartsAsync(tenantId, media, timeProvider.GetUtcNow(), cancellationToken);
        if (media.Count > 0) await CatalogLocalEdits.MarkMediaEditedAsync(db, tenantId, [productId], timeProvider.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<bool>.Ok(true);
    }

    // D5 on the bulk paths (scan, 13 Nov 2026): a card's size chart whose picture the card no longer shows on any active
    // row once these rows are archived is no longer its chart; left set, it went to every variant as the last picture and
    // kept the file from the purge. Nothing is saved here.
    private async Task ClearLeftSizeChartsAsync(Guid tenantId, IReadOnlyCollection<ProductMedia> archived, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (archived.Count == 0) return;
        var productIds = archived.Select(item => item.ProductId).Distinct().ToArray();
        var assetIds = archived.Select(item => item.FileAssetId).Distinct().ToArray();
        var archivedIds = archived.Select(item => item.Id).ToArray();
        var charts = await db.ProductSizeCharts
            .Where(chart => chart.TenantId == tenantId && productIds.Contains(chart.ProductId) && chart.FileAssetId != null && assetIds.Contains(chart.FileAssetId.Value))
            .ToListAsync(cancellationToken);
        foreach (var chart in charts)
        {
            var stillShown = await db.ProductMedia.AnyAsync(item => item.TenantId == tenantId && item.ProductId == chart.ProductId && item.FileAssetId == chart.FileAssetId
                && item.Status == "ACTIVE" && !archivedIds.Contains(item.Id), cancellationToken);
            if (stillShown) continue;
            chart.FileAssetId = null;
            chart.UpdatedAt = now;
        }
    }

    // Archives the named picture rows (1-100 of them). Returns how many were active.
    public async Task<ServiceResult<int>> DeleteItemsAsync(Guid tenantId, IReadOnlyList<Guid>? requestedIds, CancellationToken cancellationToken)
    {
        var mediaIds = requestedIds?.Distinct().ToArray() ?? [];
        if (mediaIds.Length is 0 or > 100) return ServiceResult<int>.Fail("PRODUCT_MEDIA_DELETE_LIMIT", "Bir işlemde 1-100 görsel bağlantısı kaldırılabilir.", 422);

        // A row the same save already archived (the variant pictures Kaydet reconciled a moment before) counts as removed;
        // only an id this tenant never had is refused.
        var found = await db.ProductMedia.Where(item => item.TenantId == tenantId && mediaIds.Contains(item.Id)).ToListAsync(cancellationToken);
        if (found.Count != mediaIds.Length) return ServiceResult<int>.Fail("PRODUCT_MEDIA_NOT_FOUND", "Görsel bağlantılarından biri bulunamadı.", 404);
        var media = found.Where(item => item.Status == "ACTIVE").ToList();
        if (media.Count == 0) return ServiceResult<int>.Ok(0);
        var productIds = media.Select(item => item.ProductId).Distinct().ToArray();
        var products = await db.Products.Where(product => product.TenantId == tenantId && productIds.Contains(product.Id)).ToListAsync(cancellationToken);
        if (products.Count != productIds.Length) return ServiceResult<int>.Fail("PRODUCT_MEDIA_NOT_FOUND", "Görselin kaynak ürünü bulunamadı.", 404);

        foreach (var item in media) item.Status = "ARCHIVED";
        await ClearLeftSizeChartsAsync(tenantId, media, timeProvider.GetUtcNow(), cancellationToken);
        await CatalogLocalEdits.MarkMediaEditedAsync(db, tenantId, products, timeProvider.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<int>.Ok(media.Count);
    }

    // Archives one picture on every card of the card's family, against the version the page read. StaleVersion is the card's
    // current version when it is not the expected one (the endpoint answers it as the ETag of its 412).
    public async Task<(ServiceResult<ItemDeletion> Result, long? StaleVersion)> DeleteItemAsync(Guid tenantId, Guid productId, long expectedVersion, string? url, CancellationToken cancellationToken)
    {
        var product = await db.Products.SingleOrDefaultAsync(item => item.TenantId == tenantId && item.Id == productId, cancellationToken);
        if (product is null) return (ServiceResult<ItemDeletion>.Fail("RESOURCE_NOT_FOUND", "Ürün bulunamadı.", 404), null);
        if (product.Version != expectedVersion)
            return (ServiceResult<ItemDeletion>.Fail("PRECONDITION_FAILED", "Ürün başka bir işlemle değişti. Sayfayı yenileyip tekrar deneyin.", 412), product.Version);

        Guid assetId;
        if (ProductMediaRules.TryGetStoredProductMediaAssetId(url, out var storedAssetId))
        {
            assetId = storedAssetId;
        }
        else
        {
            if (!ProductMediaRules.TryNormalizePublicProductMediaUrl(url, out var normalizedUrl, out var issue))
                return (ServiceResult<ItemDeletion>.Fail("PRODUCT_MEDIA_URL_INVALID", issue!, 422), null);
            var remoteAsset = await db.FileAssets.AsNoTracking().SingleOrDefaultAsync(asset =>
                asset.TenantId == tenantId && asset.RelativePath == normalizedUrl && asset.Classification == "PRODUCT_MEDIA_URL" && asset.Status == "ACTIVE",
                cancellationToken);
            if (remoteAsset is null) return (ServiceResult<ItemDeletion>.Fail("PRODUCT_MEDIA_NOT_FOUND", "Görsel üründe artık etkin değil.", 404), null);
            assetId = remoteAsset.Id;
        }

        var asset = await db.FileAssets.AsNoTracking().SingleOrDefaultAsync(item =>
            item.TenantId == tenantId && item.Id == assetId && item.Status == "ACTIVE" && (item.Classification == "PRODUCT_MEDIA" || item.Classification == "PRODUCT_MEDIA_URL"),
            cancellationToken);
        if (asset is null) return (ServiceResult<ItemDeletion>.Fail("PRODUCT_MEDIA_NOT_FOUND", "Görsel üründe artık etkin değil.", 404), null);

        var modelCode = await db.ProductVariants.AsNoTracking()
            .Where(variant => variant.TenantId == tenantId && variant.ProductId == product.Id && variant.ModelCode != null && variant.ModelCode != "")
            .OrderBy(variant => variant.SortOrder).ThenBy(variant => variant.Id)
            .Select(variant => variant.ModelCode)
            .FirstOrDefaultAsync(cancellationToken);
        var familyProductIds = await VisibleFamilyProductIdsAsync(tenantId, product.BrandId, modelCode, cancellationToken);
        if (!familyProductIds.Contains(product.Id)) familyProductIds.Add(product.Id);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var media = await db.ProductMedia
            .Where(item => item.TenantId == tenantId && familyProductIds.Contains(item.ProductId) && item.FileAssetId == assetId && item.Status == "ACTIVE")
            .ToListAsync(cancellationToken);
        if (media.Count == 0) return (ServiceResult<ItemDeletion>.Fail("PRODUCT_MEDIA_NOT_FOUND", "Görsel ürün ailesinde artık etkin değil.", 404), null);

        foreach (var item in media) item.Status = "ARCHIVED";
        var affectedProductIds = media.Select(item => item.ProductId).Distinct().ToArray();
        var affectedProducts = await db.Products
            .Where(item => item.TenantId == tenantId && affectedProductIds.Contains(item.Id))
            .ToListAsync(cancellationToken);
        // D5: a picture that leaves its card is no longer the card's size chart.
        foreach (var chart in await db.ProductSizeCharts.Where(chart => chart.TenantId == tenantId && affectedProductIds.Contains(chart.ProductId) && chart.FileAssetId == assetId).ToListAsync(cancellationToken))
        {
            chart.FileAssetId = null;
            chart.UpdatedAt = timeProvider.GetUtcNow();
        }
        await CatalogLocalEdits.MarkMediaEditedAsync(db, tenantId, affectedProducts, timeProvider.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var version = affectedProducts.SingleOrDefault(item => item.Id == product.Id)?.Version ?? product.Version;
        return (ServiceResult<ItemDeletion>.Ok(new(media.Count, version, affectedProducts.ToDictionary(item => item.Id.ToString("D"), item => item.Version))), null);
    }
}
