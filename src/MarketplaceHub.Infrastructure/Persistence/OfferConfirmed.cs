using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// Offer write model F4 (owner, 20 Dec 2026: the model is the one record of what the marketplace confirmed): an offer's confirmed
// values as its model row (inventory.offer_write_states) holds them, each lane at the code it was confirmed at, with the time the
// confirmation was recorded and whether a send is on its way. channel_offers.LastSent* (still written by the pipeline: the model's
// source through the mirror) are read only for an offer without a model row, or when the rows could not be read.
// - SaleAt/ListAt/QuantityAt: the value confirmed at this code (null: not known), FullStockReconcileRuns.ConfirmedPrice's rule.
// - At: the latest confirmation of either lane (the model's own time: the poll that applied the send, some seconds after LastSentAt,
//   which was the request's submit time).
internal sealed record OfferConfirmed(string? StockCode, decimal? Quantity, string? PriceCode, decimal? SalePrice, decimal? ListPrice, DateTimeOffset? At, bool InFlight)
{
    public static OfferConfirmed Legacy(string? code, decimal? quantity, decimal? sale, decimal? list, DateTimeOffset? at) => new(code, quantity, code, sale, list, at, false);

    public static OfferConfirmed Model(OfferWriteState row) => new(row.StockConfirmedCode, row.StockConfirmed, row.PriceConfirmedCode, row.PriceConfirmedSale,
        row.PriceConfirmedList, Latest(row.StockConfirmedAt, row.PriceConfirmedAt), row.StockInFlightJobId is not null || row.PriceInFlightJobId is not null);

    // The model row when there is one, else the offer's LastSent*.
    public static OfferConfirmed Of(OfferWriteState? row, ChannelOffer offer) =>
        row is not null ? Model(row) : Legacy(offer.LastSentCode, offer.LastSentQuantity, offer.LastSentSalePrice, offer.LastSentListPrice, offer.LastSentAt);

    public decimal? QuantityAt(string code) => Same(StockCode, code) ? Quantity : null;
    public decimal? SaleAt(string code) => Same(PriceCode, code) ? SalePrice : null;
    public decimal? ListAt(string code) => Same(PriceCode, code) ? ListPrice : null;

    // The price the panel knows the marketplace holds at this code, for the price guard of the scheduled sends: the model's, else the
    // offer's LastSent*. A price known without a code (read from the marketplace) counts: a changed address clears both.
    public static (decimal? Sale, decimal? List) KnownPriceAt(OfferWriteState? row, string? lastSentCode, decimal? lastSentSale, decimal? lastSentList, string code)
    {
        if (row?.PriceConfirmedSale is { } sale && (row.PriceConfirmedCode is null || Same(row.PriceConfirmedCode, code))) return (sale, row.PriceConfirmedList);
        return lastSentCode is null || Same(lastSentCode, code) ? (lastSentSale, lastSentList) : (null, null);
    }

    private static bool Same(string? confirmedCode, string code) => confirmedCode is not null && string.Equals(confirmedCode, code, StringComparison.Ordinal);

    private static DateTimeOffset? Latest(DateTimeOffset? first, DateTimeOffset? second) =>
        first is { } a && second is { } b ? (a > b ? a : b) : first ?? second;
}

internal static class OfferConfirmedReader
{
    // The model rows of the given offers, read like the shadow reads them (its own connection and short timeout, never the caller's
    // transaction); empty when the mirror is off (the rows are not kept current then) or the read fails or runs out of time, so every
    // offer falls back to LastSent*. Counted and logged by the shadow (ConfirmedReadFailures).
    public static async Task<IReadOnlyDictionary<Guid, OfferWriteState>> RowsAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid> offerIds, CancellationToken cancellationToken,
        [System.Runtime.CompilerServices.CallerMemberName] string reader = "") =>
        await KnownRowsAsync(db, tenantId, offerIds, cancellationToken, reader) ?? new Dictionary<Guid, OfferWriteState>();

    // The same read for a caller that may not take LastSent* in place of rows it could not read: null when the read failed or ran out of time.
    public static async Task<IReadOnlyDictionary<Guid, OfferWriteState>?> KnownRowsAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid> offerIds, CancellationToken cancellationToken,
        [System.Runtime.CompilerServices.CallerMemberName] string reader = "")
    {
        var shadow = OfferWriteModel.Of(db);
        var ids = offerIds.Distinct().ToArray();
        if (!shadow.MirrorEnabled || ids.Length == 0) return new Dictionary<Guid, OfferWriteState>();
        return await shadow.ReadDecisionRowsAsync(db, tenantId, ids, cancellationToken, reader: reader);
    }
}
