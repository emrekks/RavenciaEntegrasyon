using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The panel finds its product on Shopify by the handle it made from the brand and the model code (ShopifyHandle). When one of them
// changes after the publication the handle changes too: an update then found nothing there, took the product for deleted and dropped
// the card's links, and the next publication opened a second product beside the first (L23-2). Such a send stops here instead.
internal static class ShopifyMovedAddress
{
    internal const string RefusalCode = "SHOPIFY_PRODUCT_ADDRESS_CHANGED";

    internal const string Message = "Bu model Shopify'da eski adresiyle duruyor: panel ürünün adresini markadan ve model kodundan üretir, biri yayından sonra değişmiş. "
        + "Gönderilse Shopify'da ikinci bir ürün açılırdı; gönderim yapılmadı. Marka ve model kodunu eskisine döndürün ya da eski ürünü Shopify'dan silin; "
        + "gece kontrolleri onu bulamayınca ürün Pazaryerinde Bulunamadı olur ve yeniden yayınlanabilir.";

    // A card of the family Shopify still holds (a link not broken) was last written there under another handle, and no card of the
    // family was ever written under this one. A card that joined a model already on Shopify is not stopped: its product is there.
    internal static async Task<bool> IsMovedAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> memberIds, string handle, CancellationToken cancellationToken)
    {
        var linked = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                            join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, link.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                            where link.TenantId == tenantId && link.ConnectionId == connectionId && memberIds.Contains(variant.ProductId) && variant.Status != ProductStatus.Archived
                                && (link.HealthStatus == null || link.HealthStatus != MarketplaceVariantLinkHealth.NotFound && link.HealthStatus != MarketplaceVariantLinkHealth.Rejected)
                            select variant.ProductId).Distinct().ToListAsync(cancellationToken);
        if (linked.Count == 0) return false;
        var prefix = $"product-create:{connectionId:N}:";
        var keys = memberIds.Select(id => id.ToString("N")).ToList();
        // The sends Shopify took: the product was written, with or without every picture.
        var written = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductCreate
                && x.JobDedupKey.StartsWith(prefix) && keys.Contains(x.JobDedupKey.Substring(prefix.Length, 32))
                && (x.Status == JobStatus.Succeeded || x.LastErrorCode == ShopifyHttpClient.MediaIncompleteCode))
            .Select(x => new { ProductKey = x.JobDedupKey.Substring(prefix.Length, 32), Here = x.PayloadJson.Contains(handle) })
            .ToListAsync(cancellationToken);
        return written.All(send => !send.Here) && linked.Any(id => written.Any(send => send.ProductKey == id.ToString("N")));
    }
}
