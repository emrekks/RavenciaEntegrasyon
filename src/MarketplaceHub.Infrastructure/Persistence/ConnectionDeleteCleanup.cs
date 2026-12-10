namespace MarketplaceHub.Infrastructure.Persistence;

// The tail of Entegrasyonlar › Sil for the API (ARC-004): once the delete itself went through, the connection's settings
// are removed at once on the request's context (ConnectionLeftovers.PurgeAsync; the hourly sweep is the net when this fails).
// The context is cleared first, so nothing the delete left tracked rides along. Only the given tenant's connection is purged.
public sealed class ConnectionDeleteCleanup(AppDbContext db, TimeProvider timeProvider)
{
    public async Task PurgeAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        await ConnectionLeftovers.PurgeAsync(db, tenantId, connectionId, timeProvider.GetUtcNow(), cancellationToken);
    }
}
