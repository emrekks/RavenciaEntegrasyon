using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// What the API's health checks read from the database (ARC-004): the checks decide healthy or degraded, this reads. All of
// it is system-wide on purpose (a probe of the whole installation, not of one tenant), so none of it has a TenantId filter.
public sealed class ApiHealthProbes(AppDbContext db, IConfiguration configuration)
{
    // /health/ready: the database answers.
    public Task<bool> CanConnectAsync(CancellationToken cancellationToken) => db.Database.CanConnectAsync(cancellationToken);

    // /health/queues: the oldest job that is really runnable (not held back by its connection's busy lock group or a quota
    // backoff, the panel's queue depth rule), the oldest one its workspace's own limit keeps waiting, and the leases that
    // expired more than five minutes ago.
    public async Task<(QueueHealthService.OldestWaits Oldest, int StaleLeases)> JobQueueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The worker's hot lane ceiling, read as QueueHealthService reads it: the lanes are the ones the worker leases by.
        var hotPriorityCeiling = Math.Clamp(configuration.GetValue("Worker:HotPriorityCeiling", WorkerLanes.DefaultHotPriorityCeiling), 0, 5);
        var oldest = await QueueHealthService.OldestRunnableAvailableAtAsync(db, (jobType, priority) => WorkerLaneModel.LaneFor(configuration, jobType, priority, hotPriorityCeiling), now, cancellationToken);
        var staleLeaseCutoff = now - TimeSpan.FromMinutes(5);
        var staleLeases = await db.IntegrationJobs.AcrossTenants("IntegrationJob@ApiHealthProbes.JobQueueAsync").AsNoTracking()
            .CountAsync(job => job.Status == JobStatus.Leased && job.LeaseExpiresAt < staleLeaseCutoff, cancellationToken);
        return (oldest, staleLeases);
    }

    // /health/order-reads: the platform codes of the active connections whose new-order read stalled (OrderReadStalls).
    public async Task<IReadOnlyList<string>> StalledOrderReadPlatformsAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        [.. (await OrderReadStalls.FindAsync(db, null, now, cancellationToken)).Select(stall => stall.PlatformCode)];
}
