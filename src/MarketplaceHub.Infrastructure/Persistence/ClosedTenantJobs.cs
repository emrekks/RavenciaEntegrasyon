using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What the job queue does with a job that runs while its tenant is closed (TenantGate). JobLeaseService asks here at each place a run ends
// or renews its lease; that no job of a closed tenant is leased is said in its SQL.
internal static class ClosedTenantJobs
{
    // The interrupted run is refunded: its attempt row is dropped so the next lease re-runs the job under the same attempt number.
    public static async Task<bool> PutBackAsync(AppDbContext db, IntegrationJob job, string code, string summary, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var attempt = await JobLeaseService.AttemptOf(db, job.TenantId, job.Id, job.AttemptCount).SingleOrDefaultAsync(cancellationToken);
        if (attempt is not null) db.JobAttempts.Remove(attempt);
        job.AttemptCount = Math.Max(0, job.AttemptCount - 1);
        JobStateMachine.MoveTo(job, JobStatus.RetryScheduled);
        job.AvailableAt = now;
        (job.LastErrorCode, job.LastErrorSummary) = (code, summary);
        job.LeaseTokenHash = null;
        job.LeaseExpiresAt = null;
        job.HeartbeatAt = null;
        job.BumpVersion();
        JobStateMachine.Publish(db, job, now);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public static Task<bool> PutBackAsync(AppDbContext db, IntegrationJob job, DateTimeOffset now, CancellationToken cancellationToken) =>
        PutBackAsync(db, job, TenantGate.ClosedCode, TenantGate.ClosedSummary, now, cancellationToken);

    // The tenant was closed while the run was on: what the closing kept it from doing (TenantGate.IsStopOfClosing) is no outcome of the
    // job. It waits for the reopening instead of ending blocked or spending its try. Every other result stands, a refusal of the
    // marketplace above all: put back, the refused request would go out again after the reopening.
    public static async Task<bool> WasHeldBackAsync(AppDbContext db, IntegrationJob job, JobExecutionResult result, CancellationToken cancellationToken) =>
        result.Kind is JobCompletionKind.Retry or JobCompletionKind.Blocked && TenantGate.IsStopOfClosing(result.ErrorCode)
        && !JobTypeRegistry.IsDestructive(job.JobType) && await TenantGate.IsClosedAsync(db, job.TenantId, cancellationToken);

    // At a heartbeat: a read of a closed tenant loses its lease, so the worker cancels it, and the mark lets the reaper put the job back
    // without spending its attempt. A write is left alone (IsStoppedByClosing), as on a shutdown: cancelled in flight it could be applied
    // with nothing recorded. It records the answer it waits for, and its next request is the one the main lock refuses.
    public static async Task<bool> StopsAsync(AppDbContext db, IntegrationJob job, JobAttempt? attempt, CancellationToken cancellationToken)
    {
        if (!JobTypeRegistry.IsStoppedByClosing(job.JobType) || !await TenantGate.IsClosedAsync(db, job.TenantId, cancellationToken)) return false;
        if (attempt is { CompletedAt: null }) (attempt.ErrorCode, attempt.ErrorSummary) = (TenantGate.ClosedCode, TenantGate.ClosedSummary);
        return true;
    }

    // The closed ones among the tenants of the expired leases.
    public static async Task<IReadOnlyCollection<Guid>> ClosedAmongAsync(AppDbContext db, IReadOnlyCollection<IntegrationJob> expired, CancellationToken cancellationToken)
    {
        if (expired.Count == 0) return [];
        var tenants = expired.Select(job => job.TenantId).Distinct().ToArray();
        return await db.Tenants.AsNoTracking().Where(tenant => tenants.Contains(tenant.Id) && tenant.Status == RecordStatus.Disabled).Select(tenant => tenant.Id).ToListAsync(cancellationToken);
    }

    // At the reaper: a run its tenant's closing stopped (StopsAsync marked it), or one that died while its tenant is closed, goes back without
    // spending its attempt: nothing leases it before the tenant opens again. A write that died is given back only where a second run
    // cannot send twice (ShutdownHandover's types); any other one counts as run, as for an open tenant.
    public static bool GoesBackFree(IntegrationJob job, JobAttempt? attempt, IReadOnlyCollection<Guid> closedTenants) =>
        attempt is { CompletedAt: null } && (attempt.ErrorCode == TenantGate.ClosedCode
            || closedTenants.Contains(job.TenantId) && (JobTypeRegistry.IsStoppedByClosing(job.JobType) || ShutdownHandover.Applies(job.JobType)));
}
