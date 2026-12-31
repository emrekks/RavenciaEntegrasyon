using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The active marketplace connections with their order read on, judged by OrderReadStallPolicy (audit OPS-010). Read only:
// the API's /health/order-reads (the healthwatch alarm) and the worker's issue sync (the in-panel problem) both ask it.
// A connection whose first order read (its activation import's orders job) is still open is not judged: its new-order reads wait
// for it (INITIAL_SYNC_PENDING, FirstReads). The stall is counted from the later of the last completed read, the newest activation
// import's creation (Aktifleştir) and the order flow's switch-on (ConnectionSyncPolicy.EnabledAt).
public static class OrderReadStalls
{
    // Since: the moment the stall is counted from (OrderReadStallPolicy.Since).
    public sealed record Judged(Guid TenantId, Guid ConnectionId, string PlatformCode, DateTimeOffset? LastSuccessAt, DateTimeOffset Since, TimeSpan Threshold, bool Stalled);

    public static async Task<IReadOnlyList<Judged>> JudgeAsync(AppDbContext db, Guid? tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var connections = await (
                from connection in db.PlatformConnections.AcrossTenants("PlatformConnection@OrderReadStalls.JudgeAsync").AsNoTracking().OfOpenTenants(db)
                join policy in db.ConnectionSyncPolicies.AsNoTracking() on new { connection.TenantId, ConnectionId = connection.Id } equals new { policy.TenantId, policy.ConnectionId }
                join cursor in db.SyncCursors.AsNoTracking().Where(x => x.ResourceType == OrderReadStallPolicy.Resource)
                    on new { connection.TenantId, ConnectionId = connection.Id } equals new { cursor.TenantId, cursor.ConnectionId }
                where (tenantId == null || connection.TenantId == tenantId)
                    && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                    && OrderReadStallPolicy.MarketplacePlatforms.Contains(connection.PlatformCode)
                    && policy.ResourceType == "ORDERS" && policy.Enabled
                select new
                {
                    connection.TenantId,
                    ConnectionId = connection.Id,
                    connection.PlatformCode,
                    policy.IntervalSeconds,
                    policy.IdleBackoffEnabled,
                    policy.IdleIntervalSeconds,
                    policy.EnabledAt,
                    cursor.LastSuccessAt
                })
            .ToListAsync(cancellationToken);
        var imports = await ActivationImportsAsync(db, connections.Select(x => (x.TenantId, x.ConnectionId)).ToList(), cancellationToken);
        return connections.Where(row => !imports.TryGetValue(row.ConnectionId, out var import) || !import.Open).Select(row =>
        {
            DateTimeOffset? activatedAt = imports.TryGetValue(row.ConnectionId, out var import) ? import.NewestCreatedAt : null;
            var threshold = OrderReadStallPolicy.Threshold(row.PlatformCode, row.IntervalSeconds, row.IdleBackoffEnabled, row.IdleIntervalSeconds);
            var activeSince = OrderReadStallPolicy.Later(activatedAt, row.EnabledAt);
            // A connection whose new-order read never completed is judged from the end of its activation import: until then the
            // import shows its own progress, after it nothing else would say that no order arrives.
            var lastRead = row.LastSuccessAt ?? (imports.TryGetValue(row.ConnectionId, out var ended) ? ended.EndedAt : null);
            return new Judged(row.TenantId, row.ConnectionId, row.PlatformCode, row.LastSuccessAt,
                lastRead is { } success ? OrderReadStallPolicy.Since(success, activeSince) : activeSince ?? now, threshold,
                OrderReadStallPolicy.IsStalled(lastRead, activeSince, now, threshold));
        }).ToList();
    }

    public static async Task<IReadOnlyList<Judged>> FindAsync(AppDbContext db, Guid? tenantId, DateTimeOffset now, CancellationToken cancellationToken) =>
        [.. (await JudgeAsync(db, tenantId, now, cancellationToken)).Where(judged => judged.Stalled)];

    private readonly record struct Import(DateTimeOffset NewestCreatedAt, bool Open, DateTimeOffset EndedAt);

    // The activation imports' order reads (key prefix and end) of the given connections in one read, not one read of the jobs table per
    // connection: per connection the newest creation, whether one is still open (pending, leased or waiting to retry) and when the
    // last one ended (its creation when it stopped without an end time: blocked or waiting for review). The
    // job types (ActivationBootstrapJobTypes) let the jobs index (TenantId, JobType, JobDedupKey) answer it.
    private static async Task<Dictionary<Guid, Import>> ActivationImportsAsync(AppDbContext db, List<(Guid TenantId, Guid ConnectionId)> connections, CancellationToken cancellationToken)
    {
        if (connections.Count == 0) return [];
        var prefix = MarketplaceJobTypes.ActivationBootstrapPrefix;
        var types = ActivationBootstrapJobTypes.All;
        var tenantIds = connections.Select(x => x.TenantId).Distinct().ToArray();
        var connectionIds = connections.Select(x => (Guid?)x.ConnectionId).ToArray();
        var rows = await db.IntegrationJobs.AcrossTenants("IntegrationJob@OrderReadStalls.ActivationImportsAsync").AsNoTracking()
            .Where(job => tenantIds.Contains(job.TenantId) && types.Contains(job.JobType) && connectionIds.Contains(job.ConnectionId) && job.JobDedupKey.StartsWith(prefix) && job.JobDedupKey.EndsWith(":orders"))
            .GroupBy(job => new { job.TenantId, job.ConnectionId })
            .Select(group => new
            {
                group.Key.TenantId,
                group.Key.ConnectionId,
                Newest = group.Max(job => job.CreatedAt),
                Ended = group.Max(job => job.CompletedAt ?? job.CreatedAt),
                Open = group.Count(job => job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled)
            })
            .ToListAsync(cancellationToken);
        // The group's tenant matches the connection's (a connection id belongs to one tenant); a job of another tenant naming it does not count.
        var tenantOf = connections.ToDictionary(x => x.ConnectionId, x => x.TenantId);
        return rows.Where(row => row.ConnectionId is { } id && tenantOf.TryGetValue(id, out var tenant) && tenant == row.TenantId)
            .ToDictionary(row => row.ConnectionId!.Value, row => new Import(row.Newest, row.Open > 0, row.Ended));
    }
}
