using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Stok ve Fiyat Kontrolü" (FullStockReconcilePolicy): a run walks its plan through its own chain of rounds (STOCK_RECONCILIATION
// jobs whose key names the run). One batch per round; the connection's regular reconciliation rounds never take a batch.
// Pace (2 Dec 2026): the next batch is queued once the previous one's answer is recorded (counted, the pause rule read), not
// before the gap after the previous batch (the minimum gap or the platform's hourly cap) and not while an order read or a
// normal price/stock send of the connection is running or due. A batch's own end brings the waiting round forward
// (NudgeFullStockRoundAsync); the round also looks again by itself while the batch is on its way.
// A batch is one PRICE_INVENTORY_SYNC job, built by the normal composer for the run's next units with the stock marks
// bypassed (as "Stok ve Fiyatı Yeniden Gönder" does): the same gates, limits, lanes and order-read guard (at SUBMIT). A connection
// that is no longer eligible (passive, writes off, automatic writes off) or a batch cancelled from the job list cancels
// the run; refusals over the threshold or a batch that could not be sent pause it; only the owner's Devam Et continues it.
internal sealed partial class PriceStockService
{
    // How long a round waits before it looks again when normal work of the connection goes first.
    private static readonly TimeSpan YieldRecheck = TimeSpan.FromSeconds(30);
    // The ended batch's job is marked finished by the queue right after its run; the round comes a moment later.
    private static readonly TimeSpan NudgeDelay = TimeSpan.FromSeconds(5);

    // The run a round belongs to: its key ("full-stock-reconcile:{run}:round:…"). Null for every other job.
    private async Task<Guid?> FullStockRunOfJobAsync(Guid tenantId, Guid? jobId, CancellationToken cancellationToken)
    {
        if (jobId is not { } id) return null;
        var key = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == id).Select(x => x.JobDedupKey).SingleOrDefaultAsync(cancellationToken);
        return FullStockReconcilePolicy.RunOfRoundKey(key);
    }

    // A batch of a run that ended (its answer recorded, refused or given up) brings the run's waiting round forward, so the
    // next batch does not wait for the round's own recheck.
    private async Task NudgeFullStockRoundAsync(Guid tenantId, string payloadJson, CancellationToken cancellationToken)
    {
        Guid jobId;
        try
        {
            var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson, JsonOptions);
            if (payload is null || payload.Trigger != PriceStockSendTriggers.FullReconcile) return;
            jobId = payload.JobId;
        }
        catch (JsonException) { return; }
        var key = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == jobId).Select(x => x.JobDedupKey).SingleOrDefaultAsync(cancellationToken);
        if (FullStockReconcilePolicy.RunOfBatchKey(key) is not { } runId) return;
        var prefix = FullStockReconcilePolicy.RoundPrefix(runId);
        var at = (timeProvider.GetUtcNow() + NudgeDelay).ToUniversalTime();
        await db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.StockReconciliation && x.JobDedupKey.StartsWith(prefix)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled) && x.AvailableAt > at)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AvailableAt, at), cancellationToken);
    }

    // FS-2 (scan of 2 Dec 2026): a batch whose run was stopped, ended or cancelled while it waited sends nothing at its
    // SUBMIT; its units return to the run (Devam Et sends them again), as Durdur does for a batch it can still withdraw.
    private async Task<JobExecutionResult?> StoppedFullStockBatchAsync(Guid tenantId, IntegrationJob job, CancellationToken cancellationToken)
    {
        if (FullStockReconcilePolicy.RunOfBatchKey(job.JobDedupKey) is not { } runId) return null;
        var run = await db.FullStockReconcileRuns.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (run is null || run.Status == FullStockReconcilePolicy.Running) return null;
        var now = timeProvider.GetUtcNow();
        // Only a paused run takes the units back (Devam Et sends them); an ended run keeps the counts its notice gave.
        if (run.Status == FullStockReconcilePolicy.Paused && run.CurrentJobId == job.Id) FullStockReconcileRuns.ReturnBatch(run, job, now);
        else job.JobDedupKey = PriceInventoryOutboxPolicy.RetiredDedupKey(job.JobDedupKey, job.Id);
        await db.SaveChangesAsync(cancellationToken);
        return JobExecutionResult.SuccessWithNote(FullStockReconcilePolicy.BatchWithdrawnCode, "Stok ve fiyat kontrolü çalışmıyor (durduruldu ya da bitti); parti pazaryerine gönderilmedi.");
    }

    // What every stage of one round works on: the round's job, the run, its connection and platform, the round's one clock
    // reading and the gap after a batch.
    private sealed record FullStockRound(Guid TenantId, Guid ConnectionId, Guid? RoundJobId, string CorrelationId, DateTimeOffset Now,
        FullStockReconcileRun Run, PlatformConnection Connection, string PlatformCode, TimeSpan Gap);

    // How the run's batches are built, read once the previous batch's answer is recorded (HeldPrices grows while a round goes).
    private sealed record FullStockBatchSettings(IReadOnlyList<IReadOnlyList<Guid>> Units, bool WithPrice, bool HoldPrice, HashSet<Guid> HeldPrices,
        bool Guarded, bool FulfilledPrice, bool Ptt);

    // Each stage of a round (StageOutcome) stops the round with its result or goes on (with the stage's value where it has one).
    internal async Task<JobExecutionResult> FullStockChainAsync(Guid tenantId, Guid connectionId, Guid runId, Guid? roundJobId, string correlationId, CancellationToken cancellationToken)
    {
        var opened = await OpenFullStockRoundAsync(tenantId, connectionId, runId, roundJobId, correlationId, cancellationToken);
        if (opened.Stops) return opened.Answer;
        var round = opened.Value;
        var recorded = await RecordPreviousFullStockBatchAsync(round, cancellationToken);
        if (recorded.Stops) return recorded.Answer;
        var settings = FullStockBatchSettingsOf(round);
        var paced = await PaceFullStockBatchAsync(round, settings, cancellationToken);
        if (paced.Stops) return paced.Answer;
        // A batch the composer leaves empty (every offer of it refused, changed or gone since the plan) moves the cursor on;
        // a few of them in a row are walked in the same round.
        for (var attempt = 0; attempt < 5 && round.Run.Cursor < settings.Units.Count; attempt++)
        {
            var queued = await QueueFullStockBatchAsync(round, settings, cancellationToken);
            if (queued.Stops) return queued.Answer;
        }
        return await EndFullStockRoundAsync(round, settings, cancellationToken);
    }

    // The round's run and connection. A run that is not running sends nothing; a connection that is no longer eligible
    // cancels the run; a SHADOW or DIFF run outside its SEND phase walks that phase.
    private async Task<StageOutcome<JobExecutionResult, FullStockRound>> OpenFullStockRoundAsync(Guid tenantId, Guid connectionId, Guid runId, Guid? roundJobId, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var run = await db.FullStockReconcileRuns.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId && x.ConnectionId == connectionId, cancellationToken);
        if (run is null || run.Status != FullStockReconcilePolicy.Running)
            return StageOutcome.Stop(JobExecutionResult.SuccessWithNote("FULL_STOCK_RECONCILE_NOT_RUNNING", "Stok ve fiyat kontrolü çalışmıyor; bu tur bir şey göndermedi."));
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        var open = await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, connectionId, cancellationToken);
        var skip = connection is null ? "Bağlantı bulunamadı." : FullStockReconcileRuns.SkipReason(connection, open, FullStockReconcileRuns.GlobalWritesEnabled(configuration));
        if (skip is not null)
            return StageOutcome.Stop(await FullStockReconcileRuns.CancelRunAsync(db, run, connection, skip, now, cancellationToken));
        var platformCode = connection!.PlatformCode;
        var gap = FullStockReconcileRuns.BatchGap(configuration, platformCode, run.PaceHalved);
        // A SHADOW or DIFF run outside its SEND phase (reading, waiting for or reading its proof) walks that phase; null: it
        // moved to SEND in this round and sends now (FullStockReconcileNightly).
        if (run.Mode != FullStockReconcileModes.Full && run.Phase is not (null or FullStockReconcilePhases.Send)
            && await FullStockReconcileNightly.RoundAsync(db, configuration, run, connection, now, correlationId, roundJobId, cancellationToken) is { } nightly)
            return StageOutcome.Stop(nightly);
        return StageOutcome.Continue(new FullStockRound(tenantId, connectionId, roundJobId, correlationId, now, run, connection, platformCode, gap));
    }

    // The previous batch, once it ended. A missing job (removed by the retention) counts as ended.
    private async Task<StageOutcome<JobExecutionResult>> RecordPreviousFullStockBatchAsync(FullStockRound round, CancellationToken cancellationToken)
    {
        var (tenantId, run, connection, platformCode, now) = (round.TenantId, round.Run, round.Connection, round.PlatformCode, round.Now);
        if (run.CurrentJobId is not { } previous) return StageOutcome.Continue();
        var job = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == previous)
            .Select(x => new { x.Status, x.LastErrorCode, x.LastErrorSummary, x.CreatedAt, x.JobDedupKey, x.PayloadJson })
            .SingleOrDefaultAsync(cancellationToken);
        if (job is not null && job.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled)
        {
            var recheck = FullStockReconcileRuns.InFlightRecheck(now - job.CreatedAt, FullStockReconcileRuns.MinGapSeconds(configuration, platformCode));
            await FullStockReconcileRuns.QueueRoundAsync(db, run, round.CorrelationId, now + recheck, now, round.RoundJobId, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return StageOutcome.Stop(JobExecutionResult.SuccessWithNote("FULL_STOCK_BATCH_IN_FLIGHT", "Stok ve fiyat kontrolünün partisi henüz bitmedi; sonraki tur devam edecek."));
        }
        var logged = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == tenantId && x.JobId == previous)
            .Select(x => new SentRow(x.VariantId, x.CreatedAt, new(x.Result, x.ErrorCode, x.ErrorMessage, x.Barcode, x.NewQuantity, x.NewSalePrice, x.NewListPrice))).ToListAsync(cancellationToken);
        int Count(params string[] results) => logged.Count(x => results.Contains(x.Row.Result));
        var sent = logged.Count;
        var applied = Count(PriceStockSendResults.Applied, PriceStockSendResults.Unchanged, PriceStockSendResults.Superseded);
        var rejected = Count(PriceStockSendResults.Rejected, PriceStockSendResults.Failed);
        var unknown = sent - applied - rejected;
        // Live finding of 2 Dec 2026: a batch that ended without any recorded result (dead after its retries, blocked) is
        // never skipped. The cursor returns to the batch's start, its key is given up, the run pauses with the reason and
        // Devam Et sends the same batch again; the run never moves past unsent offers.
        // A batch whose last attempt ended unclear logs its lines as unknown (CV-2) and is still such a batch.
        var noResult = sent == 0 || logged.All(x => x.Row.Result == PriceStockSendResults.Unknown && x.Row.ErrorCode == OutcomeUnknownCode);
        if (noResult && job is not null && job.Status is not (JobStatus.Succeeded or JobStatus.Cancelled))
        {
            await FullStockReconcileRuns.RewindToBatchAsync(db, run, previous, job.JobDedupKey, now, cancellationToken);
            return StageOutcome.Stop(await FullStockReconcileRuns.PauseAsync(db, run, connection, $"Parti pazaryerine gönderilemedi: {job.LastErrorSummary ?? "neden kaydedilmedi"}. Devam Et aynı partiyi yeniden gönderir.", now, cancellationToken));
        }
        // A batch that failed part-way: its lines without a result are not skipped either; they wait as missing offers
        // (Eksikleri Gönder). Only a batch that ran to its end leaves out lines legitimately (the composer's own reasons).
        // Lines of the batch without a log row: a batch that ran to its end left them out at send time (an exclusion, never
        // missing); one that failed part-way did not send them (missing, found at the end from the send log).
        var notLogged = 0;
        var heldOut = 0;
        if (job is not null && job.Status is not JobStatus.Cancelled)
        {
            var loggedVariants = logged.Select(x => x.VariantId).ToHashSet();
            // FS-4: what the price check held at the send is held, counted once: never excluded, missing or skipped.
            var guardHeld = FullStockReconcileRuns.GuardHeld(job.PayloadJson);
            FullStockReconcileRuns.AddHeld(run, guardHeld, FullStockReconcilePolicy.GuardHeld);
            heldOut = guardHeld.Count(variant => !loggedVariants.Contains(variant));
            var withoutLog = (FullStockReconcileRuns.PayloadLines(job.PayloadJson) ?? []).Select(line => line.VariantId).Where(variant => !loggedVariants.Contains(variant) && !guardHeld.Contains(variant)).ToList();
            if (job.Status == JobStatus.Succeeded) FullStockReconcileRuns.AddExcluded(run, withoutLog);
            else notLogged = withoutLog.Count;
        }
        var skipped = Math.Max(0, run.CurrentJobLines - sent - notLogged - heldOut);
        run.AppliedCount += applied; run.RejectedCount += rejected; run.UnknownCount += unknown; run.SkippedCount += skipped;
        run.SentCount += sent - run.CurrentJobLines;
        run.CurrentJobId = null; run.CurrentJobLines = 0; run.UpdatedAt = now; run.BumpVersion();
        // The first rate-limit answer the batch met halves the run's pace for the rest of it; it never speeds up again.
        if (!run.PaceHalved && (await db.JobAttempts.AsNoTracking().Where(x => x.TenantId == tenantId && x.JobId == previous && x.ErrorCode != null).Select(x => x.ErrorCode).ToListAsync(cancellationToken))
                .Any(code => ApiHealthSignalPolicy.IsRateLimited(code) || LocalCircuitOpen.IsCode(code)))
            run.PaceHalved = true;
        if (job?.Status == JobStatus.Cancelled)
            return StageOutcome.Stop(await FullStockReconcileRuns.CancelRunAsync(db, run, connection, FullStockReconcilePolicy.CancelledBatchReason(job.LastErrorCode, job.LastErrorSummary), now, cancellationToken));
        // The same rows refused for the same reason as at their last send are no evidence that the marketplace is broken: they
        // count in the run's figures, not in the share that pauses it. A run whose every row was refused so still pauses at the
        // first batch of rows not refused before.
        var repeated = await RepeatedRefusalsAsync(tenantId, run.ConnectionId, previous, logged, now, cancellationToken);
        var (judged, refused) = (sent - repeated, rejected - repeated);
        if (FullStockReconcilePolicy.Paces(judged == 0 ? 0 : (refused + unknown) / (double)judged, judged, FullStockReconcileRuns.PauseShare(configuration)))
            return StageOutcome.Stop(await FullStockReconcileRuns.PauseAsync(db, run, connection, FullStockReconcilePolicy.RefusalPauseReason(judged, refused, unknown, repeated), now, cancellationToken,
                FullStockReconcilePolicy.PausedMessage(judged, refused + unknown)));
        return StageOutcome.Continue();
    }

    private sealed record SentRow(Guid VariantId, DateTimeOffset CreatedAt, RefusedSendPolicy.Row Row);

    // How many of the batch's refused rows repeat their variant's last send before it (any send of the connection: one taken or
    // unclear in between makes the refusal new again).
    private async Task<int> RepeatedRefusalsAsync(Guid tenantId, Guid connectionId, Guid jobId, List<SentRow> logged, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var refused = logged.Where(x => RefusedSendPolicy.IsExplicit(x.Row.Result, x.Row.ErrorCode, x.Row.ErrorMessage)).ToList();
        if (refused.Count == 0) return 0;
        var ids = refused.Select(x => x.VariantId).Distinct().ToArray();
        var (from, until) = ((now - RefusedSendPolicy.RepeatLookback).ToUniversalTime(), refused.Min(x => x.CreatedAt));
        var before = (await db.PriceStockSendLogs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobId != jobId && ids.Contains(x.VariantId) && x.CreatedAt >= from && x.CreatedAt <= until)
                .Select(x => new SentRow(x.VariantId, x.CreatedAt, new(x.Result, x.ErrorCode, x.ErrorMessage, x.Barcode, x.NewQuantity, x.NewSalePrice, x.NewListPrice))).ToListAsync(cancellationToken))
            .GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.MaxBy(x => x.CreatedAt)!.Row);
        return refused.Count(x => RefusedSendPolicy.Repeats(x.Row, before.GetValueOrDefault(x.VariantId)));
    }

    private FullStockBatchSettings FullStockBatchSettingsOf(FullStockRound round)
    {
        var (run, platformCode) = (round.Run, round.PlatformCode);
        var units = FullStockReconcileRuns.Units(run);
        // The run keeps the mode it was started with: a stock-only run (every run before 2 Dec 2026) stays stock only to its
        // end, as the owner approved it; a stock-and-price run holds the prices it names (FullStockReconcileRuns.HeldPrices).
        var withPrice = run.PriceMode == FullStockReconcilePolicy.StockPriceMode;
        var holdPrice = !withPrice && StockResendPolicy.HoldsPriceInRequest(platformCode);
        var heldPrices = withPrice ? FullStockReconcileRuns.HeldPrices(run).ToHashSet() : [];
        // A scheduled run with prices keeps checking them at send time; PTT AVM holds whole products.
        // A DIFF run started by hand keeps the nightly rule too (FullStockReconcileRuns.NightlyPriceRules); FULL runs as before.
        var guarded = withPrice && FullStockReconcileRuns.NightlyPriceRules(run);
        // K-1: a DIFF batch on Hepsiburada sends the price of a listing whose stock Hepsiburada keeps.
        var fulfilledPrice = FullStockReconcileRuns.SendsFulfilledPrice(run, platformCode);
        var ptt = FullStockReconcileRuns.IsPttAvm(platformCode);
        return new(units, withPrice, holdPrice, heldPrices, guarded, fulfilledPrice, ptt);
    }

    // The answer is recorded above; the next batch keeps its gap and lets the connection's normal work go first.
    private async Task<StageOutcome<JobExecutionResult>> PaceFullStockBatchAsync(FullStockRound round, FullStockBatchSettings settings, CancellationToken cancellationToken)
    {
        var (run, platformCode, now, correlationId, roundJobId) = (round.Run, round.PlatformCode, round.Now, round.CorrelationId, round.RoundJobId);
        if (run.Cursor < settings.Units.Count)
        {
            if (await FullStockReconcileRuns.NextBatchAtAsync(db, run, configuration, platformCode, now, cancellationToken) is { } nextAt)
            {
                await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, nextAt, now, roundJobId, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return StageOutcome.Stop(JobExecutionResult.SuccessWithNote("FULL_STOCK_BATCH_PACED", "Stok ve fiyat kontrolünün sonraki partisi, partiler arası en kısa süre ya da saatlik üst sınır dolunca gidecek."));
            }
            if (await FullStockReconcileRuns.NormalWorkWaitingAsync(db, run, now, cancellationToken))
            {
                await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, now + YieldRecheck, now, roundJobId, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return StageOutcome.Stop(JobExecutionResult.SuccessWithNote("FULL_STOCK_YIELDS", "Bağlantının sipariş okuması ya da normal fiyat-stok gönderimi önce gidiyor; stok ve fiyat kontrolü biraz sonra sürecek."));
            }
        }
        return StageOutcome.Continue();
    }

    // The run's next batch at its cursor: built, checked again, queued. Continue: the composer left it empty (the cursor moved
    // on past it); Stop: the batch is queued.
    private async Task<StageOutcome<JobExecutionResult>> QueueFullStockBatchAsync(FullStockRound round, FullStockBatchSettings settings, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, run, platformCode, now, correlationId, roundJobId) = (round.TenantId, round.ConnectionId, round.Run, round.PlatformCode, round.Now, round.CorrelationId, round.RoundJobId);
        var (units, withPrice, holdPrice, heldPrices, guarded, fulfilledPrice, ptt) = (settings.Units, settings.WithPrice, settings.HoldPrice, settings.HeldPrices, settings.Guarded, settings.FulfilledPrice, settings.Ptt);
        var cursor = run.Cursor;
        var batch = units.Skip(cursor).Take(Math.Max(1, run.BatchSize)).ToList();
        var allVariants = batch.SelectMany(unit => unit).Distinct().ToArray();
        // PTT AVM: a held product stays out of a scheduled run entirely (no stock without its price there).
        var variantIds = ptt && heldPrices.Count > 0 ? batch.Where(unit => !unit.Any(heldPrices.Contains)).SelectMany(unit => unit).Distinct().ToArray() : allVariants;
        // Stock and price together (owner, 2 Dec 2026): each line as a due automatic stock send composes it.
        var held = ptt || heldPrices.Count == 0 ? null : variantIds.Where(heldPrices.Contains).ToArray();
        var (composer, build) = await BuildFullStockBatchAsync(round, settings, variantIds, held, cancellationToken);
        // A scheduled run checks the batch's prices again now (a price edited while the run goes cannot slip past the bound).
        if (guarded && build is { Succeeded: true } && build.Value!.Lines.Count > 0)
        {
            var bad = await FullStockReconcileRuns.ScheduledViolationsAsync(db, tenantId, build.Value.Lines, configuration, cancellationToken, platformCode);
            if (held is not null) bad.ExceptWith(held);
            if (bad.Count > 0)
            {
                var newlyHeld = ptt ? FullStockReconcileRuns.WholeUnits(bad, batch) : bad;
                FullStockReconcileRuns.AddHeld(run, newlyHeld, FullStockReconcilePolicy.GuardHeld);
                heldPrices.UnionWith(newlyHeld);
                if (ptt) variantIds = variantIds.Where(variant => !heldPrices.Contains(variant)).ToArray();
                else held = variantIds.Where(heldPrices.Contains).ToArray();
                (composer, build) = await BuildFullStockBatchAsync(round, settings, variantIds, held, cancellationToken);
            }
        }
        // An hourly cycle never sends a stock above what the read saw for a variant that had an order, a cancellation or a
        // return since its read (K2's race), whatever the line's difference: the batch as built is checked and built again.
        if (run.Cycle == FullStockReconcileCycles.Hourly && build is { Succeeded: true }
            && await FullStockReconcileHourly.WithholdAtSendAsync(db, run, build.Value!.Lines, now, cancellationToken) is { Count: > 0 } withheld)
        {
            variantIds = variantIds.Where(variant => !withheld.Contains(variant)).ToArray();
            held = held?.Where(variant => !withheld.Contains(variant)).ToArray();
            FullStockReconcileRuns.AddExcluded(run, withheld);
            (composer, build) = await BuildFullStockBatchAsync(round, settings, variantIds, held, cancellationToken);
        }
        foreach (var invalid in composer.InvalidOffers)
            await RecordOfferIssue(tenantId, connectionId, invalid.VariantId, invalid.Code, invalid.Message, cancellationToken);
        run.Cursor += batch.Count; run.ProcessedCount += allVariants.Length; run.UpdatedAt = now; run.BumpVersion();
        // What the composer left out of the batch for its own reasons is an exclusion, never missing (PTT AVM's held
        // products are counted as held instead).
        var built = build is { Succeeded: true } ? build.Value!.Lines.Select(line => line.VariantId).ToHashSet() : [];
        FullStockReconcileRuns.AddExcluded(run, variantIds.Where(variant => !built.Contains(variant)));
        if (build is null || !build.Succeeded || build.Value!.Lines.Count == 0) return StageOutcome.Continue();
        var draft = build.Value;
        var id = Guid.CreateVersion7();
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(id, connectionId, "SUBMIT", draft.PayloadHash, draft.PayloadJson, draft.Lines, null, null,
            Automatic: true, Trigger: PriceStockSendTriggers.FullReconcile, HoldPrice: holdPrice, ResendVariantIds: variantIds,
                ResendRideAlong: true, ResendPrice: withPrice, PriceHeldVariantIds: held is { Length: > 0 } ? held : null, GuardPrices: guarded,
                ResendFulfilledPrice: fulfilledPrice));
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.PriceInventorySync, payload, FullStockReconcilePolicy.BatchDedupKey(run.Id, cursor), correlationId, now)
        {
            Id = id,
            EffectIdempotencyKey = FullStockReconcilePolicy.BatchEffectKey(run.Id, cursor, id),
            Priority = JobPriorityPolicy.For(MarketplaceJobTypes.PriceInventorySync, userInitiated: false),
            MaxAttempts = 10,
            CreatedAt = now
        });
        // Counted as planned now; the lines the batch really sent replace it when its answer is read.
        run.CurrentJobId = id; run.CurrentJobLines = draft.Lines.Count; run.SentCount += draft.Lines.Count;
        // The next round comes when the gap is over; the batch's end brings it forward if it ends later.
        await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, now + round.Gap, now, roundJobId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return StageOutcome.Stop(JobExecutionResult.SuccessWithNote("FULL_STOCK_BATCH_QUEUED", $"Stok ve fiyat kontrolü: {draft.Lines.Count} satırlık parti kuyruğa alındı ({run.Cursor}/{units.Count})."));
    }

    // One build of a batch's variants by a fresh composer, as a resend of the run (nothing when every variant of it is held).
    private async Task<(PriceInventoryComposer Composer, ServiceResult<PriceInventoryDraft>? Build)> BuildFullStockBatchAsync(FullStockRound round, FullStockBatchSettings settings,
        Guid[] variantIds, Guid[]? held, CancellationToken cancellationToken)
    {
        var composer = Composer(ShadowObservations);
        var build = variantIds.Length == 0 ? null
            : await composer.BuildAsync(round.TenantId, round.ConnectionId,
                new()
                {
                    Automatic = true,
                    HoldPrice = settings.HoldPrice,
                    ResendVariantIds = variantIds,
                    ResendRideAlong = true,
                    ResendPrice = settings.WithPrice,
                    PriceHeldVariantIds = held,
                    ResendFulfilledPrice = settings.FulfilledPrice
                },
                cancellationToken);
        return (composer, build);
    }

    // The round ends: the plan's rest waits for the next round, or the run's send is over.
    private async Task<JobExecutionResult> EndFullStockRoundAsync(FullStockRound round, FullStockBatchSettings settings, CancellationToken cancellationToken)
    {
        var (run, connection, platformCode, now, correlationId, roundJobId) = (round.Run, round.Connection, round.PlatformCode, round.Now, round.CorrelationId, round.RoundJobId);
        if (run.Cursor < settings.Units.Count)
        {
            await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, now + TimeSpan.FromSeconds(FullStockReconcileRuns.MinGapSeconds(configuration, platformCode)), now, roundJobId, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return JobExecutionResult.SuccessWithNote("FULL_STOCK_BATCH_EMPTY", "Stok ve fiyat kontrolünün bu partisinde gönderilecek satır kalmadı; sonraki tur devam edecek.");
        }
        return await FullStockReconcileNightly.SendEndedAsync(db, configuration, run, connection, now, correlationId, roundJobId, cancellationToken);
    }
}
