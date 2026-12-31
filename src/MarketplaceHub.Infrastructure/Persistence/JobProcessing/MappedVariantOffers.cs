using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// Ürün Eşleme on Trendyol, Hepsiburada and Shopify links variants without an offer, and a variant without an offer sends neither stock nor
// price. The offers used to open only when the automatic writes were switched on after the mapping, or by hand ("Eksik Teklifleri Aç"):
// a store whose writes were on before its first mapping kept every link without one (31 Dec 2026, a new store's Hepsiburada: 739 links,
// no offer), so a sale elsewhere never lowered its stock there. While the writes are on, the links a mapping makes now open theirs.
internal sealed partial class CatalogImportService
{
    // The model's links and their offers together or not at all. An offer opens at the panel price and counts as sent
    // (PanelPriceOffers.OpenAsync), so nothing goes out until the variant's next change. Links the store had stay as they are.
    private async Task SaveMappedModelLinksAsync(Guid tenantId, Guid connectionId, string platform, bool isPttAvm, List<RemoteCatalogProduct> snapshotGroups, CancellationToken cancellationToken)
    {
        // N11, Pazarama and PTT AVM: the mapping itself opens the offers (SeedChannelOfferAsync).
        var opens = run.LinkedNow.Count > 0 && !PlatformProfile.Of(platform).FlatCatalog && await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, connectionId, cancellationToken);
        if (!opens)
        {
            await SaveModelLinksAsync(tenantId, connectionId, platform, isPttAvm, snapshotGroups, onlyAdded: false, cancellationToken);
            return;
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await SaveModelLinksAsync(tenantId, connectionId, platform, isPttAvm, snapshotGroups, onlyAdded: false, cancellationToken);
        await PanelPriceOffers.OpenAsync(db, tenantId, connectionId, platform, null, timeProvider.GetUtcNow(), cancellationToken, run.LinkedNow, audited: false);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
