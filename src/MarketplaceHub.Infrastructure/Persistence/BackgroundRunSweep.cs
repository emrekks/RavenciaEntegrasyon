using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Z8 (review of 17 Dec 2026): what the jobs of a background run could not finish themselves. Runs with the external effect
// sweep (WorkerUpkeepLoops):
//   - an open item whose job ended without closing it (cancelled in İşlem Takibi, dead, blocked, gone) is closed by its decision
//     rows (BackgroundRuns.VerdictAsync over every attempt key): an attempt that was sent counts as sent whatever became of the
//     job; no decision row means nothing left the panel;
//   - a running run without an open item is ended (its notice written);
//   - an item told as unknown whose decision has settled since is updated, and its run's notice with it (no new notice);
//   - the running invoice runs are settled from their invoices (InvoiceRuns): the end of every invoice no request or job settled.
public static class BackgroundRunSweep
{
    private const int MaximumPerPass = 200;
    private static readonly TimeSpan RefreshUnknownFor = TimeSpan.FromDays(7);

    public static async Task<int> SweepAsync(AppDbContext db, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var changed = await CloseOrphansAsync(db, now, cancellationToken);
        var openItems = db.Set<BackgroundRunItem>().AcrossTenants("BackgroundRunItem@BackgroundRunSweep.SweepAsync");
        var running = await db.Set<BackgroundRun>().AcrossTenants("BackgroundRun@BackgroundRunSweep.SweepAsync").AsNoTracking().Where(x => x.Status == BackgroundRunStatuses.Running && !InvoiceRunPolicy.Kinds.Contains(x.Kind)
                && !openItems.Any(item => item.TenantId == x.TenantId && item.RunId == x.Id && (item.Status == BackgroundRunItemStatuses.Queued || item.Status == BackgroundRunItemStatuses.Running)))
            .OrderBy(x => x.CreatedAt).Select(x => new { x.TenantId, x.Id }).Take(MaximumPerPass).ToListAsync(cancellationToken);
        foreach (var run in running)
        {
            using var part = db.ServeTenant(run.TenantId);
            if (await BackgroundRuns.TryCompleteAsync(db, run.TenantId, run.Id, now, cancellationToken)) changed++;
        }
        db.ChangeTracker.Clear();
        changed += await RefreshUnknownAsync(db, now, cancellationToken);
        // Z11: finished runs go after BackgroundRunPolicy.Retention (their items with them); a running one never.
        var cutoff = now - BackgroundRunPolicy.Retention;
        await db.Set<BackgroundRun>().AcrossTenants("BackgroundRun@BackgroundRunSweep.SweepAsync").Where(x => x.Status == BackgroundRunStatuses.Completed && x.CompletedAt < cutoff)
            .OrderBy(x => x.CompletedAt).Take(MaximumPerPass).ExecuteDeleteAsync(cancellationToken);
        // Last, so a fault there never keeps the returns' steps above from running.
        return changed + await SettleInvoiceRunsAsync(db, now, cancellationToken);
    }

    // The oldest first: no run is passed over for ever, and each closes at InvoiceRunPolicy.MaximumAge at the latest.
    private static async Task<int> SettleInvoiceRunsAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var runs = await db.Set<BackgroundRun>().AcrossTenants("BackgroundRun@BackgroundRunSweep.SettleInvoiceRunsAsync").AsNoTracking().OfOpenTenants(db)
            .Where(x => x.Status == BackgroundRunStatuses.Running && InvoiceRunPolicy.Kinds.Contains(x.Kind))
            .OrderBy(x => x.CreatedAt).Select(x => new { x.TenantId, x.Id }).Take(MaximumPerPass).ToListAsync(cancellationToken);
        var changed = 0;
        foreach (var run in runs)
        {
            db.ChangeTracker.Clear();
            using var part = db.ServeTenant(run.TenantId);
            if (await InvoiceRuns.SettleAsync(db, run.TenantId, run.Id, now, cancellationToken)) changed++;
        }
        db.ChangeTracker.Clear();
        return changed;
    }

    private static async Task<int> CloseOrphansAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var openJobs = db.IntegrationJobs.AcrossTenants("IntegrationJob@BackgroundRunSweep.CloseOrphansAsync");
        var orphans = await db.Set<BackgroundRunItem>().AcrossTenants("BackgroundRunItem@BackgroundRunSweep.CloseOrphansAsync")
            .Where(item => item.SubjectType == ReturnBulkActionPolicy.SubjectType && (item.Status == BackgroundRunItemStatuses.Queued || item.Status == BackgroundRunItemStatuses.Running)
                && !openJobs.Any(job => job.TenantId == item.TenantId && job.Id == item.JobId
                    && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled)))
            .OrderBy(item => item.CreatedAt).Take(MaximumPerPass).ToListAsync(cancellationToken);
        var changed = 0;
        foreach (var item in orphans)
        {
            // An item inserted a moment ago may not have its job id yet (the request sets it in the same transaction).
            if (item.JobId is null && now - item.CreatedAt < TimeSpan.FromMinutes(5)) continue;
            using var part = db.ServeTenant(item.TenantId);
            var verdict = await BackgroundRuns.VerdictAsync(db, item, now, cancellationToken);
            var job = item.JobId is { } jobId
                ? await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == item.TenantId && x.Id == jobId).Select(x => new { x.Status, x.LastErrorSummary }).SingleOrDefaultAsync(cancellationToken)
                : null;
            var final = verdict.Step switch
            {
                ReturnBulkStep.Succeeded or ReturnBulkStep.Failed or ReturnBulkStep.Unknown => verdict,
                // Sent and being checked, with no job left to look again: told as unknown; the effect check goes on.
                ReturnBulkStep.Verifying => new ReturnBulkVerdict(ReturnBulkStep.Unknown, verdict.Code, "Karar pazaryerine gönderildi; sonucu doğrulanıyor."),
                // Nothing was sent (no decision row, or only refusals that never left the panel).
                _ => new ReturnBulkVerdict(ReturnBulkStep.Failed, job?.Status == JobStatus.Cancelled ? "JOB_CANCELLED" : "RETURN_BULK_JOB_STOPPED",
                    job?.Status == JobStatus.Cancelled ? "İşlem durduruldu; karar gönderilmedi." : $"İşlem tamamlanamadı; karar gönderilmedi.{(string.IsNullOrWhiteSpace(job?.LastErrorSummary) ? "" : $" {job.LastErrorSummary}")}")
            };
            await BackgroundRuns.CloseAsync(db, item, final, final.Message, now, cancellationToken);
            changed++;
        }
        if (changed == 0) return 0;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // An item's own job closed it meanwhile (it ended right after this pass read it): its close stands; the next pass
            // looks at the rest again.
            db.ChangeTracker.Clear();
            return 0;
        }
        return changed;
    }

    // Z-3: an UNKNOWN item is read again with a growing wait (a tenth of its age, two minutes to an hour), not every pass for a
    // week; an item whose claim and decisions were deleted is never read again. A conflict with a job that saved meanwhile
    // leaves the pass's changes for the next pass instead of failing the sweep (and its retention step).
    internal static TimeSpan RecheckAfter(TimeSpan age) => TimeSpan.FromTicks(Math.Clamp(age.Ticks / 10, TimeSpan.FromMinutes(2).Ticks, TimeSpan.FromHours(1).Ticks));

    private static async Task<int> RefreshUnknownAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = now - RefreshUnknownFor;
        var unknown = (await db.Set<BackgroundRunItem>().AcrossTenants("BackgroundRunItem@BackgroundRunSweep.RefreshUnknownAsync")
            .Where(item => item.SubjectType == ReturnBulkActionPolicy.SubjectType && item.Status == BackgroundRunItemStatuses.Unknown && item.CompletedAt >= since
                && item.ErrorCode != BackgroundRuns.ClaimGone.Code)
            .OrderBy(item => item.CheckedAt ?? item.CompletedAt).Take(MaximumPerPass).ToListAsync(cancellationToken))
            .Where(item => item.CheckedAt is null || now - item.CheckedAt >= RecheckAfter(now - item.CompletedAt!.Value)).ToList();
        if (unknown.Count == 0) return 0;
        var runs = new HashSet<(Guid TenantId, Guid RunId)>();
        foreach (var item in unknown)
        {
            using var part = db.ServeTenant(item.TenantId);
            item.CheckedAt = now;
            item.BumpVersion();
            var verdict = await BackgroundRuns.VerdictAsync(db, item, now, cancellationToken);
            if (verdict.Step is not (ReturnBulkStep.Succeeded or ReturnBulkStep.Failed)) continue;
            await BackgroundRuns.CloseAsync(db, item, verdict, null, now, cancellationToken);
            runs.Add((item.TenantId, item.RunId));
        }
        var notices = new List<ServerNotices.Notice>();
        foreach (var (tenantId, runId) in runs)
        {
            using var part = db.ServeTenant(tenantId);
            var run = await db.Set<BackgroundRun>().SingleAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
            if (run.Status != BackgroundRunStatuses.Completed) continue;
            var key = BackgroundRunPolicy.NoticeKey(runId);
            var noticed = await db.PanelNotifications.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ClientKey == key, cancellationToken);
            var items = await db.Set<BackgroundRunItem>().AsNoTracking().Where(x => x.TenantId == tenantId && x.RunId == runId).ToListAsync(cancellationToken);
            // The tracked items carry the new outcome; the rest come as stored. A notice no longer kept is not written again.
            var current = items.Select(stored => unknown.FirstOrDefault(x => x.Id == stored.Id) ?? stored).ToList();
            if (noticed) notices.Add(BackgroundRuns.EndNotice(run, current, now));
            run.BumpVersion();
        }
        // The items, the runs and their restated notices stand together (one transaction), as they did in one save.
        await using var transaction = notices.Count > 0 ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return 0;
        }
        foreach (var notice in notices)
        {
            using var part = db.ServeTenant(notice.TenantId);
            await ServerNotices.WriteAsync(db, notice, ServerNotices.Repeat.Restate, cancellationToken);
        }
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return runs.Count;
    }
}
