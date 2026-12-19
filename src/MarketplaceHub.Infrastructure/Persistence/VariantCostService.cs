using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.ProductEditorRules;

namespace MarketplaceHub.Infrastructure.Persistence;

// The panel's own unit cost of one variant (Toplu Düzenleme's Maliyet). Only the panel's cost changes: no channel offer is
// touched and nothing is queued for a marketplace (cost is not a marketplace field). Zero is "not entered" and is stored as
// empty, as the editor and the file import do. A sale already costed keeps the cost it took (OrderLineCostSnapshot); the
// reports read the variant's cost for the lines that hold none. Ürün Hareketleri records the change as the editor's does.
internal sealed class VariantCostService(AppDbContext db, TimeProvider timeProvider) : IVariantCostService
{
    private const decimal MaxCost = 100_000_000m;

    public async Task<ServiceResult<VariantCostView>> UpdateVariantCostAsync(Guid tenantId, Guid userId, Guid variantId, long expectedVersion,
        UpdateVariantCostCommand command, string correlationId, CancellationToken cancellationToken)
    {
        if (command.CostPrice < 0) return CatalogResults.Invalid<VariantCostView>("costPrice", "Maliyet negatif olamaz.");
        if (command.CostPrice > MaxCost) return CatalogResults.Invalid<VariantCostView>("costPrice", "Maliyet çok büyük.");
        if (decimal.Round(command.CostPrice, 2) != command.CostPrice) return CatalogResults.Invalid<VariantCostView>("costPrice", "Maliyet en fazla iki ondalık basamak içerebilir.");
        var variant = await db.ProductVariants.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == variantId, cancellationToken);
        if (variant is null) return CatalogResults.NotFound<VariantCostView>();
        if (variant.Version != expectedVersion) return CatalogResults.Precondition<VariantCostView>(variant.Version);
        var product = await db.Products.SingleAsync(x => x.TenantId == tenantId && x.Id == variant.ProductId, cancellationToken);
        var next = PositiveOrNull(command.CostPrice);
        if (variant.CostPrice == next) return ServiceResult<VariantCostView>.Ok(new(variant.Id, variant.ProductId, variant.CostPrice, variant.Version, product.Version));
        var now = timeProvider.GetUtcNow();
        variant.CostPrice = next; variant.UpdatedAt = now; variant.BumpVersion();
        product.UpdatedAt = now; product.BumpVersion();
        await ProductFieldChangeRecorder.RecordAsync(db, tenantId, ProductChangeSources.PriceEdit, userId, correlationId, now, cancellationToken);
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            var current = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == variantId).Select(x => x.Version).SingleOrDefaultAsync(cancellationToken);
            return CatalogResults.Precondition<VariantCostView>(current);
        }
        return ServiceResult<VariantCostView>.Ok(new(variant.Id, variant.ProductId, variant.CostPrice, variant.Version, product.Version));
    }
}
