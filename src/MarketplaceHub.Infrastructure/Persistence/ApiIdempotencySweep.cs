namespace MarketplaceHub.Infrastructure.Persistence;

// The API's hourly idempotency sweep on the request-free scope the hosted service opens (ARC-004): expired records go,
// unfinished ones are kept as unknown (ApiIdempotencyRetention). Installation-wide housekeeping, so no tenant filter.
public sealed class ApiIdempotencySweep(AppDbContext db)
{
    public Task<(int Deleted, int MarkedUnknown)> RunAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        ApiIdempotencyRetention.SweepAsync(db, now, cancellationToken);
}
