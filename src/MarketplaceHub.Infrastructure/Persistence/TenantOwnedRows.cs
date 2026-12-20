using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-011: rows a path reaches by an id it already holds (or joins by one), named by its tenant as well. The read then carries its own
// tenant condition (the tenant filter shadow counts it as filtered; the filter, when on, adds nothing) and the answer is the same: the
// row belongs to the tenant the path holds. Each is the one query its path runs, so TenantFilterShadowTests compiles it.
internal static class TenantOwnedRows
{
    // The models the cards name (the products file's apply, ProductTransferService: ApplyRun.CheckModelFieldsAsync and CheckDesiAsync,
    // the inner side of a join): a card's model is its tenant's (the key (TenantId, FamilyId)).
    internal static IQueryable<ProductModel> Models(AppDbContext db, Guid tenantId) => db.ProductModels.AsNoTracking().Where(x => x.TenantId == tenantId);

    // A product link by its id (ProductJobService.ReplacePlaceholderProductLink: the placeholder the approval reconciler read with its tenant).
    internal static IQueryable<MarketplaceProductLink> ProductLink(AppDbContext db, Guid tenantId, Guid linkId) =>
        db.MarketplaceProductLinks.Where(x => x.TenantId == tenantId && x.Id == linkId);
}
