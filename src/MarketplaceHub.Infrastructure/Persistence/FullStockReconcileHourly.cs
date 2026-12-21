using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Stok ve Fiyat Kontrolü" more often than once a day (plan of 5 Dec 2026, phase S1): an hourly cycle of a SHADOW or DIFF
// schedule (FullStockReconcileCycles.Hourly). It reads like the nightly run (FullStockReconcileNightly.ReadAsync, with its own
// deadline) and then, in one save:
//   K9: the previous hourly cycle's sends are judged by this read (the nightly proof's classification, final);
//   K2-K6: each different variant is decided (HourlyReconcilePolicy.Decide) from what the send log, the order and return
//       lines, the order read and the earlier cycles' lines say;
//   K7: a read with far fewer listings than the last one, or more differences than the cap, sends nothing;
//   DIFF sends the variants decided "send" through the normal plan (the nightly price rules unchanged) and reads no proof;
//   SHADOW ("Saatlik Gölge") sends nothing and records what it would have sent.
// Only lines of variants the read found different or unknown are written (no "same" lines); the decisions are their outcomes.
// The read keeps its "same" results beside its rows, never as rows; once the plan is saved they go too (DropSameRowsAsync,
// PRF-011).
internal static class FullStockReconcileHourly
{
    // How many earlier trusted reads K5's streak and K2's previous cycle look at.
    private const int HistoryDepth = 6;

    internal static TimeSpan ReadDeadline(IConfiguration configuration, string platformCode) => HourlyReconcilePolicy.ReadDeadline(platformCode,
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:Hourly:ReadDeadlineMinutes", HourlyReconcilePolicy.DefaultReadDeadlineMinutes), 2, 120),
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:Hourly:HepsiburadaReadDeadlineMinutes", HourlyReconcilePolicy.DefaultHepsiburadaReadDeadlineMinutes), 2, 120));

    private static int MaxDiffOffers(IConfiguration configuration) =>
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:Hourly:MaxDiffOffers", HourlyReconcilePolicy.DefaultMaxDiffOffers), 0, 100_000);

    private static double MaxDiffShare(IConfiguration configuration) =>
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:Hourly:MaxDiffShare", HourlyReconcilePolicy.DefaultMaxDiffShare), 0, 1);

    private static int MinDiffCap(IConfiguration configuration) =>
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:Hourly:MinDiffCap", HourlyReconcilePolicy.DefaultMinDiffCap), 0, 100_000);

    // K7: the cycle sends nothing and ends now, saying why (Breaker, and the detail in PauseReason). Never a full send.
    internal static async Task<JobExecutionResult?> StopAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection? connection, string breaker, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        run.Breaker = breaker;
        run.PauseReason = reason.Length > 500 ? reason[..500] : reason;
        FullStockReconcileNightly.SetPhase(run, FullStockReconcilePhases.Done, now);
        // A cycle whose read failed or could not be trusted is one more failed cycle in a row; a cap stop read well.
        if (!HourlyBreakers.ReadTrusted(breaker)) await RecordHealthAsync(db, run, breaker, run.PauseReason, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return await FullStockReconcileRuns.CompleteAsync(db, run, connection, now, cancellationToken);
    }

    // K7's "three failed cycles in a row" through the existing failing-read record: the hourly cycles keep their own sync
    // cursor (HealthCursor); its consecutive failures make the issue sync open the "art arda başarısız" problem record at three
    // (OperationalIssueSync, with its Görüldü rules and bell), and the next trusted read resets it, which closes the record.
    // breaker null: the read was trusted.
    internal const string HealthCursor = "STOCK_CHECK_HOURLY";

    private static async Task RecordHealthAsync(AppDbContext db, FullStockReconcileRun run, string? breaker, string? reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var at = now.ToUniversalTime();
        var cursor = await db.SyncCursors.SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && x.ResourceType == HealthCursor, cancellationToken);
        if (cursor is null)
        {
            if (breaker is null) return;
            cursor = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = run.TenantId, ConnectionId = run.ConnectionId, ResourceType = HealthCursor, Version = 1 };
            db.SyncCursors.Add(cursor);
        }
        cursor.LastAttemptAt = at;
        if (breaker is null)
        {
            SyncCursorWrites.MarkSuccess(cursor, at);
            cursor.ConsecutiveFailureCount = 0;
            return;
        }
        cursor.ConsecutiveFailureCount++;
        var error = $"{breaker}: {reason}";
        cursor.LastError = error.Length > 1024 ? error[..1024] : error;
        cursor.LastErrorAt = at;
    }

    private static readonly string[] NotLines = [NightlyReadKinds.Same, MarketplaceComparisonOutcomes.PassiveOffer, MarketplaceComparisonOutcomes.SecondListing, MarketplaceComparisonOutcomes.NotApproved, MarketplaceComparisonOutcomes.Unmatched];

    // The plan of an hourly cycle from its complete read. Null: the run moved to SEND and the caller sends now.
    internal static async Task<JobExecutionResult?> PlanAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileRun run,
        PlatformConnection connection, MarketplaceComparisonRun comparison, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var connectionId = run.ConnectionId;
        // The plan, its lines and SEND are one save; lines of a round cut before it are written again.
        if (await db.FullStockReconcileLines.AnyAsync(x => x.TenantId == tenantId && x.RunId == run.Id, cancellationToken))
            await db.FullStockReconcileLines.Where(x => x.TenantId == tenantId && x.RunId == run.Id).ExecuteDeleteAsync(cancellationToken);
        var readStart = comparison.StartedAt ?? comparison.CreatedAt;

        var rows = await FullStockReconcileNightly.ReadRowsAsync(db, tenantId, comparison.Id, cancellationToken);
        var candidates = await CandidatesAsync(db, tenantId, connectionId, cancellationToken);
        var selection = NightlyDiffPolicy.Select(rows, candidates);
        var byVariant = rows.Where(row => row.Outcome != MarketplaceComparisonOutcomes.SecondListing).GroupBy(row => row.VariantId).ToDictionary(group => group.Key, group => group.First());
        NightlyReadCell? Cell(Guid variantId, string field) => byVariant.TryGetValue(variantId, out var row) ? row.Cells.FirstOrDefault(cell => cell.Field == field) : null;
        var different = selection.Choices.Where(choice => choice.Kind == NightlyReadKinds.Different).ToList();
        var diffIds = different.Select(choice => choice.VariantId).ToArray();

        // K7, before anything is judged by this read: far fewer listings than the last read that tripped no breaker (a low read
        // is never its own baseline), or more differences than the cap (the owner decides).
        string? breaker = null;
        string? breakerNote = null;
        var lastListings = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Id != run.Id && x.ListingsRead != null && x.Breaker == null && x.CreatedAt <= run.CreatedAt)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => x.ListingsRead).FirstOrDefaultAsync(cancellationToken);
        if (HourlyReconcilePolicy.ListingsDropped(comparison.ListingsRead, lastListings))
        {
            breaker = HourlyBreakers.ListingsDrop;
            breakerNote = $"Okunan ilan {comparison.ListingsRead:N0}, son güvenilir okumada {lastListings:N0}.";
        }
        else if (HourlyReconcilePolicy.OverCap(different.Count, candidates.Count, MaxDiffOffers(configuration), MaxDiffShare(configuration), MinDiffCap(configuration)))
        {
            breaker = HourlyBreakers.DiffCap;
            breakerNote = $"{different.Count:N0} teklifte fark bulundu; tavan {HourlyReconcilePolicy.DiffCap(candidates.Count, MaxDiffOffers(configuration), MaxDiffShare(configuration), MinDiffCap(configuration)):N0}. Bu tur hiçbir şey göndermedi; farklar onayınızı bekliyor.";
        }
        // K9: only a read that tripped no breaker is the proof of what the previous cycle sent; otherwise the proof waits for
        // the next one.
        if (breaker is null) await JudgePreviousAsync(db, run, connection, comparison, now, cancellationToken);

        // K2-K5: the facts of every different variant, as of now.
        var readEnd = ReadEnd(comparison, now);
        var inputs = different.Select(choice => new HourlyInput(choice.VariantId, Cell(choice.VariantId, MarketplaceComparisonFields.Stock)?.Panel, Cell(choice.VariantId, MarketplaceComparisonFields.Stock)?.Marketplace,
            Cell(choice.VariantId, MarketplaceComparisonFields.SalePrice)?.Panel, Cell(choice.VariantId, MarketplaceComparisonFields.ListPrice)?.Panel, choice.StockDiff, choice.PriceDiff)).ToList();
        var order = diffIds.Length == 0 ? new OrderSync(false, false, false) : await OrderSyncAsync(db, tenantId, connectionId, readEnd, now, cancellationToken);
        var factsOf = await FactsAsync(db, run, inputs, readStart, order.Fresh, now, cancellationToken);
        // A raise held back only by the order sync is parked (judged again in this run once the sync caught up) when the
        // connection's order flow is alive and the wait is not over; everything else is decided and goes now, as before.
        var parks = breaker is null && order.Alive && HourlyReconcilePolicy.OrderSyncRecheckAt(readEnd, now) is not null;

        var decisions = new Dictionary<Guid, string>();
        var notes = new Dictionary<Guid, string>();
        foreach (var choice in selection.Choices)
        {
            var variantId = choice.VariantId;
            var panel = Cell(variantId, MarketplaceComparisonFields.Stock)?.Panel;
            var market = Cell(variantId, MarketplaceComparisonFields.Stock)?.Marketplace;
            var facts = factsOf.GetValueOrDefault(variantId) ?? new HourlyFacts(false, 0, false, false, false);
            var decision = HourlyReconcilePolicy.Decide(choice, panel, market, facts);
            if (parks && choice.Kind == NightlyReadKinds.Different && HourlyReconcilePolicy.WaitsOnlyForOrderSync(choice, panel, market, facts))
            {
                decision = HourlyDecisions.WaitOrderSync;
                notes[variantId] = HourlyReconcilePolicy.ParkedNote;
            }
            else if (decision == HourlyDecisions.WaitConfirmation) notes[variantId] = HourlyReconcilePolicy.WaitNote(panel, market, facts);
            decisions[variantId] = decision;
        }

        var shadow = run.Mode == FullStockReconcileModes.Shadow;
        var parked = decisions.Values.Any(decision => decision == HourlyDecisions.WaitOrderSync);
        var sendIds = decisions.Where(x => x.Value == HourlyDecisions.Send).Select(x => x.Key).ToList();
        // What DIFF sends (and SHADOW would send): the normal plan of the variants decided "send", with every composer exclusion.
        var plan = breaker is not null || sendIds.Count == 0 ? EmptyPlan : await FullStockReconcileRuns.PlanAsync(db, tenantId, connection, cancellationToken, sendIds, fulfilledPrice: IsHepsiburada(connection));
        var sends = !shadow && breaker is null && plan.Units.Count > 0;
        var (held, heldReason) = sends ? await FullStockReconcileRuns.ScheduledHoldsAsync(db, tenantId, connection, plan, configuration, now, cancellationToken) : ([], null);
        var planned = plan.Lines.Select(line => line.VariantId).ToHashSet();

        if (breaker != HourlyBreakers.ListingsDrop)
            await WriteLinesAsync(db, run, selection, byVariant, decisions, notes, shadow, breaker is not null, planned, now, cancellationToken);
        run.ListingsRead = comparison.ListingsRead;
        run.SameCount = selection.Count(NightlyReadKinds.Same);
        // K7's cap counted the round's differences once, here; the parked raises' later judgement does not count them again.
        run.DiffCount = different.Count;
        run.DiffStockCount = different.Count(choice => choice.StockDiff);
        run.DiffPriceCount = different.Count(choice => choice.PriceDiff);
        run.UnreadableNotSendableCount = selection.Count(NightlyReadKinds.UnreadableNotSendable);
        run.WouldSendCount = breaker is null ? plan.Lines.Count : sendIds.Count;
        var tally = FullStockReconcileNightly.Tally(run.OutcomeJson);
        foreach (var code in new[] { HourlyDecisions.WaitConfirmation, HourlyDecisions.InFlight, HourlyDecisions.Damped, HourlyDecisions.UnreadableHeld })
            tally[code] = decisions.Values.Count(decision => decision == code);
        if (decisions.Values.Count(decision => decision == HourlyDecisions.RefusedHeld) is > 0 and var refusedHeld) tally[HourlyDecisions.RefusedHeld] = refusedHeld;
        // A parked raise waits for confirmation until its judgement.
        tally[HourlyDecisions.WaitConfirmation] += decisions.Values.Count(decision => decision == HourlyDecisions.WaitOrderSync);
        run.OutcomeJson = JsonSerializer.Serialize(tally);
        if (breaker is not null) return await StopAsync(db, run, connection, breaker, breakerNote!, now, cancellationToken);
        // A trusted read ends the connection's run of failed cycles (K7's problem record closes on its own).
        await RecordHealthAsync(db, run, null, null, now, cancellationToken);
        // SEND walks the first pass's plan (none in SHADOW); at its end the parked raises are judged (ParkedAsync).
        if (sends || parked)
        {
            FullStockReconcileNightly.SetPlan(run, sends ? plan : EmptyPlan, held, heldReason);
            FullStockReconcileNightly.SetPhase(run, FullStockReconcilePhases.Send, now);
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }
        FullStockReconcileNightly.SetPhase(run, FullStockReconcilePhases.Done, now);
        await db.SaveChangesAsync(cancellationToken);
        // A whole, trusted read with nothing open: the nightly open-differences record closes (it never opens here).
        if (comparison.Status == MarketplaceComparisonStatuses.Completed && comparison.Scope == MarketplaceComparisonPolicy.ScopeAll && HourlyReconcilePolicy.ClearsOpenDiff(selection))
            await FullStockReconcileIssues.CloseByHourlyAsync(db, run, now, cancellationToken);
        return await FullStockReconcileRuns.CompleteAsync(db, run, connection, now, cancellationToken);
    }

    private static readonly FullStockReconcileRuns.Plan EmptyPlan = new([], [], [], []);

    // PRF-011: an hourly read compared every listing (~3,400 a connection on live, 7 Dec 2026) and wrote a row for each, most
    // of them "same", only to delete those once the plan was saved. Its "same" results serve only the read itself (its
    // second listings, "Pazaryerinde Yok", the counts) and this cycle's plan: the difference set (a candidate without a result
    // is NO_ROW, never "same") and K9's judgement of the previous cycle by this read. The read now keeps them beside its rows,
    // one compact record per page (MarketplaceComparisonSameLedger), never as rows; every reader takes both, so the counts,
    // the plan and the sends are what they were. Once the plan is saved (the phase is past READ and the plan was claimed, so
    // it is never planned again), nothing reads them: the next cycle judges by its own read, the lines carry what K2-K5 look
    // back at, and the sends go by the plan. They go now; their count stays on the read (Same) and the run (SameCount). The
    // deep run's read keeps every row (a SHADOW night's proof reads it again for its gate).
    // MarketplaceSync:FullStockReconcile:Hourly:KeepSameRows = true: an hourly read writes its "same" rows and keeps them, as
    // before PRF-011.
    // Best effort: the plan is saved and goes on whatever happens here. The delete runs under its own short time limit, not
    // the job's token (a shutdown does not turn a saved plan into a failed turn; the turn stops at its next step as it did
    // before); a failure (a lock, a timeout, a deadlock with a reset) is logged and the retention removes them later.
    internal static readonly TimeSpan DropSameRowsTimeLimit = TimeSpan.FromSeconds(10);

    internal static bool KeepsSameRows(IConfiguration? configuration) => configuration?.GetValue("MarketplaceSync:FullStockReconcile:Hourly:KeepSameRows", false) ?? false;

    internal static async Task DropSameRowsAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileRun run, Guid comparisonId)
    {
        if (run.Cycle != FullStockReconcileCycles.Hourly || run.Phase is null or FullStockReconcilePhases.Read || KeepsSameRows(configuration)) return;
        try
        {
            using var limit = new CancellationTokenSource(DropSameRowsTimeLimit);
            await db.MarketplaceComparisonSamePages.Where(x => x.TenantId == run.TenantId && x.RunId == comparisonId).ExecuteDeleteAsync(limit.Token);
            // A read written before PRF-011's second step (or while KeepSameRows was set) has them as rows.
            await db.MarketplaceComparisonRows
                .Where(x => x.TenantId == run.TenantId && x.RunId == comparisonId && x.Outcome == MarketplaceComparisonOutcomes.Same)
                .ExecuteDeleteAsync(limit.Token);
        }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception) || exception is OperationCanceledException)
        {
            (db.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance).CreateLogger(typeof(FullStockReconcileHourly))
                .LogWarning(exception, "Hourly check {RunId}: the read's same rows were not removed; the plan goes on and the retention removes them later", run.Id);
        }
    }

    private static bool IsHepsiburada(PlatformConnection connection) => string.Equals(connection.PlatformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase);

    // The read's end (the order sync's reference, K2): its completion, else its start, else now.
    private static DateTimeOffset ReadEnd(MarketplaceComparisonRun comparison, DateTimeOffset now) => comparison.CompletedAt ?? comparison.StartedAt ?? now;

    // What the read saw of a different variant (the values K2-K5 judge by).
    private sealed record HourlyInput(Guid VariantId, decimal? PanelStock, decimal? MarketStock, decimal? PanelSale, decimal? PanelList, bool StockDiff, bool PriceDiff);

    // K2-K5's facts of the given variants as of now: K3 from the send log and the offer, K5 and K2's "seen before" from the
    // connection's earlier trusted reads, K2's order activity from the margin before the read on, and the order sync given.
    private static async Task<Dictionary<Guid, HourlyFacts>> FactsAsync(AppDbContext db, FullStockReconcileRun run, IReadOnlyList<HourlyInput> inputs, DateTimeOffset readStart, bool fresh, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (inputs.Count == 0) return [];
        var tenantId = run.TenantId;
        var connectionId = run.ConnectionId;
        var ids = inputs.Select(input => input.VariantId).Distinct().ToArray();
        // The connection's earlier trusted reads, newest first: their lines (K2's previous cycle, K5's proofs).
        var trusted = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Id != run.Id && x.ListingsRead != null && x.CreatedAt <= run.CreatedAt
                && (x.Breaker == null || x.Breaker == HourlyBreakers.DiffCap) && (x.Status == FullStockReconcilePolicy.Completed || x.Status == FullStockReconcilePolicy.Incomplete))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => x.Id).Take(HistoryDepth).ToListAsync(cancellationToken);
        var history = trusted.Count == 0 ? [] : await db.FullStockReconcileLines.AsNoTracking()
            .Where(x => x.TenantId == tenantId && trusted.Contains(x.RunId) && ids.Contains(x.VariantId))
            .Select(x => new { x.RunId, x.VariantId, x.Outcome, x.PanelStockAtRead, x.MarketStockAtRead, x.PanelSaleAtRead, x.PanelListAtRead }).ToListAsync(cancellationToken);
        var historyBy = history.GroupBy(x => (x.RunId, x.VariantId)).ToDictionary(group => group.Key, group => group.First());
        List<HourlyHistoryLine?> HistoryOf(Guid variantId) => trusted.Select(runId => historyBy.TryGetValue((runId, variantId), out var line)
            ? new HourlyHistoryLine(line.Outcome, line.PanelStockAtRead, line.MarketStockAtRead, line.PanelSaleAtRead, line.PanelListAtRead) : null).ToList();

        // K3: the send log's last row of each variant and its offer's last confirmed send.
        var windowStart = HourlyReconcilePolicy.InFlightWindowStart(now, readStart).ToUniversalTime();
        var lookback = (now - HourlyReconcilePolicy.UnresolvedLookback).ToUniversalTime();
        var lastLogs = (await db.PriceStockSendLogs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.VariantId) && x.CreatedAt >= lookback)
                .Select(x => new { x.VariantId, x.CreatedAt, x.Result, x.ErrorCode, x.ErrorMessage, x.Trigger, x.Barcode, x.NewQuantity, x.NewSalePrice, x.NewListPrice }).ToListAsync(cancellationToken))
            .GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.OrderBy(x => x.CreatedAt).Last());
        // What the marketplace refused in a run that paused and was then ended (by the sweep or the owner) is not sent again by
        // the next cycles: that would send the refused batch once more by itself (RefusedSendPolicy; Decide keeps a decrease going).
        // One run of a connection is open at a time, so a full-check send between a run's start and its end is that run's.
        var endedRuns = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == FullStockReconcilePolicy.Cancelled && x.PausedAt != null && x.CompletedAt >= lookback)
            .Select(x => new { x.CreatedAt, x.CompletedAt }).ToListAsync(cancellationToken);
        // F4: the offer's last confirmation and whether a send is on its way come from its model row (OfferConfirmed), LastSent*
        // only for an offer without one. A send on its way counts as a send now (the window start), as a SUBMITTED log row does.
        var offers = await db.ChannelOffers.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.VariantId) && x.Status == "ACTIVE")
            .Select(x => new { x.Id, x.VariantId, x.LastSentAt }).ToListAsync(cancellationToken);
        var model = await OfferConfirmedReader.RowsAsync(db, tenantId, offers.Select(x => x.Id), cancellationToken);
        // Review of 20 Dec 2026: a send on its way counts only while its job is still queued, running or retrying (a stale record
        // of a job that is over never holds the variant back hour after hour).
        var inFlightJobs = model.Values.SelectMany(row => new[] { row.StockInFlightJobId, row.PriceInFlightJobId }).OfType<Guid>().Distinct().ToArray();
        var activeJobs = inFlightJobs.Length == 0 ? new HashSet<Guid>() : (await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && inFlightJobs.Contains(x.Id) && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled))
            .Select(x => x.Id).ToListAsync(cancellationToken)).ToHashSet();
        var lastSent = offers.Select(x => (x.VariantId, At: LastSendAt(model.GetValueOrDefault(x.Id), x.LastSentAt, activeJobs, now)))
            .GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.Max(x => x.At));
        // K2: order activity of the variants from the margin before the read on.
        var activity = await ActivityAsync(db, tenantId, connectionId, ids, readStart - MarketplaceComparisonPolicy.OrderActivityMargin, cancellationToken);

        var facts = new Dictionary<Guid, HourlyFacts>();
        foreach (var input in inputs)
        {
            var past = HistoryOf(input.VariantId);
            lastLogs.TryGetValue(input.VariantId, out var log);
            facts[input.VariantId] = new HourlyFacts(
                HourlyReconcilePolicy.InFlight(log?.CreatedAt, log?.Result, lastSent.GetValueOrDefault(input.VariantId), windowStart),
                HourlyReconcilePolicy.NotReflectedStreak(past, input.PanelStock, input.PanelSale, input.PanelList),
                fresh, activity.Contains(input.VariantId), HourlyReconcilePolicy.SeenBefore(past.FirstOrDefault(), input.PanelStock, input.MarketStock),
                log is { Trigger: PriceStockSendTriggers.FullReconcile } && RefusedSendPolicy.IsExplicit(log.Result, log.ErrorCode, log.ErrorMessage)
                    && endedRuns.Any(ended => log.CreatedAt >= ended.CreatedAt && log.CreatedAt <= ended.CompletedAt)
                    && RefusedSendPolicy.SameValues(new(log.Result, log.ErrorCode, log.ErrorMessage, log.Barcode, log.NewQuantity, log.NewSalePrice, log.NewListPrice),
                        input.StockDiff, input.PriceDiff, input.PanelStock, input.PanelSale, input.PanelList));
        }
        return facts;
    }

    // K3's last send of an offer (F4): its model row's latest confirmation, or now while a send of it is on a job still queued,
    // running or retrying; LastSentAt for an offer without a model row.
    internal static DateTimeOffset? LastSendAt(OfferWriteState? row, DateTimeOffset? legacyAt, IReadOnlySet<Guid> activeJobs, DateTimeOffset now) =>
        row is null ? legacyAt
        : row.StockInFlightJobId is { } stockJob && activeJobs.Contains(stockJob) || row.PriceInFlightJobId is { } priceJob && activeJobs.Contains(priceJob) ? now
        : OfferConfirmed.Model(row).At;

    // K2, at the end of the first pass's sends (FullStockReconcileNightly.SendEndedAsync): the run's parked raises. While the
    // order sync has not caught up and the wait is not over, the round looks again later with a light probe only (the same
    // job, re-armed); then each parked raise is judged from scratch (K3, K5, order activity, the order sync now) by the
    // values its read saw, and those decided "send" go as a further batch of this run (planned like the first pass, with
    // every composer exclusion and WithholdAtSendAsync at the send). Null: no parked raise (the run ends as before).
    internal static async Task<JobExecutionResult?> ParkedAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileRun run,
        PlatformConnection connection, DateTimeOffset now, string correlationId, Guid? roundJobId, CancellationToken cancellationToken)
    {
        var parked = await db.FullStockReconcileLines.Where(x => x.TenantId == run.TenantId && x.RunId == run.Id && x.Outcome == HourlyDecisions.WaitOrderSync).ToListAsync(cancellationToken);
        if (parked.Count == 0) return null;
        var comparison = run.ReadComparisonRunId is { } readId
            ? await db.MarketplaceComparisonRuns.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.Id == readId, cancellationToken)
            : null;
        var readStart = comparison?.StartedAt ?? comparison?.CreatedAt ?? run.CreatedAt;
        var readEnd = comparison is null ? run.CreatedAt : ReadEnd(comparison, now);
        var order = await OrderSyncAsync(db, run.TenantId, run.ConnectionId, readEnd, now, cancellationToken);
        if (!order.Fresh && order.Alive && HourlyReconcilePolicy.OrderSyncRecheckAt(readEnd, now) is { } recheckAt)
        {
            // Nothing judged yet; what the round settled before (the previous batch's answer) is kept.
            await db.SaveChangesAsync(cancellationToken);
            const string waiting = "Saatlik kontrol: pazaryerinde stok panelden az; yükseltmeden önce okumadan sonraki sipariş okuması bekleniyor.";
            if (roundJobId is null)
            {
                await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, recheckAt, now, roundJobId, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return JobExecutionResult.SuccessWithNote("FULL_STOCK_HOURLY_ORDER_SYNC_WAIT", waiting);
            }
            var delay = recheckAt - now;
            return JobExecutionResult.Continue(waiting, delay > TimeSpan.FromSeconds(1) ? delay : TimeSpan.FromSeconds(1));
        }

        var inputs = parked.Select(line => (Line: line, Choice: new NightlyDiffChoice(line.VariantId, NightlyReadKinds.Different, line.DiffFields, null)))
            .Select(x => new HourlyInput(x.Line.VariantId, x.Line.PanelStockAtRead, x.Line.MarketStockAtRead, x.Line.PanelSaleAtRead, x.Line.PanelListAtRead, x.Choice.StockDiff, x.Choice.PriceDiff)).ToList();
        var factsOf = await FactsAsync(db, run, inputs, readStart, order.Fresh, now, cancellationToken);
        var shadow = run.Mode == FullStockReconcileModes.Shadow;
        var tally = FullStockReconcileNightly.Tally(run.OutcomeJson);
        tally[HourlyDecisions.WaitConfirmation] = Math.Max(0, tally.GetValueOrDefault(HourlyDecisions.WaitConfirmation) - parked.Count);
        var released = new List<FullStockReconcileLine>();
        foreach (var line in parked)
        {
            var facts = factsOf[line.VariantId];
            var decision = HourlyReconcilePolicy.Decide(new NightlyDiffChoice(line.VariantId, NightlyReadKinds.Different, line.DiffFields, null), line.PanelStockAtRead, line.MarketStockAtRead, facts);
            line.UpdatedAt = now;
            if (decision == HourlyDecisions.Send)
            {
                released.Add(line);
                continue;
            }
            line.Outcome = decision;
            line.OutcomeNote = decision == HourlyDecisions.WaitConfirmation ? HourlyReconcilePolicy.WaitNote(line.PanelStockAtRead, line.MarketStockAtRead, facts) : null;
            tally[decision] = tally.GetValueOrDefault(decision) + 1;
        }

        var plan = released.Count == 0 ? EmptyPlan : await FullStockReconcileRuns.PlanAsync(db, run.TenantId, connection, cancellationToken, released.Select(line => line.VariantId).ToList(), fulfilledPrice: IsHepsiburada(connection));
        var planned = plan.Lines.Select(line => line.VariantId).ToHashSet();
        foreach (var line in released)
        {
            (line.Outcome, line.OutcomeNote) = shadow ? (HourlyDecisions.WouldSend, null)
                : planned.Contains(line.VariantId) ? ((string?)null, (string?)null)
                : (NightlyReconcileOutcomes.NotSentExcluded, "Gönderim planına alınmadı (bağ, teklif ya da kod gönderilebilir değil).");
        }
        run.WouldSendCount = (run.WouldSendCount ?? 0) + plan.Lines.Count;
        run.OutcomeJson = JsonSerializer.Serialize(tally);
        run.UpdatedAt = now; run.BumpVersion();
        if (!shadow && plan.Units.Count > 0)
        {
            var (held, heldReason) = await FullStockReconcileRuns.ScheduledHoldsAsync(db, run.TenantId, connection, plan, configuration, now, cancellationToken);
            FullStockReconcileNightly.AppendPlan(run, plan, held, heldReason);
            await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, now, now, roundJobId, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return JobExecutionResult.SuccessWithNote("FULL_STOCK_HOURLY_RAISES_PLANNED", $"Saatlik kontrol: sipariş okuması yetişti; {plan.Lines.Count} stok yükseltmesi gönderilecek.");
        }
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    private static async Task WriteLinesAsync(AppDbContext db, FullStockReconcileRun run, NightlyDiffSelection selection, IReadOnlyDictionary<Guid, NightlyReadRow> byVariant, IReadOnlyDictionary<Guid, string> decisions,
        IReadOnlyDictionary<Guid, string> notes, bool shadow, bool stopped, IReadOnlySet<Guid> planned, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var chosen = selection.Choices.Where(choice => !NotLines.Contains(choice.Kind)).ToList();
        if (chosen.Count == 0) return;
        var ids = chosen.Select(choice => choice.VariantId).ToArray();
        var offers = (await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && ids.Contains(x.VariantId))
            .Select(x => new { x.VariantId, x.Id, x.PriceVersion, x.Status }).ToListAsync(cancellationToken))
            .GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.OrderBy(x => x.Status == "ACTIVE" ? 0 : 1).First());
        var versions = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.LocationCode == "MAIN" && ids.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, x => x.ProjectionVersion, cancellationToken);
        foreach (var choice in chosen)
        {
            var variantId = choice.VariantId;
            byVariant.TryGetValue(variantId, out var row);
            NightlyReadCell? Cell(string field) => row?.Cells.FirstOrDefault(cell => cell.Field == field);
            offers.TryGetValue(variantId, out var offer);
            var decision = decisions.GetValueOrDefault(variantId, HourlyDecisions.NotSent);
            var (outcome, note) = choice.Kind switch
            {
                NightlyReadKinds.UnreadableNotSendable => (NightlyReconcileOutcomes.NotSendable, choice.Note),
                NightlyReadKinds.Skipped => (NightlyReconcileOutcomes.SkippedBySend, choice.Note),
                _ when decision == HourlyDecisions.Send => shadow ? (HourlyDecisions.WouldSend, choice.Note)
                    : stopped ? (HourlyDecisions.BreakerHeld, choice.Note)
                    : planned.Contains(variantId) ? ((string?)null, choice.Note)
                    : (NightlyReconcileOutcomes.NotSentExcluded, (string?)"Gönderim planına alınmadı (bağ, teklif ya da kod gönderilebilir değil)."),
                _ when decision == HourlyDecisions.NotSent => ((string?)null, choice.Note),
                _ when notes.TryGetValue(variantId, out var why) => (decision, choice.Note is { Length: > 0 } read ? $"{why} {read}" : why),
                _ => (decision, choice.Note)
            };
            db.FullStockReconcileLines.Add(new FullStockReconcileLine
            {
                Id = Guid.CreateVersion7(),
                TenantId = run.TenantId,
                RunId = run.Id,
                ConnectionId = run.ConnectionId,
                VariantId = variantId,
                OfferId = offer?.Id,
                DiffFields = choice.DiffFields,
                ReadOutcome = choice.Kind,
                PanelStockAtRead = Cell(MarketplaceComparisonFields.Stock)?.Panel,
                MarketStockAtRead = Cell(MarketplaceComparisonFields.Stock)?.Marketplace,
                PanelSaleAtRead = Cell(MarketplaceComparisonFields.SalePrice)?.Panel,
                MarketSaleAtRead = Cell(MarketplaceComparisonFields.SalePrice)?.Marketplace,
                PanelListAtRead = Cell(MarketplaceComparisonFields.ListPrice)?.Panel,
                MarketListAtRead = Cell(MarketplaceComparisonFields.ListPrice)?.Marketplace,
                ProjectionVersionAtRead = versions.TryGetValue(variantId, out var version) ? version : null,
                PriceVersionAtRead = offer?.PriceVersion,
                Outcome = outcome,
                OutcomeNote = note is { Length: > 500 } ? note[..500] : note,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
    }

    // K9: the previous run whose read tripped no breaker (a stopped cycle sent nothing), when it is an hourly DIFF cycle that
    // sent, has its sent lines judged by this read (the nightly proof's rules, as its final read). Its streak of "not
    // reflected" feeds K5. Called only for a trusted read.
    private static async Task JudgePreviousAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection connection, MarketplaceComparisonRun proof, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var previous = await db.FullStockReconcileRuns
            .Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && x.Id != run.Id && x.CreatedAt <= run.CreatedAt && x.Breaker == null && x.Status != FullStockReconcilePolicy.Cancelled)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        if (previous is not { Cycle: FullStockReconcileCycles.Hourly, Mode: FullStockReconcileModes.Diff, Status: FullStockReconcilePolicy.Completed or FullStockReconcilePolicy.Incomplete }) return;
        if (!await db.FullStockReconcileLines.AnyAsync(x => x.TenantId == run.TenantId && x.RunId == previous.Id && x.Outcome == null, cancellationToken)) return;
        await FullStockReconcileNightly.ClassifyAsync(db, previous, connection, proof, final: true, now, cancellationToken);
    }

    // The race between the read and the send (K2), on the batch as built now, for every line whatever its difference: a line
    // whose stock would go out above the marketplace stock the read saw (or unknown there) on a variant that had an order, a
    // cancellation or a return since the read began (within the margin) is withheld from the batch; its line waits for
    // confirmation again (the price of such a line waits with it: the composer has no stock-only hold per line). Returns the
    // variants withheld.
    internal static async Task<HashSet<Guid>> WithholdAtSendAsync(AppDbContext db, FullStockReconcileRun run, IReadOnlyList<PriceInventoryPushLine> built, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (run.Cycle != FullStockReconcileCycles.Hourly || built.Count == 0) return [];
        var outgoing = built.Where(line => !line.QuantityOmitted).GroupBy(line => line.VariantId).ToDictionary(group => group.Key, group => group.Max(line => line.Quantity));
        var ids = outgoing.Keys.ToArray();
        var lines = await db.FullStockReconcileLines.Where(x => x.TenantId == run.TenantId && x.RunId == run.Id && ids.Contains(x.VariantId) && x.Outcome == null).ToListAsync(cancellationToken);
        var raising = lines.Where(line => line.MarketStockAtRead is not { } market || outgoing[line.VariantId] > market).ToList();
        if (raising.Count == 0) return [];
        var readStart = run.ReadComparisonRunId is { } readId
            ? await db.MarketplaceComparisonRuns.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.Id == readId).Select(x => x.StartedAt ?? x.CreatedAt).SingleOrDefaultAsync(cancellationToken)
            : run.CreatedAt;
        var activity = await ActivityAsync(db, run.TenantId, run.ConnectionId, raising.Select(line => line.VariantId).ToArray(), readStart - MarketplaceComparisonPolicy.OrderActivityMargin, cancellationToken);
        var withheld = new HashSet<Guid>();
        foreach (var line in raising.Where(line => activity.Contains(line.VariantId)))
        {
            line.Outcome = HourlyDecisions.WaitConfirmation;
            line.OutcomeNote = "Okumadan sonra bu bedende sipariş, iptal ya da iade geldi; stok yükseltilmedi, bir sonraki turda yeniden bakılır.";
            line.UpdatedAt = now;
            withheld.Add(line.VariantId);
        }
        if (withheld.Count == 0) return withheld;
        var tally = FullStockReconcileNightly.Tally(run.OutcomeJson);
        tally[HourlyDecisions.WaitConfirmation] = tally.GetValueOrDefault(HourlyDecisions.WaitConfirmation) + withheld.Count;
        run.OutcomeJson = JsonSerializer.Serialize(tally);
        return withheld;
    }

    // The connection's active offers on a non-draft card (the read's difference set is chosen from them).
    private static async Task<List<Guid>> CandidatesAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        await (from offer in db.ChannelOffers.AsNoTracking()
               join variant in db.ProductVariants.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
               join product in db.Products.AsNoTracking() on new { variant.TenantId, variant.ProductId } equals new { product.TenantId, ProductId = product.Id }
               where offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.Status == "ACTIVE" && product.Status != ProductStatus.Draft
               select offer.VariantId).Distinct().ToListAsync(cancellationToken);

    // Variants with an order, a cancellation or a return on this connection since the given time.
    internal static async Task<HashSet<Guid>> ActivityAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid[] variantIds, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var start = since.ToUniversalTime();
        var orders = await (from orderLine in db.OrderLines.AsNoTracking()
                            join order in db.Orders.AsNoTracking() on new { orderLine.TenantId, Id = orderLine.OrderId } equals new { order.TenantId, order.Id }
                            where orderLine.TenantId == tenantId && order.ConnectionId == connectionId && orderLine.VariantId != null && variantIds.Contains(orderLine.VariantId.Value)
                                && (order.OrderedAt >= start || orderLine.CancelledAt >= start || orderLine.CancelSeenAt >= start)
                            select orderLine.VariantId!.Value).Distinct().ToListAsync(cancellationToken);
        var returns = await (from returnLine in db.ReturnLines.AsNoTracking()
                             join claim in db.ReturnClaims.AsNoTracking() on new { returnLine.TenantId, Id = returnLine.ClaimId } equals new { claim.TenantId, claim.Id }
                             join orderLine in db.OrderLines.AsNoTracking() on new { returnLine.TenantId, Id = returnLine.OrderLineId } equals new { orderLine.TenantId, orderLine.Id }
                             where returnLine.TenantId == tenantId && claim.ConnectionId == connectionId && orderLine.VariantId != null && variantIds.Contains(orderLine.VariantId.Value)
                                 && (claim.CreatedAt >= start || claim.DecidedAt >= start || claim.LastRemoteModifiedAt >= start)
                             select orderLine.VariantId!.Value).Distinct().ToListAsync(cancellationToken);
        return [.. orders, .. returns];
    }

    // The connection's order sync as K2 reads it. Fresh: HourlyReconcilePolicy.OrderSyncFresh, both paths from the read's end
    // (an order read begun after it and finished, or healthy notifications past their grace with none waiting). Alive: the
    // connection reads orders, has an order cursor, and its last order read succeeded recently without failures since
    // (HourlyReconcilePolicy.OrderFlowAlive); only then is a raise parked for the sync. A light probe: two or three small
    // reads, the webhook state only once the grace has passed.
    private sealed record OrderSync(bool Alive, bool Fresh, bool ReadsOrders);

    private static async Task<OrderSync> OrderSyncAsync(AppDbContext db, Guid tenantId, Guid connectionId, DateTimeOffset readEnd, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var readsOrders = await db.ConnectionSyncPolicies.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "ORDERS" && x.Enabled, cancellationToken);
        if (!readsOrders) return new(false, false, false);
        var cursor = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == OrderFreshnessGatePolicy.OrderReadCursor)
            .Select(x => new { x.LastAttemptAt, x.LastSuccessAt, x.ConsecutiveFailureCount }).SingleOrDefaultAsync(cancellationToken);
        if (cursor is null) return new(false, false, true);
        var alive = HourlyReconcilePolicy.OrderFlowAlive(true, cursor.LastSuccessAt, cursor.ConsecutiveFailureCount, now);
        if (OrderFreshnessGatePolicy.OrdersReadAfter(readEnd, cursor.LastAttemptAt, cursor.LastSuccessAt)) return new(alive, true, true);
        if (!OrderFreshnessGatePolicy.NotificationGraceElapsed(readEnd, now) || !await ScheduledJobProducer.WebhookHealthyAsync(db, tenantId, connectionId, now, cancellationToken)) return new(alive, false, true);
        var notificationsPending = await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && (x.JobType == MarketplaceJobTypes.WebhookIngest || x.JobType == MarketplaceJobTypes.ShopifyWebhookIngest || x.JobType == MarketplaceJobTypes.HepsiburadaWebhookIngest)
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken);
        return new(alive, HourlyReconcilePolicy.OrderSyncFresh(true, readEnd, cursor.LastAttemptAt, cursor.LastSuccessAt, now, webhookHealthy: true, notificationsPending), true);
    }
}
