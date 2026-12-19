using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Writes the price/stock send log where the job already knows the outcome, in the job's own save: the submit adds one
// row per line of the request (one read of the offers' confirmed values for the whole request), the poll settles them
// (one read of the job's open rows, or one UPDATE when every line gets the same outcome). No marketplace call of its own.
internal static class PriceStockSendLogRecorder
{
    public static string Trigger(IntegrationJob job, PriceInventoryJobPayload payload) =>
        PriceStockSendTriggers.ForJob(payload.Trigger, payload.Manual, payload.Automatic, string.Equals(job.TriggerType, "user", StringComparison.Ordinal), payload.VariantId is not null);

    // Rows for every line of a request the marketplace was sent; added to the caller's unit of work.
    public static async Task AddAsync(AppDbContext db, Guid tenantId, Guid connectionId, string platformCode, IntegrationJob job, PriceInventoryJobPayload payload,
        string? externalRequestId, DateTimeOffset now, string result, string? errorCode, string? errorMessage, CancellationToken cancellationToken)
    {
        if (payload.Lines.Count == 0) return;
        var offerIds = payload.Lines.Select(line => line.OfferId).Distinct().ToArray();
        var offers = await db.ChannelOffers.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && offerIds.Contains(x.Id))
            .Select(x => new { x.Id, Values = new PriceStockConfirmedValues(x.LastSentCode, x.LastSentQuantity, x.LastSentSalePrice, x.LastSentListPrice) })
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        // Offer write model F3: with the mirror on, an offer's confirmed values come from its model row (each lane at the code
        // it was confirmed at); an offer without a row keeps LastSent*. Read like the shadow reads (its own connection and short
        // timeout, never this job's transaction): a read that fails or runs out of time leaves every offer on LastSent*.
        var shadow = OfferWriteShadow.Current;
        var model = (shadow.MirrorEnabled ? await shadow.ReadDecisionRowsAsync(db, tenantId, offerIds, cancellationToken, reader: "the send log's previous values") : null)
            ?? new Dictionary<Guid, OfferWriteState>();
        // Owner rule of 18 Nov 2026: the previous values are filled whenever they are known. The confirmed values of the
        // same code first (cleared when the writes were switched on, which left every first send empty on live); else the
        // last values the marketplace took for the same code in this log; else unknown (null). The offer's stored price is
        // not a previous value: it is what the line sends (review of 18 Nov: "750 → 750"), and a wrong value is worse than none.
        var earlier = (await db.PriceStockSendLogs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && offerIds.Contains(x.OfferId)
                    && (x.Result == PriceStockSendResults.Applied || x.Result == PriceStockSendResults.Unchanged))
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => new { x.OfferId, x.Barcode, x.NewQuantity, x.NewSalePrice, x.NewListPrice })
                .Take(Math.Max(200, offerIds.Length * 4))
                .ToListAsync(cancellationToken))
            .GroupBy(x => (x.OfferId, x.Barcode))
            .ToDictionary(group => group.Key, group => new PriceStockConfirmedValues(group.Key.Barcode,
                group.Select(x => x.NewQuantity).FirstOrDefault(x => x is not null),
                group.Select(x => x.NewSalePrice).FirstOrDefault(x => x is not null),
                group.Select(x => x.NewListPrice).FirstOrDefault(x => x is not null)));
        PriceStockConfirmedValues? Previous(PriceInventoryPushLine line)
        {
            if (!offers.TryGetValue(line.OfferId, out var offer)) return null;
            var confirmed = model.TryGetValue(line.OfferId, out var row) ? ModelConfirmed(row, line.Barcode)
                : offer.Values.Code is not null && string.Equals(offer.Values.Code, line.Barcode, StringComparison.Ordinal) ? offer.Values
                // A price known without a code (read from the marketplace, or held before a panel price pulled the stored one).
                : offer.Values.Code is null && offer.Values.SalePrice is not null ? offer.Values with { Quantity = null } : null;
            var logged = earlier.GetValueOrDefault((line.OfferId, line.Barcode));
            return new(line.Barcode,
                confirmed?.Quantity ?? logged?.Quantity,
                confirmed?.SalePrice ?? logged?.SalePrice,
                confirmed?.ListPrice ?? logged?.ListPrice);
        }
        var trigger = Trigger(job, payload);
        db.PriceStockSendLogs.AddRange(payload.Lines.Select(line => PriceStockSendLogPolicy.Row(tenantId, connectionId, platformCode, job.Id, line,
            Previous(line), trigger, externalRequestId, now, result, errorCode, errorMessage)));
    }

    // The model's confirmed values for a line's code, read as LastSent* were: a lane confirmed at this code gives its value; a price
    // known without a code (nothing confirmed at any code, a price read from the marketplace) gives the price alone; else nothing.
    internal static PriceStockConfirmedValues? ModelConfirmed(OfferWriteState row, string barcode)
    {
        var quantity = string.Equals(row.StockConfirmedCode, barcode, StringComparison.Ordinal) ? row.StockConfirmed : null;
        var priceHere = string.Equals(row.PriceConfirmedCode, barcode, StringComparison.Ordinal)
            || row.PriceConfirmedCode is null && row.StockConfirmedCode is null && row.PriceConfirmedSale is not null;
        var (sale, list) = priceHere ? (row.PriceConfirmedSale, row.PriceConfirmedList) : ((decimal?)null, (decimal?)null);
        return quantity is null && sale is null && list is null ? null : new(barcode, quantity, sale, list);
    }

    // The open rows of a polled request, tracked, so the poll's own save writes their outcomes with the offers.
    public static async Task<PendingSendLog> PendingAsync(AppDbContext db, Guid tenantId, Guid jobId, string externalRequestId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = PriceStockSendLogPolicy.RequestKey(externalRequestId); var legacy = PriceStockSendLogPolicy.LegacyRequestKey(externalRequestId);
        return new(key is null ? new List<PriceStockSendLog>() : await db.PriceStockSendLogs
            .Where(x => x.TenantId == tenantId && x.JobId == jobId
                && (x.ExternalRequestId == key && x.Result == PriceStockSendResults.Submitted || x.Result == PriceStockSendResults.Unknown
                    && x.ErrorCode == PriceStockSendResults.UnrecordedCode && (x.ExternalRequestId == key || x.ExternalRequestId == legacy)))
            .ToListAsync(cancellationToken), now);
    }

    // One outcome for every open row of a polled request, written at once (the poll ends without saving anything else).
    public static Task<int> SettleAllAsync(AppDbContext db, Guid tenantId, Guid jobId, string? externalRequestId, string result, string? errorCode, string? errorMessage, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = PriceStockSendLogPolicy.RequestKey(externalRequestId); var legacy = PriceStockSendLogPolicy.LegacyRequestKey(externalRequestId);
        if (key is null) return Task.FromResult(0);
        var settled = new PriceStockSendLog { PlatformCode = "", Barcode = "", Currency = "", Trigger = "", Result = PriceStockSendResults.Submitted };
        PriceStockSendLogPolicy.Settle(settled, result, errorCode, errorMessage, now);
        return db.PriceStockSendLogs
            .Where(x => x.TenantId == tenantId && x.JobId == jobId
                && (x.ExternalRequestId == key && x.Result == PriceStockSendResults.Submitted || x.Result == PriceStockSendResults.Unknown
                    && x.ErrorCode == PriceStockSendResults.UnrecordedCode && (x.ExternalRequestId == key || x.ExternalRequestId == legacy)))
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.Result, settled.Result)
                .SetProperty(x => x.ErrorCode, settled.ErrorCode)
                .SetProperty(x => x.ErrorMessage, x => settled.ErrorMessage ?? (x.Result == PriceStockSendResults.Submitted ? x.ErrorMessage : null))
                .SetProperty(x => x.CompletedAt, settled.CompletedAt), cancellationToken);
    }
}

// The open rows of one polled request by offer; a line without a row (sent before the log existed) is skipped.
internal sealed class PendingSendLog(IReadOnlyList<PriceStockSendLog> rows, DateTimeOffset now)
{
    private readonly Dictionary<Guid, PriceStockSendLog> byOffer = rows.GroupBy(row => row.OfferId).ToDictionary(group => group.Key, group => group.First());

    public void Settle(PriceInventoryPushLine line, string result, string? errorCode = null, string? errorMessage = null)
    {
        if (byOffer.TryGetValue(line.OfferId, out var row)) PriceStockSendLogPolicy.Settle(row, result, errorCode, errorMessage, now);
    }
}
