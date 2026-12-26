using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The products of a model-code family (ProductFamilyKeyPolicy): the database narrows the caller's variants to
// the same brand, the model-code key is compared in memory. With the card's model (familyId, Model Kaydı Faz 2) the
// family is the model's linked cards plus the rule's cards linked to no model, less a card linked to another model
// (ProductModelLinks.FamilyAwareAsync); a card without a model keeps the rule alone.
public static class ProductFamilyScope
{
    public static async Task<List<Guid>> ProductIdsAsync(AppDbContext db, Guid tenantId, Guid? brandId, string? modelCode, IQueryable<ProductVariant> variants, CancellationToken cancellationToken,
        Guid? familyId = null, PublicationSharedReads? shared = null)
    {
        var ruleIds = await RuleProductIdsAsync(db, tenantId, brandId, modelCode, variants, shared, cancellationToken);
        return familyId is null ? ruleIds : await ProductModelLinks.FamilyAwareAsync(db, tenantId, familyId, ruleIds, db.Products.AsNoTracking(), cancellationToken, shared);
    }

    // A card's family, itself included: by its brand, its model code (its first coded variant's) and its model.
    internal static async Task<List<Guid>> CardFamilyIdsAsync(AppDbContext db, Guid tenantId, Guid productId, CancellationToken cancellationToken)
    {
        var card = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && x.Id == productId).Select(x => new { x.BrandId, x.FamilyId }).SingleOrDefaultAsync(cancellationToken);
        var brandId = card?.BrandId;
        var modelCode = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ModelCode != null)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
            .Select(x => x.ModelCode)
            .FirstOrDefaultAsync(cancellationToken);
        var ids = await ProductIdsAsync(db, tenantId, brandId, modelCode, db.ProductVariants.AsNoTracking(), cancellationToken, card?.FamilyId);
        if (!ids.Contains(productId)) ids.Add(productId);
        return ids;
    }

    private static async Task<List<Guid>> RuleProductIdsAsync(AppDbContext db, Guid tenantId, Guid? brandId, string? modelCode, IQueryable<ProductVariant> variants, PublicationSharedReads? shared, CancellationToken cancellationToken)
    {
        if (ProductFamilyKeyPolicy.ModelCodeKey(modelCode) is not { } key) return [];
        // KATALOG-8: only the brand's cards that may hold the key are read (ModelCodeOwnership.ProductIdsWithKeys), not
        // every coded variant of the brand; the key is still compared in memory.
        var candidates = ModelCodeOwnership.ProductIdsWithKeys(db, tenantId, [key]);
        var rows = await variants
            .Where(variant => variant.TenantId == tenantId
                && variant.ModelCode != null
                && candidates.Contains(variant.ProductId)
                && db.Products.Any(product => product.TenantId == tenantId && product.Id == variant.ProductId && product.BrandId == brandId))
            .Select(variant => new { variant.ProductId, variant.ModelCode })
            .Distinct()
            .ToListAsync(shared, cancellationToken);
        return rows
            .Where(row => ProductFamilyKeyPolicy.SameFamily(brandId, row.ModelCode, brandId, modelCode))
            .Select(row => row.ProductId)
            .Distinct()
            .ToList();
    }
}
