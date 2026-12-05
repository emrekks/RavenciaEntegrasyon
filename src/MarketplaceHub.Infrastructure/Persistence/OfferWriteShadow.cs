using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace MarketplaceHub.Infrastructure.Persistence;

// The offer write model's shadow (plan of 5 Dec 2026, phase F0). After the price/stock pipeline has saved its own work it
// folds what happened into inventory.offer_write_states (OfferWriteStateMachine) and, where the pipeline decided whether
// to send, compares that decision with the model's (integration.offer_write_shadow_diffs). The invariant of F0: the
// marketplace writes stay byte for byte the same, nothing decides from these rows.
// - It never touches the caller's unit of work: its own connection and transaction, opened after the caller's save, raw
//   INSERT … ON CONFLICT DO UPDATE … WHERE "Version" = expected (a row another writer moved meanwhile is left, counted and
//   judged again next time), SET LOCAL lock_timeout/statement_timeout and a short overall timeout.
// - Every exception is caught, logged and counted (Failures): the shadow can neither fail nor hold up a job; it never
//   writes channel_offers (so never its Version, the 18 Nov CONCURRENCY_CONFLICT lesson).
// - MarketplaceSync:OfferWriteModel:Shadow (default on) turns it off at once: off, it runs no query at all.
internal sealed class OfferWriteShadow
{
    public const string SwitchKey = "MarketplaceSync:OfferWriteModel:Shadow";
    public const string TimeoutKey = "MarketplaceSync:OfferWriteModel:ShadowTimeoutMs";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);
    private const int Chunk = 500;

    private static OfferWriteShadow configured = new(enabled: true, logger: null);
    private static readonly AsyncLocal<OfferWriteShadow?> Scoped = new();

    // The process's shadow (Configure at start-up); a test can put its own in place for one flow (Use).
    public static OfferWriteShadow Current => Scoped.Value ?? configured;

    public static void Configure(IConfiguration configuration, ILogger? logger) =>
        configured = new(configuration.GetValue(SwitchKey, true), logger, TimeSpan.FromMilliseconds(Math.Clamp(configuration.GetValue(TimeoutKey, (int)DefaultTimeout.TotalMilliseconds), 200, 60_000)));

    internal static IDisposable Use(OfferWriteShadow shadow)
    {
        var previous = Scoped.Value;
        Scoped.Value = shadow;
        return new Restore(() => Scoped.Value = previous);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    private readonly ILogger? logger;
    private long failures;
    private long conflicts;

    public OfferWriteShadow(bool enabled, ILogger? logger, TimeSpan? timeout = null)
    {
        Enabled = enabled;
        this.logger = logger;
        Timeout = timeout ?? DefaultTimeout;
    }

    public bool Enabled { get; }
    public TimeSpan Timeout { get; }
    // Failures caught (any exception, the timeout included) and rows left because another writer moved them meanwhile.
    public long Failures => Interlocked.Read(ref failures);
    public long Conflicts => Interlocked.Read(ref conflicts);
    // A test's hook: the connection the shadow writes with (null: a fresh one to the caller's database).
    internal Func<AppDbContext, NpgsqlConnection>? ConnectionFactory { get; init; }

    // ---- entry points (called after the caller's own save) ----

    // The desired values the builds of a run computed (event 1), the address they go to (event 11), what a lost send left in
    // flight (event 9), and where the run decided whether to send, the model's decision beside the pipeline's.
    public Task RecordDesiredAsync(AppDbContext db, OfferWriteObservations? observations, CancellationToken cancellationToken)
    {
        if (!Enabled || observations is null || observations.IsEmpty) return Task.CompletedTask;
        // A whole-connection build (the catch-up pass) is read in chunks of 500: each chunk gets the timeout, at most ten of them
        // in all; each chunk commits by itself, so a cut leaves what was written consistent.
        var chunks = observations.Batches.Sum(batch => (batch.Items.Count + Chunk - 1) / Chunk);
        return GuardAsync(db, "desired values", async (connection, token) =>
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var batch in observations.Batches.Where(batch => batch.Items.Count > 0))
                foreach (var chunk in batch.Items.Values.Chunk(Chunk))
                    await RecordDesiredChunkAsync(connection, batch, chunk, now, token);
        }, cancellationToken, overall: Timeout * Math.Clamp(chunks, 1, 10));
    }

    // The send log rows of a price/stock job, read again after each of its runs: submitted (event 3), applied (4), refused (5),
    // uncertain (6), refused as a repeat (7), partial or not sent (8). Diagnostic: the versions a submitted line carried go on
    // its send log row (StockDesiredVersion, PriceDesiredVersion).
    public Task RecordJobAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid jobId, CancellationToken cancellationToken)
    {
        if (!Enabled || jobId == Guid.Empty) return Task.CompletedTask;
        return GuardAsync(db, "job results", (connection, token) => RecordJobCoreAsync(connection, tenantId, connectionId, jobId, DateTimeOffset.UtcNow, token), cancellationToken);
    }

    // Decision B when the automatic writes are switched on (event 12): every lane's current desired value never goes by itself.
    public Task RecordBaselineAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!Enabled) return Task.CompletedTask;
        return GuardAsync(db, "baseline", async (connection, token) =>
        {
            var ids = new List<Guid>();
            await using (var select = new NpgsqlCommand("""SELECT "OfferId" FROM inventory.offer_write_states WHERE "TenantId" = @t AND "ConnectionId" = @c""", connection))
            {
                select.Parameters.AddWithValue("t", tenantId);
                select.Parameters.AddWithValue("c", connectionId);
                await using var reader = await select.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) ids.Add(reader.GetGuid(0));
            }
            foreach (var chunk in ids.Chunk(2_000))
                await InTransactionAsync(connection, async transaction =>
                {
                    await using var update = new NpgsqlCommand("""
                        UPDATE inventory.offer_write_states SET
                          "StockSuppressedThrough" = "StockDesiredVersion", "PriceSuppressedThrough" = "PriceDesiredVersion",
                          "StockConfirmed" = NULL, "StockConfirmedState" = 'NONE', "StockConfirmedVersion" = NULL, "StockConfirmedAt" = NULL, "StockConfirmedCode" = NULL,
                          "PriceConfirmedSale" = CASE WHEN "PriceConfirmedCode" IS NULL THEN "PriceConfirmedSale" END,
                          "PriceConfirmedList" = CASE WHEN "PriceConfirmedCode" IS NULL THEN "PriceConfirmedList" END,
                          "PriceConfirmedState" = CASE WHEN "PriceConfirmedCode" IS NULL AND "PriceConfirmedSale" IS NOT NULL THEN "PriceConfirmedState" ELSE 'NONE' END,
                          "PriceConfirmedVersion" = CASE WHEN "PriceConfirmedCode" IS NULL THEN "PriceConfirmedVersion" END,
                          "PriceConfirmedAt" = CASE WHEN "PriceConfirmedCode" IS NULL THEN "PriceConfirmedAt" END,
                          "NeedsSend" = FALSE, "Version" = "Version" + 1, "UpdatedAt" = now()
                        WHERE "TenantId" = @t AND "OfferId" = ANY(@ids)
                        """, connection, transaction);
                    update.Parameters.AddWithValue("t", tenantId);
                    update.Parameters.AddWithValue("ids", chunk);
                    await update.ExecuteNonQueryAsync(token);
                }, token);
        }, cancellationToken, overall: Timeout * 10);
    }

    // What the nightly read saw (event 10): F0–F1 write the observation only, the confirmed values stay.
    public Task RecordObservedAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid runId, IReadOnlyList<NightlyReadRow> rows, DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (!Enabled || rows.Count == 0) return Task.CompletedTask;
        return GuardAsync(db, "nightly observation", async (connection, token) =>
        {
            static decimal? Seen(NightlyReadRow row, string field) => row.Cells.FirstOrDefault(cell => cell.Field == field)?.Marketplace;
            var seen = rows.GroupBy(row => row.VariantId).Select(group => group.First())
                .Select(row => (row.VariantId, Stock: Seen(row, MarketplaceComparisonFields.Stock), Sale: Seen(row, MarketplaceComparisonFields.SalePrice), List: Seen(row, MarketplaceComparisonFields.ListPrice)))
                .Where(row => row.Stock is not null || row.Sale is not null || row.List is not null)
                .ToList();
            foreach (var chunk in seen.Chunk(Chunk))
                await InTransactionAsync(connection, async transaction =>
                {
                    await using var update = new NpgsqlCommand("""
                        UPDATE inventory.offer_write_states s SET
                          "ObservedStock" = r.stock, "ObservedSale" = r.sale, "ObservedList" = r.list, "ObservedAt" = @at, "ObservedRunId" = @run,
                          "Version" = s."Version" + 1, "UpdatedAt" = now()
                        FROM unnest(@variants, @stocks, @sales, @lists) AS r(variant, stock, sale, list)
                        WHERE s."TenantId" = @t AND s."ConnectionId" = @c AND s."VariantId" = r.variant
                        """, connection, transaction);
                    update.Parameters.AddWithValue("t", tenantId);
                    update.Parameters.AddWithValue("c", connectionId);
                    update.Parameters.AddWithValue("at", at.ToUniversalTime());
                    update.Parameters.AddWithValue("run", runId);
                    update.Parameters.AddWithValue("variants", chunk.Select(x => x.VariantId).ToArray());
                    update.Parameters.Add(new NpgsqlParameter("stocks", NpgsqlDbType.Array | NpgsqlDbType.Numeric) { Value = chunk.Select(x => x.Stock).ToArray() });
                    update.Parameters.Add(new NpgsqlParameter("sales", NpgsqlDbType.Array | NpgsqlDbType.Numeric) { Value = chunk.Select(x => x.Sale).ToArray() });
                    update.Parameters.Add(new NpgsqlParameter("lists", NpgsqlDbType.Array | NpgsqlDbType.Numeric) { Value = chunk.Select(x => x.List).ToArray() });
                    await update.ExecuteNonQueryAsync(token);
                }, token);
        }, cancellationToken, overall: Timeout * 10);
    }

    // ---- desired values and the decision comparison ----

    private async Task RecordDesiredChunkAsync(NpgsqlConnection connection, OfferWriteObservations.Batch batch, OfferWriteObservations.Item[] items, DateTimeOffset now, CancellationToken token)
    {
        await InTransactionAsync(connection, async transaction =>
        {
            var rows = await ReadStatesAsync(connection, transaction, batch.TenantId, items.Select(item => item.OfferId).ToArray(), token);
            var writes = new List<(OfferWriteState Row, long Expected)>();
            var diffs = new List<OfferWriteShadowDiff>();
            foreach (var item in items)
            {
                var existing = rows.GetValueOrDefault(item.OfferId);
                var row = existing is null ? NewRow(batch.TenantId, batch.ConnectionId, batch.PlatformCode, item.OfferId, item.VariantId, now) : Copy(existing);
                if (existing is null)
                    diffs.AddRange(SeedLegacy(row, item.Desired, item.StockMarkCurrent, item.PriceMarkCurrent, item.LastSentCode, item.LastSentQuantity, item.LastSentSalePrice, item.LastSentListPrice, item.LastSentAt, now));
                var stock = StockLane(row);
                var price = PriceLane(row);
                // 11: the address moved since the last build, or the pipeline reset its marks (ChannelOfferSendMarks.Reset).
                if (existing is not null && (row.Code is not null && !string.Equals(row.Code, item.Code, StringComparison.Ordinal)
                    || item.MarksCleared && (stock.Confirmed.State != OfferConfirmedStates.None || price.Confirmed.State != OfferConfirmedStates.None)))
                {
                    stock = OfferWriteStateMachine.Readdressed(stock);
                    price = OfferWriteStateMachine.Readdressed(price);
                }
                // 9: a send whose window and grace passed without a result is given up.
                var deadline = PriceInventorySendPolicy.PollDeadline(batch.PlatformCode);
                stock = OfferWriteStateMachine.TimedOut(stock, now, deadline);
                price = OfferWriteStateMachine.TimedOut(price, now, deadline);
                // 1: the desired values as the build computed them.
                stock = OfferWriteStateMachine.Desire(stock, item.Desired.StockMode, OfferLaneValue.Stock(item.Desired.Quantity), item.Desired.StockHash);
                price = OfferWriteStateMachine.Desire(price, item.Desired.StockMode == OfferLaneModes.Blocked ? OfferLaneModes.Blocked : OfferLaneModes.Send, item.Desired.PriceValue, item.Desired.PriceHash, item.PriceHoldReason);
                row.Code = item.Code;
                row.PlatformCode = batch.PlatformCode;
                row.StockSourceStamp = Short(item.Desired.StockStamp, 200);
                row.PriceSourceStamp = Short(item.Desired.PriceStamp, 300);
                row.PriceKnown = item.Desired.PriceKnown;
                var stockDue = OfferWriteStateMachine.NeedsSend(stock, item.Code);
                var priceDue = OfferWriteStateMachine.NeedsSend(price, item.Code);
                Apply(row, stock, price, stockDue || priceDue);
                if (batch.Decision) diffs.AddRange(CompareDecision(batch, item, row, stock, price, stockDue, priceDue, now));
                if (existing is null || !SameState(existing, row)) writes.Add((row, existing?.Version ?? 0));
            }
            await UpsertAsync(connection, transaction, writes, now, token);
            await InsertDiffsAsync(connection, transaction, diffs, token);
        }, token);
    }

    // The pipeline's decision of one build against the model's, lane by lane.
    private static IEnumerable<OfferWriteShadowDiff> CompareDecision(OfferWriteObservations.Batch batch, OfferWriteObservations.Item item, OfferWriteState row, OfferLane stock, OfferLane price, bool stockDue, bool priceDue, DateTimeOffset now)
    {
        var line = item.Outcome == OfferWriteObservations.LegacyOutcome.Line;
        var legacyStock = line && item.StockCarried;
        var legacyPrice = line && item.PriceCarried;
        var legacyHow = item.Outcome switch
        {
            OfferWriteObservations.LegacyOutcome.Settled => "SETTLED",
            OfferWriteObservations.LegacyOutcome.Line => "LINE_WITHOUT_FIELD",
            _ => "NO_LINE"
        };
        if (legacyStock && !stockDue)
            yield return Diff(batch, item, OfferWriteShadowDiffKinds.LegacySentShadowIdle, "STOCK", IdleReason(stock, item.Code), stock, row, now);
        if (!legacyStock && stockDue && !item.StockHeld)
            yield return Diff(batch, item, OfferWriteShadowDiffKinds.LegacySettledShadowDue, "STOCK", legacyHow, stock, row, now);
        // A price riding along a stock line the pipeline sent is the owner's 18 Nov rule; the stock row speaks for that line.
        if (legacyPrice && !priceDue && !legacyStock)
            yield return Diff(batch, item, OfferWriteShadowDiffKinds.LegacySentShadowIdle, "PRICE", IdleReason(price, item.Code), price, row, now);
        if (!legacyPrice && priceDue && item.PriceHoldReason is null)
            yield return Diff(batch, item, OfferWriteShadowDiffKinds.LegacySettledShadowDue, "PRICE", legacyHow, price, row, now);
    }

    // Why the model holds a lane the pipeline sent not due: the marketplace already confirmed the value (a new version of the
    // same value, which the model does not send by design), the value is already on its way, or another reason.
    private static string IdleReason(OfferLane lane, string code) =>
        lane.InFlight is { } inFlight && (inFlight.Value == lane.Desired || inFlight.Version == lane.DesiredVersion) ? "IN_FLIGHT_CARRIES_VALUE"
        : OfferConfirmedStates.Trusted(lane.Confirmed.State) && lane.Confirmed.Value == lane.Desired && string.Equals(lane.Confirmed.Code, code, StringComparison.Ordinal) ? "VALUE_ALREADY_CONFIRMED"
        : lane.SuppressedThrough is { } through && lane.DesiredVersion <= through ? "BASELINE"
        : lane.Mode != OfferLaneModes.Send ? $"MODE_{lane.Mode}"
        : lane.Desired is null ? "NO_DESIRED_VALUE"
        : lane.RefusedHash is not null ? "REFUSED"
        : "OTHER";

    private static OfferWriteShadowDiff Diff(OfferWriteObservations.Batch batch, OfferWriteObservations.Item item, string kind, string laneName, string reason, OfferLane lane, OfferWriteState row, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = batch.TenantId,
        ConnectionId = batch.ConnectionId,
        OfferId = item.OfferId,
        Kind = kind,
        Fingerprint = Short($"{laneName}:{reason}:v{lane.DesiredVersion}:{lane.Confirmed.State}", 200)!,
        Detail = JsonSerializer.Serialize(new
        {
            lane = laneName,
            reason,
            platform = batch.PlatformCode,
            code = item.Code,
            desired = lane.Desired?.ToString(),
            desiredVersion = lane.DesiredVersion,
            confirmed = lane.Confirmed.Value?.ToString(),
            confirmedState = lane.Confirmed.State,
            confirmedCode = lane.Confirmed.Code,
            inFlightJobId = lane.InFlight?.JobId,
            inFlight = lane.InFlight?.Value.ToString(),
            stockMarkCurrent = item.StockMarkCurrent,
            priceMarkCurrent = item.PriceMarkCurrent,
            legacyLastSent = laneName == "STOCK" ? item.LastSentQuantity?.ToString("0.####", CultureInfo.InvariantCulture) : item.LastSentSalePrice?.ToString("0.####", CultureInfo.InvariantCulture),
            legacyLastSentCode = item.LastSentCode,
            stockSource = row.StockSourceStamp,
            priceSource = row.PriceSourceStamp
        }),
        CreatedAt = now
    };

    // ---- job results ----

    private sealed record SendRow(Guid Id, Guid OfferId, string Barcode, decimal? NewQuantity, decimal? NewSalePrice, decimal? NewListPrice, string Result, string? ErrorCode, long? StockDesiredVersion, long? PriceDesiredVersion, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);

    private async Task RecordJobCoreAsync(NpgsqlConnection connection, Guid tenantId, Guid connectionId, Guid jobId, DateTimeOffset now, CancellationToken token)
    {
        var sendRows = new List<SendRow>();
        await using (var select = new NpgsqlCommand("""
            SELECT "Id", "OfferId", "Barcode", "NewQuantity", "NewSalePrice", "NewListPrice", "Result", "ErrorCode", "StockDesiredVersion", "PriceDesiredVersion", "CreatedAt", "CompletedAt"
            FROM integration.price_stock_send_log
            WHERE "TenantId" = @t AND "JobId" = @j
            ORDER BY "CreatedAt", "Id"
            """, connection))
        {
            select.Parameters.AddWithValue("t", tenantId);
            select.Parameters.AddWithValue("j", jobId);
            await using var reader = await select.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                sendRows.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), NullableDecimal(reader, 3), NullableDecimal(reader, 4), NullableDecimal(reader, 5), reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetInt64(8), reader.IsDBNull(9) ? null : reader.GetInt64(9),
                    reader.GetFieldValue<DateTimeOffset>(10), reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11)));
        }
        if (sendRows.Count == 0) return;
        foreach (var chunk in sendRows.Chunk(Chunk))
            await InTransactionAsync(connection, async transaction =>
            {
                var offerIds = chunk.Select(row => row.OfferId).Distinct().ToArray();
                var states = await ReadStatesAsync(connection, transaction, tenantId, offerIds, token);
                var marks = await ReadStockMarksAsync(connection, transaction, tenantId, offerIds, token);
                var working = new Dictionary<Guid, (OfferWriteState Original, OfferWriteState Row)>();
                var diffs = new List<OfferWriteShadowDiff>();
                var versions = new List<(Guid Id, long? Stock, long? Price)>();
                foreach (var send in chunk)
                {
                    if (!states.TryGetValue(send.OfferId, out var original)) continue;
                    if (!working.TryGetValue(send.OfferId, out var pair)) working[send.OfferId] = pair = (original, Copy(original));
                    var row = pair.Row;
                    var stock = StockLane(row);
                    var price = PriceLane(row);
                    var carriesStock = send.NewQuantity is not null;
                    var carriesPrice = send.NewSalePrice is not null;
                    var stockValue = OfferLaneValue.Stock(send.NewQuantity ?? 0);
                    var priceValue = OfferLaneValue.Price(send.NewSalePrice ?? 0, send.NewListPrice ?? send.NewSalePrice ?? 0);
                    var at = send.CompletedAt ?? send.CreatedAt;
                    long? stockVersion = send.StockDesiredVersion ?? (stock.InFlight?.JobId == jobId ? stock.InFlight.Version : null);
                    long? priceVersion = send.PriceDesiredVersion ?? (price.InFlight?.JobId == jobId ? price.InFlight.Version : null);
                    switch (send.Result)
                    {
                        case PriceStockSendResults.Submitted:
                            if (carriesStock)
                            {
                                if (stock.InFlight is { } other && other.JobId != jobId) diffs.Add(JobDiff(tenantId, connectionId, send, jobId, OfferWriteShadowDiffKinds.ShadowInflightOverlap, "STOCK", $"other job {other.JobId}", stock, now: at));
                                stockVersion = stock.Desired == stockValue ? stock.DesiredVersion : stockVersion ?? 0;
                                stock = OfferWriteStateMachine.Submit(stock, jobId, stockVersion.Value, stockValue, send.CreatedAt);
                            }
                            if (carriesPrice)
                            {
                                if (price.InFlight is { } other && other.JobId != jobId) diffs.Add(JobDiff(tenantId, connectionId, send, jobId, OfferWriteShadowDiffKinds.ShadowInflightOverlap, "PRICE", $"other job {other.JobId}", price, now: at));
                                priceVersion = price.Desired == priceValue ? price.DesiredVersion : priceVersion ?? 0;
                                price = OfferWriteStateMachine.Submit(price, jobId, priceVersion.Value, priceValue, send.CreatedAt);
                            }
                            versions.Add((send.Id, carriesStock ? stockVersion : null, carriesPrice ? priceVersion : null));
                            break;
                        case PriceStockSendResults.Applied or PriceStockSendResults.Superseded:
                            if (carriesStock) stock = AppliedWithDiff(stock, "STOCK", stockVersion, stockValue);
                            if (carriesPrice) price = AppliedWithDiff(price, "PRICE", priceVersion, priceValue);
                            break;
                        case PriceStockSendResults.Unchanged:
                            if (carriesStock) stock = OfferWriteStateMachine.RepeatRefused(stock, jobId, stockValue, send.Barcode, at);
                            if (carriesPrice) price = OfferWriteStateMachine.RepeatRefused(price, jobId, priceValue, send.Barcode, at);
                            break;
                        case PriceStockSendResults.Unknown:
                            if (carriesStock)
                            {
                                // §1.8-1: the pipeline's stock mark names the current projection as sent while this line's value never
                                // got confirmed and is not the desired one.
                                if (marks.TryGetValue(send.OfferId, out var mark) && mark.Current && stock.Desired != stockValue)
                                    diffs.Add(JobDiff(tenantId, connectionId, send, jobId, OfferWriteShadowDiffKinds.UnknownAfterSettle, "STOCK", "STOCK_MARK_CURRENT", stock, at));
                                stock = OfferWriteStateMachine.Unknown(stock, jobId, send.ErrorCode);
                            }
                            if (carriesPrice) price = OfferWriteStateMachine.Unknown(price, jobId, send.ErrorCode);
                            break;
                        case PriceStockSendResults.Failed:
                            switch (send.ErrorCode)
                            {
                                case PriceStockService.PriceOnlyAppliedCode:
                                    if (carriesPrice) price = AppliedWithDiff(price, "PRICE", priceVersion, priceValue);
                                    if (carriesStock) stock = OfferWriteStateMachine.NotSent(stock, jobId, send.ErrorCode);
                                    break;
                                case PriceStockService.StockOnlyAppliedCode:
                                    if (carriesStock) stock = AppliedWithDiff(stock, "STOCK", stockVersion, stockValue);
                                    if (carriesPrice) price = OfferWriteStateMachine.Rejected(price, jobId, priceValue, send.ErrorCode);
                                    break;
                                case "PRICE_INVENTORY_UPLOAD_FAILED":
                                    if (carriesStock) stock = OfferWriteStateMachine.Unknown(stock, jobId, send.ErrorCode);
                                    if (carriesPrice) price = OfferWriteStateMachine.Unknown(price, jobId, send.ErrorCode);
                                    break;
                                default:
                                    if (carriesStock) stock = OfferWriteStateMachine.NotSent(stock, jobId, send.ErrorCode);
                                    if (carriesPrice) price = OfferWriteStateMachine.NotSent(price, jobId, send.ErrorCode);
                                    break;
                            }
                            break;
                        case PriceStockSendResults.Rejected:
                            if (string.Equals(send.ErrorCode, TrendyolPriceRefusal.Code, StringComparison.Ordinal))
                            {
                                // Trendyol refused the line for its price: the stock was not written either and stays due.
                                if (carriesPrice) price = OfferWriteStateMachine.Rejected(price, jobId, priceValue, send.ErrorCode);
                                if (carriesStock) stock = OfferWriteStateMachine.NotSent(stock, jobId, send.ErrorCode);
                            }
                            else
                            {
                                if (carriesStock) stock = OfferWriteStateMachine.Rejected(stock, jobId, stockValue, send.ErrorCode);
                                if (carriesPrice) price = OfferWriteStateMachine.Rejected(price, jobId, priceValue, send.ErrorCode);
                            }
                            break;
                    }
                    Apply(row, stock, price, OfferWriteStateMachine.NeedsSend(stock, row.Code) || OfferWriteStateMachine.NeedsSend(price, row.Code));

                    OfferLane AppliedWithDiff(OfferLane lane, string laneName, long? version, OfferLaneValue value)
                    {
                        if (version is { } carried && lane.Confirmed.Version is { } confirmedVersion && carried < confirmedVersion && lane.Confirmed.State != OfferConfirmedStates.None)
                            diffs.Add(JobDiff(tenantId, connectionId, send, jobId, OfferWriteShadowDiffKinds.OutOfOrderResult, laneName, $"v{carried}<v{confirmedVersion}", lane, at));
                        return OfferWriteStateMachine.Applied(lane, jobId, version, value, send.Barcode, at);
                    }
                }
                await UpsertAsync(connection, transaction, working.Values.Where(pair => !SameState(pair.Original, pair.Row)).Select(pair => (pair.Row, pair.Original.Version)).ToList(), now, token);
                await InsertDiffsAsync(connection, transaction, diffs, token);
                foreach (var version in versions)
                {
                    await using var update = new NpgsqlCommand("""UPDATE integration.price_stock_send_log SET "StockDesiredVersion" = @s, "PriceDesiredVersion" = @p WHERE "Id" = @id""", connection, transaction);
                    update.Parameters.AddWithValue("id", version.Id);
                    update.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Bigint) { Value = (object?)version.Stock ?? DBNull.Value });
                    update.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Bigint) { Value = (object?)version.Price ?? DBNull.Value });
                    await update.ExecuteNonQueryAsync(token);
                }
            }, token);
    }

    private static OfferWriteShadowDiff JobDiff(Guid tenantId, Guid connectionId, SendRow send, Guid jobId, string kind, string laneName, string reason, OfferLane lane, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        OfferId = send.OfferId,
        JobId = jobId,
        Kind = kind,
        Fingerprint = Short($"{laneName}:{jobId:N}:{send.Result}", 200)!,
        Detail = JsonSerializer.Serialize(new
        {
            lane = laneName,
            reason,
            result = send.Result,
            errorCode = send.ErrorCode,
            code = send.Barcode,
            sentQuantity = send.NewQuantity,
            sentSale = send.NewSalePrice,
            desired = lane.Desired?.ToString(),
            desiredVersion = lane.DesiredVersion,
            confirmed = lane.Confirmed.Value?.ToString(),
            confirmedState = lane.Confirmed.State,
            confirmedVersion = lane.Confirmed.Version,
            inFlightJobId = lane.InFlight?.JobId,
            inFlightVersion = lane.InFlight?.Version
        }),
        CreatedAt = now
    };

    private static async Task<Dictionary<Guid, (bool Current, long? Mark)>> ReadStockMarksAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, Guid[] offerIds, CancellationToken token)
    {
        var marks = new Dictionary<Guid, (bool, long?)>();
        await using var select = new NpgsqlCommand("""
            SELECT o."Id", o."LastStockProjectionVersion", i."ProjectionVersion"
            FROM inventory.channel_offers o
            LEFT JOIN inventory.inventory_items i ON i."TenantId" = o."TenantId" AND i."VariantId" = o."VariantId" AND i."LocationCode" = 'MAIN'
            WHERE o."TenantId" = @t AND o."Id" = ANY(@ids)
            """, connection, transaction);
        select.Parameters.AddWithValue("t", tenantId);
        select.Parameters.AddWithValue("ids", offerIds);
        await using var reader = await select.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            long? mark = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            long? projection = reader.IsDBNull(2) ? null : reader.GetInt64(2);
            marks[reader.GetGuid(0)] = (mark is not null && mark == projection, mark);
        }
        return marks;
    }

    // ---- seeding (shared with OfferWriteStateSeeder) ----

    internal static OfferWriteState NewRow(Guid tenantId, Guid connectionId, string platformCode, Guid offerId, Guid variantId, DateTimeOffset now) => new()
    {
        OfferId = offerId,
        TenantId = tenantId,
        ConnectionId = connectionId,
        VariantId = variantId,
        PlatformCode = platformCode,
        StockMode = OfferLaneModes.Send,
        StockConfirmedState = OfferConfirmedStates.None,
        PriceConfirmedState = OfferConfirmedStates.None,
        Version = 1,
        CreatedAt = now,
        UpdatedAt = now
    };

    // A row seeded from the pipeline's own record (plan §5 F0): the desired values now (version 1), the confirmed values from
    // LastSent* as LEGACY; marks current with nothing confirmed is decision B's baseline (nothing goes until a change). Returns
    // a SEED_MISMATCH for a lane whose marks say sent while the value last confirmed is not the desired one (FS-1's trace).
    internal static IEnumerable<OfferWriteShadowDiff> SeedLegacy(OfferWriteState row, OfferDesired desired, bool stockMarkCurrent, bool priceMarkCurrent, string? lastSentCode, decimal? lastSentQuantity, decimal? lastSentSale, decimal? lastSentList, DateTimeOffset? lastSentAt, DateTimeOffset now)
    {
        var stock = OfferWriteStateMachine.Desire(OfferLane.Empty(), desired.StockMode, OfferLaneValue.Stock(desired.Quantity), desired.StockHash);
        var price = OfferWriteStateMachine.Desire(OfferLane.Empty(), desired.StockMode == OfferLaneModes.Blocked ? OfferLaneModes.Blocked : OfferLaneModes.Send, desired.PriceValue, desired.PriceHash);
        if (lastSentQuantity is { } quantity)
            stock = stock with { Confirmed = new(OfferLaneValue.Stock(quantity), OfferConfirmedStates.Legacy, OfferLaneValue.Stock(quantity) == stock.Desired ? stock.DesiredVersion : 0, lastSentCode, lastSentAt) };
        else if (stockMarkCurrent) stock = stock with { SuppressedThrough = stock.DesiredVersion };
        if (lastSentSale is { } sale)
        {
            var value = OfferLaneValue.Price(sale, lastSentList ?? sale);
            price = price with { Confirmed = new(value, OfferConfirmedStates.Legacy, value == price.Desired ? price.DesiredVersion : 0, lastSentCode, lastSentAt) };
        }
        else if (priceMarkCurrent) price = price with { SuppressedThrough = price.DesiredVersion };
        row.Code ??= lastSentCode;
        row.PriceKnown = desired.PriceKnown;
        Apply(row, stock, price, OfferWriteStateMachine.NeedsSend(stock, row.Code) || OfferWriteStateMachine.NeedsSend(price, row.Code));
        var diffs = new List<OfferWriteShadowDiff>();
        if (stockMarkCurrent && desired.StockMode == OfferLaneModes.Send && lastSentQuantity is { } sentQuantity && sentQuantity != desired.Quantity)
            diffs.Add(SeedDiff(row, "STOCK", sentQuantity.ToString("0.####", CultureInfo.InvariantCulture), stock, now));
        if (priceMarkCurrent && desired.PriceValue is { } desiredPrice && lastSentSale is { } sentSale && OfferLaneValue.Price(sentSale, lastSentList ?? sentSale) != desiredPrice)
            diffs.Add(SeedDiff(row, "PRICE", OfferLaneValue.Price(sentSale, lastSentList ?? sentSale).ToString(), price, now));
        return diffs;
    }

    private static OfferWriteShadowDiff SeedDiff(OfferWriteState row, string laneName, string legacy, OfferLane lane, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = row.TenantId,
        ConnectionId = row.ConnectionId,
        OfferId = row.OfferId,
        Kind = OfferWriteShadowDiffKinds.SeedMismatch,
        Fingerprint = $"{laneName}:seed",
        Detail = JsonSerializer.Serialize(new { lane = laneName, platform = row.PlatformCode, code = row.Code, legacyLastSent = legacy, desired = lane.Desired?.ToString(), desiredVersion = lane.DesiredVersion }),
        CreatedAt = now
    };

    // A send in flight when the row is seeded (a PRICE_INVENTORY_SYNC job in its POLL phase): its value as the line carried it.
    internal static void SeedInFlight(OfferWriteState row, Guid jobId, PriceInventoryPushLine line, DateTimeOffset submittedAt)
    {
        var stock = StockLane(row);
        var price = PriceLane(row);
        if (!line.QuantityOmitted && !line.StockHeld)
        {
            var value = OfferLaneValue.Stock(line.Quantity);
            stock = OfferWriteStateMachine.Submit(stock, jobId, value == stock.Desired ? stock.DesiredVersion : 0, value, submittedAt);
        }
        if (!line.PriceOmitted && !line.PriceHeld)
        {
            var value = OfferLaneValue.Price(line.SalePrice, line.ListPrice);
            price = OfferWriteStateMachine.Submit(price, jobId, value == price.Desired ? price.DesiredVersion : 0, value, submittedAt);
        }
        Apply(row, stock, price, OfferWriteStateMachine.NeedsSend(stock, row.Code) || OfferWriteStateMachine.NeedsSend(price, row.Code));
    }

    // ---- lanes <-> row ----

    internal static OfferLane StockLane(OfferWriteState row) => new(
        row.StockMode,
        row.StockDesired is { } desired ? OfferLaneValue.Stock(desired) : null,
        row.StockDesired is { } hash ? hash.ToString("0.####", CultureInfo.InvariantCulture) : null,
        row.StockDesiredVersion,
        null,
        row.StockInFlightJobId is { } job ? new(job, row.StockInFlightVersion ?? 0, OfferLaneValue.Stock(row.StockInFlightValue ?? 0), row.StockInFlightPhase ?? OfferInFlightPhases.Submitted, row.StockInFlightAt ?? row.UpdatedAt) : null,
        new(row.StockConfirmed is { } confirmed ? OfferLaneValue.Stock(confirmed) : null, row.StockConfirmedState, row.StockConfirmedVersion, row.StockConfirmedCode, row.StockConfirmedAt),
        row.StockSuppressedThrough,
        row.StockRefusedHash,
        row.StockOverlapPending,
        row.StockLastResult,
        row.StockLastErrorCode);

    internal static OfferLane PriceLane(OfferWriteState row) => new(
        row.StockMode == OfferLaneModes.Blocked ? OfferLaneModes.Blocked : OfferLaneModes.Send,
        row.PriceKnown && row.PriceDesiredSale is { } sale ? OfferLaneValue.Price(sale, row.PriceDesiredList ?? sale) : null,
        row.PriceDesiredHash,
        row.PriceDesiredVersion,
        row.PriceHoldReason,
        row.PriceInFlightJobId is { } job ? new(job, row.PriceInFlightVersion ?? 0, OfferLaneValue.Price(row.PriceInFlightSale ?? 0, row.PriceInFlightList ?? row.PriceInFlightSale ?? 0), row.PriceInFlightPhase ?? OfferInFlightPhases.Submitted, row.PriceInFlightAt ?? row.UpdatedAt) : null,
        new(row.PriceConfirmedSale is { } confirmedSale ? OfferLaneValue.Price(confirmedSale, row.PriceConfirmedList ?? confirmedSale) : null, row.PriceConfirmedState, row.PriceConfirmedVersion, row.PriceConfirmedCode, row.PriceConfirmedAt),
        row.PriceSuppressedThrough,
        row.PriceRefusedHash,
        row.PriceOverlapPending,
        row.PriceLastResult,
        row.PriceLastErrorCode);

    internal static void Apply(OfferWriteState row, OfferLane stock, OfferLane price, bool needsSend)
    {
        row.StockMode = stock.Mode;
        row.StockDesired = stock.Desired?.A;
        row.StockDesiredVersion = stock.DesiredVersion;
        row.StockInFlightJobId = stock.InFlight?.JobId;
        row.StockInFlightVersion = stock.InFlight?.Version;
        row.StockInFlightValue = stock.InFlight?.Value.A;
        row.StockInFlightAt = stock.InFlight?.At.ToUniversalTime();
        row.StockInFlightPhase = stock.InFlight?.Phase;
        row.StockConfirmed = stock.Confirmed.Value?.A;
        row.StockConfirmedState = stock.Confirmed.State;
        row.StockConfirmedVersion = stock.Confirmed.Version;
        row.StockConfirmedAt = stock.Confirmed.At?.ToUniversalTime();
        row.StockConfirmedCode = Short(stock.Confirmed.Code, 256);
        row.StockSuppressedThrough = stock.SuppressedThrough;
        row.StockRefusedHash = stock.RefusedHash;
        row.StockOverlapPending = stock.OverlapPending;
        row.StockLastResult = stock.LastResult;
        row.StockLastErrorCode = Short(stock.LastErrorCode, 100);
        row.PriceDesiredSale = price.Desired?.A;
        row.PriceDesiredList = price.Desired?.B;
        row.PriceDesiredHash = price.DesiredHash;
        row.PriceDesiredVersion = price.DesiredVersion;
        row.PriceHoldReason = price.HoldReason;
        row.PriceInFlightJobId = price.InFlight?.JobId;
        row.PriceInFlightVersion = price.InFlight?.Version;
        row.PriceInFlightSale = price.InFlight?.Value.A;
        row.PriceInFlightList = price.InFlight?.Value.B;
        row.PriceInFlightAt = price.InFlight?.At.ToUniversalTime();
        row.PriceInFlightPhase = price.InFlight?.Phase;
        row.PriceConfirmedSale = price.Confirmed.Value?.A;
        row.PriceConfirmedList = price.Confirmed.Value?.B;
        row.PriceConfirmedState = price.Confirmed.State;
        row.PriceConfirmedVersion = price.Confirmed.Version;
        row.PriceConfirmedAt = price.Confirmed.At?.ToUniversalTime();
        row.PriceConfirmedCode = Short(price.Confirmed.Code, 256);
        row.PriceSuppressedThrough = price.SuppressedThrough;
        row.PriceRefusedHash = price.RefusedHash;
        row.PriceOverlapPending = price.OverlapPending;
        row.PriceLastResult = price.LastResult;
        row.PriceLastErrorCode = Short(price.LastErrorCode, 100);
        row.NeedsSend = needsSend;
    }

    // ---- raw SQL over the entity's mapping ----

    private sealed record Column(string Name, PropertyInfo Property, NpgsqlDbType Type, bool Key);

    private static readonly Lazy<Column[]> Columns = new(() =>
    {
        using var model = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=model-only").Options);
        var entity = model.Model.FindEntityType(typeof(OfferWriteState))!;
        return entity.GetProperties().Where(property => property.PropertyInfo is not null).Select(property =>
        {
            var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            var dbType = type == typeof(Guid) ? NpgsqlDbType.Uuid : type == typeof(string) ? NpgsqlDbType.Text : type == typeof(decimal) ? NpgsqlDbType.Numeric
                : type == typeof(long) ? NpgsqlDbType.Bigint : type == typeof(bool) ? NpgsqlDbType.Boolean : type == typeof(DateTimeOffset) ? NpgsqlDbType.TimestampTz
                : throw new InvalidOperationException($"OfferWriteState.{property.Name}: unmapped type {type}");
            return new Column(property.GetColumnName(), property.PropertyInfo!, dbType, property.IsPrimaryKey());
        }).ToArray();
    });

    private static readonly Lazy<string> UpsertSql = new(() =>
    {
        var columns = Columns.Value;
        var names = string.Join(", ", columns.Select(column => $"\"{column.Name}\""));
        var values = string.Join(", ", columns.Select((_, index) => $"@p{index}"));
        var updates = string.Join(", ", columns.Where(column => !column.Key && column.Name is not ("TenantId" or "CreatedAt" or "Version")).Select(column => $"\"{column.Name}\" = EXCLUDED.\"{column.Name}\""));
        return $"""
            INSERT INTO inventory.offer_write_states ({names}) VALUES ({values})
            ON CONFLICT ("OfferId") DO UPDATE SET {updates}, "Version" = offer_write_states."Version" + 1
            WHERE offer_write_states."Version" = @expected AND offer_write_states."TenantId" = EXCLUDED."TenantId"
            """;
    });

    private static readonly Lazy<string> SelectSql = new(() =>
        $"""SELECT {string.Join(", ", Columns.Value.Select(column => $"\"{column.Name}\""))} FROM inventory.offer_write_states WHERE "TenantId" = @t AND "OfferId" = ANY(@ids)""");

    private static async Task<Dictionary<Guid, OfferWriteState>> ReadStatesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, Guid[] offerIds, CancellationToken token)
    {
        var rows = new Dictionary<Guid, OfferWriteState>();
        if (offerIds.Length == 0) return rows;
        await using var select = new NpgsqlCommand(SelectSql.Value, connection, transaction);
        select.Parameters.AddWithValue("t", tenantId);
        select.Parameters.AddWithValue("ids", offerIds);
        await using var reader = await select.ExecuteReaderAsync(token);
        var columns = Columns.Value;
        while (await reader.ReadAsync(token))
        {
            var row = NewRow(Guid.Empty, Guid.Empty, "", Guid.Empty, Guid.Empty, default);
            for (var index = 0; index < columns.Length; index++)
            {
                if (reader.IsDBNull(index)) { columns[index].Property.SetValue(row, null); continue; }
                object value = columns[index].Type switch
                {
                    NpgsqlDbType.Uuid => reader.GetGuid(index),
                    NpgsqlDbType.Text => reader.GetString(index),
                    NpgsqlDbType.Numeric => reader.GetDecimal(index),
                    NpgsqlDbType.Bigint => reader.GetInt64(index),
                    NpgsqlDbType.Boolean => reader.GetBoolean(index),
                    _ => reader.GetFieldValue<DateTimeOffset>(index)
                };
                columns[index].Property.SetValue(row, value);
            }
            rows[row.OfferId] = row;
        }
        return rows;
    }

    private async Task UpsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<(OfferWriteState Row, long Expected)> writes, DateTimeOffset now, CancellationToken token)
    {
        if (writes.Count == 0) return;
        var columns = Columns.Value;
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var (row, expected) in writes)
        {
            row.UpdatedAt = now.ToUniversalTime();
            row.CreatedAt = row.CreatedAt == default ? now.ToUniversalTime() : row.CreatedAt.ToUniversalTime();
            var command = new NpgsqlBatchCommand(UpsertSql.Value);
            for (var index = 0; index < columns.Length; index++)
            {
                var value = columns[index].Property.GetValue(row);
                if (value is DateTimeOffset moment) value = moment.ToUniversalTime();
                if (columns[index].Name == "Version") value = 1L;
                command.Parameters.Add(new NpgsqlParameter($"p{index}", columns[index].Type) { Value = value ?? DBNull.Value });
            }
            command.Parameters.Add(new NpgsqlParameter("expected", NpgsqlDbType.Bigint) { Value = expected });
            batch.BatchCommands.Add(command);
        }
        await using var reader = await batch.ExecuteReaderAsync(token);
        await reader.CloseAsync();
        var left = batch.BatchCommands.Cast<NpgsqlBatchCommand>().Count(command => command.RecordsAffected == 0);
        if (left > 0) Interlocked.Add(ref conflicts, left);
    }

    private static async Task InsertDiffsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<OfferWriteShadowDiff> diffs, CancellationToken token)
    {
        if (diffs.Count == 0) return;
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var diff in diffs)
        {
            var command = new NpgsqlBatchCommand("""
                INSERT INTO integration.offer_write_shadow_diffs ("Id", "TenantId", "ConnectionId", "OfferId", "JobId", "Kind", "Fingerprint", "Detail", "CreatedAt")
                VALUES (@id, @t, @c, @o, @j, @k, @f, @d, @at)
                ON CONFLICT ("TenantId", "OfferId", "Kind", "Fingerprint") DO NOTHING
                """);
            command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = diff.Id });
            command.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Uuid) { Value = diff.TenantId });
            command.Parameters.Add(new NpgsqlParameter("c", NpgsqlDbType.Uuid) { Value = diff.ConnectionId });
            command.Parameters.Add(new NpgsqlParameter("o", NpgsqlDbType.Uuid) { Value = diff.OfferId });
            command.Parameters.Add(new NpgsqlParameter("j", NpgsqlDbType.Uuid) { Value = (object?)diff.JobId ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Text) { Value = diff.Kind });
            command.Parameters.Add(new NpgsqlParameter("f", NpgsqlDbType.Text) { Value = diff.Fingerprint });
            command.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Jsonb) { Value = (object?)diff.Detail ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = diff.CreatedAt.ToUniversalTime() });
            batch.BatchCommands.Add(command);
        }
        await batch.ExecuteNonQueryAsync(token);
    }

    // Seeding writes new rows only: a row the live shadow made meanwhile stays.
    internal static async Task<(int Rows, int Diffs)> InsertNewAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<OfferWriteState> rows, IReadOnlyList<OfferWriteShadowDiff> diffs, CancellationToken token)
    {
        if (rows.Count == 0) return (0, 0);
        var columns = Columns.Value;
        var names = string.Join(", ", columns.Select(column => $"\"{column.Name}\""));
        var values = string.Join(", ", columns.Select((_, index) => $"@p{index}"));
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var row in rows)
        {
            var command = new NpgsqlBatchCommand($"""INSERT INTO inventory.offer_write_states ({names}) VALUES ({values}) ON CONFLICT ("OfferId") DO NOTHING""");
            for (var index = 0; index < columns.Length; index++)
            {
                var value = columns[index].Property.GetValue(row);
                if (value is DateTimeOffset moment) value = moment.ToUniversalTime();
                command.Parameters.Add(new NpgsqlParameter($"p{index}", columns[index].Type) { Value = value ?? DBNull.Value });
            }
            batch.BatchCommands.Add(command);
        }
        await using (var reader = await batch.ExecuteReaderAsync(token)) await reader.CloseAsync();
        var inserted = batch.BatchCommands.Cast<NpgsqlBatchCommand>().Count(command => command.RecordsAffected > 0);
        var kept = rows.Where((_, index) => batch.BatchCommands[index].RecordsAffected > 0).Select(row => row.OfferId).ToHashSet();
        var keptDiffs = diffs.Where(diff => kept.Contains(diff.OfferId)).ToList();
        await InsertDiffsAsync(connection, transaction, keptDiffs, token);
        return (inserted, keptDiffs.Count);
    }

    // The seeding pass (OfferWriteStateSeeder): new rows only, in one short transaction; a failure is the pass's to log.
    internal async Task<(int Rows, int Diffs)> SeedAsync(AppDbContext db, IReadOnlyList<OfferWriteState> rows, IReadOnlyList<OfferWriteShadowDiff> diffs, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return (0, 0);
        await using var connection = ConnectionFactory?.Invoke(db) ?? Open(db);
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(cancellationToken);
        (int Rows, int Diffs) written = default;
        await InTransactionAsync(connection, async transaction => written = await InsertNewAsync(connection, transaction, rows, diffs, cancellationToken), cancellationToken);
        return written;
    }

    private static OfferWriteState Copy(OfferWriteState row)
    {
        var copy = NewRow(row.TenantId, row.ConnectionId, row.PlatformCode ?? "", row.OfferId, row.VariantId, row.CreatedAt);
        foreach (var column in Columns.Value) column.Property.SetValue(copy, column.Property.GetValue(row));
        return copy;
    }

    // Whether a fold changed anything worth a write (the stamps of when it was written aside).
    private static bool SameState(OfferWriteState left, OfferWriteState right) =>
        Columns.Value.Where(column => column.Name is not ("UpdatedAt" or "Version" or "CreatedAt"))
            .All(column => Equals(Normalize(column.Property.GetValue(left)), Normalize(column.Property.GetValue(right))));

    private static object? Normalize(object? value) => value switch
    {
        DateTimeOffset moment => moment.ToUniversalTime(),
        decimal number => number / 1.0000000000000000000000000000m,
        _ => value
    };

    // ---- isolation ----

    private async Task GuardAsync(AppDbContext db, string what, Func<NpgsqlConnection, CancellationToken, Task> work, CancellationToken cancellationToken, TimeSpan? overall = null)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(overall ?? Timeout);
            await using var connection = ConnectionFactory?.Invoke(db) ?? Open(db);
            if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(timeout.Token);
            await work(connection, timeout.Token);
        }
        catch (Exception exception)
        {
            Interlocked.Increment(ref failures);
            logger?.LogWarning(exception, "Offer write shadow ({What}) failed after {ElapsedMs} ms; the price/stock work is not affected", what, watch.ElapsedMilliseconds);
        }
    }

    // A new connection to the caller's database, outside the caller's connection and transaction.
    private static NpgsqlConnection Open(AppDbContext db)
    {
        if (db.Database.GetConnectionString() is { Length: > 0 } connectionString) return new NpgsqlConnection(connectionString);
        if (db.Database.GetDbConnection() is ICloneable cloneable) return (NpgsqlConnection)cloneable.Clone();
        throw new InvalidOperationException("The caller's connection cannot be opened again.");
    }

    private async Task InTransactionAsync(NpgsqlConnection connection, Func<NpgsqlTransaction, Task> work, CancellationToken token)
    {
        await using var transaction = await connection.BeginTransactionAsync(token);
        // A row lock held by another writer is not waited for long: the shadow gives up instead of holding the job up.
        var statement = (int)Math.Max(200, Timeout.TotalMilliseconds);
        var settings = string.Create(CultureInfo.InvariantCulture, $"SET LOCAL lock_timeout = '{Math.Min(1000, statement)}ms'; SET LOCAL statement_timeout = '{statement}ms'");
        await using (var command = new NpgsqlCommand(settings, connection, transaction))
            await command.ExecuteNonQueryAsync(token);
        await work(transaction);
        await transaction.CommitAsync(token);
    }

    private static decimal? NullableDecimal(DbDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetDecimal(index);

    private static string? Short(string? value, int maximum) => value is null || value.Length <= maximum ? value : value[..maximum];
}
