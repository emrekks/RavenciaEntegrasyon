using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.SizeCharts;

// A card's size chart is always its last picture: in the strip, in every variant's list and in what goes to the
// marketplaces, whatever order the rows were saved in (an upload after it, a drag that put it first).
public static class SizeChartPlacement
{
    // The urls with the chart moved to the end (compared as the same picture, CatalogImageIdentity.Key).
    public static IReadOnlyList<string> Last(IReadOnlyList<string> urls, string? chartUrl)
    {
        if (string.IsNullOrWhiteSpace(chartUrl) || urls.Count == 0) return urls;
        var key = CatalogImageIdentity.Key(chartUrl);
        var chart = urls.Where(url => string.Equals(CatalogImageIdentity.Key(url), key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (chart.Count == 0) return urls;
        return urls.Where(url => !string.Equals(CatalogImageIdentity.Key(url), key, StringComparison.OrdinalIgnoreCase)).Concat(chart.Take(1)).ToList();
    }

    // A model family's strip: every card's chart moved to the end (each card has its own), the other pictures in order.
    public static IReadOnlyList<string> LastAll(IReadOnlyList<string> urls, IEnumerable<string?> chartUrls) =>
        TakeKeepingCharts(urls, int.MaxValue, chartUrls.OfType<string>().ToList());

    // A variant's publication pictures with the chart last, and the chart added when the variant's own pictures lack
    // it (it belongs to every variant of the card). The chart is taken from the card's rows (chartRows).
    public static List<T> Last<T>(List<T> pictures, IEnumerable<T> chartRows, Func<T, bool> isChart)
    {
        var chart = pictures.FirstOrDefault(isChart) ?? chartRows.FirstOrDefault(isChart);
        if (chart is null) return pictures;
        var result = pictures.Where(item => !isChart(item)).ToList();
        result.Add(chart);
        return result;
    }

    // A marketplace takes at most `limit` pictures: when the list is longer, the size chart (its last) still goes, as
    // the last one sent, in place of the picture before it.
    public static IReadOnlyList<string> TakeKeepingLast(IReadOnlyList<string> urls, int limit, bool lastIsSizeChart) =>
        urls.Count <= limit ? urls
        : lastIsSizeChart && limit > 0 ? urls.Take(limit - 1).Append(urls[^1]).ToArray()
        : urls.Take(limit).ToArray();

    // Ş2: the chart is told by its url (CatalogImageIdentity.Key), not by the media rows: the url list is what gets
    // trimmed, after blank urls were dropped and duplicates merged, so only its own last element can be the chart.
    public static IReadOnlyList<string> TakeKeepingChart(IReadOnlyList<string> urls, int limit, string? chartUrl)
    {
        var ordered = Last(urls, chartUrl);
        return TakeKeepingLast(ordered, limit, EndsWith(ordered, chartUrl));
    }

    // O6: a model family's pictures with every card's chart moved to the end once (each card has its own), the
    // charts kept when the list is longer than `limit`.
    public static IReadOnlyList<string> TakeKeepingCharts(IReadOnlyList<string> urls, int limit, IReadOnlyCollection<string> chartUrls)
    {
        var chartKeys = chartUrls.Where(url => !string.IsNullOrWhiteSpace(url)).Select(CatalogImageIdentity.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (chartKeys.Count == 0) return urls.Take(limit).ToList();
        var charts = urls.Where(url => chartKeys.Contains(CatalogImageIdentity.Key(url)))
            .DistinctBy(CatalogImageIdentity.Key, StringComparer.OrdinalIgnoreCase).Take(limit).ToList();
        var others = urls.Where(url => !chartKeys.Contains(CatalogImageIdentity.Key(url))).Take(limit - charts.Count);
        return others.Concat(charts).ToList();
    }

    private static bool EndsWith(IReadOnlyList<string> urls, string? chartUrl) =>
        !string.IsNullOrWhiteSpace(chartUrl) && urls.Count > 0
        && string.Equals(CatalogImageIdentity.Key(urls[^1]), CatalogImageIdentity.Key(chartUrl), StringComparison.OrdinalIgnoreCase);

    // The cards' chart rows whose picture the card still shows: an active picture row of the card holds it, or it is the
    // image generated for the card last (not in the strip until Kaydet). A chart whose picture left the card (removed
    // before the D5 rule reached every delete path) is no chart: it would go to every variant as the last picture.
    private static IQueryable<ProductSizeChart> Shown(AppDbContext db, Guid tenantId) =>
        db.ProductSizeCharts.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.FileAssetId != null
                && (x.LastGeneratedAssetId == x.FileAssetId
                    || db.ProductMedia.Any(media => media.TenantId == tenantId && media.ProductId == x.ProductId && media.FileAssetId == x.FileAssetId && media.Status == "ACTIVE")));

    // The asset of the card's size chart, null when it has none.
    public static Task<Guid?> AssetIdAsync(AppDbContext db, Guid tenantId, Guid productId, CancellationToken cancellationToken) =>
        Shown(db, tenantId)
            .Where(x => x.ProductId == productId)
            .Select(x => x.FileAssetId)
            .FirstOrDefaultAsync(cancellationToken);

    // The model's size chart, the one picture that goes last with every variant of every colour card (owner, 12.11.2026,
    // MZ051BYC: "51bcy beden tablosu seçilmemiş neden?"): the card's own; for a card without one, the chart of its model
    // family (FamilyAssetIdAsync). The editor shows the same chart for every colour row (familySizeChartUrl).
    public static async Task<Guid?> ModelAssetIdAsync(AppDbContext db, Guid tenantId, CatalogCard product, IReadOnlyCollection<CatalogVariant> cardVariants, CancellationToken cancellationToken, PublicationSharedReads? shared = null)
    {
        if (await AssetIdAsync(db, tenantId, product.Id, cancellationToken) is Guid own) return own;
        // KATALOG-13 / KATALOG-14 phase D4: the model's own chart picture (product_model_size_charts), an active product file.
        if (product.FamilyId is Guid modelId && await ModelRowAssetIdAsync(db, tenantId, modelId, cancellationToken, shared) is Guid modelAsset) return modelAsset;
        var modelCode = cardVariants.OrderBy(x => x.SortOrder).ThenBy(x => x.Id).Select(x => x.ModelCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        var familyIds = await ProductFamilyScope.ProductIdsAsync(db, tenantId, product.BrandId, modelCode, db.ProductVariants.AsNoTracking(), cancellationToken, product.FamilyId, shared);
        familyIds.Remove(product.Id);
        return await FamilyAssetIdAsync(db, tenantId, familyIds, cancellationToken);
    }

    // The model row's chart picture while a colour of the model still shows it (Shown's rule: an active picture row of a
    // colour holds it, or it is a colour's last generated chart) and its file is an active product picture; null
    // otherwise, so a chart removed from every colour goes to none (review, 17 Nov 2026).
    public static Task<Guid?> ModelRowAssetIdAsync(AppDbContext db, Guid tenantId, Guid modelId, CancellationToken cancellationToken, PublicationSharedReads? shared = null) =>
        (from chart in db.ProductModelSizeCharts.AsNoTracking()
         join asset in db.FileAssets.AsNoTracking() on chart.FileAssetId equals asset.Id
         where chart.TenantId == tenantId && chart.ModelId == modelId && asset.TenantId == tenantId && asset.Status == "ACTIVE" && asset.ArchivedAt == null
               && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
               && (db.ProductMedia.Any(media => media.TenantId == tenantId && media.FileAssetId == chart.FileAssetId && media.Status == "ACTIVE"
                       && db.Products.Any(card => card.TenantId == tenantId && card.Id == media.ProductId && card.FamilyId == modelId))
                   || db.ProductSizeCharts.Any(own => own.TenantId == tenantId && own.LastGeneratedAssetId == chart.FileAssetId
                       && db.Products.Any(card => card.TenantId == tenantId && card.Id == own.ProductId && card.FamilyId == modelId)))
         select chart.FileAssetId).FirstOrDefaultAsync(shared, cancellationToken);

    // A model family's chart: that of its earliest card (CreatedAt, then id) not archived that has one; null when none has.
    public static async Task<Guid?> FamilyAssetIdAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> familyIds, CancellationToken cancellationToken)
    {
        if (familyIds.Count == 0) return null;
        return await (from chart in Shown(db, tenantId)
                      join card in EffectiveCatalog.Products(db) on chart.ProductId equals card.Id
                      where card.TenantId == tenantId && familyIds.Contains(chart.ProductId) && card.Status != ProductStatus.Archived
                      orderby card.CreatedAt, card.Id
                      select chart.FileAssetId).FirstOrDefaultAsync(cancellationToken);
    }

    // The model's chart picture for a card whose own rows (heldAssetIds) lack it, another colour card holding it; null
    // when the card holds it, there is no chart, or the file is not an active product picture (it then goes nowhere, as a
    // card's archived picture does). Read only for such a card, so a card holding its chart costs no query.
    public static async Task<ChartAsset?> MissingAssetAsync(AppDbContext db, Guid tenantId, Guid? chartAssetId, IEnumerable<Guid> heldAssetIds, CancellationToken cancellationToken)
    {
        if (chartAssetId is not Guid assetId || heldAssetIds.Contains(assetId)) return null;
        return await db.FileAssets.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == assetId && x.Status == "ACTIVE" && x.ArchivedAt == null && (x.Classification == "PRODUCT_MEDIA_URL" || x.Classification == "PRODUCT_MEDIA"))
            .Select(x => new ChartAsset(x.Id, x.Classification, x.RelativePath, x.MimeType))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public sealed record ChartAsset(Guid Id, string Classification, string RelativePath, string MimeType);

    // The size chart assets of several cards (a model family), each card's own.
    public static Task<List<Guid>> AssetIdsAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> productIds, CancellationToken cancellationToken) =>
        Shown(db, tenantId)
            .Where(x => productIds.Contains(x.ProductId))
            .Select(x => x.FileAssetId!.Value)
            .ToListAsync(cancellationToken);
}
