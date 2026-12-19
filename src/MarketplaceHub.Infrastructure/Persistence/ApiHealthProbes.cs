using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What the API's health checks read from the database (ARC-004): the checks decide healthy or degraded, this reads. All of
// it is system-wide on purpose (a probe of the whole installation, not of one tenant), so none of it has a TenantId filter.
public sealed class ApiHealthProbes(AppDbContext db)
{
    // /health/ready: the database answers.
    public Task<bool> CanConnectAsync(CancellationToken cancellationToken) => db.Database.CanConnectAsync(cancellationToken);

    // /health/queues: the oldest job that is really runnable (not held back by its connection's busy lock group or a quota
    // backoff, the panel's queue depth rule) and the leases that expired more than five minutes ago.
    public async Task<(DateTimeOffset? OldestRunnableAvailableAt, int StaleLeases)> JobQueueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var oldestRunnable = await QueueHealthService.OldestRunnableAvailableAtAsync(db, now, cancellationToken);
        var staleLeaseCutoff = now - TimeSpan.FromMinutes(5);
        var staleLeases = await db.IntegrationJobs.AcrossTenants("IntegrationJob@ApiHealthProbes.JobQueueAsync").AsNoTracking()
            .CountAsync(job => job.Status == JobStatus.Leased && job.LeaseExpiresAt < staleLeaseCutoff, cancellationToken);
        return (oldestRunnable, staleLeases);
    }

    // /health/order-reads: the platform codes of the active connections whose new-order read stalled (OrderReadStalls).
    public async Task<IReadOnlyList<string>> StalledOrderReadPlatformsAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        [.. (await OrderReadStalls.FindAsync(db, null, now, cancellationToken)).Select(stall => stall.PlatformCode)];
}
