using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The active marketplace connections with their order read on, judged by OrderReadStallPolicy (audit OPS-010). Read only:
// the API's /health/queues (the healthwatch alarm) and the worker's issue sync (the in-panel problem) both ask it.
public static class OrderReadStalls
{
    public sealed record Judged(Guid TenantId, Guid ConnectionId, string PlatformCode, DateTimeOffset? LastSuccessAt, TimeSpan Threshold, bool Stalled);

    public static async Task<IReadOnlyList<Judged>> JudgeAsync(AppDbContext db, Guid? tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rows = await (
                from connection in db.PlatformConnections.AsNoTracking()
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
                    connection.DisabledAt,
                    policy.IntervalSeconds,
                    policy.IdleBackoffEnabled,
                    policy.IdleIntervalSeconds,
                    cursor.LastSuccessAt
                })
            .ToListAsync(cancellationToken);
        return rows.Select(row =>
        {
            var threshold = OrderReadStallPolicy.Threshold(row.PlatformCode, row.IntervalSeconds, row.IdleBackoffEnabled, row.IdleIntervalSeconds);
            return new Judged(row.TenantId, row.ConnectionId, row.PlatformCode, row.LastSuccessAt, threshold,
                OrderReadStallPolicy.IsStalled(row.LastSuccessAt, row.DisabledAt, now, threshold));
        }).ToList();
    }

    public static async Task<IReadOnlyList<Judged>> FindAsync(AppDbContext db, Guid? tenantId, DateTimeOffset now, CancellationToken cancellationToken) =>
        [.. (await JudgeAsync(db, tenantId, now, cancellationToken)).Where(judged => judged.Stalled)];
}
