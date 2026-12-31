using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Ürün Eşleme on Trendyol, Hepsiburada and Shopify links variants without an offer, and a variant without an offer sends neither stock nor
// price. The offers used to open only when the automatic writes were switched on after the mapping, or by hand ("Eksik Teklifleri Aç"):
// a store whose writes were on before its first mapping kept every link without one (31 Dec 2026, a new store's Hepsiburada: 739 links,
// no offer), so a sale elsewhere never lowered its stock there. While the writes are on, the links a mapping makes now open theirs.
internal static class MappedVariantOffers
{
    // A model's links and their offers together or not at all. An offer opens at the panel price and counts as sent
    // (PanelPriceOffers.OpenAsync), so nothing goes out until the variant's next change. Links the store had stay as they are.
    public static async Task SaveAsync(AppDbContext db, Guid tenantId, Guid connectionId, string platform, IReadOnlyCollection<Guid> linkedNow, Func<Task> saveLinks,
        TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        // N11, Pazarama and PTT AVM: the mapping itself opens the offers (SeedChannelOfferAsync).
        if (linkedNow.Count == 0 || PlatformProfile.Of(platform).FlatCatalog)
        {
            await saveLinks();
            return;
        }
        if (!await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, connectionId, cancellationToken))
        {
            await saveLinks();
            // Writes switched on while the links were being saved opened the offers of the links they saw, not of these: asked again. A switch
            // that commits only after this answer still misses them; "Eksik Teklifleri Aç" counts and opens those.
            if (await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, connectionId, cancellationToken)) await OpenAsync();
            return;
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await saveLinks();
        await OpenAsync();
        await transaction.CommitAsync(cancellationToken);

        async Task OpenAsync()
        {
            await PanelPriceOffers.OpenAsync(db, tenantId, connectionId, platform, null, timeProvider.GetUtcNow(), cancellationToken, linkedNow, audited: false);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    // Another save met this model's and wrote first: a deadlock, or an offer opened meanwhile ("Eksik Teklifleri Aç" beside a mapping). The
    // model is read again, and what the other wrote is then read as there.
    public static bool MeetsAnotherSave(Exception exception) =>
        SerializableWriteRetry.IsLockConflict(exception) || exception is DbUpdateException update && PanelPriceOffers.IsOfferUniqueViolation(update);
}
