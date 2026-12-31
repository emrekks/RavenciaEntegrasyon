using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// Nightly "read, compare, send the differences, prove" (plan of 2 Dec 2026, §1, phases A2 and A3): the phases of a SHADOW or
// DIFF run of "Stok ve Fiyat Kontrolü", walked by the run's own rounds (PriceStockService.FullStockChainAsync).
// READ: a Pazaryeri Karşılaştırması of the stock and the prices (Purpose NIGHTLY_READ, opened by the round, never by the
//   owner's gate); a read that fails, is cut, runs past its deadline or matches too little makes the run send in full
//   (FallbackReason) as a FULL run would.
// PLAN (same round, one save): the difference set (NightlyDiffPolicy) goes through the normal plan (PlanAsync(only: …)), so
//   every composer exclusion, PTT AVM's whole products, the scheduled run's price guard apply unchanged; the
//   lines (full_stock_reconcile_lines) and the read's counts are written with the plan. SHADOW sends the full plan as a FULL
//   run does (byte for byte) and only counts what DIFF would send; neither sends a variant two nights in a row did
//   not list (owner, 25 Dec 2026: FullStockReconcileNotListed; PTT AVM's products still go whole); DIFF sends its difference set (nothing when empty).
// SEND: unchanged. Its end goes to VERIFY_WAIT instead of completing the run (a fallback run completes as FULL does).
// VERIFY: a second read (Purpose NIGHTLY_VERIFY) VerifyDelay after the last batch's answer; each line is classified
//   (NightlyVerifyPolicy); a line that may still be on its way waits for one more read (VerifyRetry later, at most
//   VerifyAttempts reads). Then DONE: the counts, and the run completes as before (Eksik Bitti and Eksikleri Gönder unchanged).
// Every phase is rebuilt from the run's stored fields (comparison ids, VerifyDueAt), so the watchdog's round picks it up.
internal static class FullStockReconcileNightly
{
    internal static readonly TimeSpan ReadRecheck = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly (IReadOnlyCollection<Guid> Held, string? Reason) NoHolds = ([], null);

    // KARAR (plan §1.1): a read that has not finished in 60 minutes falls back.
    internal static TimeSpan ReadDeadline(IConfiguration configuration) =>
        TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:ReadDeadlineMinutes", 60), 5, 360));

    // KARAR (plan §4.2): the proof read 15 minutes after the last batch's answer, one more 30 minutes later, at most two.
    internal static TimeSpan VerifyDelay(IConfiguration configuration) =>
        TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:VerifyDelayMinutes", 15), 0, 240));

    internal static TimeSpan VerifyRetry(IConfiguration configuration) =>
        TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:VerifyRetryMinutes", 30), 1, 240));

    internal static int VerifyAttempts(IConfiguration configuration) =>
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:VerifyAttempts", 2), 1, 5);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }

    internal static MarketplaceComparisonService Comparisons(AppDbContext db, IConfiguration configuration, DateTimeOffset now) => new(db, new FixedClock(now), configuration);

    // A round of a run outside its SEND phase. Null: the run moved to SEND in this round and the caller sends now.
    internal static Task<JobExecutionResult?> RoundAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileRun run,
        PlatformConnection connection, DateTimeOffset now, string correlationId, Guid? roundJobId, CancellationToken cancellationToken) =>
        run.Phase switch
        {
            FullStockReconcilePhases.Read => ReadAsync(db, configuration, run, connection, now, correlationId, roundJobId, cancellationToken),
            FullStockReconcilePhases.VerifyWait => VerifyWaitAsync(db, configuration, run, connection, now, correlationId, roundJobId, cancellationToken),
            FullStockReconcilePhases.Verify => VerifyAsync(db, configuration, run, connection, now, correlationId, roundJobId, cancellationToken),
            // DONE written but the run not yet completed (a cut between the two): complete it now.
            FullStockReconcilePhases.Done => CompleteAsync(db, run, connection, now, cancellationToken),
            _ => Task.FromResult<JobExecutionResult?>(null)
        };

    private static async Task<JobExecutionResult?> CompleteAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection connection, DateTimeOffset now, CancellationToken cancellationToken) =>
        await FullStockReconcileRuns.CompleteAsync(db, run, connection, now, cancellationToken);

    internal static void SetPhase(FullStockReconcileRun run, string phase, DateTimeOffset now)
    {
        run.Phase = phase; run.PhaseChangedAt = now; run.UpdatedAt = now; run.BumpVersion();
    }

    private static async Task<JobExecutionResult?> WaitAsync(AppDbContext db, FullStockReconcileRun run, string correlationId, DateTimeOffset at, DateTimeOffset now, Guid? roundJobId, string code, string note, CancellationToken cancellationToken)
    {
        await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, at, now, roundJobId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return JobExecutionResult.SuccessWithNote(code, note);
    }

    // ---- READ ----

    private static async Task<JobExecutionResult?> ReadAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileRun run,
        PlatformConnection connection, DateTimeOffset now, string correlationId, Guid? roundJobId, CancellationToken cancellationToken)
    {
        var readDeadline = run.Cycle == FullStockReconcileCycles.Hourly ? FullStockReconcileHourly.ReadDeadline(configuration, connection.PlatformCode) : ReadDeadline(configuration);
        var deadline = (run.PhaseChangedAt ?? run.CreatedAt) + readDeadline;
        if (run.ReadComparisonRunId is not { } readId)
        {
            var opened = await OpenComparisonAsync(db, configuration, run, connection, MarketplaceComparisonPurposes.NightlyRead, correlationId, now, cancellationToken);
            if (opened is null)
            {
                if (now >= deadline) return await FallBackAsync(db, configuration, run, connection, "Okuma başlatılamadı: bu bağlantıda süren bir pazaryeri karşılaştırması vardı.", now, cancellationToken);
                return await WaitAsync(db, run, correlationId, now + ReadRecheck, now, roundJobId, "FULL_STOCK_NIGHTLY_READ_WAITING", "Bu bağlantıda süren bir pazaryeri karşılaştırması var; gece okuması o bitince başlayacak.", cancellationToken);
            }
            run.ReadComparisonRunId = opened; run.UpdatedAt = now; run.BumpVersion();
            return await WaitAsync(db, run, correlationId, now + ReadRecheck, now, roundJobId, "FULL_STOCK_NIGHTLY_READ_STARTED", "Gecelik kontrol: pazaryeri okuması başladı.", cancellationToken);
        }
        var comparison = await db.MarketplaceComparisonRuns.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.Id == readId, cancellationToken);
        if (comparison is null) return await FallBackAsync(db, configuration, run, connection, "Okuma kaydı bulunamadı.", now, cancellationToken);
        if (MarketplaceComparisonStatuses.Open(comparison.Status))
        {
            if (await JobEndedAsync(db, comparison, cancellationToken))
            {
                await Comparisons(db, configuration, now).CloseEndedRunsAsync(run.TenantId, cancellationToken);
                return await FallBackAsync(db, configuration, run, connection, "Okuma işi yarıda kaldı.", now, cancellationToken);
            }
            if (now >= deadline)
            {
                await Comparisons(db, configuration, now).CancelAsync(run.TenantId, comparison.Id, cancellationToken);
                return await FallBackAsync(db, configuration, run, connection, $"Okuma {readDeadline.TotalMinutes:0} dakikada bitmedi.", now, cancellationToken, HourlyBreakers.ReadDeadline);
            }
            return await WaitAsync(db, run, correlationId, now + ReadRecheck, now, roundJobId, "FULL_STOCK_NIGHTLY_READING", $"Gecelik kontrol: pazaryeri okunuyor ({TurkishNumber.Count(comparison.PagesRead)} sayfa).", cancellationToken);
        }
        if (comparison.Status == MarketplaceComparisonStatuses.Completed && comparison.Error is null)
            return await PlanFromReadAsync(db, configuration, run, connection, comparison, now, cancellationToken);
        var reason = comparison.Status switch
        {
            MarketplaceComparisonStatuses.Completed => $"Okuma güvenilir değil: {comparison.Error}",
            MarketplaceComparisonStatuses.Failed => $"Okuma başarısız: {comparison.Error ?? "neden kaydedilmedi"}",
            _ => "Okuma yarıda kesildi."
        };
        return await FallBackAsync(db, configuration, run, connection, reason, now, cancellationToken,
            comparison.Status == MarketplaceComparisonStatuses.Completed ? HourlyBreakers.LowMatch : HourlyBreakers.ReadFailed);
    }

    private static async Task<bool> JobEndedAsync(AppDbContext db, MarketplaceComparisonRun comparison, CancellationToken cancellationToken) =>
        comparison.JobId is { } jobId && !await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == comparison.TenantId && x.Id == jobId
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken);

    // A read or proof of the run: a comparison of the stock and the prices of every product, its job queued with it. Null when
    // the connection's one open comparison slot is taken (the owner's own comparison): the round tries again later.
    internal static async Task<Guid?> OpenComparisonAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileRun run,
        PlatformConnection connection, string purpose, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // A comparison whose job ended without closing it would hold the connection's slot for ever.
        await Comparisons(db, configuration, now).CloseEndedRunsAsync(run.TenantId, cancellationToken);
        // A read this run opened in this phase whose id was never stored (a cut, or a Durdur racing the round, between the
        // comparison's save and the run's) is this read: it is taken, never opened twice. One from before the phase began
        // (a read Devam Et left behind) is stale and stops.
        var since = (run.PhaseChangedAt ?? run.CreatedAt).ToUniversalTime();
        foreach (var orphan in await db.MarketplaceComparisonRuns.AsNoTracking()
                     .Where(x => x.TenantId == run.TenantId && x.ReconcileRunId == run.Id && x.Purpose == purpose && (x.Status == MarketplaceComparisonStatuses.Pending || x.Status == MarketplaceComparisonStatuses.Running))
                     .OrderByDescending(x => x.CreatedAt).ToListAsync(cancellationToken))
        {
            if (orphan.CreatedAt >= since) return orphan.Id;
            await Comparisons(db, configuration, now).CancelAsync(run.TenantId, orphan.Id, cancellationToken);
        }
        return await QueueReadAsync(db, run.TenantId, connection, purpose, run.Id, correlationId, now, cancellationToken);
    }

    // The read itself, for a run or for nobody's (LateOfferPrices: no purpose, no run). Null while the connection's slot is taken.
    internal static async Task<Guid?> QueueReadAsync(AppDbContext db, Guid tenantId, PlatformConnection connection, string? purpose, Guid? reconcileRunId, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await db.MarketplaceComparisonRuns.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connection.Id
            && (x.Status == MarketplaceComparisonStatuses.Pending || x.Status == MarketplaceComparisonStatuses.Running), cancellationToken))
            return null;
        var fields = NightlyDiffPolicy.ReadFields(connection.PlatformCode).Where(field => MarketplaceComparisonFields.Available(connection.PlatformCode, field)).ToArray();
        var id = Guid.CreateVersion7();
        var jobId = Guid.CreateVersion7();
        var at = now.ToUniversalTime();
        var job = Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connection.Id, MarketplaceJobTypes.MarketplaceComparison,
            JsonSerializer.Serialize(new MarketplaceComparisonJob.Payload(id), WebJson), $"comparison:{id:N}", correlationId, at)
        {
            Id = jobId,
            Priority = JobPriorityPolicy.For(MarketplaceJobTypes.MarketplaceComparison, userInitiated: false),
            TriggerType = MarketplaceComparisonPolicy.Trigger,
            CreatedAt = at
        });
        var comparison = new MarketplaceComparisonRun
        {
            Id = id,
            TenantId = tenantId,
            ConnectionId = connection.Id,
            BatchId = id,
            Scope = MarketplaceComparisonPolicy.ScopeAll,
            Fields = string.Join(',', fields),
            Status = MarketplaceComparisonStatuses.Pending,
            JobId = job.Id,
            CreatedAt = at,
            Purpose = purpose,
            ReconcileRunId = reconcileRunId,
            Version = 1
        };
        db.MarketplaceComparisonRuns.Add(comparison);
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Another start took the slot in the meantime (ux_marketplace_comparison_runs_open): nothing of this one stays.
            db.Entry(comparison).State = EntityState.Detached;
            db.Entry(job).State = EntityState.Detached;
            return null;
        }
        return id;
    }

    // Durdur in READ, Çalışmayı Bitir, a cancelled run: the run's read or proof still under way stops (the comparison's own
    // Durdur: a waiting one closes now, a running one at its next page).
    internal static async Task CancelComparisonsAsync(AppDbContext db, FullStockReconcileRun run, DateTimeOffset now, CancellationToken cancellationToken, IConfiguration? configuration = null)
    {
        var open = await db.MarketplaceComparisonRuns.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.ReconcileRunId == run.Id && (x.Status == MarketplaceComparisonStatuses.Pending || x.Status == MarketplaceComparisonStatuses.Running))
            .Select(x => x.Id).ToListAsync(cancellationToken);
        foreach (var id in open)
            await new MarketplaceComparisonService(db, new FixedClock(now), configuration).CancelAsync(run.TenantId, id, cancellationToken);
    }

    // The read failed, was cut or cannot be trusted (KARAR, plan §2.3): this run sends the full plan, as a FULL run would.
    // An hourly cycle never falls back (plan of 5 Dec 2026, K7): it sends nothing and ends with the breaker's code.
    // Two turns of one run in READ (a round whose lease ran out while it still worked, and its retry) claim the run first, as
    // the plan does (ClaimPlanAsync): only the turn that claims it as it loaded it falls back. The other one writes nothing (no
    // draft-held issues or price-guard notice of its own, no second plan) and ends; before, it wrote the notice and then
    // failed on the run's concurrency token.
    private static async Task<JobExecutionResult?> FallBackAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileRun run,
        PlatformConnection connection, string reason, DateTimeOffset now, CancellationToken cancellationToken,
        string breaker = HourlyBreakers.ReadFailed)
    {
        if (!await ClaimPlanAsync(db, run, cancellationToken))
            return JobExecutionResult.SuccessWithNote(PlanTakenCode, "Bu okumanın planı başka bir turda yapıldı; bu tur bir şey yapmadı.");
        if (run.Cycle == FullStockReconcileCycles.Hourly) return await FullStockReconcileHourly.StopAsync(db, run, connection, breaker, reason, now, cancellationToken);
        run.FallbackReason = reason.Length > 500 ? reason[..500] : reason;
        var plan = await FullStockReconcileRuns.PlanAsync(db, run.TenantId, connection, cancellationToken);
        await FullStockReconcileRuns.RecordDraftHeldAsync(db, run.TenantId, connection.Id, plan, now, cancellationToken);
        var (held, heldReason) = FullStockReconcileRuns.NightlyPriceRules(run) ? await FullStockReconcileRuns.ScheduledHoldsAsync(db, run.TenantId, connection, plan, configuration, now, cancellationToken) : NoHolds;
        SetPlan(run, plan, held, heldReason);
        SetPhase(run, FullStockReconcilePhases.Send, now);
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    // The plan a run sends, as NewRun stores it.
    internal static void SetPlan(FullStockReconcileRun run, FullStockReconcileRuns.Plan plan, IReadOnlyCollection<Guid> held, string? heldReason)
    {
        run.PlannedJson = JsonSerializer.Serialize(plan.Units);
        run.PlannedCount = plan.Lines.Count;
        run.UnitCount = plan.Units.Count;
        run.ZeroCount = plan.Zero;
        run.NeverSentCount = plan.NeverSent;
        run.Cursor = 0;
        run.PriceHeldJson = held.Count > 0 ? JsonSerializer.Serialize(held) : null;
        run.PriceHeldCount = held.Count;
        run.PriceHeldReason = held.Count > 0 ? heldReason : null;
    }

    // A further plan of the same run (an hourly cycle's parked raises, K2): its units go after the ones already planned, so
    // the cursor walks on and every batch keeps its own key; the counts add up and its held prices join the run's.
    internal static void AppendPlan(FullStockReconcileRun run, FullStockReconcileRuns.Plan plan, IReadOnlyCollection<Guid> held, string? heldReason)
    {
        var units = FullStockReconcileRuns.Units(run).Select(unit => unit.ToList()).ToList();
        units.AddRange(plan.Units.Select(unit => unit.ToList()));
        run.PlannedJson = JsonSerializer.Serialize(units);
        run.PlannedCount += plan.Lines.Count;
        run.UnitCount = units.Count;
        run.ZeroCount += plan.Zero;
        run.NeverSentCount += plan.NeverSent;
        if (held.Count > 0) FullStockReconcileRuns.AddHeld(run, held, heldReason ?? FullStockReconcilePolicy.GuardHeld);
    }

    // ---- PLAN ----

    internal const string PlanTakenCode = "FULL_STOCK_NIGHTLY_PLAN_TAKEN";

    // The plan's claim: the run's version moves on in the database only while it is still the version this turn loaded and
    // the run still reads (the run's concurrency token, as every save of the run checks it). The tracked run follows, so
    // this turn's own saves pass; a turn whose run moved on in the meantime gets false and must not plan.
    internal static async Task<bool> ClaimPlanAsync(AppDbContext db, FullStockReconcileRun run, CancellationToken cancellationToken)
    {
        var version = db.Entry(run).Property(x => x.Version);
        var loaded = version.OriginalValue;
        var claimed = await db.FullStockReconcileRuns
            .Where(x => x.TenantId == run.TenantId && x.Id == run.Id && x.Version == loaded && x.Status == FullStockReconcilePolicy.Running && x.Phase == FullStockReconcilePhases.Read)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
        if (claimed == 0) return false;
        run.BumpVersion();
        version.OriginalValue = loaded + 1;
        return true;
    }

    private static async Task<JobExecutionResult?> PlanFromReadAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileRun run,
        PlatformConnection connection, MarketplaceComparisonRun comparison, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Two turns of one run in READ (a round whose lease ran out while it still worked, and its retry): only the turn that
        // claims the run as it loaded it plans. The other one touches nothing (it would delete the lines the first one wrote
        // and judge the previous cycle's sends again) and ends.
        if (!await ClaimPlanAsync(db, run, cancellationToken))
            return JobExecutionResult.SuccessWithNote(PlanTakenCode, "Bu okumanın planı başka bir turda yapıldı; bu tur bir şey yapmadı.");
        // An hourly cycle decides by its own rules (plan of 5 Dec 2026, K2-K7); the deep run goes on below, unchanged. Once
        // its plan is saved, its read keeps no "same" rows (PRF-011).
        if (run.Cycle == FullStockReconcileCycles.Hourly)
        {
            var planned = await FullStockReconcileHourly.PlanAsync(db, configuration, run, connection, comparison, now, cancellationToken);
            await FullStockReconcileHourly.DropSameRowsAsync(db, configuration, run, comparison.Id);
            return planned;
        }
        var tenantId = run.TenantId;
        // The plan, its lines and SEND are one save; lines left by a run cut before DONE (an empty DIFF set) are written again.
        if (await db.FullStockReconcileLines.AnyAsync(x => x.TenantId == tenantId && x.RunId == run.Id, cancellationToken))
            await db.FullStockReconcileLines.Where(x => x.TenantId == tenantId && x.RunId == run.Id).ExecuteDeleteAsync(cancellationToken);
        var rows = await ReadRowsAsync(db, tenantId, comparison.Id, cancellationToken);
        // When this deep read began (its creation if it never recorded a start: earlier, so stricter).
        var readStartedAt = comparison.StartedAt ?? comparison.CreatedAt;
        var full = await FullStockReconcileRuns.PlanAsync(db, tenantId, connection, cancellationToken);
        var selection = NightlyDiffPolicy.Select(rows, full.Candidates ?? []);
        // What two trusted nights in a row did not list is told, and gets nothing where a send carries single variants; a PTT AVM
        // product goes whole, as before.
        selection = await FullStockReconcileNotListed.JudgeAsync(db, run, selection, comparison.ListingsRead, now, cancellationToken);
        var absent = selection.Of(NightlyReadKinds.MissingConfirmed);
        IReadOnlyList<Guid> notListed = FullStockReconcileRuns.IsPttAvm(connection.PlatformCode) ? [] : absent;
        if (notListed.Count > 0) full = await FullStockReconcileRuns.PlanAsync(db, tenantId, connection, cancellationToken, notListed: notListed);
        var send = selection.Send.ToHashSet();
        // A PTT AVM product goes whole: every variant of a unit that holds one to send. A Hepsiburada listing whose stock
        // Hepsiburada keeps is in no full unit (a resend leaves it out) and is planned with its price alone (K-1).
        var expanded = full.Units.Where(unit => unit.Any(send.Contains)).SelectMany(unit => unit).Concat(send).Distinct().ToList();
        var isHepsiburada = string.Equals(connection.PlatformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase);
        var diff = expanded.Count == 0 ? new FullStockReconcileRuns.Plan([], [], [], [], []) : await FullStockReconcileRuns.PlanAsync(db, tenantId, connection, cancellationToken, expanded, fulfilledPrice: isHepsiburada, notListed: notListed);
        // PTT AVM always sends whole products with their price (FullStockReconcileModes.Allowed): a DIFF run there sends the full plan.
        var sending = run.Mode == FullStockReconcileModes.Shadow || FullStockReconcileRuns.IsPttAvm(connection.PlatformCode) ? full : diff;
        await FullStockReconcileRuns.RecordDraftHeldAsync(db, tenantId, connection.Id, sending, now, cancellationToken);
        var (held, heldReason) = FullStockReconcileRuns.NightlyPriceRules(run) ? await FullStockReconcileRuns.ScheduledHoldsAsync(db, tenantId, connection, sending, configuration, now, cancellationToken) : NoHolds;
        SetPlan(run, sending, held, heldReason);
        await WriteLinesAsync(db, run, selection, rows, diff, sending, notListed, now, cancellationToken);
        run.ListingsRead = comparison.ListingsRead;
        run.SameCount = selection.Count(NightlyReadKinds.Same);
        var different = selection.Choices.Where(choice => choice.Kind == NightlyReadKinds.Different).ToList();
        await FullStockReconcileRuns.RecordRefusedAsync(db, tenantId, connection.Id, sending, different.Select(choice => choice.VariantId), now, cancellationToken);
        run.DiffCount = different.Count;
        run.DiffStockCount = different.Count(choice => choice.StockDiff);
        run.DiffPriceCount = different.Count(choice => choice.PriceDiff);
        run.UnreadableSentCount = selection.Count(NightlyReadKinds.UnreadableSent) + selection.Count(NightlyReadKinds.NoRow) + selection.Count(NightlyReadKinds.MissingFirst) + absent.Count - notListed.Count;
        run.UnreadableNotSendableCount = selection.Count(NightlyReadKinds.UnreadableNotSendable) + notListed.Count;
        run.WouldSendCount = diff.Lines.Count;
        await FullStockReconcileNotListed.NotifyAsync(db, run, connection, absent, withheld: notListed.Count > 0, now, cancellationToken);
        // §1.1: a DIFF run whose read found nothing to send sends nothing; the read is the proof.
        if (run.Mode == FullStockReconcileModes.Diff && sending == diff && sending.Units.Count == 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            await OfferWriteModel.Of(db).RecordObservedAsync(db, tenantId, connection.Id, run.Id, rows, now, cancellationToken, readStartedAt);
            return await FinishAsync(db, run, connection, now, cancellationToken, proven: true);
        }
        SetPhase(run, FullStockReconcilePhases.Send, now);
        await db.SaveChangesAsync(cancellationToken);
        // Offer write model, phase F0: what the read saw, as an observation on the shadow's rows (event 10), after the save; an
        // AMBIGUOUS lane the read saw at its confirmed value after its last send is trusted again (event 13, model rows only).
        await OfferWriteModel.Of(db).RecordObservedAsync(db, tenantId, connection.Id, run.Id, rows, now, cancellationToken, readStartedAt);
        return null;
    }

    private static readonly string[] NotLines = [NightlyReadKinds.Same, MarketplaceComparisonOutcomes.PassiveOffer, MarketplaceComparisonOutcomes.SecondListing, MarketplaceComparisonOutcomes.NotApproved, MarketplaceComparisonOutcomes.Unmatched];

    // The lines of a run (plan §5.4): every variant the read found different or unknown, a planned one it gave no row, a
    // skipped listing's difference, and the siblings a PTT AVM product carries along; what the read saw, copied.
    private static async Task WriteLinesAsync(AppDbContext db, FullStockReconcileRun run, NightlyDiffSelection selection,
        IReadOnlyList<NightlyReadRow> rows, FullStockReconcileRuns.Plan diff, FullStockReconcileRuns.Plan sending, IReadOnlyList<Guid> notListed, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var chosen = selection.Choices.Where(choice => !NotLines.Contains(choice.Kind)).ToDictionary(choice => choice.VariantId);
        foreach (var line in diff.Lines.Where(line => !chosen.ContainsKey(line.VariantId)))
            chosen[line.VariantId] = new(line.VariantId, NightlyReadKinds.Unit, null, null);
        if (chosen.Count == 0) return;
        var ids = chosen.Keys.ToArray();
        var byVariant = rows.Where(row => row.Outcome != MarketplaceComparisonOutcomes.SecondListing).GroupBy(row => row.VariantId).ToDictionary(group => group.Key, group => group.First());
        var offers = (await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && ids.Contains(x.VariantId))
            .Select(x => new { x.VariantId, x.Id, x.PriceVersion, x.Status }).ToListAsync(cancellationToken))
            .GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.OrderBy(x => x.Status == "ACTIVE" ? 0 : 1).First());
        var versions = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.LocationCode == "MAIN" && ids.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, x => x.ProjectionVersion, cancellationToken);
        var planned = sending.Lines.Select(line => line.VariantId).ToHashSet();
        foreach (var (variantId, choice) in chosen)
        {
            byVariant.TryGetValue(variantId, out var row);
            NightlyReadCell? Cell(string field) => row?.Cells.FirstOrDefault(cell => cell.Field == field);
            offers.TryGetValue(variantId, out var offer);
            var (outcome, note) = choice.Kind switch
            {
                NightlyReadKinds.UnreadableNotSendable => (NightlyReconcileOutcomes.NotSendable, choice.Note),
                NightlyReadKinds.MissingConfirmed when notListed.Contains(variantId) => (NightlyReconcileOutcomes.NotSentNotListed, choice.Note),
                NightlyReadKinds.Skipped => (NightlyReconcileOutcomes.SkippedBySend, choice.Note),
                // The plan's composer left it out (a refused link, an invalid offer, PTT AVM's draft sibling): it cannot go.
                _ when (NightlyReadKinds.Sends(choice.Kind) || choice.Kind == NightlyReadKinds.MissingConfirmed) && !planned.Contains(variantId) =>
                    (NightlyReconcileOutcomes.NotSentExcluded, (string?)"Gönderim planına alınmadı (bağ, teklif ya da kod gönderilebilir değil)."),
                _ => ((string?)null, choice.Note)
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

    // A comparison's rows of linked variants, their cells' numbers parsed (null: unknown or not a number), with the "same"
    // results an hourly check's read kept beside its rows (MarketplaceComparisonSameLedger: what their rows held, no note).
    internal static async Task<List<NightlyReadRow>> ReadRowsAsync(AppDbContext db, Guid tenantId, Guid comparisonId, CancellationToken cancellationToken)
    {
        var rows = await db.MarketplaceComparisonRows.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.RunId == comparisonId && x.VariantId != null && x.Outcome != MarketplaceComparisonOutcomes.Unmatched)
            .Select(x => new { VariantId = x.VariantId!.Value, x.Outcome, x.Cells, x.Note, x.ExternalCode })
            .ToListAsync(cancellationToken);
        var kept = await MarketplaceComparisonSameLedger.EntriesAsync(db, tenantId, comparisonId, cancellationToken);
        return rows.Select(row => new NightlyReadRow(row.VariantId, row.Outcome, Cells(row.Cells), row.Note, row.ExternalCode))
            .Concat(kept.Select(entry => new NightlyReadRow(entry.VariantId, MarketplaceComparisonOutcomes.Same, Cells(entry.Cells), null, entry.ExternalCode))).ToList();
    }

    private static IReadOnlyList<NightlyReadCell> Cells(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return Cells(JsonSerializer.Deserialize<List<MarketplaceComparisonCell>>(json, WebJson) ?? []); }
        catch (JsonException) { return []; }
    }

    private static IReadOnlyList<NightlyReadCell> Cells(IEnumerable<MarketplaceComparisonCell> cells) =>
        cells.Select(cell => new NightlyReadCell(cell.Field, cell.Outcome, Number(cell.Panel), Number(cell.Marketplace), cell.Note)).ToList();

    private static decimal? Number(string? text) => decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;

    // ---- SEND's end ----

    // The last batch's answer is in. A FULL run (or one from before) completes as always; a run that fell back completes the
    // same way; SHADOW and DIFF wait for the proof read.
    internal static async Task<JobExecutionResult> SendEndedAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileRun run,
        PlatformConnection connection, DateTimeOffset now, string correlationId, Guid? roundJobId, CancellationToken cancellationToken)
    {
        if (run.Mode == FullStockReconcileModes.Full || run.Phase is null) return await FullStockReconcileRuns.CompleteAsync(db, run, connection, now, cancellationToken);
        // An hourly cycle reads no proof of its own: the next cycle's read judges what it sent (K9).
        if (run.Cycle == FullStockReconcileCycles.Hourly || run.FallbackReason is not null)
        {
            // K2: an hourly cycle's parked raises are judged once its order sync caught up; those decided "send" go as a
            // further batch of the run (FullStockReconcileHourly.ParkedAsync).
            if (run.Cycle == FullStockReconcileCycles.Hourly
                && await FullStockReconcileHourly.ParkedAsync(db, configuration, run, connection, now, correlationId, roundJobId, cancellationToken) is { } parked)
                return parked;
            SetPhase(run, FullStockReconcilePhases.Done, now);
            return await FullStockReconcileRuns.CompleteAsync(db, run, connection, now, cancellationToken);
        }
        SetPhase(run, FullStockReconcilePhases.VerifyWait, now);
        run.VerifyDueAt = now + VerifyDelay(configuration);
        return (await WaitAsync(db, run, correlationId, run.VerifyDueAt.Value, now, roundJobId, "FULL_STOCK_NIGHTLY_SENT", "Gecelik kontrol gönderildi; kanıt okuması bekleniyor.", cancellationToken))!;
    }

    // ---- VERIFY ----

    private static async Task<JobExecutionResult?> VerifyWaitAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileRun run,
        PlatformConnection connection, DateTimeOffset now, string correlationId, Guid? roundJobId, CancellationToken cancellationToken)
    {
        if (run.VerifyDueAt is { } due && due > now)
            return await WaitAsync(db, run, correlationId, due, now, roundJobId, "FULL_STOCK_NIGHTLY_VERIFY_WAITING", "Gecelik kontrol: kanıt okuması bekleniyor.", cancellationToken);
        SetPhase(run, FullStockReconcilePhases.Verify, now);
        run.VerifyComparisonRunId = null;
        await db.SaveChangesAsync(cancellationToken);
        return await VerifyAsync(db, configuration, run, connection, now, correlationId, roundJobId, cancellationToken);
    }

    private static async Task<JobExecutionResult?> VerifyAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileRun run,
        PlatformConnection connection, DateTimeOffset now, string correlationId, Guid? roundJobId, CancellationToken cancellationToken)
    {
        var deadline = (run.PhaseChangedAt ?? now) + ReadDeadline(configuration);
        if (run.VerifyComparisonRunId is not { } verifyId)
        {
            var opened = await OpenComparisonAsync(db, configuration, run, connection, MarketplaceComparisonPurposes.NightlyVerify, correlationId, now, cancellationToken);
            if (opened is null)
            {
                if (now >= deadline) return await EndProofAsync(db, run, connection, NightlyReconcileOutcomes.NotProvenReadFailed, now, cancellationToken);
                return await WaitAsync(db, run, correlationId, now + ReadRecheck, now, roundJobId, "FULL_STOCK_NIGHTLY_VERIFY_WAITING", "Bu bağlantıda süren bir pazaryeri karşılaştırması var; kanıt okuması o bitince başlayacak.", cancellationToken);
            }
            run.VerifyComparisonRunId = opened; run.VerifyAttempts++; run.UpdatedAt = now; run.BumpVersion();
            return await WaitAsync(db, run, correlationId, now + ReadRecheck, now, roundJobId, "FULL_STOCK_NIGHTLY_VERIFY_STARTED", "Gecelik kontrol: kanıt okuması başladı.", cancellationToken);
        }
        var comparison = await db.MarketplaceComparisonRuns.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.Id == verifyId, cancellationToken);
        if (comparison is null) return await EndProofAsync(db, run, connection, NightlyReconcileOutcomes.NotProvenReadFailed, now, cancellationToken);
        if (MarketplaceComparisonStatuses.Open(comparison.Status))
        {
            if (await JobEndedAsync(db, comparison, cancellationToken))
            {
                await Comparisons(db, configuration, now).CloseEndedRunsAsync(run.TenantId, cancellationToken);
                return await EndProofAsync(db, run, connection, NightlyReconcileOutcomes.NotProvenReadFailed, now, cancellationToken);
            }
            if (now >= deadline)
            {
                await Comparisons(db, configuration, now).CancelAsync(run.TenantId, comparison.Id, cancellationToken);
                return await EndProofAsync(db, run, connection, NightlyReconcileOutcomes.NotProvenReadFailed, now, cancellationToken);
            }
            return await WaitAsync(db, run, correlationId, now + ReadRecheck, now, roundJobId, "FULL_STOCK_NIGHTLY_VERIFYING", $"Gecelik kontrol: kanıt okunuyor ({TurkishNumber.Count(comparison.PagesRead)} sayfa).", cancellationToken);
        }
        if (comparison.Status != MarketplaceComparisonStatuses.Completed || comparison.Error is not null)
            return await EndProofAsync(db, run, connection, NightlyReconcileOutcomes.NotProvenReadFailed, now, cancellationToken);
        var final = run.VerifyAttempts >= VerifyAttempts(configuration);
        var retry = await ClassifyAsync(db, run, connection, comparison, final, now, cancellationToken);
        if (retry && !final)
        {
            SetPhase(run, FullStockReconcilePhases.VerifyWait, now);
            run.VerifyDueAt = now + VerifyRetry(configuration);
            return await WaitAsync(db, run, correlationId, run.VerifyDueAt.Value, now, roundJobId, "FULL_STOCK_NIGHTLY_VERIFY_AGAIN", "Gecelik kontrol: henüz yansımayan satırlar için ikinci kanıt okuması bekleniyor.", cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        return await FinishAsync(db, run, connection, now, cancellationToken, proven: true);
    }

    // The proof read failed (or the run was ended in its proof): every line still unclassified is "not proven" with that
    // reason; a line an earlier proof read already judged keeps that judgement.
    internal static async Task<JobExecutionResult> EndProofAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection? connection, string outcome, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var line in await db.FullStockReconcileLines.Where(x => x.TenantId == run.TenantId && x.RunId == run.Id && x.Outcome == null).ToListAsync(cancellationToken))
        {
            line.Outcome = outcome; line.VerifyAttempt = run.VerifyAttempts; line.UpdatedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        return await FinishAsync(db, run, connection, now, cancellationToken, proven: false);
    }

    // DONE: the counts of the lines, then the run completes as every run does. proven: the proof read judged the night (a
    // proof that failed or a run ended in its proof did not: its problem record is left as it is, and a SHADOW night of it is
    // no clean night for the gate).
    private static async Task<JobExecutionResult> FinishAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection? connection, DateTimeOffset now, CancellationToken cancellationToken, bool proven)
    {
        var lines = await db.FullStockReconcileLines.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.RunId == run.Id && x.Outcome != null)
            .Select(x => new { Outcome = x.Outcome!, x.ReadOutcome, x.MarketStockAtRead }).ToListAsync(cancellationToken);
        var outcomes = lines.GroupBy(x => x.Outcome).ToDictionary(group => group.Key, group => group.Count());
        var tally = Tally(run.OutcomeJson);
        int Sum(IEnumerable<string> codes) => codes.Sum(code => outcomes.GetValueOrDefault(code));
        run.ClosedCount = Sum(NightlyReconcileOutcomes.ClosedCodes);
        run.OpenDiffCount = Sum(NightlyReconcileOutcomes.ProblemCodes);
        run.HeldPriceDiffCount = Sum(NightlyReconcileOutcomes.HeldCodes);
        run.NotProvenCount = Sum(NightlyReconcileOutcomes.NotProvenCodes);
        var stored = outcomes.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value);
        if (run.Mode == FullStockReconcileModes.Shadow && proven && tally.TryGetValue(NightlyReconcileOutcomes.MissedByDiffKey, out var missed))
        {
            stored[NightlyReconcileOutcomes.MissedByDiffKey] = missed;
            stored[NightlyReconcileOutcomes.OutsideDiffKey] = tally.GetValueOrDefault(NightlyReconcileOutcomes.OutsideDiffKey);
        }
        stored[NightlyReconcileOutcomes.ProblemCountKey] = lines.Count(x => NightlyReconcileOutcomes.CountsAsProblem(x.Outcome, x.ReadOutcome, x.MarketStockAtRead));
        stored[NightlyReconcileOutcomes.ProvenKey] = proven ? 1 : 0;
        if (lines.Count(x => x.ReadOutcome == NightlyReadKinds.MissingConfirmed) is > 0 and var absent) stored[NightlyReconcileOutcomes.MissingConfirmedKey] = absent;
        run.OutcomeJson = JsonSerializer.Serialize(stored);
        SetPhase(run, FullStockReconcilePhases.Done, now);
        await db.SaveChangesAsync(cancellationToken);
        // The lines that really did not close are the connection's one problem record (phase A4), written after the run.
        await FullStockReconcileIssues.RecordAsync(db, run, now, cancellationToken);
        return await FullStockReconcileRuns.CompleteAsync(db, run, connection, now, cancellationToken);
    }

    // Whether the proof read judged the run: its own mark, else (a run from before the mark) a SHADOW gate figure was written.
    internal static bool Proven(IReadOnlyDictionary<string, int> tally) =>
        tally.TryGetValue(NightlyReconcileOutcomes.ProvenKey, out var proven) ? proven == 1 : tally.ContainsKey(NightlyReconcileOutcomes.MissedByDiffKey);

    internal static Dictionary<string, int> Tally(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, int>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static readonly string[] Pending = [NightlyReconcileOutcomes.NotReflected, NightlyReconcileOutcomes.TransientOrder];

    // Every line not yet judged (or judged "may still be on its way" by an earlier read) against the proof read. Returns
    // whether a line asks for another read. SHADOW also counts its gate (NightlyGatePolicy.ChangedByFullSend): planned offers
    // DIFF would not have sent whose value the full send changed (MISSED_BY_DIFF) and how many there were (OUTSIDE_DIFF).
    internal static async Task<bool> ClassifyAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection connection, MarketplaceComparisonRun proof, bool final, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var lines = await db.FullStockReconcileLines.Where(x => x.TenantId == tenantId && x.RunId == run.Id && (x.Outcome == null || Pending.Contains(x.Outcome))).ToListAsync(cancellationToken);
        var proofRows = (await ReadRowsAsync(db, tenantId, proof.Id, cancellationToken)).Where(row => row.Outcome != MarketplaceComparisonOutcomes.SecondListing)
            .GroupBy(row => row.VariantId).ToDictionary(group => group.Key, group => group.First());
        var read = run.ReadComparisonRunId is { } readId ? await db.MarketplaceComparisonRuns.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == readId, cancellationToken) : null;
        var since = (read?.StartedAt ?? read?.CreatedAt ?? run.CreatedAt) - MarketplaceComparisonPolicy.OrderActivityMargin;
        var allIds = lines.Select(line => line.VariantId).ToHashSet();
        // SHADOW's gate (A3): the planned offers DIFF would not have sent, with what the first read saw of them.
        IReadOnlyList<Guid> outside = [];
        var readRows = new Dictionary<Guid, NightlyReadRow>();
        if (run.Mode == FullStockReconcileModes.Shadow && read is not null)
        {
            readRows = (await ReadRowsAsync(db, tenantId, read.Id, cancellationToken)).Where(row => row.Outcome != MarketplaceComparisonOutcomes.SecondListing)
                .GroupBy(row => row.VariantId).ToDictionary(group => group.Key, group => group.First());
            var planned = FullStockReconcileRuns.Units(run).SelectMany(unit => unit).Distinct().ToList();
            outside = NightlyDiffPolicy.Select(readRows.Values, planned).Choices.Where(choice => NightlyGatePolicy.OutsideDiff(choice.Kind)).Select(choice => choice.VariantId).ToList();
            allIds.UnionWith(outside);
        }
        var ids = allIds.ToArray();
        var activity = (await (from orderLine in db.OrderLines.AsNoTracking()
                               join order in db.Orders.AsNoTracking() on new { orderLine.TenantId, Id = orderLine.OrderId } equals new { order.TenantId, order.Id }
                               where orderLine.TenantId == tenantId && order.ConnectionId == run.ConnectionId && orderLine.VariantId != null && ids.Contains(orderLine.VariantId.Value)
                                   && (order.OrderedAt >= since || orderLine.CancelledAt >= since || orderLine.CancelSeenAt >= since)
                               select orderLine.VariantId!.Value).Distinct().ToListAsync(cancellationToken)).ToHashSet();

        if (lines.Count > 0)
        {
            var lineIds = lines.Select(line => line.VariantId).ToArray();
            var prefix = $"{FullStockReconcilePolicy.DedupPrefix}{run.Id:N}:batch:";
            var jobIds = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.JobDedupKey.StartsWith(prefix)).Select(x => x.Id).ToListAsync(cancellationToken);
            var sent = (await db.PriceStockSendLogs.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ConnectionId == run.ConnectionId && x.Trigger == PriceStockSendTriggers.FullReconcile && jobIds.Contains(x.JobId) && lineIds.Contains(x.VariantId))
                    .Select(x => new { x.VariantId, x.JobId, x.Result, x.ErrorCode, x.NewQuantity, x.NewSalePrice, x.NewListPrice, x.CreatedAt }).ToListAsync(cancellationToken))
                .GroupBy(x => x.VariantId)
                .ToDictionary(group => group.Key, group => group.OrderBy(x => x.Result == PriceStockSendResults.Submitted ? 0 : 1).ThenBy(x => x.CreatedAt).Last());
            var unsent = await FullStockReconcileRuns.UnsentAsync(db, run, cancellationToken, connection.PlatformCode);
            var planned = FullStockReconcileRuns.Units(run).SelectMany(unit => unit).ToHashSet();
            var excluded = FullStockReconcileRuns.Excluded(run).ToHashSet();
            var held = FullStockReconcileRuns.HeldPrices(run).ToHashSet();
            var refused = string.Equals(connection.PlatformCode, "TRENDYOL", StringComparison.OrdinalIgnoreCase) ? await TrendyolPriceRefusal.OpenMarksAsync(db, tenantId, run.ConnectionId, cancellationToken) : [];
            var priceVersions = (await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == run.ConnectionId && lineIds.Contains(x.VariantId)).Select(x => new { x.Id, x.PriceVersion }).ToListAsync(cancellationToken))
                .ToDictionary(x => x.Id, x => x.PriceVersion);
            var projections = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && lineIds.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId, x => x.ProjectionVersion, cancellationToken);
            var readFields = NightlyDiffPolicy.ReadFields(connection.PlatformCode);
            foreach (var line in lines)
            {
                sent.TryGetValue(line.VariantId, out var log);
                proofRows.TryGetValue(line.VariantId, out var proofRow);
                var proofFound = proofRow is not null && proofRow.Cells.Count > 0;
                var fields = (line.DiffFields ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } named ? named : readFields.ToArray();
                NightlyReadCell? ProofCell(string field) => proofRow?.Cells.FirstOrDefault(cell => cell.Field == field);
                decimal? Sent(string field) => log is null ? null : field switch
                {
                    MarketplaceComparisonFields.Stock => log.NewQuantity,
                    MarketplaceComparisonFields.SalePrice => log.NewSalePrice,
                    _ => log.NewListPrice
                };
                var verifyFields = fields.Select(field => new NightlyVerifyField(field, ProofCell(field)?.Panel, Sent(field), ProofCell(field)?.Marketplace)).ToList();
                var panelMoved = line.PriceVersionAtRead is { } priceAtRead && line.OfferId is { } offerId && priceVersions.TryGetValue(offerId, out var priceNow) && priceNow != priceAtRead
                    || line.ProjectionVersionAtRead is { } projectionAtRead && projections.TryGetValue(line.VariantId, out var projectionNow) && projectionNow != projectionAtRead;
                var notPlanned = !planned.Contains(line.VariantId) || excluded.Contains(line.VariantId);
                var facts = new NightlyVerifyFacts(log?.Result, log?.ErrorCode, notPlanned, log is null && unsent.Contains(line.VariantId) && !notPlanned, false,
                    held.Contains(line.VariantId) ? run.PriceHeldReason ?? FullStockReconcilePolicy.GuardHeld : null, refused.ContainsKey(line.VariantId), proofFound, verifyFields,
                    panelMoved, activity.Contains(line.VariantId), final,
                    ExcludedNote: notPlanned ? (planned.Contains(line.VariantId) ? "Gönderim anında partiden çıktı." : "Bu çalışmanın gönderim planında yoktu.") : null,
                    NotListed: proofRow?.Outcome == MarketplaceComparisonOutcomes.Missing);
                var result = NightlyVerifyPolicy.Classify(facts);
                line.Outcome = result.Outcome;
                line.OutcomeNote = result.Note is { Length: > 500 } note ? note[..500] : result.Note;
                line.VerifyAttempt = run.VerifyAttempts;
                line.VerifyStock = ProofCell(MarketplaceComparisonFields.Stock)?.Marketplace;
                line.VerifySale = ProofCell(MarketplaceComparisonFields.SalePrice)?.Marketplace;
                line.VerifyList = ProofCell(MarketplaceComparisonFields.ListPrice)?.Marketplace;
                line.SendJobId = log?.JobId;
                line.SendResult = log?.Result;
                line.SendErrorCode = log?.ErrorCode is { Length: > 128 } code ? code[..128] : log?.ErrorCode;
                line.SentQuantity = log?.NewQuantity;
                line.SentSalePrice = log?.NewSalePrice;
                line.SentListPrice = log?.NewListPrice;
                line.PriceHeldReason = held.Contains(line.VariantId) ? run.PriceHeldReason ?? FullStockReconcilePolicy.GuardHeld : null;
                line.UpdatedAt = now;
            }
        }
        if (run.Mode == FullStockReconcileModes.Shadow)
        {
            var missed = outside.Count(variant => proofRows.TryGetValue(variant, out var proofRow)
                && NightlyGatePolicy.ChangedByFullSend(readRows.GetValueOrDefault(variant), proofRow, activity.Contains(variant)));
            var tally = Tally(run.OutcomeJson);
            tally[NightlyReconcileOutcomes.MissedByDiffKey] = missed;
            tally[NightlyReconcileOutcomes.OutsideDiffKey] = outside.Count;
            run.OutcomeJson = JsonSerializer.Serialize(tally);
            run.UpdatedAt = now; run.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken);
        return lines.Any(line => line.Outcome is not null && Pending.Contains(line.Outcome) && !final);
    }

    // The run's nightly figures for the panel (FullStockReconcileRunView.Nightly).
    internal static FullStockReconcileNightlyView View(FullStockReconcileRun run)
    {
        var tally = Tally(run.OutcomeJson);
        int? missed = tally.TryGetValue(NightlyReconcileOutcomes.MissedByDiffKey, out var value) ? value : null;
        int? outsideDiff = tally.TryGetValue(NightlyReconcileOutcomes.OutsideDiffKey, out var outside) ? outside : null;
        int? problems = tally.TryGetValue(NightlyReconcileOutcomes.ProblemCountKey, out var counted) ? counted : null;
        var proven = Proven(tally);
        var outcomes = tally.Where(x =>
            x.Key is not (NightlyReconcileOutcomes.MissedByDiffKey or NightlyReconcileOutcomes.OutsideDiffKey or NightlyReconcileOutcomes.ProblemCountKey or NightlyReconcileOutcomes.ProvenKey
                or NightlyReconcileOutcomes.MissingConfirmedKey)
            && !HourlyDecisions.Held.Contains(x.Key) && x.Value > 0)
            .Select(x => new FullStockReconcileOutcomeCount(x.Key, NightlyReconcileOutcomes.Label(x.Key), NightlyReconcileOutcomes.Kind(x.Key), x.Value))
            .OrderBy(x => x.Kind switch { "OPEN" => 0, "NOT_PROVEN" => 1, "HELD" => 2, "TRANSIENT" => 3, "NOT_SENDABLE" => 4, _ => 5 }).ThenByDescending(x => x.Count).ToList();
        var view = new FullStockReconcileNightlyView(run.Phase, run.PhaseChangedAt, run.VerifyDueAt, run.VerifyAttempts, run.FallbackReason, run.ListingsRead, run.SameCount, run.DiffCount, run.DiffStockCount, run.DiffPriceCount,
            run.UnreadableSentCount, run.UnreadableNotSendableCount, run.WouldSendCount, run.ClosedCount, run.OpenDiffCount, run.HeldPriceDiffCount,
                run.NotProvenCount, missed, outcomes, OutsideDiff: outsideDiff, ProblemCount: problems, Proven: proven, MissingConfirmed: tally.TryGetValue(NightlyReconcileOutcomes.MissingConfirmedKey, out var absent) ? absent : null);
        if (run.Cycle == FullStockReconcileCycles.Hourly)
        {
            int? Held(string code) => tally.TryGetValue(code, out var count) ? count : null;
            view = view with
            {
                Cycle = run.Cycle,
                Breaker = run.Breaker,
                BreakerLabel = run.Breaker is { } breaker ? HourlyBreakers.Label(breaker) : null,
                AwaitingApproval = HourlyBreakers.AwaitingApproval(run.Breaker),
                WaitingConfirmation = Held(HourlyDecisions.WaitConfirmation),
                InFlight = Held(HourlyDecisions.InFlight),
                Damped = Held(HourlyDecisions.Damped),
                UnreadableHeld = Held(HourlyDecisions.UnreadableHeld),
                NotListed = Held(HourlyDecisions.NotListed)
            };
            return run.Phase == FullStockReconcilePhases.Done ? view with { Line = HourlySummaryText.Line(run.Mode, run.SentCount, view) } : view;
        }
        // The morning summary line (phase A4), once the run reached its end.
        return run.Phase == FullStockReconcilePhases.Done ? view with { Line = NightlySummaryText.Line(run.Mode, run.SentCount, view) } : view;
    }
}
