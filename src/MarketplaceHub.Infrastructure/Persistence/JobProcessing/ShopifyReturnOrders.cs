using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// 28-6: the order of a Shopify return the panel does not have yet (ReturnReadService.SyncShopifyReturns). A read; nothing is sent.
internal static class ShopifyReturnOrders
{
    // A Shopify return can be read before its order (the return read and the order read run apart), and later reads bring it
    // only when its order changes again: the order is read by its id first, as n11's and Pazarama's returns do. Only a return
    // asked for inside the order read's own history, whose order that read brings anyway, so no older order comes in with it.
    // A passing failure stops the read before its watermark moves; an order Shopify does not give leaves the claim to its issue.
    internal static async Task ReadMissingAsync(AppDbContext db, IOrderPort orders, OrderIngestionService orderIngestion, JobRunContext run, Func<string, AdapterContext> context,
        Guid tenantId, Guid connectionId, RemoteReturnClaim claim, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (claim.RequestedAt is not { } requestedAt || requestedAt < ShopifyOrderHistoryPolicy.InitialWindowStart(now)) return;
        if (!ReturnClaimStoragePolicy.ShouldPersist(MarketplaceReturnStatus.Canonicalize(claim.RawStatus))) return;
        if (await db.Orders.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && (x.ExternalOrderId == claim.ExternalOrderId || x.OrderNumber == claim.ExternalOrderId), cancellationToken)) return;
        run.TrackRequest();
        var order = await orders.GetAsync(context($"shopify-return-order:{claim.ExternalOrderId}"), claim.ExternalOrderId, cancellationToken);
        if (!order.IsSuccess)
        {
            if (order.Error?.Class is not (AdapterErrorClass.RateLimit or AdapterErrorClass.TransientNetwork or AdapterErrorClass.Remote5xx)) return;
            run.TrackResultFailure(order.Error);
            throw JobProcessingException.FromAdapter(order.Error);
        }
        run.TrackReceived();
        await orderIngestion.UpsertOrder(tenantId, connectionId, order.Value!, cancellationToken, persistFinancialObservations: true);
    }
}
