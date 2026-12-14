using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// Offer write model, phase F2 slice 2 (measurement only, decides nothing): the model's counterparts of the pipeline's second-layer
// send decisions, computed beside them and compared, so F2's next steps can lean on them with live numbers.
// - Repeat rules (PriceStockService.QueueAutomaticPushAsync): whether a built draft goes as a new job or is absorbed by a job of the
//   same values (HoldsDedupKey, AutomaticSendMayRetire, FollowUpStandsForTheValues, SucceededSendStillStands) or by a follow-up
//   decision (DecideFollowUp). Model: the draft goes when any line carries a field whose lane is due with the line's value
//   (OfferWriteStateMachine.NeedsSend: not in flight with it, not confirmed at it, not refused).
// - Reconcile diff (FullStockReconcileNightly deep run, FullStockReconcileHourly): which variants the read's difference sends
//   (NightlyDiffPolicy.Select). Model: a variant read with a value other than its desired one is due unless the desired value is
//   in flight; one read without a usable value is due when its lanes are (NeedsSend).
// One MODEL_REPEAT_RULE / MODEL_RECONCILE row per divergence; counters RepeatCompared/RepeatDiverged and ReconcileCompared/
// ReconcileDiverged. Runs like every fold (own connection, timeouts, background in the process); nothing reads its answer.
internal sealed partial class OfferWriteShadow
{
    public const string RepeatRuleKind = "MODEL_REPEAT_RULE";
    public const string ReconcileKind = "MODEL_RECONCILE";
    private long repeatCompared, repeatDiverged, reconcileCompared, reconcileDiverged;

    public long RepeatCompared => Interlocked.Read(ref repeatCompared);
    public long RepeatDiverged => Interlocked.Read(ref repeatDiverged);
    public long ReconcileCompared => Interlocked.Read(ref reconcileCompared);
    public long ReconcileDiverged => Interlocked.Read(ref reconcileDiverged);

    // rule: which decision (EXISTING_KEY: a job of the same values holds the key; FOLLOW_UP: a poll's follow-up). legacySends:
    // the pipeline queued a new job.
    public Task CompareRepeatRuleAsync(AppDbContext db, Guid tenantId, Guid connectionId, string rule, IReadOnlyList<PriceInventoryPushLine> lines, bool legacySends, CancellationToken cancellationToken)
    {
        if (!Enabled || lines.Count == 0) return Task.CompletedTask;
        var copy = lines.ToList();
        return RunAsync(db, "repeat rule", async (connection, token) =>
        {
            Dictionary<Guid, OfferWriteState> rows = [];
            await InTransactionAsync(connection, async transaction => rows = await ReadStatesAsync(connection, transaction, tenantId, copy.Select(line => line.OfferId).Distinct().ToArray(), token), token);
            var due = copy.Select(line => (line, reason: LineDue(line, rows.GetValueOrDefault(line.OfferId)))).ToList();
            var modelSends = due.Any(x => x.reason is null);
            Interlocked.Increment(ref repeatCompared);
            if (modelSends == legacySends) return;
            Interlocked.Increment(ref repeatDiverged);
            var detail = JsonSerializer.Serialize(new { rule, legacySends, modelSends, lines = due.Select(x => new { offer = x.line.OfferId, code = x.line.Barcode, why = x.reason ?? "DUE" }).Take(20) });
            var diffs = copy.Select(line => line.OfferId).Distinct().Select(offerId => new OfferWriteShadowDiff
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                OfferId = offerId,
                Kind = RepeatRuleKind,
                Fingerprint = Short($"{rule}:{(legacySends ? "LEGACY_SENDS" : "LEGACY_ABSORBS")}:{copy.First(line => line.OfferId == offerId).PriceHash}:{copy.First(line => line.OfferId == offerId).ProjectionVersion}", 200)!,
                Detail = detail,
                CreatedAt = DateTimeOffset.UtcNow
            }).ToList();
            await InTransactionAsync(connection, transaction => InsertDiffsAsync(connection, transaction, diffs, token), token);
        }, cancellationToken);
    }

    // Why the model would not send this line (null: it would). A field the line leaves out or holds says nothing.
    internal static string? LineDue(PriceInventoryPushLine line, OfferWriteState? row)
    {
        if (row is null) return OfferWriteDecision.NoModelRow;
        var reasons = new List<string>();
        if (!line.QuantityOmitted && !line.StockHeld)
        {
            var stock = WithValue(StockLane(row), OfferLaneValue.Stock(line.Quantity), line.Quantity.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture));
            if (OfferWriteStateMachine.NeedsSend(stock, line.Barcode)) return null;
            reasons.Add("STOCK:" + OfferWriteDecision.LaneReason(stock, line.Barcode));
        }
        if (!line.PriceOmitted && !line.PriceHeld)
        {
            var price = WithValue(PriceLane(row), OfferLaneValue.Price(line.SalePrice, line.ListPrice), OfferDesiredValues.PriceValueHash(line.SalePrice, line.ListPrice, null));
            if (OfferWriteStateMachine.NeedsSend(price, line.Barcode)) return null;
            reasons.Add("PRICE:" + OfferWriteDecision.LaneReason(price, line.Barcode));
        }
        return reasons.Count == 0 ? "NO_FIELD" : string.Join(',', reasons);
    }

    // The lane as it would be with the line's value desired (its stored desired value and hash kept when they are the same value).
    private static OfferLane WithValue(OfferLane lane, OfferLaneValue value, string hash) =>
        lane.Desired == value ? lane : OfferWriteStateMachine.Desire(lane, lane.Mode, value, hash, lane.HoldReason);

    // cycle: DEEP or HOURLY. legacySend: the variants the read's difference sends.
    public Task CompareReconcileAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid runId, string cycle, IReadOnlyList<NightlyReadRow> reads, IReadOnlyCollection<Guid> candidates,
        IReadOnlyCollection<Guid> legacySend, CancellationToken cancellationToken)
    {
        if (!Enabled || candidates.Count == 0) return Task.CompletedTask;
        var byVariant = reads.Where(row => row.Outcome != MarketplaceComparisonOutcomes.SecondListing).GroupBy(row => row.VariantId).ToDictionary(group => group.Key, group => group.First());
        var sends = legacySend.ToHashSet();
        var variants = candidates.Distinct().ToArray();
        return RunAsync(db, "reconcile diff", async (connection, token) =>
        {
            var offerIds = new List<Guid>();
            await using (var select = new NpgsqlCommand("""SELECT "OfferId" FROM inventory.offer_write_states WHERE "TenantId" = @t AND "ConnectionId" = @c AND "VariantId" = ANY(@v)""", connection))
            {
                select.Parameters.AddWithValue("t", tenantId);
                select.Parameters.AddWithValue("c", connectionId);
                select.Parameters.AddWithValue("v", variants);
                await using var reader = await select.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) offerIds.Add(reader.GetGuid(0));
            }
            Dictionary<Guid, OfferWriteState> rows = [];
            await InTransactionAsync(connection, async transaction => rows = await ReadStatesAsync(connection, transaction, tenantId, [.. offerIds], token), token);
            var byVariantRow = rows.Values.GroupBy(row => row.VariantId).ToDictionary(group => group.Key, group => group.First());
            var diffs = new List<OfferWriteShadowDiff>();
            foreach (var variant in variants)
            {
                var row = byVariantRow.GetValueOrDefault(variant);
                var (modelSends, why) = ReconcileDue(byVariant.GetValueOrDefault(variant), row);
                var legacySends = sends.Contains(variant);
                Interlocked.Increment(ref reconcileCompared);
                if (row is null || modelSends == legacySends) continue;
                Interlocked.Increment(ref reconcileDiverged);
                diffs.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    ConnectionId = connectionId,
                    OfferId = row.OfferId,
                    Kind = ReconcileKind,
                    // One row per offer and standing difference (not per run): an hourly run seeing the same difference adds nothing.
                    Fingerprint = Short($"{cycle}:{why}:{(legacySends ? "LEGACY_SENDS" : "LEGACY_WAITS")}:s{row.StockDesiredVersion}:p{row.PriceDesiredVersion}:o{SeenValues(byVariant.GetValueOrDefault(variant))}", 200)!,
                    Detail = JsonSerializer.Serialize(new { cycle, runId, legacySends, modelSends, why, code = row.Code, platform = row.PlatformCode }),
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
            await InTransactionAsync(connection, transaction => InsertDiffsAsync(connection, transaction, diffs, token), token);
        }, cancellationToken);
    }

    // The values a read saw (stock/sale), for the fingerprint: two different observed values are two rows; an unreadable cell is no value.
    internal static string SeenValues(NightlyReadRow? read) => read is null ? "-" : string.Join('/', new[] { MarketplaceComparisonFields.Stock, MarketplaceComparisonFields.SalePrice }
        .Select(field => Seen(read, field)?.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) ?? "-"));
    // A field's value as the read saw it; null when the read has no such cell or the cell was unreadable (ReconcileDue ignores it too).
    private static decimal? Seen(NightlyReadRow? read, string field) => read?.Cells.FirstOrDefault(cell => cell.Field == field && cell.Outcome != MarketplaceComparisonOutcomes.Unreadable)?.Marketplace;

    // The model's answer for one variant of a reconcile read.
    internal static (bool Sends, string Why) ReconcileDue(NightlyReadRow? read, OfferWriteState? row)
    {
        if (row is null) return (true, OfferWriteDecision.NoModelRow);
        var stock = StockLane(row);
        var price = PriceLane(row);
        var seenStock = Seen(read, MarketplaceComparisonFields.Stock);
        var seenSale = Seen(read, MarketplaceComparisonFields.SalePrice);
        var readable = read is not null && read.Outcome is MarketplaceComparisonOutcomes.Same or MarketplaceComparisonOutcomes.Different && (seenStock is not null || seenSale is not null);
        if (!readable)
            return OfferWriteStateMachine.NeedsSend(stock, row.Code) || OfferWriteStateMachine.NeedsSend(price, row.Code) ? (true, "UNREAD_LANE_DUE") : (false, "UNREAD_LANE_CONFIRMED");
        var stockDiffers = seenStock is { } s && stock.Mode == OfferLaneModes.Send && stock.Desired is { } d && d.A != s;
        var priceDiffers = seenSale is { } p && price.Desired is { } dp && dp.A != p;
        if (!stockDiffers && !priceDiffers) return (false, "READ_EQUALS_DESIRED");
        var waits = (!stockDiffers || stock.InFlight?.Value == stock.Desired) && (!priceDiffers || price.InFlight?.Value == price.Desired);
        return waits ? (false, OfferWriteDecision.InFlightCarriesValue) : (true, stockDiffers ? "STOCK_READ_DIFFERS" : "PRICE_READ_DIFFERS");
    }
}
