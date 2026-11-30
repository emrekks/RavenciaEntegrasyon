using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Tam Stok Uzlaştırma" (FullStockReconcilePolicy): a round of the connection's stock reconciliation that had nothing of
// its own to send takes the next batch of the connection's running full run. The batch is one PRICE_INVENTORY_SYNC job,
// built by the normal composer for the run's next units with their stock marks bypassed (as "Stoğu Yeniden Gönder" does):
// the same gates (automatic writes open), limits, lanes and order-read guard (at SUBMIT); a "system" job, so the
// incremental round waits for it and it waits for any automatic push of the connection. A round starts a scheduled run
// when the connection's own schedule is due, and nothing else starts one.
internal sealed partial class PriceStockService
{
    internal async Task<JobExecutionResult?> FullStockRoundAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null || !FullStockReconcileRuns.Platforms.Contains(connection.PlatformCode)) return null;
        var run = await db.FullStockReconcileRuns.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == FullStockReconcilePolicy.Running, cancellationToken)
            ?? await StartScheduledFullRunAsync(tenantId, connection, correlationId, now, cancellationToken);
        if (run is null) return null;
        var pace = TimeSpan.FromMinutes(FullStockReconcileRuns.PaceMinutes(configuration));

        // The previous batch, once it ended: its lines' outcomes from its send log rows.
        if (run.CurrentJobId is { } previous)
        {
            var job = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == previous).Select(x => new { x.Status }).SingleOrDefaultAsync(cancellationToken);
            if (job is not null && job.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled)
                return JobExecutionResult.SuccessWithNote("FULL_STOCK_BATCH_IN_FLIGHT", "Tam stok uzlaştırmasının partisi henüz bitmedi; sonraki tur devam edecek.");
            var outcomes = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == tenantId && x.JobId == previous)
                .GroupBy(x => x.Result).Select(group => new { Result = group.Key, Count = group.Count() }).ToListAsync(cancellationToken);
            int Count(params string[] results) => outcomes.Where(x => results.Contains(x.Result)).Sum(x => x.Count);
            var applied = Count(PriceStockSendResults.Applied, PriceStockSendResults.Unchanged, PriceStockSendResults.Superseded);
            var rejected = Count(PriceStockSendResults.Rejected, PriceStockSendResults.Failed);
            var unknown = Math.Max(0, run.CurrentJobLines - applied - rejected);
            run.AppliedCount += applied; run.RejectedCount += rejected; run.UnknownCount += unknown;
            var lines = run.CurrentJobLines;
            run.CurrentJobId = null; run.CurrentJobLines = 0; run.UpdatedAt = now; run.Version++;
            if (FullStockReconcilePolicy.Paces(lines == 0 ? 0 : (rejected + unknown) / (double)lines, lines, FullStockReconcileRuns.PauseShare(configuration)))
            {
                run.Status = FullStockReconcilePolicy.Paused;
                run.PauseReason = $"Son partideki {lines} satırın {rejected + unknown} tanesi reddedildi ya da sonucu belirsiz kaldı.";
                await db.SaveChangesAsync(cancellationToken);
                await FullStockReconcileRuns.NotifyAsync(db, run, connection, FullStockReconcilePolicy.PausedKey(run.Id, run.Cursor), PanelNotificationSeverities.Warning, FullStockReconcilePolicy.PausedTitle,
                    FullStockReconcilePolicy.PausedMessage(connection.DisplayName, lines, rejected + unknown), now, cancellationToken);
                return JobExecutionResult.SuccessWithNote("FULL_STOCK_RECONCILE_PAUSED", run.PauseReason);
            }
        }

        var units = FullStockReconcileRuns.Units(run);
        var holdPrice = StockResendPolicy.HoldsPriceInRequest(connection.PlatformCode);
        // A batch the composer leaves empty (every offer of it refused, changed or gone since the plan) moves the cursor on;
        // a few of them in a row are walked in the same round.
        for (var attempt = 0; attempt < 5 && run.Cursor < units.Count; attempt++)
        {
            var cursor = run.Cursor;
            var batch = units.Skip(cursor).Take(Math.Max(1, run.BatchSize)).ToList();
            var variantIds = batch.SelectMany(unit => unit).Distinct().ToArray();
            var composer = new PriceInventoryComposer(db);
            var build = await composer.BuildAsync(tenantId, connectionId, cancellationToken, automatic: true, holdPrice: holdPrice, resendVariantIds: variantIds, resendRideAlong: true);
            foreach (var invalid in composer.InvalidOffers)
                await RecordOfferIssue(tenantId, connectionId, invalid.VariantId, invalid.Code, invalid.Message, cancellationToken);
            run.Cursor += batch.Count; run.ProcessedCount += variantIds.Length; run.UpdatedAt = now; run.Version++;
            if (!build.Succeeded || build.Value!.Lines.Count == 0) continue;
            var draft = build.Value;
            var id = Guid.CreateVersion7();
            var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(id, connectionId, "SUBMIT", draft.PayloadHash, draft.PayloadJson, draft.Lines, null, null,
                Automatic: true, Trigger: PriceStockSendTriggers.FullReconcile, HoldPrice: holdPrice, ResendVariantIds: variantIds, ResendRideAlong: true));
            Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.PriceInventorySync, payload, FullStockReconcilePolicy.BatchDedupKey(run.Id, cursor), correlationId, now)
            {
                Id = id,
                Priority = JobPriorityPolicy.For(MarketplaceJobTypes.PriceInventorySync, userInitiated: false),
                MaxAttempts = 10,
                CreatedAt = now
            });
            run.CurrentJobId = id; run.CurrentJobLines = draft.Lines.Count; run.SentCount += draft.Lines.Count;
            await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, now + pace, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return JobExecutionResult.SuccessWithNote("FULL_STOCK_BATCH_QUEUED", $"Tam stok uzlaştırması: {draft.Lines.Count} satırlık parti kuyruğa alındı ({run.Cursor}/{units.Count}).");
        }
        if (run.Cursor < units.Count)
        {
            await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, now + pace, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return JobExecutionResult.SuccessWithNote("FULL_STOCK_BATCH_EMPTY", "Tam stok uzlaştırmasının bu partisinde gönderilecek satır kalmadı; sonraki tur devam edecek.");
        }
        run.Status = FullStockReconcilePolicy.Completed; run.CompletedAt = now; run.UpdatedAt = now; run.Version++;
        await db.SaveChangesAsync(cancellationToken);
        await FullStockReconcileRuns.NotifyAsync(db, run, connection, FullStockReconcilePolicy.DoneKey(run.Id), PanelNotificationSeverities.Success, FullStockReconcilePolicy.DoneTitle,
            FullStockReconcilePolicy.DoneMessage(connection.DisplayName, run.SentCount, run.AppliedCount, run.RejectedCount, run.UnknownCount), now, cancellationToken);
        return JobExecutionResult.SuccessWithNote("FULL_STOCK_RECONCILE_COMPLETED", "Tam stok uzlaştırması tamamlandı.");
    }

    // The connection's schedule (Kapalı unless the owner set it): a due slot starts a run, once. A slot that finds a run
    // still open is taken as used.
    private async Task<FullStockReconcileRun?> StartScheduledFullRunAsync(Guid tenantId, PlatformConnection connection, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var schedule = await db.FullStockReconcileSchedules.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connection.Id, cancellationToken);
        if (schedule is null || FullStockReconcilePolicy.DueSlot(schedule.Frequency, schedule.Hour, schedule.DayOfWeek, schedule.LastStartedAt, now) is not { } slot) return null;
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        await FullStockReconcileRuns.LockTenantAsync(db, tenantId, cancellationToken);
        schedule.LastStartedAt = slot; schedule.Version++;
        FullStockReconcileRun? run = null;
        if (!await db.FullStockReconcileRuns.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connection.Id && (x.Status == FullStockReconcilePolicy.Running || x.Status == FullStockReconcilePolicy.Paused), cancellationToken))
        {
            var plan = await FullStockReconcileRuns.PlanAsync(db, tenantId, connection, cancellationToken);
            await FullStockReconcileRuns.RecordDraftHeldAsync(db, tenantId, connection.Id, plan, now, cancellationToken);
            if (plan.Units.Count > 0)
            {
                run = FullStockReconcileRuns.NewRun(tenantId, connection.Id, plan, FullStockReconcilePolicy.ScheduledTrigger, null, $"schedule:{slot:yyyyMMddHH}", FullStockReconcileRuns.BatchSize(configuration, connection.PlatformCode), now);
                db.FullStockReconcileRuns.Add(run);
            }
        }
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return run;
    }

    // A round the run queued itself waits while the run's batch (or another automatic push) is still on its way.
    private async Task<bool> IsFullStockRoundAsync(Guid? jobId, CancellationToken cancellationToken) =>
        jobId is { } id && await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.Id == id && x.JobDedupKey.StartsWith(FullStockReconcilePolicy.DedupPrefix), cancellationToken);
}
