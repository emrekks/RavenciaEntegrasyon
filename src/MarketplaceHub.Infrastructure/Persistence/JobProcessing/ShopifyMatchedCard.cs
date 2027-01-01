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

    // A send of this card succeeded and its product was not found missing since: a missing handle means it was deleted, whatever a later
    // send that failed left on the card's rows. A colour that only went with a sibling's send counts as matched: kept links that lead
    // nowhere are found by the night's check, dropped ones typed by hand are lost.
    internal static Task<bool> OpenedHereBeforeAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid productId, CancellationToken cancellationToken)
    {
        var card = $"product-create:{connectionId:N}:{productId:N}:";
        return db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductCreate
            && (x.Status == JobStatus.Succeeded || x.LastErrorCode == ShopifyHttpClient.MediaIncompleteCode) && x.JobDedupKey.StartsWith(card)
            && !x.JobDedupKey.Contains(PublicationJobSupersession.NotFoundKeyMark), cancellationToken);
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
