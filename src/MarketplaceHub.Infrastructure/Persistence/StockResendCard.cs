using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A card of the stock resend preview (InventoryService.PreviewStockResendAsync) with its brand name. The brand is joined on the tenant as
// well as the id: the product's foreign key to its brand is (TenantId, BrandId), so the answer is the same, and the query carries its own
// tenant condition (ARC-011; live 15-16 Dec 2026 the join by id alone was the shadow's unknown pair Brand@PreviewStockResendAsync).
internal sealed record StockResendCard(Guid Id, string Title, Guid? BrandId, string? BrandName, ProductStatus Status)
{
    public static IQueryable<StockResendCard> Query(AppDbContext db, Guid tenantId, Guid[] cardIds) =>
        from product in db.Products.AsNoTracking()
        join brand in db.Brands.AsNoTracking() on new { product.TenantId, product.BrandId } equals new { brand.TenantId, BrandId = (Guid?)brand.Id } into brands
        from brand in brands.DefaultIfEmpty()
        where product.TenantId == tenantId && cardIds.Contains(product.Id)
        select new StockResendCard(product.Id, product.Title, product.BrandId, brand == null ? null : brand.Name, product.Status);
}
