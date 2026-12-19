using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>
/// Keeps published realtime invalidation events for 3 days. Unpublished and
/// failed events are retained until they are successfully delivered. Nothing
/// reads an old published event: the dispatcher reads only unpublished ones,
/// panels get no replay on reconnect (they re-read their data), and the
/// dashboard snapshot refresher looks back only to its snapshot, which is at
/// most DashboardSnapshotRefreshPolicy.Reconciliation (5 minutes) old when it
/// reads the outbox. The rows are deleted BatchSize at a time by the worker's
/// hourly job retention pass (JobRetentionService.PurgePublishedOutboxEventsAsync;
/// audit ARC-017, 6 Dec 2026: before, the API's realtime broadcaster ran it, so
/// the table grew while the API was down), each batch its own small transaction.
/// </summary>
public static class OperationsRealtimeOutboxRetention
{
    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromDays(3);
    public const int BatchSize = 1_000;

    public static Task<int> DeleteExpiredPublishedBatchAsync(
        AppDbContext db,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var cutoff = now.ToUniversalTime() - RetentionPeriod;
        var expiredIds = db.IntegrationOutboxEvents.AcrossTenants("IntegrationOutboxEvent@OperationsRealtimeOutboxRetention.DeleteExpiredPublishedBatchAsync").AsNoTracking()
            .Where(row => row.PublishedAt != null && row.PublishedAt < cutoff)
            .OrderBy(row => row.PublishedAt)
            .ThenBy(row => row.Id)
            .Select(row => row.Id)
            .Take(BatchSize);

        return db.IntegrationOutboxEvents.AcrossTenants("IntegrationOutboxEvent@OperationsRealtimeOutboxRetention.DeleteExpiredPublishedBatchAsync")
            .Where(row => expiredIds.Contains(row.Id))
            .ExecuteDeleteAsync(cancellationToken);
    }
}
