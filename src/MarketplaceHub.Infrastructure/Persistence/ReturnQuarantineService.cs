using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// İadeler › Okunamayan İadeler for the API (ARC-004): the list, its count and "Görüldü" (ReturnQuarantineActions) on the
// request's context and at the request's time. Every action is filtered by the tenant id it is given.
public sealed class ReturnQuarantineService(AppDbContext db, TimeProvider timeProvider)
{
    public Task<ReturnQuarantinePageView> ListAsync(Guid tenantId, bool includeResolved, CancellationToken cancellationToken) =>
        ReturnQuarantineActions.ListAsync(db, tenantId, timeProvider.GetUtcNow(), includeResolved, cancellationToken);

    public Task<ReturnQuarantineCountView> CountAsync(Guid tenantId, CancellationToken cancellationToken) =>
        ReturnQuarantineActions.CountAsync(db, tenantId, cancellationToken);

    public Task<ServiceResult<ReturnQuarantineSeenResult>> MarkSeenAsync(Guid tenantId, Guid userId, ReturnQuarantineSeenCommand command, string correlationId, CancellationToken cancellationToken) =>
        ReturnQuarantineActions.MarkSeenAsync(db, tenantId, userId, command, timeProvider.GetUtcNow(), correlationId, cancellationToken);
}
