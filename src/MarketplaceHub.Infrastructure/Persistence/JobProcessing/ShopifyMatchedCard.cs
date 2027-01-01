using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A Shopify card matched to a product the panel did not open (by an import, or by variant ids typed by hand): Güncelle looks for the
// panel's own handle and finds none. Nothing was deleted there, so the match stays (owner, 1 Jan 2027).
internal static class ShopifyMatchedCard
{
    internal const string KeptMessage = "Shopify'da bu kart için panelden açılmış bir ürün yok; kart Shopify'daki başka bir ürüne eşleşmiş ya da ürün silinmiş olabilir. "
        + "Eşleşme korundu, ürün bilgisi gönderilmedi. Ürünün bilgilerini Shopify yönetim panelinden değiştirin.";

    internal const string DeletedMessage = "Shopify'da bu kartın ürünü yok (Shopify'dan silinmiş); paneldeki Shopify bağları kaldırıldı. Ürünü Platformlarda Yayınla ile yeniden gönderebilirsiniz.";

    // A send of this card succeeded and no later one was answered "not found" (ResetMissingPublication marks that job): a missing handle
    // means the product was deleted, whatever a send that failed left on the card's rows. A variant id typed since says the card is sold as
    // another product now. A colour that only went with a sibling's send counts as matched: kept links that lead nowhere are found by the
    // night's check, dropped ones typed by hand are lost.
    internal static async Task<bool> OpenedHereBeforeAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid productId, CancellationToken cancellationToken)
    {
        if (await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                   join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, link.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                   where link.TenantId == tenantId && link.ConnectionId == connectionId && variant.ProductId == productId && link.HealthStatus == MarketplaceVariantLinkHealth.Unverified
                   select link.Id).AnyAsync(cancellationToken)) return false;
        var card = $"product-create:{connectionId:N}:{productId:N}:";
        var sends = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey.StartsWith(card))
            .Select(x => new { x.CreatedAt, Missing = x.JobDedupKey.Contains(PublicationJobSupersession.NotFoundKeyMark), Taken = x.Status == JobStatus.Succeeded || x.LastErrorCode == ShopifyHttpClient.MediaIncompleteCode })
            .ToListAsync(cancellationToken);
        var missing = sends.Where(x => x.Missing).Select(x => (DateTimeOffset?)x.CreatedAt).Max();
        return sends.Any(x => x.Taken && !x.Missing && (missing is null || x.CreatedAt > missing));
    }

    // The rows the refused send wrote go again: with them the card counts as sent by the panel and not on sale, and the price and stock
    // its links carry would stop (StandardPriceInventoryBuild). An imported profile's rows do not stop them and stay. The caller saves.
    internal static async Task<JobExecutionResult> KeepAsync(AppDbContext db, ChannelListingProfile profile, string errorCode, CancellationToken cancellationToken)
    {
        if (profile.Source != ChannelListingProfileSource.MarketplaceImport)
            db.ChannelListingVariants.RemoveRange(await db.ChannelListingVariants
                .Where(x => x.TenantId == profile.TenantId && x.ProfileId == profile.Id && x.ActualStatus != "LIVE").ToListAsync(cancellationToken));
        return JobExecutionResult.Blocked(errorCode, KeptMessage);
    }

    internal static Task<Dictionary<Guid, MarketplaceListingState>> StatesAsync(AppDbContext db, ChannelListingProfile profile, IReadOnlyCollection<ChannelListingVariant> listings, CancellationToken cancellationToken)
    {
        var variantIds = listings.Select(x => x.VariantId).ToArray();
        return db.MarketplaceListingStates.Where(x => x.TenantId == profile.TenantId && x.ConnectionId == profile.ConnectionId && variantIds.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, cancellationToken);
    }
}
