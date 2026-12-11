using System.Collections.Concurrent;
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
// - It never touches the caller's unit of work: its own connection and transaction, raw INSERT … ON CONFLICT DO UPDATE …
//   WHERE "Version" = expected (a row another writer moved meanwhile is folded again once, then left and counted), SET LOCAL
//   lock_timeout (500 ms: in a deadlock with a connection reset the shadow is the victim) and statement_timeout.
// - In the process (Configure) it runs in the background after the caller returns, at most two at a time and 32 waiting
//   (more are dropped and counted), so it adds nothing to a job's time or lease nor to the request that switches writes on.
// - Every exception is caught and counted (Failures, Cancelled; a failure is logged at most once a minute, the counters
//   in one line every five minutes by OfferWriteShadowStartup); it never writes channel_offers (never its Version).
// - MarketplaceSync:OfferWriteModel:Shadow (default on) is read again every ten seconds: off, it runs no query at all.
internal sealed partial class OfferWriteShadow
{
    public const string SwitchKey = "MarketplaceSync:OfferWriteModel:Shadow";
    public const string TimeoutKey = "MarketplaceSync:OfferWriteModel:ShadowTimeoutMs";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SwitchRefresh = TimeSpan.FromSeconds(10);
    private const int Chunk = 500;
    private const int MaxWaiting = 32;

    private static OfferWriteShadow configured = new(enabled: true, logger: null);
    private static readonly AsyncLocal<OfferWriteShadow?> Scoped = new();
    // Where each connection's next whole-connection fold starts (a cut pass leaves another slice out each time).
    private static readonly ConcurrentDictionary<Guid, int> Rotation = new();

    // The process's shadow (Configure at start-up); a test can put its own in place for one flow (Use).
    public static OfferWriteShadow Current => Scoped.Value ?? configured;

    public static void Configure(IConfiguration configuration, ILogger? logger) => configured = ForConfiguration(configuration, logger);

    // A shadow that reads its switch from the configuration every `refresh` (the process: ten seconds).
    internal static OfferWriteShadow ForConfiguration(IConfiguration configuration, ILogger? logger, TimeSpan? refresh = null) => new(configuration, logger) { switchRefresh = refresh ?? SwitchRefresh };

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
    private readonly IConfiguration? configuration;
    private readonly bool fixedEnabled;
    private TimeSpan switchRefresh = SwitchRefresh;
    private bool enabledNow;
    // "Never": far enough back that now minus it cannot overflow.
    private long enabledReadAt = long.MinValue / 2;
    private long failures, conflicts, retried, cancelled, dropped, waiting, lastFailureLog = long.MinValue / 2;
    private readonly SemaphoreSlim gate = new(2);
    private readonly ConcurrentDictionary<Task, byte> running = new();

    // A fixed shadow (tests): runs inline unless background is asked for.
    public OfferWriteShadow(bool enabled, ILogger? logger, TimeSpan? timeout = null, bool background = false)
    {
        fixedEnabled = enabled;
        this.logger = logger;
        Timeout = timeout ?? DefaultTimeout;
        Background = background;
    }

    // The process's shadow: its switch read from the configuration as it is now, in the background.
    private OfferWriteShadow(IConfiguration configuration, ILogger? logger)
    {
        this.configuration = configuration;
        this.logger = logger;
        Timeout = TimeSpan.FromMilliseconds(Math.Clamp(configuration.GetValue(TimeoutKey, (int)DefaultTimeout.TotalMilliseconds), 200, 60_000));
        MirrorBudget = TimeSpan.FromMilliseconds(Math.Clamp(configuration.GetValue(MirrorBudgetKey, (int)DefaultMirrorBudget.TotalMilliseconds), 100, 30_000));
        Background = true;
    }

    public bool Enabled
    {
        get
        {
            if (configuration is null) return fixedEnabled;
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref enabledReadAt) >= (long)switchRefresh.TotalMilliseconds)
            {
                enabledNow = configuration.GetValue(SwitchKey, true);
                Interlocked.Exchange(ref enabledReadAt, now);
            }
            return enabledNow;
        }
    }

    public TimeSpan Timeout { get; }
    public bool Background { get; }
    // Failures caught (the timeout included), rows left after their one retry because another writer moved them, rows folded
    // again after such a move, folds cut by a cancellation, folds dropped because too many were waiting.
    public long Failures => Interlocked.Read(ref failures);
    public long Conflicts => Interlocked.Read(ref conflicts);
    public long Retried => Interlocked.Read(ref retried);
    public long Cancelled => Interlocked.Read(ref cancelled);
    public long Dropped => Interlocked.Read(ref dropped);
    // A test's hook: the connection the shadow writes with (null: a fresh one to the caller's database).
    internal Func<AppDbContext, NpgsqlConnection>? ConnectionFactory { get; init; }
    // A test's hook: runs after a fold read its rows and before it writes them (another writer moving a row meanwhile).
    internal Func<Task>? BeforeWrite { get; init; }
    // The measurement rows of the builds this shadow has seen committed (not asked of the database again while they last).
    internal OfferWriteDiffMemory DiffMemory { get; init; } = new();

    // Waits for the background folds started so far (tests, shutdown).
    internal Task DrainAsync() => Task.WhenAll(running.Keys.ToArray());

    // COD-011 (audit of 6 Dec 2026): at shutdown (a deploy) the folds still waiting or running are given `bound` to finish;
    // those that do not are cut with the process and counted here, so F1's criteria can see that the shadow missed them
    // (before, they were lost without a trace). Returns how many were cut.
    internal async Task<int> DrainAtShutdownAsync(TimeSpan bound)
    {
        var all = DrainAsync();
        await Task.WhenAny(all, Task.Delay(bound));
        var left = running.Keys.Count(task => !task.IsCompleted);
        Interlocked.Add(ref cutAtShutdown, left);
        return left;
    }

    private long cutAtShutdown;
    public long CutAtShutdown => Interlocked.Read(ref cutAtShutdown);

    // ---- entry points (called after the caller's own save) ----

    // The desired values the builds of a run computed (event 1), the address they go to (event 11), what a lost send left in
    // flight (event 9), and where the run decided whether to send, the model's decision beside the pipeline's.
    public Task RecordDesiredAsync(AppDbContext db, OfferWriteObservations? observations, CancellationToken cancellationToken)
    {
        if (!Enabled || observations is null || observations.IsEmpty) return Task.CompletedTask;
        // A whole-connection build (the catch-up pass) is read in chunks of 500: each chunk gets the timeout, at most ten of them
        // in all; each chunk commits by itself, and the next pass of the connection starts one chunk further on, so a pass cut
        // by the budget never leaves the same slice out twice running.
        var chunks = observations.Batches.Sum(batch => (batch.Items.Count + Chunk - 1) / Chunk);
        return RunAsync(db, "desired values", async (connection, token) =>
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var batch in observations.Batches.Where(batch => batch.Items.Count > 0))
            {
                var slices = batch.Items.Values.Chunk(Chunk).ToList();
                var start = slices.Count > 1 ? Rotation.AddOrUpdate(batch.ConnectionId, 1, (_, at) => at + 1) % slices.Count : 0;
                for (var index = 0; index < slices.Count; index++)
                {
                    var slice = slices[(start + index) % slices.Count];
                    var moved = await RecordDesiredChunkAsync(connection, batch, slice, now, token);
                    // A row another writer moved meanwhile is folded once more on what it holds now.
                    if (moved.Count == 0) continue;
                    Interlocked.Add(ref retried, moved.Count);
                    var left = await RecordDesiredChunkAsync(connection, batch, slice.Where(item => moved.Contains(item.OfferId)).ToArray(), now, token);
                    Interlocked.Add(ref conflicts, left.Count);
                }
            }
        }, cancellationToken, overall: Timeout * Math.Clamp(chunks, 1, 10));
    }

    // The send log rows of a price/stock job whose result the shadow has not folded yet (ShadowResult differs from Result):
    // submitted (event 3), applied (4), refused (5), uncertain (6), refused as a repeat (7), partial or not sent (8). Each
    // result is folded once; the versions a submitted line carried go on its row (StockDesiredVersion, PriceDesiredVersion).
    public Task RecordJobAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid jobId, CancellationToken cancellationToken)
    {
        if (!Enabled || jobId == Guid.Empty) return Task.CompletedTask;
        return RunAsync(db, "job results", (connection, token) => RecordJobCoreAsync(connection, tenantId, connectionId, jobId, DateTimeOffset.UtcNow, token), cancellationToken);
    }

    // Decision B when the automatic writes are switched on (event 12): every lane's current desired value never goes by itself.
    public Task RecordBaselineAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!Enabled) return Task.CompletedTask;
        return RunAsync(db, "baseline", async (connection, token) =>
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

    // What the nightly read saw (event 10): F0–F1 write the observation only, the confirmed values stay. readStartedAt (the
    // deep nightly read only, when it began): an AMBIGUOUS lane the read saw at its confirmed value after its last send is
    // trusted again (event 13, OfferWriteShadow.ReadVerify.cs); null (the default) judges nothing.
    public Task RecordObservedAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid runId, IReadOnlyList<NightlyReadRow> rows, DateTimeOffset at, CancellationToken cancellationToken,
        DateTimeOffset? readStartedAt = null)
    {
        if (!Enabled || rows.Count == 0) return Task.CompletedTask;
        var reads = readStartedAt is null ? null : VerifiableReads(rows);
        return RunAsync(db, "nightly observation", async (connection, token) =>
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
                    // F1's question: how often is a LEGACY confirmation (LastSent*) not what the marketplace holds? A lane with
                    // nothing in flight whose LEGACY value the read saw otherwise is one row per run and lane (LEGACY_VS_OBSERVED);
                    // the agreeing ones are the rows of the run whose LEGACY value equals what was seen.
                    await using var legacy = new NpgsqlCommand("""
                        INSERT INTO integration.offer_write_shadow_diffs ("Id", "TenantId", "ConnectionId", "OfferId", "JobId", "Kind", "Fingerprint", "Detail", "CreatedAt")
                        SELECT gen_random_uuid(), s."TenantId", s."ConnectionId", s."OfferId", NULL::uuid, 'LEGACY_VS_OBSERVED', 'STOCK:run:' || @run::text,
                               jsonb_build_object('lane', 'STOCK', 'legacy', s."StockConfirmed", 'observed', s."ObservedStock", 'desired', s."StockDesired", 'code', s."Code", 'platform', s."PlatformCode", 'runId', @run), now()
                        FROM inventory.offer_write_states s
                        WHERE s."TenantId" = @t AND s."ConnectionId" = @c AND s."VariantId" = ANY(@variants) AND s."ObservedRunId" = @run
                          AND s."StockConfirmedState" = 'LEGACY' AND s."StockInFlightJobId" IS NULL
                          AND s."ObservedStock" IS NOT NULL AND s."StockConfirmed" IS NOT NULL AND s."ObservedStock" <> s."StockConfirmed"
                        UNION ALL
                        SELECT gen_random_uuid(), s."TenantId", s."ConnectionId", s."OfferId", NULL::uuid, 'LEGACY_VS_OBSERVED', 'PRICE:run:' || @run::text,
                               jsonb_build_object('lane', 'PRICE', 'legacy', s."PriceConfirmedSale", 'observed', s."ObservedSale", 'desired', s."PriceDesiredSale", 'code', s."Code", 'platform', s."PlatformCode", 'runId', @run), now()
                        FROM inventory.offer_write_states s
                        WHERE s."TenantId" = @t AND s."ConnectionId" = @c AND s."VariantId" = ANY(@variants) AND s."ObservedRunId" = @run
                          AND s."PriceConfirmedState" = 'LEGACY' AND s."PriceInFlightJobId" IS NULL
                          AND s."ObservedSale" IS NOT NULL AND s."PriceConfirmedSale" IS NOT NULL AND s."ObservedSale" <> s."PriceConfirmedSale"
                        ON CONFLICT ("TenantId", "OfferId", "Kind", "Fingerprint") DO NOTHING
                        """, connection, transaction);
                    legacy.Parameters.AddWithValue("t", tenantId);
                    legacy.Parameters.AddWithValue("c", connectionId);
                    legacy.Parameters.AddWithValue("run", runId);
                    legacy.Parameters.AddWithValue("variants", chunk.Select(x => x.VariantId).ToArray());
                    await legacy.ExecuteNonQueryAsync(token);
                    if (readStartedAt is { } started && reads is not null)
                        await VerifyAmbiguousAsync(connection, transaction, tenantId, connectionId, runId, reads, chunk.Select(x => x.VariantId).ToArray(), started, at, token);
                }, token);
        }, cancellationToken, overall: Timeout * 10);
    }

    // ---- desired values and the decision comparison ----

    // One slice of a build's observations in one transaction. Returns the offers whose row another writer moved meanwhile
    // (nothing of them was written; the caller folds them once more).
    private async Task<HashSet<Guid>> RecordDesiredChunkAsync(NpgsqlConnection connection, OfferWriteObservations.Batch batch, OfferWriteObservations.Item[] items, DateTimeOffset now, CancellationToken token)
    {
        var moved = new HashSet<Guid>();
        if (items.Length == 0) return moved;
        List<OfferWriteShadowDiff> written = [];
        await InTransactionAsync(connection, async transaction =>
        {
            var rows = await ReadStatesAsync(connection, transaction, batch.TenantId, items.Select(item => item.OfferId).ToArray(), token);
            var deadline = PriceInventorySendPolicy.PollDeadline(batch.PlatformCode);
            // 9 is for a send whose job is over: a job still queued, running or retrying keeps its send in flight.
            var overdue = rows.Values.SelectMany(row => new[] { (Job: row.StockInFlightJobId, At: row.StockInFlightAt), (Job: row.PriceInFlightJobId, At: row.PriceInFlightAt) })
                .Where(x => x.Job is not null && (x.At ?? DateTimeOffset.MinValue) + deadline + OfferWriteStateMachine.InFlightGrace <= now)
                .Select(x => x.Job!.Value).Distinct().ToArray();
            var active = await ActiveJobsAsync(connection, transaction, overdue, token);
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
                // 9: a send whose window and grace passed without a result, and whose job is over, is given up.
                if (stock.InFlight is not { } stockFlight || !active.Contains(stockFlight.JobId)) stock = OfferWriteStateMachine.TimedOut(stock, now, deadline);
                if (price.InFlight is not { } priceFlight || !active.Contains(priceFlight.JobId)) price = OfferWriteStateMachine.TimedOut(price, now, deadline);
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
            if (BeforeWrite is { } beforeWrite) await beforeWrite();
            moved = await UpsertAsync(connection, transaction, writes, now, token);
            // A lasting condition gives the same row every build: only the rows this process has not seen committed go to the database.
            written = DiffMemory.Unwritten(diffs.Where(diff => !moved.Contains(diff.OfferId)));
            await InsertDiffsAsync(connection, transaction, written, token);
        }, token);
        // Remembered only once the transaction committed (a failed or rolled back fold is tried again).
        DiffMemory.Remember(written);
        return moved;
    }

    // Of the given jobs, those still queued, running or retrying.
    private static async Task<HashSet<Guid>> ActiveJobsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid[] jobIds, CancellationToken token)
    {
        var active = new HashSet<Guid>();
        if (jobIds.Length == 0) return active;
        await using var select = new NpgsqlCommand("""SELECT "Id" FROM integration.jobs WHERE "Id" = ANY(@ids) AND "Status" = ANY(@active)""", connection, transaction);
        select.Parameters.AddWithValue("ids", jobIds);
        select.Parameters.AddWithValue("active", new[] { "PENDING", "LEASED", "RETRY_SCHEDULED" });
        await using var reader = await select.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) active.Add(reader.GetGuid(0));
        return active;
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
        // Both agree not to send, but only because LEGACY (the pipeline's LastSent*) is trusted: counted apart for F1.
        if (!legacyStock && !stockDue && IdleOnLegacy(stock, item.Code))
            yield return Diff(batch, item, OfferWriteShadowDiffKinds.IdleOnLegacy, "STOCK", "LEGACY_EQUALS_DESIRED", stock, row, now);
        if (!legacyPrice && !priceDue && IdleOnLegacy(price, item.Code))
            yield return Diff(batch, item, OfferWriteShadowDiffKinds.IdleOnLegacy, "PRICE", "LEGACY_EQUALS_DESIRED", price, row, now);
    }

    // A lane that could send and is quiet only because its LEGACY value equals the desired one.
    private static bool IdleOnLegacy(OfferLane lane, string code) =>
        lane.InFlight is null && lane.Confirmed.State == OfferConfirmedStates.Legacy && OfferWriteStateMachine.MaySend(lane)
        && lane.Confirmed.Value == lane.Desired && string.Equals(lane.Confirmed.Code, code, StringComparison.Ordinal);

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

    private sealed record SendRow(Guid Id, Guid OfferId, string Barcode, decimal? NewQuantity, decimal? NewSalePrice, decimal? NewListPrice,
        string Result, string? ErrorCode, long? StockDesiredVersion, long? PriceDesiredVersion, DateTimeOffset CreatedAt,
        DateTimeOffset? CompletedAt);

    private async Task RecordJobCoreAsync(NpgsqlConnection connection, Guid tenantId, Guid connectionId, Guid jobId, DateTimeOffset now, CancellationToken token)
    {
        var sendRows = await ReadUnfoldedSendRowsAsync(connection, null, tenantId, jobId, token);
        // A row whose offer another writer moved meanwhile is folded once more; still moved, it stays unmarked for the job's next run.
        for (var attempt = 0; attempt < 2 && sendRows.Count > 0; attempt++)
        {
            var left = new List<SendRow>();
            foreach (var chunk in sendRows.Chunk(Chunk))
                left.AddRange(await RecordJobChunkAsync(connection, tenantId, connectionId, jobId, chunk, now, token));
            var offers = left.Select(row => row.OfferId).Distinct().Count();
            if (attempt == 0) Interlocked.Add(ref retried, offers);
            else Interlocked.Add(ref conflicts, offers);
            sendRows = left;
        }
    }

    // The job's send log rows whose current result the model has not folded yet (ShadowResult differs from Result).
    private static async Task<List<SendRow>> ReadUnfoldedSendRowsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid tenantId, Guid jobId, CancellationToken token)
    {
        var sendRows = new List<SendRow>();
        await using var select = new NpgsqlCommand("""
            SELECT "Id", "OfferId", "Barcode", "NewQuantity", "NewSalePrice", "NewListPrice", "Result", "ErrorCode", "StockDesiredVersion", "PriceDesiredVersion", "CreatedAt", "CompletedAt"
            FROM integration.price_stock_send_log
            WHERE "TenantId" = @t AND "JobId" = @j AND "ShadowResult" IS DISTINCT FROM "Result"
            ORDER BY "CreatedAt", "Id"
            """, connection, transaction);
        select.Parameters.AddWithValue("t", tenantId);
        select.Parameters.AddWithValue("j", jobId);
        await using var reader = await select.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            sendRows.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), NullableDecimal(reader, 3), NullableDecimal(reader, 4), NullableDecimal(reader, 5), reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetInt64(8), reader.IsDBNull(9) ? null : reader.GetInt64(9),
                reader.GetFieldValue<DateTimeOffset>(10), reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11)));
        return sendRows;
    }

    // One slice of a job's unfolded send log rows in one transaction; each row folded is marked with the result it carried
    // (ShadowResult), so the same result is never folded twice. Returns the rows of offers another writer moved meanwhile.
    private async Task<List<SendRow>> RecordJobChunkAsync(NpgsqlConnection connection, Guid tenantId, Guid connectionId, Guid jobId, SendRow[] chunk, DateTimeOffset now, CancellationToken token)
    {
        var left = new List<SendRow>();
        await InTransactionAsync(connection, async transaction => left = (await FoldJobChunkAsync(connection, transaction, tenantId, connectionId, jobId, chunk, now, FoldOptions.Background, token)).Left, token);
        return left;
    }

    // The fold itself, in the transaction it is given: the shadow's own (a background fold) or the price/stock pipeline's (F1's
    // mirror, OfferWriteShadow.Mirror.cs). Left: the rows not folded (another writer moved their offer, or the job's lock was
    // not free for a mirror); Diverged: the measurement rows written for a mirror whose model value differs from LastSent*.
    private sealed record FoldOutcome(List<SendRow> Left, int Folded, int Diverged);

    // Verdicts: lanes of a line the marketplace took one of while the line's one result row says refused (Pazarama's separate
    // price and stock requests). CompareLegacy: the offer's LastSent* were saved in this very transaction, so the model's
    // confirmed value can be held against them.
    private sealed record FoldOptions(IReadOnlyDictionary<Guid, OfferLaneVerdict>? Verdicts, bool InPipelineTransaction)
    {
        public static readonly FoldOptions Background = new(null, false);
    }

    private async Task<FoldOutcome> FoldJobChunkAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, Guid connectionId, Guid jobId, SendRow[] chunk, DateTimeOffset now, FoldOptions options, CancellationToken token)
    {
        // Two folds of the same job (its submit's and its poll's) never fold a row twice: one at a time per job, and only
        // the rows still unfolded with the result read. The pipeline's own transaction never waits for it (a deadlock with
        // a background fold waiting for the rows this transaction wrote): its rows are left for the background fold.
        if (options.InPipelineTransaction)
        {
            await using var attempt = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction);
            attempt.Parameters.AddWithValue("key", $"offer-write-shadow:{jobId:N}");
            if (await attempt.ExecuteScalarAsync(token) is not true) return new(chunk.ToList(), 0, 0);
        }
        else
        {
            await using var serialize = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction);
            serialize.Parameters.AddWithValue("key", $"offer-write-shadow:{jobId:N}");
            await serialize.ExecuteNonQueryAsync(token);
        }
        var pending = new HashSet<(Guid, string)>();
        await using (var still = new NpgsqlCommand("""SELECT "Id", "Result" FROM integration.price_stock_send_log WHERE "Id" = ANY(@ids) AND "ShadowResult" IS DISTINCT FROM "Result" """, connection, transaction))
        {
            still.Parameters.AddWithValue("ids", chunk.Select(row => row.Id).ToArray());
            await using var reader = await still.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) pending.Add((reader.GetGuid(0), reader.GetString(1)));
        }
        chunk = chunk.Where(row => pending.Contains((row.Id, row.Result))).ToArray();
        if (chunk.Length == 0) return new([], 0, 0);
        var offerIds = chunk.Select(row => row.OfferId).Distinct().ToArray();
        var states = await ReadStatesAsync(connection, transaction, tenantId, offerIds, token);
        var marks = await ReadLegacyAsync(connection, transaction, tenantId, offerIds, token);
        var mixedCurrency = await MixedCurrencyOffersAsync(connection, transaction, tenantId, connectionId, chunk, token);
        var working = new Dictionary<Guid, (OfferWriteState Original, OfferWriteState Row)>();
        var diffs = new List<OfferWriteShadowDiff>();
        var versions = new List<(Guid Id, long? Stock, long? Price)>();
        // Per offer, whether this fold applied a value to a lane: fresh (the model confirms what LastSent* now holds) or stale
        // (an older send after a newer one: the model keeps the newer value on purpose, OUT_OF_ORDER_RESULT counts it).
        var applied = new Dictionary<Guid, (int Stock, int Price)>();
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
            // Option E compares a price only when every recent price send of the offer went in one currency.
            var priceComparable = !mixedCurrency.Contains(send.OfferId);
            switch (send.Result)
            {
                case PriceStockSendResults.Submitted:
                    if (carriesStock)
                    {
                        // The overlap is still measured when both sends carry one value (sameValue: how often the pipeline sends a value twice).
                        if (stock.InFlight is { } other && other.JobId != jobId)
                            diffs.Add(JobDiff(tenantId, connectionId, send, jobId, OfferWriteShadowDiffKinds.ShadowInflightOverlap, "STOCK", $"other job {other.JobId}", stock, now: at, sameValue: OfferLaneValue.Same(other.Value, stockValue)));
                        stockVersion = stock.Desired == stockValue ? stock.DesiredVersion : stockVersion ?? 0;
                        stock = OfferWriteStateMachine.Submit(stock, jobId, stockVersion.Value, stockValue, send.CreatedAt);
                    }
                    if (carriesPrice)
                    {
                        if (price.InFlight is { } other && other.JobId != jobId)
                        {
                            var same = priceComparable && OfferLaneValue.Same(other.Value, priceValue);
                            diffs.Add(JobDiff(tenantId, connectionId, send, jobId, OfferWriteShadowDiffKinds.ShadowInflightOverlap, "PRICE", $"other job {other.JobId}", price, now: at, sameValue: same));
                        }
                        priceVersion = price.Desired == priceValue ? price.DesiredVersion : priceVersion ?? 0;
                        price = OfferWriteStateMachine.Submit(price, jobId, priceVersion.Value, priceValue, send.CreatedAt, priceComparable);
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
                        if (marks.TryGetValue(send.OfferId, out var mark) && mark.StockMarkCurrent && stock.Desired != stockValue)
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
                    else if (options.Verdicts is not null && options.Verdicts.TryGetValue(send.OfferId, out var verdict))
                    {
                        // Pazarama took one of the line's two requests and refused the other: the line's one result row says refused,
                        // the pipeline recorded the accepted part as sent (LastSent*), so the model confirms it too.
                        if (carriesStock) stock = verdict.StockTaken ? AppliedWithDiff(stock, "STOCK", stockVersion, stockValue) : OfferWriteStateMachine.Rejected(stock, jobId, stockValue, send.ErrorCode);
                        if (carriesPrice) price = verdict.PriceTaken ? AppliedWithDiff(price, "PRICE", priceVersion, priceValue) : OfferWriteStateMachine.Rejected(price, jobId, priceValue, send.ErrorCode);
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
                var stale = version is { } carried && lane.Confirmed.Version is { } confirmedVersion && carried < confirmedVersion && lane.Confirmed.State != OfferConfirmedStates.None;
                if (stale) diffs.Add(JobDiff(tenantId, connectionId, send, jobId, OfferWriteShadowDiffKinds.OutOfOrderResult, laneName, $"v{version}<v{lane.Confirmed.Version}", lane, at));
                var before = applied.GetValueOrDefault(send.OfferId);
                var kind = stale ? AppliedStale : AppliedFresh;
                applied[send.OfferId] = laneName == "STOCK" ? (Math.Max(before.Stock, kind), before.Price) : (before.Stock, Math.Max(before.Price, kind));
                return OfferWriteStateMachine.Applied(lane, jobId, version, value, send.Barcode, at, laneName != "PRICE" || priceComparable);
            }
        }
        // F1: the pipeline saved LastSent* in this very transaction, so what the model now confirms is held against them.
        if (options.InPipelineTransaction)
            foreach (var (offerId, lanes) in applied)
                if (working.TryGetValue(offerId, out var held) && marks.TryGetValue(offerId, out var legacy))
                    diffs.AddRange(MirrorDiffs(tenantId, connectionId, jobId, offerId, held.Row, legacy, lanes, now));
        var moved = await UpsertAsync(connection, transaction, working.Values.Where(pair => !SameState(pair.Original, pair.Row)).Select(pair => (pair.Row, pair.Original.Version)).ToList(), now, token);
        var written = diffs.Where(diff => !moved.Contains(diff.OfferId)).ToList();
        await InsertDiffsAsync(connection, transaction, written, token);
        // A row of an offer without a state row is marked too: the seeding pass starts that offer from its LastSent*.
        var versionOf = versions.ToDictionary(version => version.Id);
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var send in chunk.Where(send => !moved.Contains(send.OfferId)))
        {
            var version = versionOf.GetValueOrDefault(send.Id);
            var command = new NpgsqlBatchCommand(version.Id == Guid.Empty
                ? """UPDATE integration.price_stock_send_log SET "ShadowResult" = @r WHERE "Id" = @id AND "Result" = @r"""
                : """UPDATE integration.price_stock_send_log SET "ShadowResult" = @r, "StockDesiredVersion" = @s, "PriceDesiredVersion" = @p WHERE "Id" = @id AND "Result" = @r""");
            command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = send.Id });
            command.Parameters.Add(new NpgsqlParameter("r", NpgsqlDbType.Text) { Value = send.Result });
            if (version.Id != Guid.Empty)
            {
                command.Parameters.Add(new NpgsqlParameter("s", NpgsqlDbType.Bigint) { Value = (object?)version.Stock ?? DBNull.Value });
                command.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Bigint) { Value = (object?)version.Price ?? DBNull.Value });
            }
            batch.BatchCommands.Add(command);
        }
        if (batch.BatchCommands.Count > 0) await batch.ExecuteNonQueryAsync(token);
        return new(chunk.Where(send => moved.Contains(send.OfferId)).ToList(), batch.BatchCommands.Count, written.Count(diff => diff.Kind == OfferWriteShadowDiffKinds.MirrorDiverged));
    }

    // sameValue (an overlap only): whether the two sends carry one value (option E, plan of 11 Dec 2026).
    private static OfferWriteShadowDiff JobDiff(Guid tenantId, Guid connectionId, SendRow send, Guid jobId, string kind, string laneName, string reason, OfferLane lane, DateTimeOffset now, bool? sameValue = null)
    {
        var detail = JsonSerializer.SerializeToNode(new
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
        })!.AsObject();
        if (sameValue is { } same) detail["sameValue"] = same;
        return new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            OfferId = send.OfferId,
            JobId = jobId,
            Kind = kind,
            Fingerprint = Short($"{laneName}:{jobId:N}:{send.Result}", 200)!,
            Detail = detail.ToJsonString(),
            CreatedAt = now
        };
    }

    // Offers of the chunk whose price sends of the last day went in more than one currency: their prices cannot be compared as
    // numbers (option E stays off for their price lane). Read only when the chunk carries a price.
    private static async Task<HashSet<Guid>> MixedCurrencyOffersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, Guid connectionId, SendRow[] chunk, CancellationToken token)
    {
        var mixed = new HashSet<Guid>();
        var priced = chunk.Where(send => send.NewSalePrice is not null).ToList();
        if (priced.Count == 0) return mixed;
        await using var select = new NpgsqlCommand("""
            SELECT "OfferId" FROM integration.price_stock_send_log
            WHERE "TenantId" = @t AND "ConnectionId" = @c AND "OfferId" = ANY(@offers) AND "CreatedAt" >= @since AND "NewSalePrice" IS NOT NULL
            GROUP BY "OfferId" HAVING count(DISTINCT upper("Currency")) > 1
            """, connection, transaction);
        select.Parameters.AddWithValue("t", tenantId);
        select.Parameters.AddWithValue("c", connectionId);
        select.Parameters.AddWithValue("offers", priced.Select(send => send.OfferId).Distinct().ToArray());
        select.Parameters.AddWithValue("since", priced.Min(send => send.CreatedAt).ToUniversalTime().AddDays(-1));
        await using var reader = await select.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) mixed.Add(reader.GetGuid(0));
        return mixed;
    }

    // What the pipeline's own record (channel_offers) holds for an offer: whether its stock mark names the current projection
    // and the values it last confirmed (LastSent*) with the address they are for.
    private sealed record LegacyValues(bool StockMarkCurrent, long? StockMark, string? Code, decimal? Quantity, decimal? Sale, decimal? List);

    private static async Task<Dictionary<Guid, LegacyValues>> ReadLegacyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId, Guid[] offerIds, CancellationToken token)
    {
        var marks = new Dictionary<Guid, LegacyValues>();
        await using var select = new NpgsqlCommand("""
            SELECT o."Id", o."LastStockProjectionVersion", i."ProjectionVersion", o."LastSentCode", o."LastSentQuantity", o."LastSentSalePrice", o."LastSentListPrice"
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
            marks[reader.GetGuid(0)] = new(mark is not null && mark == projection, mark, reader.IsDBNull(3) ? null : reader.GetString(3), NullableDecimal(reader, 4), NullableDecimal(reader, 5), NullableDecimal(reader, 6));
        }
        return marks;
    }

    private const int AppliedFresh = 1;
    private const int AppliedStale = 2;

    // F1's measurement: a lane this fold applied a value to must hold what LastSent* holds now (the pipeline saved them in the
    // same transaction): the value and the address it is for. A stale result (an older send after a newer one) is left out: the
    // model keeps the newer value on purpose and OUT_OF_ORDER_RESULT counts it.
    private static IEnumerable<OfferWriteShadowDiff> MirrorDiffs(Guid tenantId, Guid connectionId, Guid jobId, Guid offerId, OfferWriteState row, LegacyValues legacy, (int Stock, int Price) lanes, DateTimeOffset now)
    {
        if (lanes.Stock == AppliedFresh && !(row.StockConfirmed == legacy.Quantity && string.Equals(row.StockConfirmedCode, legacy.Code, StringComparison.Ordinal)))
            yield return MirrorDiff("STOCK", row.StockConfirmed, row.StockConfirmedCode, legacy.Quantity, legacy.Code);
        if (lanes.Price == AppliedFresh && !(row.PriceConfirmedSale == legacy.Sale && row.PriceConfirmedList == (legacy.List ?? legacy.Sale) && string.Equals(row.PriceConfirmedCode, legacy.Code, StringComparison.Ordinal)))
            yield return MirrorDiff("PRICE", row.PriceConfirmedSale, row.PriceConfirmedCode, legacy.Sale, legacy.Code);

        OfferWriteShadowDiff MirrorDiff(string lane, decimal? model, string? modelCode, decimal? legacyValue, string? legacyCode) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            OfferId = offerId,
            JobId = jobId,
            Kind = OfferWriteShadowDiffKinds.MirrorDiverged,
            Fingerprint = $"{lane}:{jobId:N}",
            Detail = JsonSerializer.Serialize(new
            {
                lane,
                platform = row.PlatformCode,
                model = model?.ToString("0.####", CultureInfo.InvariantCulture),
                modelCode,
                legacy = legacyValue?.ToString("0.####", CultureInfo.InvariantCulture),
                legacyCode,
                modelState = lane == "STOCK" ? row.StockConfirmedState : row.PriceConfirmedState
            }),
            CreatedAt = now
        };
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
    internal static IEnumerable<OfferWriteShadowDiff> SeedLegacy(OfferWriteState row, OfferDesired desired, bool stockMarkCurrent,
        bool priceMarkCurrent, string? lastSentCode, decimal? lastSentQuantity, decimal? lastSentSale, decimal? lastSentList,
        DateTimeOffset? lastSentAt, DateTimeOffset now)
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
        row.PriceInFlightJobId is { } job
            ? new(job, row.PriceInFlightVersion ?? 0,
                OfferLaneValue.Price(row.PriceInFlightSale ?? 0, row.PriceInFlightList ?? row.PriceInFlightSale ?? 0), row.PriceInFlightPhase
                ?? OfferInFlightPhases.Submitted, row.PriceInFlightAt ?? row.UpdatedAt)
            : null,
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

    // Returns the offers whose row another writer moved since it was read (the WHERE "Version" = expected left it as it is).
    private static async Task<HashSet<Guid>> UpsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<(OfferWriteState Row, long Expected)> writes, DateTimeOffset now, CancellationToken token)
    {
        if (writes.Count == 0) return [];
        // Row locks are taken in one order (by offer), so two writers of the same offers (the mirror in the pipeline's
        // transaction, the background fold) wait for each other instead of locking each other out.
        writes = [.. writes.OrderBy(write => write.Row.OfferId)];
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
        return writes.Where((_, index) => batch.BatchCommands[index].RecordsAffected == 0).Select(write => write.Row.OfferId).ToHashSet();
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

    // Inline (a test's shadow) or, in the process, in the background after the caller returns: the connection is taken from
    // the caller's settings now, the fold runs on its own with its own timeout, never on the caller's token or time.
    private Task RunAsync(AppDbContext db, string what, Func<NpgsqlConnection, CancellationToken, Task> work, CancellationToken cancellationToken, TimeSpan? overall = null)
    {
        var source = Source(db);
        if (!Background) return GuardAsync(source, what, work, cancellationToken, overall);
        if (Interlocked.Increment(ref waiting) > MaxWaiting)
        {
            Interlocked.Decrement(ref waiting);
            Interlocked.Increment(ref dropped);
            return Task.CompletedTask;
        }
        var task = Task.Run(async () =>
        {
            try
            {
                await gate.WaitAsync();
                try { await GuardAsync(source, what, work, CancellationToken.None, overall); }
                finally { gate.Release(); }
            }
            finally { Interlocked.Decrement(ref waiting); }
        });
        running.TryAdd(task, 0);
        _ = task.ContinueWith(done => running.TryRemove(done, out _), TaskScheduler.Default);
        return Task.CompletedTask;
    }

    private async Task GuardAsync(Func<NpgsqlConnection> source, string what, Func<NpgsqlConnection, CancellationToken, Task> work, CancellationToken cancellationToken, TimeSpan? overall)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(overall ?? Timeout);
            await using var connection = source();
            if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(timeout.Token);
            await work(connection, timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller was cancelled (a job stopped): counted, not logged each time.
            Interlocked.Increment(ref cancelled);
        }
        catch (Exception exception)
        {
            Interlocked.Increment(ref failures);
            // At most one warning a minute; the five-minute summary counts the rest (OfferWriteShadowStartup).
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref lastFailureLog);
            if (now - last >= 60_000 && Interlocked.CompareExchange(ref lastFailureLog, now, last) == last)
                logger?.LogWarning(exception, "Offer write shadow ({What}) failed after {ElapsedMs} ms; the price/stock work is not affected", what, watch.ElapsedMilliseconds);
        }
    }

    // The way to a new connection to the caller's database, outside the caller's connection and transaction, taken while the
    // caller's context is still alive.
    private Func<NpgsqlConnection> Source(AppDbContext db)
    {
        if (ConnectionFactory is { } factory) return () => factory(db);
        if (db.Database.GetConnectionString() is { Length: > 0 } connectionString) return () => new NpgsqlConnection(connectionString);
        if (db.Database.GetDbConnection() is ICloneable cloneable)
        {
            var clone = (NpgsqlConnection)cloneable.Clone();
            return () => clone;
        }
        throw new InvalidOperationException("The caller's connection cannot be opened again.");
    }

    private static NpgsqlConnection Open(AppDbContext db)
    {
        if (db.Database.GetConnectionString() is { Length: > 0 } connectionString) return new NpgsqlConnection(connectionString);
        if (db.Database.GetDbConnection() is ICloneable cloneable) return (NpgsqlConnection)cloneable.Clone();
        throw new InvalidOperationException("The caller's connection cannot be opened again.");
    }

    private async Task InTransactionAsync(NpgsqlConnection connection, Func<NpgsqlTransaction, Task> work, CancellationToken token)
    {
        await using var transaction = await connection.BeginTransactionAsync(token);
        // A row lock held by another writer is waited for half a second at most: the shadow gives up (in a deadlock with a
        // connection reset it is the victim) instead of holding anyone up.
        var statement = (int)Math.Max(200, Timeout.TotalMilliseconds);
        var settings = string.Create(CultureInfo.InvariantCulture, $"SET LOCAL lock_timeout = '{Math.Min(500, statement)}ms'; SET LOCAL statement_timeout = '{statement}ms'");
        await using (var command = new NpgsqlCommand(settings, connection, transaction))
            await command.ExecuteNonQueryAsync(token);
        await work(transaction);
        await transaction.CommitAsync(token);
    }

    private static decimal? NullableDecimal(DbDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetDecimal(index);

    private static string? Short(string? value, int maximum) => value is null || value.Length <= maximum ? value : value[..maximum];
}
