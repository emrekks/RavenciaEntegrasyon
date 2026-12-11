using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// Option A of the plan of 11 Dec 2026 (the narrow form of K4): a deep nightly read (FullStockReconcileNightly, the deep run's
// PlanFromReadAsync only, never the hourly cycle) that saw an AMBIGUOUS lane's confirmed value after the lane's last send
// makes the lane trusted again (OfferWriteStateMachine.VerifiedByRead). Only the model's rows change: never a value, a
// version, a code, a send, a job or the offer's LastSent*. Each AMBIGUOUS lane the read could judge leaves one measurement
// row per run (AMBIGUOUS_VS_OBSERVED, VERIFIED or DIFFERENT); a DIFFERENT lane stays AMBIGUOUS.
internal sealed partial class OfferWriteShadow
{
    // What a read saw of a variant, kept only where it can prove something: the variant has exactly one row (no second listing,
    // no duplicate) and the cell was really read (SAME or DIFFERENT with a number); anything else is unknown and stays unknown.
    internal sealed record ReadValues(decimal? Stock, decimal? Sale, decimal? List);

    internal static Dictionary<Guid, ReadValues> VerifiableReads(IReadOnlyList<NightlyReadRow> rows)
    {
        static decimal? Read(NightlyReadRow row, string field) =>
            row.Cells.FirstOrDefault(cell => cell.Field == field) is { Outcome: MarketplaceComparisonOutcomes.Same or MarketplaceComparisonOutcomes.Different, Marketplace: { } value } ? value : null;
        return rows.GroupBy(row => row.VariantId)
            .Where(group => group.Count() == 1 && group.First().Outcome != MarketplaceComparisonOutcomes.SecondListing)
            .Select(group => group.First())
            .ToDictionary(row => row.VariantId, row => new ReadValues(Read(row, MarketplaceComparisonFields.Stock), Read(row, MarketplaceComparisonFields.SalePrice), Read(row, MarketplaceComparisonFields.ListPrice)));
    }

    // In the observation's transaction, after its rows were written: the AMBIGUOUS lanes of the run's variants (one model row
    // per variant on the connection) are judged against what was read. A row another writer moved meanwhile is left alone
    // (the next night judges it again).
    private static async Task VerifyAmbiguousAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, Guid connectionId, Guid runId,
        IReadOnlyDictionary<Guid, ReadValues> reads, Guid[] variants, DateTimeOffset readStartedAt, DateTimeOffset now, CancellationToken token)
    {
        var judged = variants.Where(reads.ContainsKey).ToArray();
        if (judged.Length == 0) return;
        var offerIds = new List<Guid>();
        await using (var select = new NpgsqlCommand("""
            SELECT s."OfferId" FROM inventory.offer_write_states s
            WHERE s."TenantId" = @t AND s."ConnectionId" = @c AND s."VariantId" = ANY(@variants) AND s."ObservedRunId" = @run
              AND (s."StockConfirmedState" = 'AMBIGUOUS' OR s."PriceConfirmedState" = 'AMBIGUOUS')
              AND NOT EXISTS (SELECT 1 FROM inventory.offer_write_states o
                              WHERE o."TenantId" = s."TenantId" AND o."ConnectionId" = s."ConnectionId" AND o."VariantId" = s."VariantId" AND o."OfferId" <> s."OfferId")
            """, connection, transaction))
        {
            select.Parameters.AddWithValue("t", tenantId);
            select.Parameters.AddWithValue("c", connectionId);
            select.Parameters.AddWithValue("variants", judged);
            select.Parameters.AddWithValue("run", runId);
            await using var reader = await select.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) offerIds.Add(reader.GetGuid(0));
        }
        if (offerIds.Count == 0) return;
        var states = await ReadStatesAsync(connection, transaction, tenantId, [.. offerIds], token);
        var lastSends = await LastSendsAsync(connection, transaction, tenantId, connectionId, [.. offerIds], readStartedAt, token);
        var writes = new List<(OfferWriteState Row, long Expected)>();
        var diffs = new List<OfferWriteShadowDiff>();
        foreach (var original in states.Values)
        {
            var read = reads[original.VariantId];
            DateTimeOffset? lastSendAt = lastSends.TryGetValue(original.OfferId, out var sent) ? sent : null;
            var row = Copy(original);
            var stockBefore = StockLane(row);
            var priceBefore = PriceLane(row);
            var stock = Judge(row, stockBefore, "STOCK", read.Stock is { } quantity ? OfferLaneValue.Stock(quantity) : null);
            // A price is its sale and its list price, both read; a confirmed price stored without its list price is not compared.
            var price = Judge(row, priceBefore, "PRICE", read.Sale is { } sale && read.List is { } list && row.PriceConfirmedList is not null ? OfferLaneValue.Price(sale, list) : null);
            if (!ReferenceEquals(stock, stockBefore) || !ReferenceEquals(price, priceBefore))
            {
                Apply(row, stock, price, OfferWriteStateMachine.NeedsSend(stock, row.Code) || OfferWriteStateMachine.NeedsSend(price, row.Code));
                if (!SameState(original, row)) writes.Add((row, original.Version));
            }

            OfferLane Judge(OfferWriteState state, OfferLane lane, string laneName, OfferLaneValue? seen)
            {
                if (lane.Confirmed.State != OfferConfirmedStates.Ambiguous || seen is null) return lane;
                var verified = OfferWriteStateMachine.VerifiedByRead(lane, seen, state.Code, readStartedAt, lastSendAt);
                // Different: the lane would have been judged (quiet, read after its last send) but the marketplace holds another value.
                var quiet = !ReferenceEquals(OfferWriteStateMachine.VerifiedByRead(lane, lane.Confirmed.Value, state.Code, readStartedAt, lastSendAt), lane);
                if (!ReferenceEquals(verified, lane)) diffs.Add(ReadDiff(state, laneName, "VERIFIED", lane, seen.Value, runId, readStartedAt, lastSendAt, now));
                else if (quiet) diffs.Add(ReadDiff(state, laneName, "DIFFERENT", lane, seen.Value, runId, readStartedAt, lastSendAt, now));
                return verified;
            }
        }
        var moved = await UpsertAsync(connection, transaction, writes, now, token);
        await InsertDiffsAsync(connection, transaction, diffs.Where(diff => !moved.Contains(diff.OfferId)).ToList(), token);
    }

    // Per offer, the latest submit or result of its sends around the read (DateTimeOffset.MaxValue while one is still out or its
    // result not yet folded into the model): a send that landed after the read began may have changed what the read saw.
    private static async Task<Dictionary<Guid, DateTimeOffset>> LastSendsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, Guid connectionId,
        Guid[] offerIds, DateTimeOffset readStartedAt, CancellationToken token)
    {
        var last = new Dictionary<Guid, DateTimeOffset>();
        await using var select = new NpgsqlCommand("""
            SELECT "OfferId", max(greatest("CreatedAt", coalesce("CompletedAt", "CreatedAt"))),
                   bool_or("Result" = 'SUBMITTED' OR "ShadowResult" IS DISTINCT FROM "Result")
            FROM integration.price_stock_send_log
            WHERE "TenantId" = @t AND "ConnectionId" = @c AND "OfferId" = ANY(@offers) AND "CreatedAt" >= @since
            GROUP BY "OfferId"
            """, connection, transaction);
        select.Parameters.AddWithValue("t", tenantId);
        select.Parameters.AddWithValue("c", connectionId);
        select.Parameters.AddWithValue("offers", offerIds);
        select.Parameters.AddWithValue("since", readStartedAt.ToUniversalTime().AddDays(-1));
        await using var reader = await select.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            last[reader.GetGuid(0)] = reader.GetBoolean(2) ? DateTimeOffset.MaxValue : reader.GetFieldValue<DateTimeOffset>(1);
        return last;
    }

    private static OfferWriteShadowDiff ReadDiff(OfferWriteState row, string laneName, string verdict, OfferLane lane, OfferLaneValue seen, Guid runId,
        DateTimeOffset readStartedAt, DateTimeOffset? lastSendAt, DateTimeOffset now) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = row.TenantId,
            ConnectionId = row.ConnectionId,
            OfferId = row.OfferId,
            JobId = null,
            Kind = OfferWriteShadowDiffKinds.AmbiguousVsObserved,
            Fingerprint = $"{laneName}:run:{runId}",
            Detail = JsonSerializer.Serialize(new
            {
                lane = laneName,
                verdict,
                confirmed = lane.Confirmed.Value?.ToString(),
                confirmedAt = lane.Confirmed.At,
                observed = seen.ToString(),
                code = row.Code,
                platform = row.PlatformCode,
                runId,
                readStartedAt,
                lastSendAt = lastSendAt == DateTimeOffset.MaxValue ? null : lastSendAt
            }),
            CreatedAt = now
        };
}
