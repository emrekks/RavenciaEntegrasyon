using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a product read saw a new store hold and ask for the variants linked there, kept on the store's own offers for its first send
// (FirstSendService). The stock card keeps one number for all stores and a mapping noted neither, so the first send could not say what it
// changes, nor see that it would empty the store or move a price far off (reviews of 31 Dec 2026).
internal static class FirstSendObservations
{
    // Only before the first send, also while its owner keeps it off (it starts from these notes when they open it again): nothing is written for
    // a store that sends already.
    public static bool Wanted(PlatformConnection connection) => connection.FirstSendState is FirstSendStates.Off || Waits(connection);

    private static bool Waits(PlatformConnection connection) => connection.FirstSendState is FirstSendStates.Orders or FirstSendStates.Products or FirstSendStates.Scheduled;

    // Kept as known without a code: read there, never confirmed, so the first send still carries every line (OfferWriteStateMachine.NeedsSend).
    // exact: the row a mapping linked each variant by, where the codes alone do not tell a product's variants apart (PTT AVM).
    public static async Task RecordAsync(AppDbContext db, PlatformConnection connection, IReadOnlyList<RemoteCatalogProduct> page, IReadOnlyDictionary<Guid, RemoteCatalogVariant> exact, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (connection.TenantId, connection.Id);
        if (VariantLinkBookkeeping.LinksNamedOn(db, tenantId, connectionId, page) is not { } named) return;
        var variants = page.SelectMany(product => product.Variants).ToList();
        var seen = new Dictionary<Guid, IReadOnlyList<RemoteCatalogVariant>>();
        foreach (var link in await named.AsNoTracking().Select(link => new { link.VariantId, link.ExternalId, link.ExternalBarcode, link.ExternalSku }).ToListAsync(cancellationToken))
            seen[link.VariantId] = ListingSaleStateReads.Matching(link.ExternalId, link.ExternalBarcode, link.ExternalSku, variants);
        foreach (var (variantId, row) in exact) seen[variantId] = [row];
        if (seen.Count == 0) return;

        var linked = seen.Keys.ToArray();
        // N11, Pazarama and PTT AVM: the mapping opens the offers itself, with the price it read (SeedChannelOfferAsync).
        var opensOwn = PlatformProfile.Of(connection.PlatformCode).FlatCatalog;
        if (!opensOwn && Waits(connection))
        {
            await PanelPriceOffers.OpenAsync(db, tenantId, connectionId, connection.PlatformCode, null, now, cancellationToken, linked, audited: false);
            await db.SaveChangesAsync(cancellationToken);
        }
        foreach (var offer in await db.ChannelOffers.Where(offer => offer.TenantId == tenantId && offer.ConnectionId == connectionId && linked.Contains(offer.VariantId) && offer.LastSentCode == null).ToListAsync(cancellationToken))
        {
            // An offer without a price mark is one whose product is still being created there (CreatedOfferPrices).
            if (!opensOwn && offer.LastPriceHash is null) continue;
            var rows = seen[offer.VariantId];
            var before = (offer.LastSentQuantity, offer.LastSentSalePrice, offer.LastSentListPrice);
            if (One(rows, row => row.StockQuantity) is { } stock) offer.LastSentQuantity = decimal.Round(Math.Max(0m, stock), 4, MidpointRounding.ToEven);
            if ((offer.LastPriceHash ?? (object?)offer.LastSentSalePrice) is not null && One(rows, row => row.SalePrice ?? row.ListPrice) is > 0 and { } asked && rows.All(row => CatalogImportService.NormalizeCurrency(row.Currency) == offer.Currency))
            {
                offer.LastSentSalePrice = decimal.Round(asked, 4, MidpointRounding.ToEven);
                offer.LastSentListPrice = decimal.Round(Math.Max(asked, rows[0].ListPrice ?? asked), 4, MidpointRounding.ToEven);
            }
            if (before != (offer.LastSentQuantity, offer.LastSentSalePrice, offer.LastSentListPrice)) offer.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    // Rows that disagree say nothing.
    private static decimal? One(IReadOnlyList<RemoteCatalogVariant> rows, Func<RemoteCatalogVariant, decimal?> value) => rows.Select(value).Distinct().ToList() is [var only] ? only : null;
}
