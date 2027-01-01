using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed record IncompleteCard(CatalogCard Product, IReadOnlyList<ProductRequiredFields.Gap> Gaps, string? ModelCode);

// The catalog's shared reads (CatalogService): the visible cards, the cards missing a required field and a card's family.
internal static class CatalogQueries
{
    // The stored cards that miss a required field (ProductRequiredFields), with what they miss and their model code (the
    // first variant's), in the given order.
    internal static async Task<List<IncompleteCard>> IncompleteCardsAsync(AppDbContext db, Guid tenantId, IReadOnlyList<Guid> productIds, CancellationToken cancellationToken)
    {
        if (productIds.Count == 0) return [];
        var ids = productIds.Distinct().ToArray();
        // The desi as every reader sees it (its model's, EffectiveCatalog.Variants).
        var rows = (await EffectiveCatalog.Variants(db).Where(x => x.TenantId == tenantId && ids.Contains(x.ProductId))
                .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
                .Select(x => new { x.ProductId, Row = new ProductRequiredFields.Row(x.Sku, x.Barcode, x.ModelCode, x.Desi, x.DefaultListPrice, x.DefaultSalePrice) }).ToListAsync(cancellationToken))
            .GroupBy(x => x.ProductId).ToDictionary(group => group.Key, group => group.Select(x => x.Row).ToList());
        var result = new List<IncompleteCard>();
        // The cards' shared values as every reader sees them (EffectiveCatalog); the caller keeps the tracked cards.
        var effective = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        foreach (var productId in productIds)
        {
            if (effective.GetValueOrDefault(productId) is not { } product) continue;
            var productRows = rows.GetValueOrDefault(product.Id) ?? [];
            var gaps = ProductRequiredFields.Missing(new ProductRequiredFields.Card(product.Title, product.BrandId, product.CategoryId, WarrantyGiven: product.WarrantyMonths is not null, DeliveryDaysGiven: product.DeliveryDays is not null,
                product.DefaultListPrice, product.DefaultSalePrice, productRows, VatGiven: product.VatRate is not null && !string.IsNullOrWhiteSpace(product.VatInclusion)));
            if (gaps.Count > 0) result.Add(new(product, gaps, productRows.Select(row => row.ModelCode?.Trim()).FirstOrDefault(code => !string.IsNullOrEmpty(code))));
        }
        return result;
    }

    // A card of a store whose data is hidden leaves the list, unless another open store sells it: by the card's own link, or by a variant's
    // alone (a card published to Shopify, the second colour of an n11 listing).
    internal static IQueryable<CatalogCard> VisibleProducts(AppDbContext db, Guid tenantId) => EffectiveCatalog.Products(db).Where(product =>
        product.TenantId == tenantId
        && (!db.MarketplaceProductLinks.Any(link => link.TenantId == tenantId && link.ProductId == product.Id)
            || db.MarketplaceProductLinks.Any(link => link.TenantId == tenantId && link.ProductId == product.Id
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == link.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
            || db.ProductVariants.Any(sold => sold.TenantId == tenantId && sold.ProductId == product.Id
                && db.MarketplaceVariantLinks.Any(link => link.TenantId == tenantId && link.VariantId == sold.Id
                    && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == link.ConnectionId
                        && (connection.Status == ConnectionStatus.Active || connection.Status == ConnectionStatus.Verified))))));

    internal static Task<List<Guid>> ProductFamilyProductIdsAsync(AppDbContext db, Guid tenantId, Product product, CancellationToken cancellationToken) =>
        ProductFamilyProductIdsAsync(db, tenantId, product.Id, product.BrandId, product.FamilyId, cancellationToken);

    internal static Task<List<Guid>> ProductFamilyProductIdsAsync(AppDbContext db, Guid tenantId, CatalogCard product, CancellationToken cancellationToken) =>
        ProductFamilyProductIdsAsync(db, tenantId, product.Id, product.BrandId, product.FamilyId, cancellationToken);

    internal static async Task<List<Guid>> ProductFamilyProductIdsAsync(AppDbContext db, Guid tenantId, Guid productId, Guid? brandId, Guid? familyId, CancellationToken cancellationToken)
    {
        var modelCode = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ModelCode != null)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
            .Select(x => x.ModelCode)
            .FirstOrDefaultAsync(cancellationToken);
        var ids = await VisibleFamilyProductIdsAsync(db, tenantId, brandId, modelCode, cancellationToken, familyId);
        if (!ids.Contains(productId)) ids.Add(productId);
        return ids;
    }

    // D9: the visible products of the same brand whose model code has the same key. With the opened card's model
    // (Model Kaydı Faz 1, familyId): the model's linked cards, plus the rule's unlinked ones, less a card of another model.
    internal static async Task<List<Guid>> VisibleFamilyProductIdsAsync(AppDbContext db, Guid tenantId, Guid? brandId, string? modelCode, CancellationToken cancellationToken, Guid? familyId = null)
    {
        var ruleIds = await ProductFamilyScope.ProductIdsAsync(db, tenantId, brandId, modelCode,
            from siblingVariant in db.ProductVariants.AsNoTracking()
            join siblingProduct in VisibleProducts(db, tenantId) on siblingVariant.ProductId equals siblingProduct.Id
            select siblingVariant,
            cancellationToken);
        return await ProductModelLinks.FamilyAwareAsync(db, tenantId, familyId, ruleIds, VisibleProducts(db, tenantId), cancellationToken);
    }
}
