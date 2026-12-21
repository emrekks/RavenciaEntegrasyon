using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Kaydet's reconcile of one picture scope (ProductMediaWriteService): the card's gallery, or one variant's, becomes exactly
// the list the editor sends, in one transaction. The rows are moved aside to temporary orders first (the order is unique
// per scope), then set to their places; rows the list no longer names are archived.
public sealed partial class ProductMediaWriteService
{
    public sealed record ReconcileItem(string Url, int SortOrder);

    // Returns how many pictures the scope holds afterwards.
    public async Task<ServiceResult<int>> ReconcileAsync(Guid tenantId, Guid productId, Guid? scopeVariantId, IReadOnlyList<ReconcileItem>? requestedItems, string? altText, CancellationToken cancellationToken)
    {
        var items = requestedItems ?? [];
        if (items.Count > 100 || items.Any(item => item.SortOrder is < 0 or > 999) || items.Select(item => item.SortOrder).Distinct().Count() != items.Count)
            return ServiceResult<int>.Fail("PRODUCT_MEDIA_RECONCILE_INVALID", "Görsel sayısı en fazla 100 olabilir; sıralar 0-999 arasında ve benzersiz olmalıdır.", 422);

        var product = await db.Products.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken);
        if (product is null) return ServiceResult<int>.Fail("RESOURCE_NOT_FOUND", "Ürün bulunamadı.", 404);
        if (scopeVariantId is Guid variantId && !await db.ProductVariants.AnyAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.Id == variantId, cancellationToken))
            return ServiceResult<int>.Fail("RESOURCE_NOT_FOUND", "Ürün varyantı bulunamadı.", 404);

        var references = new List<(Guid? AssetId, string? Url, int SortOrder)>();
        var externalUrls = new HashSet<string>(StringComparer.Ordinal);
        var storedAssetIds = new HashSet<Guid>();
        foreach (var item in items)
        {
            if (ProductMediaRules.TryGetStoredProductMediaAssetId(item.Url, out var assetId))
            {
                storedAssetIds.Add(assetId);
                references.Add((assetId, null, item.SortOrder));
                continue;
            }
            if (!ProductMediaRules.TryNormalizePublicProductMediaUrl(item.Url, out var url, out var issue))
                return ServiceResult<int>.Fail("PRODUCT_MEDIA_URL_INVALID", issue!, 422, new Dictionary<string, string[]> { ["url"] = [issue!] });
            externalUrls.Add(url!);
            references.Add((null, url, item.SortOrder));
        }

        var assets = await db.FileAssets
            .Where(asset => asset.TenantId == tenantId && (storedAssetIds.Contains(asset.Id) || externalUrls.Contains(asset.RelativePath)))
            .ToListAsync(cancellationToken);
        var activeTenantMediaAssetIds = await ActiveMediaAssetIdsAsync(tenantId, productId, storedAssetIds, cancellationToken);
        var assetsById = assets.ToDictionary(asset => asset.Id);
        var assetsByUrl = assets.Where(asset => externalUrls.Contains(asset.RelativePath)).ToDictionary(asset => asset.RelativePath, StringComparer.Ordinal);
        var desiredAssets = new List<FileAsset>(references.Count);
        var now = timeProvider.GetUtcNow();
        foreach (var reference in references)
        {
            if (reference.AssetId is Guid storedId)
            {
                if (!activeTenantMediaAssetIds.Contains(storedId) || !assetsById.TryGetValue(storedId, out var storedAsset) || storedAsset.Status != "ACTIVE" || storedAsset.Classification != "PRODUCT_MEDIA")
                    return ServiceResult<int>.Fail("PRODUCT_MEDIA_NOT_FOUND", "Kayıtlı görsellerden biri bulunamadı veya artık kullanılamıyor.", 404);
                desiredAssets.Add(storedAsset);
                continue;
            }

            var url = reference.Url!;
            if (!assetsByUrl.TryGetValue(url, out var remoteAsset))
                assetsByUrl[url] = remoteAsset = AddRemoteUrlAsset(tenantId, url, now);
            else if (remoteAsset.Classification != "PRODUCT_MEDIA_URL")
                return ServiceResult<int>.Fail("PRODUCT_MEDIA_URL_CONFLICT", "Bu URL farklı bir dosya sınıfında kayıtlı.", 409);
            else { remoteAsset.Status = "ACTIVE"; remoteAsset.ArchivedAt = null; }
            desiredAssets.Add(remoteAsset);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var scopedMedia = await db.ProductMedia
            .Where(media => media.TenantId == tenantId && media.ProductId == productId && media.VariantId == scopeVariantId)
            .OrderBy(media => media.SortOrder)
            .ToListAsync(cancellationToken);
        var desiredOrder = desiredAssets
            .Select((asset, index) => new
            {
                AssetId = asset.Id,
                SortOrder = references[index].SortOrder,
                MediaRole = scopeVariantId is null
                    ? references[index].SortOrder == 0 ? "ORDERED_PRIMARY" : "ORDERED_GALLERY"
                    : references[index].SortOrder == 0 ? "PRIMARY" : "GALLERY"
            })
            .OrderBy(item => item.SortOrder)
            .ToArray();
        var activeScopedMedia = scopedMedia.Where(media => media.Status == "ACTIVE").OrderBy(media => media.SortOrder).ToArray();
        var safeAltText = ProductMediaRules.SafeAltText(altText);
        if (activeScopedMedia.Length == desiredOrder.Length && activeScopedMedia.Select((media, index) =>
                media.SortOrder == desiredOrder[index].SortOrder
                && media.FileAssetId == desiredOrder[index].AssetId
                && media.MediaRole == desiredOrder[index].MediaRole
                && media.AltText == safeAltText).All(isSame => isSame))
        {
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<int>.Ok(activeScopedMedia.Length);
        }
        var occupiedSortOrders = scopedMedia.Select(media => media.SortOrder).ToHashSet();
        var temporarySortOrders = new HashSet<int>();
        var nextTemporarySortOrder = -1;
        int TemporarySortOrder()
        {
            while (occupiedSortOrders.Contains(nextTemporarySortOrder) || !temporarySortOrders.Add(nextTemporarySortOrder))
            {
                if (nextTemporarySortOrder == int.MinValue) throw new InvalidOperationException("Geçici görsel sıralama alanı bulunamadı.");
                nextTemporarySortOrder--;
            }
            var value = nextTemporarySortOrder;
            if (nextTemporarySortOrder != int.MinValue) nextTemporarySortOrder--;
            return value;
        }

        foreach (var media in scopedMedia)
        {
            var temporarySortOrder = TemporarySortOrder();
            var updatedCount = await db.ProductMedia
                .Where(item => item.TenantId == tenantId && item.Id == media.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.SortOrder, temporarySortOrder), cancellationToken);
            if (updatedCount != 1) return ServiceResult<int>.Fail("PRODUCT_MEDIA_CHANGED", "Görsel sırası eşzamanlı olarak değişti. Sayfayı yenileyip tekrar deneyin.", 409);
            media.SortOrder = temporarySortOrder;
            var sortOrderEntry = db.Entry(media).Property(item => item.SortOrder);
            sortOrderEntry.OriginalValue = temporarySortOrder;
            sortOrderEntry.IsModified = false;
        }

        var availableMedia = scopedMedia.ToList();
        var desiredMedia = new List<ProductMedia>(references.Count);
        foreach (var (asset, index) in desiredAssets.Select((asset, index) => (asset, index)))
        {
            var media = availableMedia.FirstOrDefault(candidate => candidate.FileAssetId == asset.Id) ?? availableMedia.FirstOrDefault();
            if (media is not null) availableMedia.Remove(media);
            else
            {
                media = new ProductMedia
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    ProductId = productId,
                    VariantId = scopeVariantId,
                    FileAssetId = asset.Id,
                    MediaRole = "GALLERY",
                    SortOrder = TemporarySortOrder(),
                    Status = "ACTIVE"
                };
                db.ProductMedia.Add(media);
            }
            media.FileAssetId = asset.Id;
            media.MediaRole = scopeVariantId is null
                ? references[index].SortOrder == 0 ? "ORDERED_PRIMARY" : "ORDERED_GALLERY"
                : ProductMediaRules.MediaRole(references[index].SortOrder == 0 ? "PRIMARY" : "GALLERY");
            media.SortOrder = references[index].SortOrder;
            db.Entry(media).Property(item => item.SortOrder).IsModified = true;
            media.AltText = safeAltText;
            media.Status = "ACTIVE";
            desiredMedia.Add(media);
        }
        foreach (var media in availableMedia) media.Status = "ARCHIVED";
        await CatalogLocalEdits.MarkMediaEditedAsync(db, tenantId, [product], now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ServiceResult<int>.Ok(desiredMedia.Count);
    }

    // The stored pictures the save may name: assets with an active picture row of this tenant, and size charts generated for
    // this card that have no picture row yet.
    private async Task<HashSet<Guid>> ActiveMediaAssetIdsAsync(Guid tenantId, Guid productId, HashSet<Guid> storedAssetIds, CancellationToken cancellationToken)
    {
        var activeTenantMediaAssetIds = storedAssetIds.Count == 0
            ? new HashSet<Guid>()
            : (await db.ProductMedia.AsNoTracking()
                .Where(media => media.TenantId == tenantId && storedAssetIds.Contains(media.FileAssetId) && media.Status == "ACTIVE")
                .Select(media => media.FileAssetId)
                .Distinct()
                .ToListAsync(cancellationToken)).ToHashSet();
        // A size chart generated for this card ("Kullan") has no picture row yet; its save attaches it. Any of the card's
        // tries counts, not only the newest: Kullan, then Yeniden Oluştur without using it, then Kaydet (O8).
        activeTenantMediaAssetIds.UnionWith(await SizeCharts.SizeChartService.GeneratedForProductAsync(db, tenantId, productId, storedAssetIds, cancellationToken));
        return activeTenantMediaAssetIds;
    }

    // A new file asset row for an external picture URL the scope did not hold yet.
    private FileAsset AddRemoteUrlAsset(Guid tenantId, string url, DateTimeOffset now)
    {
        var uri = new Uri(url, UriKind.Absolute);
        var fileName = Path.GetFileName(uri.AbsolutePath);
        var remoteAsset = new FileAsset
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Classification = "PRODUCT_MEDIA_URL",
            RelativePath = url,
            OriginalNameSafe = string.IsNullOrWhiteSpace(fileName) ? null : fileName[..Math.Min(fileName.Length, 256)],
            MimeType = "image/remote",
            SizeBytes = 0,
            Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))),
            Status = "ACTIVE",
            CreatedAt = now
        };
        db.FileAssets.Add(remoteAsset);
        return remoteAsset;
    }
}
