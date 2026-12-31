using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a mapping saw a new store ask and hold for the variants it links, kept for the store's first send (FirstSendService). A mapping
// changes nothing of the panel's, so it left the store's prices and stock unknown: the first send could then neither say what it changes nor
// see that it would empty the store or move a price far off (review of 31 Dec 2026).
internal static class FirstSendObservations
{
    // Only while the first send waits: nothing is written for a store that sends already.
    public static bool Wanted(PlatformConnection connection) => connection.FirstSendState is FirstSendStates.Orders or FirstSendStates.Products or FirstSendStates.Scheduled;

    // The stock goes beside the panel's own, as a product pull notes it, and moves nothing. The price is kept as known without a code: read
    // there, never confirmed, so the first send still carries every line (OfferConfirmed.ConfirmedPriceAt).
    public static async Task RecordAsync(AppDbContext db, PlatformConnection connection, IReadOnlyList<RemoteCatalogProduct> page, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (connection.TenantId, connection.Id);
        var remotes = page.SelectMany(product => product.Variants).DistinctBy(Id, StringComparer.Ordinal).ToDictionary(Id, StringComparer.Ordinal);
        var ids = remotes.Keys.ToArray();
        var links = await db.MarketplaceVariantLinks.AsNoTracking().Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId && ids.Contains(link.ExternalId))
            .Select(link => new { link.VariantId, link.ExternalId }).ToListAsync(cancellationToken);
        if (links.Count == 0) return;
        var seen = links.DistinctBy(link => link.VariantId).ToDictionary(link => link.VariantId, link => remotes[link.ExternalId]);

        foreach (var group in seen.Where(item => item.Value.StockQuantity is not null).GroupBy(item => decimal.Round(Math.Max(0m, item.Value.StockQuantity!.Value), 4, MidpointRounding.ToEven), item => item.Key))
        {
            var variants = group.ToArray();
            await db.InventoryItems.Where(item => item.TenantId == tenantId && item.LocationCode == "MAIN" && variants.Contains(item.VariantId))
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ObservedRemoteQuantity, group.Key).SetProperty(item => item.ObservedRemoteAt, now), cancellationToken);
        }

        // N11, Pazarama and PTT AVM: the mapping opens the offers itself, with the price it read (SeedChannelOfferAsync).
        if (PlatformProfile.Of(connection.PlatformCode).FlatCatalog) return;
        var linked = seen.Keys.ToArray();
        await PanelPriceOffers.OpenAsync(db, tenantId, connectionId, connection.PlatformCode, null, now, cancellationToken, linked, audited: false);
        await db.SaveChangesAsync(cancellationToken);
        // An offer without a price mark is one whose product is still being created there (CreatedOfferPrices).
        foreach (var offer in await db.ChannelOffers.Where(offer => offer.TenantId == tenantId && offer.ConnectionId == connectionId && linked.Contains(offer.VariantId) && offer.LastSentCode == null && offer.LastPriceHash != null)
            .ToListAsync(cancellationToken))
        {
            var remote = seen[offer.VariantId];
            if ((remote.SalePrice ?? remote.ListPrice) is not { } asked || asked <= 0 || CatalogImportService.NormalizeCurrency(remote.Currency) != offer.Currency) continue;
            var sale = decimal.Round(asked, 4, MidpointRounding.ToEven);
            var list = decimal.Round(Math.Max(sale, remote.ListPrice ?? sale), 4, MidpointRounding.ToEven);
            if (offer.LastSentSalePrice == sale && offer.LastSentListPrice == list) continue;
            (offer.LastSentSalePrice, offer.LastSentListPrice) = (sale, list);
            offer.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string Id(RemoteCatalogVariant remote) => CatalogImportService.Short(remote.ExternalVariantId, 256);
}
