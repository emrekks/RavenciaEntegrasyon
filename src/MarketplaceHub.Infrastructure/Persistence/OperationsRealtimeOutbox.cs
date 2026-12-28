using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The database side of the API's realtime dispatcher (ARC-004). One instance is one scope's context, and the dispatcher
// keeps the same order as before: open the connection, take the advisory lease on it, read the due events, mark them,
// release the lease, close the connection. The lease is a session lock, so it lives and dies with the connection this
// context holds open; nothing here opens another. Installation-wide on purpose (every tenant's events, grouped by the caller).
public sealed class OperationsRealtimeOutbox(AppDbContext db)
{
    public Task OpenConnectionAsync(CancellationToken cancellationToken) => db.Database.OpenConnectionAsync(cancellationToken);

    public Task<bool> TryAcquireDispatchLeaseAsync(CancellationToken cancellationToken) =>
        OperationsRealtimeDispatchLease.TryAcquireAsync(db.Database.GetDbConnection(), cancellationToken);

    public Task ReleaseDispatchLeaseAsync() => OperationsRealtimeDispatchLease.ReleaseAsync(db.Database.GetDbConnection(), CancellationToken.None);

    public Task CloseConnectionAsync() => db.Database.CloseConnectionAsync();

    // The oldest unpublished events whose next attempt is due, 250 a pass.
    public Task<List<IntegrationOutboxEvent>> ReadDueEventsAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        db.IntegrationOutboxEvents.AcrossTenants("IntegrationOutboxEvent@OperationsRealtimeOutbox.ReadDueEventsAsync").AsNoTracking()
            .Where(x => x.PublishedAt == null && x.NextAttemptAt <= now)
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .Take(250)
            .ToListAsync(cancellationToken);

    public async Task MarkPublishedAsync(Guid tenantId, Guid[] ids, DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var part = db.ServeTenant(tenantId);
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).ExecuteUpdateAsync(update => update
            .SetProperty(x => x.PublishedAt, now)
            .SetProperty(x => x.DispatchAttempts, x => x.DispatchAttempts + 1)
            .SetProperty(x => x.LastDispatchError, (string?)null), cancellationToken);
    }

    // A tenant's batch that failed: nothing half-written for it may ride along with the next save, so the context is
    // cleared first; then each event counts the attempt and waits its backoff.
    public async Task RecordFailureAsync(Guid tenantId, Guid[] ids, DateTimeOffset now, Exception exception, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        using var part = db.ServeTenant(tenantId);
        var safeError = exception.Message.Length > 512 ? exception.Message[..512] : exception.Message;
        var events = await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).ToListAsync(cancellationToken);
        foreach (var item in events)
        {
            item.DispatchAttempts++;
            item.LastDispatchError = safeError;
            item.NextAttemptAt = now.AddSeconds(BackoffSeconds(item.DispatchAttempts));
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private static double BackoffSeconds(int attempts) => Math.Min(60, Math.Pow(2, Math.Min(attempts + 1, 6)));
}
