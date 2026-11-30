using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Tam Stok Uzlaştırma" (FullStockReconcilePolicy): a run walks its plan through its own chain of rounds (STOCK_RECONCILIATION
// jobs whose key names the run). The chain alone sets the pace: one batch per round, the next round PaceMinutes later, and
// it re-arms itself while a batch is still on its way. The connection's regular reconciliation rounds never take a batch.
// A batch is one PRICE_INVENTORY_SYNC job, built by the normal composer for the run's next units with the stock marks
// bypassed (as "Stoğu Yeniden Gönder" does): the same gates, limits, lanes and order-read guard (at SUBMIT). A connection
// that is no longer eligible (passive, writes off, automatic writes off) or a batch that was cancelled or could not be sent
// pauses the run; only the owner's Devam Et continues it.
internal sealed partial class PriceStockService
{
    private static readonly TimeSpan InFlightRecheck = TimeSpan.FromMinutes(5);

    // The run a round belongs to: its key ("full-stock-reconcile:{run}:round:…"). Null for every other job.
    private async Task<Guid?> FullStockRunOfJobAsync(Guid tenantId, Guid? jobId, CancellationToken cancellationToken)
    {
        if (jobId is not { } id) return null;
        var key = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == id).Select(x => x.JobDedupKey).SingleOrDefaultAsync(cancellationToken);
        return FullStockReconcilePolicy.RunOfRoundKey(key);
    }

    internal async Task<JobExecutionResult> FullStockChainAsync(Guid tenantId, Guid connectionId, Guid runId, Guid? roundJobId, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var run = await db.FullStockReconcileRuns.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId && x.ConnectionId == connectionId, cancellationToken);
        if (run is null || run.Status != FullStockReconcilePolicy.Running)
            return JobExecutionResult.SuccessWithNote("FULL_STOCK_RECONCILE_NOT_RUNNING", "Tam stok uzlaştırması çalışmıyor; bu tur bir şey göndermedi.");
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        var open = await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, connectionId, cancellationToken);
        var skip = connection is null ? "Bağlantı bulunamadı." : FullStockReconcileRuns.SkipReason(connection, open, FullStockReconcileRuns.GlobalWritesEnabled(configuration));
        if (skip is not null)
            return await FullStockReconcileRuns.PauseAsync(db, run, connection, FullStockReconcileRuns.IneligibleReason(skip), now, cancellationToken);
        var pace = TimeSpan.FromMinutes(FullStockReconcileRuns.PaceMinutes(configuration));

        // The previous batch, once it ended. A missing job (removed by the retention) counts as ended.
        if (run.CurrentJobId is { } previous)
        {
            var job = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == previous).Select(x => new { x.Status, x.LastErrorSummary }).SingleOrDefaultAsync(cancellationToken);
            if (job is not null && job.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled)
            {
                await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, now + InFlightRecheck, now, roundJobId, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return JobExecutionResult.SuccessWithNote("FULL_STOCK_BATCH_IN_FLIGHT", "Tam stok uzlaştırmasının partisi henüz bitmedi; sonraki tur devam edecek.");
            }
            var outcomes = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == tenantId && x.JobId == previous)
                .GroupBy(x => x.Result).Select(group => new { Result = group.Key, Count = group.Count() }).ToListAsync(cancellationToken);
            int Count(params string[] results) => outcomes.Where(x => results.Contains(x.Result)).Sum(x => x.Count);
            var sent = outcomes.Sum(x => x.Count);
            var applied = Count(PriceStockSendResults.Applied, PriceStockSendResults.Unchanged, PriceStockSendResults.Superseded);
            var rejected = Count(PriceStockSendResults.Rejected, PriceStockSendResults.Failed);
            var unknown = sent - applied - rejected;
            var skipped = Math.Max(0, run.CurrentJobLines - sent);
            run.AppliedCount += applied; run.RejectedCount += rejected; run.UnknownCount += unknown; run.SkippedCount += skipped;
            run.SentCount += sent - run.CurrentJobLines;
            run.CurrentJobId = null; run.CurrentJobLines = 0; run.UpdatedAt = now; run.Version++;
            if (job?.Status == JobStatus.Cancelled)
                return await FullStockReconcileRuns.PauseAsync(db, run, connection, "Partinin işi iptal edildi; gönderilmeyen satırlar kaldı. Kontrol edip Devam Et ile sürdürün.", now, cancellationToken);
            if (sent == 0 && job is not null && job.Status is not JobStatus.Succeeded)
                return await FullStockReconcileRuns.PauseAsync(db, run, connection, $"Parti pazaryerine gönderilemedi: {job.LastErrorSummary ?? "neden kaydedilmedi"}", now, cancellationToken);
            if (FullStockReconcilePolicy.Paces(sent == 0 ? 0 : (rejected + unknown) / (double)sent, sent, FullStockReconcileRuns.PauseShare(configuration)))
                return await FullStockReconcileRuns.PauseAsync(db, run, connection, $"Son partide gönderilen {sent} satırın {rejected + unknown} tanesi reddedildi ya da sonucu belirsiz kaldı.", now, cancellationToken,
                    FullStockReconcilePolicy.PausedMessage(connection!.DisplayName, sent, rejected + unknown));
        }

        var units = FullStockReconcileRuns.Units(run);
        var holdPrice = StockResendPolicy.HoldsPriceInRequest(connection!.PlatformCode);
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
            // Counted as planned now; the lines the batch really sent replace it when its answer is read.
            run.CurrentJobId = id; run.CurrentJobLines = draft.Lines.Count; run.SentCount += draft.Lines.Count;
            await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, now + pace, now, roundJobId, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return JobExecutionResult.SuccessWithNote("FULL_STOCK_BATCH_QUEUED", $"Tam stok uzlaştırması: {draft.Lines.Count} satırlık parti kuyruğa alındı ({run.Cursor}/{units.Count}).");
        }
        if (run.Cursor < units.Count)
        {
            await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, now + pace, now, roundJobId, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return JobExecutionResult.SuccessWithNote("FULL_STOCK_BATCH_EMPTY", "Tam stok uzlaştırmasının bu partisinde gönderilecek satır kalmadı; sonraki tur devam edecek.");
        }
        return await FullStockReconcileRuns.CompleteAsync(db, run, connection, now, cancellationToken);
    }
}
