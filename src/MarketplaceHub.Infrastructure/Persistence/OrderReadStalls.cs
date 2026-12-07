using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The active marketplace connections with their order read on, judged by OrderReadStallPolicy (audit OPS-010). Read only:
// the API's /health/order-reads (the healthwatch alarm) and the worker's issue sync (the in-panel problem) both ask it.
// A connection whose activation import (activation-bootstrap jobs) is still open is not judged: its new-order reads wait
// for it (INITIAL_SYNC_PENDING). The stall is counted from the later of the last completed read, the newest activation
// import's creation (Aktifleştir) and the order flow's switch-on (ConnectionSyncPolicy.EnabledAt).
public static class OrderReadStalls
{
    // Since: the moment the stall is counted from (OrderReadStallPolicy.Since).
    public sealed record Judged(Guid TenantId, Guid ConnectionId, string PlatformCode, DateTimeOffset? LastSuccessAt, DateTimeOffset Since, TimeSpan Threshold, bool Stalled);

    public static async Task<IReadOnlyList<Judged>> JudgeAsync(AppDbContext db, Guid? tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var bootstrapPrefix = MarketplaceJobTypes.ActivationBootstrapPrefix;
        var rows = await (
                from connection in db.PlatformConnections.AsNoTracking()
                join policy in db.ConnectionSyncPolicies.AsNoTracking() on new { connection.TenantId, ConnectionId = connection.Id } equals new { policy.TenantId, policy.ConnectionId }
                join cursor in db.SyncCursors.AsNoTracking().Where(x => x.ResourceType == OrderReadStallPolicy.Resource)
                    on new { connection.TenantId, ConnectionId = connection.Id } equals new { cursor.TenantId, cursor.ConnectionId }
                where (tenantId == null || connection.TenantId == tenantId)
                    && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                    && OrderReadStallPolicy.MarketplacePlatforms.Contains(connection.PlatformCode)
                    && policy.ResourceType == "ORDERS" && policy.Enabled
                    && !db.IntegrationJobs.Any(job => job.TenantId == connection.TenantId && job.ConnectionId == connection.Id
                        && job.JobDedupKey.StartsWith(bootstrapPrefix)
                        && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled))
                select new
                {
                    connection.TenantId,
                    ConnectionId = connection.Id,
                    connection.PlatformCode,
                    policy.IntervalSeconds,
                    policy.IdleBackoffEnabled,
                    policy.IdleIntervalSeconds,
                    policy.EnabledAt,
                    ActivatedAt = db.IntegrationJobs
                        .Where(job => job.TenantId == connection.TenantId && job.ConnectionId == connection.Id && job.JobDedupKey.StartsWith(bootstrapPrefix))
                        .Max(job => (DateTimeOffset?)job.CreatedAt),
                    cursor.LastSuccessAt
                })
            .ToListAsync(cancellationToken);
        return rows.Select(row =>
        {
            var threshold = OrderReadStallPolicy.Threshold(row.PlatformCode, row.IntervalSeconds, row.IdleBackoffEnabled, row.IdleIntervalSeconds);
            var activeSince = OrderReadStallPolicy.Later(row.ActivatedAt, row.EnabledAt);
            return new Judged(row.TenantId, row.ConnectionId, row.PlatformCode, row.LastSuccessAt,
                row.LastSuccessAt is { } success ? OrderReadStallPolicy.Since(success, activeSince) : activeSince ?? now, threshold,
                OrderReadStallPolicy.IsStalled(row.LastSuccessAt, activeSince, now, threshold));
        }).ToList();
    }

    public static async Task<IReadOnlyList<Judged>> FindAsync(AppDbContext db, Guid? tenantId, DateTimeOffset now, CancellationToken cancellationToken) =>
        [.. (await JudgeAsync(db, tenantId, now, cancellationToken)).Where(judged => judged.Stalled)];
}
