using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Pazaryerinde Şu An" of the Stok ve Fiyatı Yeniden Gönder window (owner, 18 Dec 2026: the table shows what changes on the
// marketplace, not the panel's figure twice). Per variant of one connection, the stock and the sale price the marketplace is
// last KNOWN to hold, the newest of:
// - a send the marketplace confirmed (the offer write model's lane in CONFIRMED, or OBSERVED: a read confirmed it), with its time;
// - the nightly reconciliation's read (offer_write_states.Observed*, OfferWriteModel.RecordObservedAsync);
// - the owner's Pazaryeri Karşılaştırması (a completed manual run's compared row; those keep their "same" rows too).
// A read counts from when it began: a value it saw is at least that old, so a send the marketplace confirmed while the read
// was still running (minutes for a whole list) is the newer one, not the value the read saw before it.
// The panel's own send marks (ChannelOffer.LastSent*) are never used: the baseline of 30 Nov 2026 marked offers as sent
// without a request, and a LEGACY lane is seeded from them. Nothing found is unknown (null), never 0. Read only.
internal static class StockResendKnownValues
{
    internal sealed record Known(decimal Value, DateTimeOffset At, string Source);

    internal sealed record Values(Known? Stock, Known? Price);

    // The values of one connection, put on the window's rows.
    internal sealed class Map(Dictionary<Guid, Values> values)
    {
        public IReadOnlyDictionary<Guid, Values> Values => values;

        public StockResendVariantRow Apply(StockResendVariantRow row) => !values.TryGetValue(row.VariantId, out var known) ? row : row with
        {
            MarketQuantity = known.Stock?.Value,
            MarketQuantityAt = known.Stock?.At,
            MarketQuantitySource = known.Stock?.Source,
            MarketSalePrice = known.Price?.Value,
            MarketPriceAt = known.Price?.At,
            MarketPriceSource = known.Price?.Source
        };
    }

    private static readonly JsonSerializerOptions CellJson = new(JsonSerializerDefaults.Web);

    public static async Task<Map> ReadAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken)
    {
        var ids = variantIds.Distinct().ToArray();
        var stock = new Dictionary<Guid, Known>();
        var price = new Dictionary<Guid, Known>();
        if (ids.Length == 0) return new([]);
        static void Offer(Dictionary<Guid, Known> into, Guid variantId, decimal? value, DateTimeOffset? at, string source)
        {
            if (value is not { } known || at is not { } when) return;
            if (!into.TryGetValue(variantId, out var current) || when > current.At) into[variantId] = new(known, when, source);
        }
        var states = await db.OfferWriteStates.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.VariantId))
            .Select(x => new
            {
                x.VariantId,
                x.StockConfirmed,
                x.StockConfirmedState,
                x.StockConfirmedAt,
                x.PriceConfirmedSale,
                x.PriceConfirmedState,
                x.PriceConfirmedAt,
                x.ObservedStock,
                x.ObservedSale,
                x.ObservedAt,
                x.ObservedRunId
            })
            .ToListAsync(cancellationToken);
        var readBegan = await ReadBeganAsync(db, tenantId, states.Select(x => x.ObservedRunId), cancellationToken);
        foreach (var state in states)
        {
            // CONFIRMED: the marketplace confirmed a send of the value; OBSERVED: a read saw it. NONE, UNKNOWN, AMBIGUOUS and
            // LEGACY (the panel's own marks) say nothing of what the marketplace holds.
            if (Seen(state.StockConfirmedState) is { } stockSource) Offer(stock, state.VariantId, state.StockConfirmed, state.StockConfirmedAt, stockSource);
            if (Seen(state.PriceConfirmedState) is { } priceSource) Offer(price, state.VariantId, state.PriceConfirmedSale, state.PriceConfirmedAt, priceSource);
            // A read the retention removed keeps the time its values were stored.
            var observedAt = state.ObservedRunId is { } observed && readBegan.TryGetValue(observed, out var began) ? began : state.ObservedAt;
            Offer(stock, state.VariantId, state.ObservedStock, observedAt, StockResendKnownSources.Read);
            Offer(price, state.VariantId, state.ObservedSale, observedAt, StockResendKnownSources.Read);
        }
        var compared = await (from row in db.MarketplaceComparisonRows.AsNoTracking()
                              join run in db.MarketplaceComparisonRuns.AsNoTracking() on new { row.TenantId, Id = row.RunId } equals new { run.TenantId, run.Id }
                              where row.TenantId == tenantId && run.ConnectionId == connectionId && run.Status == MarketplaceComparisonStatuses.Completed
                                  && (run.Purpose == null || run.Purpose == MarketplaceComparisonPurposes.Manual)
                                  && row.VariantId != null && ids.Contains(row.VariantId.Value)
                                  && (row.Outcome == MarketplaceComparisonOutcomes.Same || row.Outcome == MarketplaceComparisonOutcomes.Different)
                              select new { VariantId = row.VariantId!.Value, row.Field, row.MarketplaceValue, row.Cells, At = run.StartedAt ?? run.CreatedAt })
            .ToListAsync(cancellationToken);
        foreach (var row in compared)
        {
            var cells = Cells(row.Cells);
            var stockText = cells.TryGetValue(MarketplaceComparisonFields.Stock, out var stockCell) ? stockCell
                : row.Field == MarketplaceComparisonFields.Stock ? row.MarketplaceValue : null;
            Offer(stock, row.VariantId, Number(stockText), row.At, StockResendKnownSources.Comparison);
            Offer(price, row.VariantId, Number(cells.GetValueOrDefault(MarketplaceComparisonFields.SalePrice)), row.At, StockResendKnownSources.Comparison);
        }
        return new(ids.Where(id => stock.ContainsKey(id) || price.ContainsKey(id))
            .ToDictionary(id => id, id => new Values(stock.GetValueOrDefault(id), price.GetValueOrDefault(id))));
    }

    // When the read of each deep run (offer_write_states.ObservedRunId) began; none for a run the retention removed.
    internal static async Task<Dictionary<Guid, DateTimeOffset>> ReadBeganAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid?> observedRunIds, CancellationToken cancellationToken)
    {
        var runs = observedRunIds.OfType<Guid>().Distinct().ToArray();
        return runs.Length == 0 ? [] : await (from run in db.FullStockReconcileRuns.AsNoTracking()
                                              join read in db.MarketplaceComparisonRuns.AsNoTracking() on new { run.TenantId, Id = run.ReadComparisonRunId } equals new { read.TenantId, Id = (Guid?)read.Id }
                                              where run.TenantId == tenantId && runs.Contains(run.Id)
                                              select new { run.Id, At = read.StartedAt ?? read.CreatedAt }).ToDictionaryAsync(x => x.Id, x => x.At, cancellationToken);
    }

    private static string? Seen(string state) => state switch
    {
        OfferConfirmedStates.Confirmed => StockResendKnownSources.Send,
        OfferConfirmedStates.Observed => StockResendKnownSources.Read,
        _ => null
    };

    // A compared row's cells: the marketplace side of each field the read could read (SAME or DIFFERENT).
    private static Dictionary<string, string?> Cells(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<MarketplaceComparisonCell>>(json, CellJson) ?? [])
                .Where(cell => cell.Outcome is MarketplaceComparisonOutcomes.Same or MarketplaceComparisonOutcomes.Different)
                .GroupBy(cell => cell.Field)
                .ToDictionary(group => group.Key, group => group.First().Marketplace);
        }
        catch (JsonException) { return []; }
    }

    private static decimal? Number(string? text) => decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
}
