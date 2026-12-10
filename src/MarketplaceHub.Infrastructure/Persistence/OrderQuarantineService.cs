using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// Siparişler › Okunamayan Siparişler for the API (ARC-004): the list, its count, "Yeniden Oku" and "Görüldü"
// (OrderQuarantineActions) on the request's context and at the request's time. Every action is filtered by the tenant id it is given.
public sealed class OrderQuarantineService(AppDbContext db, IMarketplaceSalesService sales, TimeProvider timeProvider)
{
    public Task<OrderQuarantinePageView> ListAsync(Guid tenantId, bool includeResolved, CancellationToken cancellationToken) =>
        OrderQuarantineActions.ListAsync(db, tenantId, timeProvider.GetUtcNow(), includeResolved, cancellationToken);

    public Task<OrderQuarantineCountView> CountAsync(Guid tenantId, CancellationToken cancellationToken) =>
        OrderQuarantineActions.CountAsync(db, tenantId, timeProvider.GetUtcNow(), cancellationToken);

    public Task<ServiceResult<OrderQuarantineRereadResult>> RereadAsync(Guid tenantId, Guid userId, Guid id, string correlationId, CancellationToken cancellationToken) =>
        OrderQuarantineActions.RereadAsync(db, sales, tenantId, userId, id, timeProvider.GetUtcNow(), correlationId, cancellationToken);

    public Task<ServiceResult<OrderQuarantineSeenResult>> MarkSeenAsync(Guid tenantId, Guid userId, OrderQuarantineSeenCommand command, string correlationId, CancellationToken cancellationToken) =>
        OrderQuarantineActions.MarkSeenAsync(db, tenantId, userId, command, timeProvider.GetUtcNow(), correlationId, cancellationToken);
}
