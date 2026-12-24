using System.Text.Json;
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
        + "Gönderilse Shopify'da ikinci bir ürün açılırdı; gönderim yapılmadı. Marka ve model kodunu eskisine döndürün. "
        + "Eski üründe başka renkler varsa onu Shopify'dan silmeyin, o renkler de silinir; yalnız bu ürün varsa silebilirsiniz: "
        + "gece kontrolleri onu bulamayınca ürün Pazaryerinde Bulunamadı olur ve yeniden yayınlanabilir.";

    // A card of the family Shopify still holds (a link not broken) was last written there under another handle, by its own send or by
    // the send of a colour it shared a model with, and no card of the family was ever written under this one. A card that joined a
    // model already on Shopify is not stopped: its product is there.
    internal static async Task<bool> IsMovedAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> memberIds, string handle, CancellationToken cancellationToken)
    {
        var linked = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                            join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, link.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                            where link.TenantId == tenantId && link.ConnectionId == connectionId && memberIds.Contains(variant.ProductId) && variant.Status != ProductStatus.Archived
                                && (link.HealthStatus == null || link.HealthStatus != MarketplaceVariantLinkHealth.NotFound && link.HealthStatus != MarketplaceVariantLinkHealth.Rejected)
                            select new { variant.ProductId, variant.Sku }).Distinct().ToListAsync(cancellationToken);
        if (linked.Count == 0) return false;
        var prefix = $"product-create:{connectionId:N}:";
        var keys = memberIds.Select(id => id.ToString("N")).ToList();
        // The sends Shopify took: the product was written, with or without every picture.
        var taken = db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductCreate
                && x.JobDedupKey.StartsWith(prefix) && (x.Status == JobStatus.Succeeded || x.LastErrorCode == ShopifyHttpClient.MediaIncompleteCode));
        var written = await taken.Where(x => keys.Contains(x.JobDedupKey.Substring(prefix.Length, 32)))
            .Select(x => new { ProductKey = x.JobDedupKey.Substring(prefix.Length, 32), Here = x.PayloadJson.Contains(handle) })
            .ToListAsync(cancellationToken);
        if (written.Any(send => send.Here)) return false;
        if (linked.Any(variant => written.Any(send => send.ProductKey == variant.ProductId.ToString("N")))) return true;
        // No send of its own: a family goes to Shopify in one send, which records a job for the card it was started from alone. The
        // request names every variant by its stock code.
        var codes = linked.Select(variant => StockCodeInPayload(variant.Sku)).Distinct().ToArray();
        var carried = await taken.Where(x => codes.Any(code => x.PayloadJson.Contains(code))).Select(x => x.PayloadJson.Contains(handle)).ToListAsync(cancellationToken);
        return carried.Count > 0 && !carried.Contains(true);
    }

    // The stock code as a job's payload holds it: the request is a JSON text inside the job's own JSON.
    private static string StockCodeInPayload(string sku) =>
        JsonSerializer.Serialize($"\"sku\":{JsonSerializer.Serialize(sku.Trim())}")[1..^1];
}
