using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// Owner decision C: an automatic send waits (bounded) for an order read of the connection that started after the
// change was queued, so an order placed before the change is taken off the panel before the absolute number goes out.
internal static class OrderFreshnessWait
{
    // Whether a change made at changedAt still waits for that order read.
    public static async Task<bool> WaitsAsync(AppDbContext db, IConfiguration configuration, TimeProvider timeProvider, Guid tenantId, Guid connectionId, DateTimeOffset? changedAt, CancellationToken cancellationToken)
    {
        var readsOrders = await db.ConnectionSyncPolicies.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "ORDERS" && x.Enabled, cancellationToken);
        var cursor = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == OrderFreshnessGatePolicy.OrderReadCursor)
            .Select(x => new { x.LastAttemptAt, x.LastSuccessAt })
            .SingleOrDefaultAsync(cancellationToken);
        var maxWait = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MarketplaceSync:StockPush:OrderFreshnessMaxWaitSeconds", (int)OrderFreshnessGatePolicy.DefaultMaxWait.TotalSeconds), 0, 3_600));
        var now = timeProvider.GetUtcNow();
        var decision = OrderFreshnessGatePolicy.Decide(readsOrders && cursor is not null, changedAt, cursor?.LastAttemptAt, cursor?.LastSuccessAt, now, maxWait);
        // Webhook first: healthy order notifications cover the change once they have had time to arrive and every one
        // received has been ingested, without waiting for the (stretched) scheduled read.
        if (decision == OrderFreshnessDecision.Wait && OrderFreshnessGatePolicy.NotificationGraceElapsed(changedAt, now)
            && await ScheduledJobProducer.WebhookHealthyAsync(db, tenantId, connectionId, now, cancellationToken))
        {
            var notificationsPending = await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
                && (x.JobType == MarketplaceJobTypes.WebhookIngest || x.JobType == MarketplaceJobTypes.ShopifyWebhookIngest || x.JobType == MarketplaceJobTypes.HepsiburadaWebhookIngest)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken);
            decision = OrderFreshnessGatePolicy.Decide(readsOrders && cursor is not null, changedAt, cursor?.LastAttemptAt, cursor?.LastSuccessAt, now, maxWait, webhookHealthy: true, notificationsPending);
        }
        return decision == OrderFreshnessDecision.Wait;
    }

    // A change that took the variant down to nothing to sell in the store need not wait: an order not read yet can only make the true stock
    // lower, and a 0 never raises what the marketplace shows. Waiting left a sold last piece on sale in the other stores for the
    // whole read interval. Only for the dispatch of a decrease, with the quantity the send itself would carry. PTT AVM waits as before:
    // its send may carry the product's other variants, whose numbers are not 0.
    public static async Task<bool> SoldOutAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid variantId, Guid jobId, CancellationToken cancellationToken)
    {
        var priority = await StockDispatchOrigin.Job(db, tenantId, jobId).Select(x => (int?)x.Priority).SingleOrDefaultAsync(cancellationToken);
        if (priority is not { } queuedAt || !StockDecreaseFirst.IsDecrease(StockDecreaseFirst.TierOf(queuedAt))) return false;
        var stock = await (from offer in db.ChannelOffers.AsNoTracking()
                           join connection in db.PlatformConnections.AsNoTracking() on new { offer.TenantId, Id = offer.ConnectionId } equals new { connection.TenantId, connection.Id }
                           join inventory in db.InventoryItems.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { inventory.TenantId, inventory.VariantId }
                           where offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.VariantId == variantId && inventory.LocationCode == "MAIN"
                           select new { connection.PlatformCode, inventory.Available, offer.SafetyStock }).FirstOrDefaultAsync(cancellationToken);
        // No stock row: nothing is known to be 0.
        return stock is not null && !FullStockReconcileRuns.IsPttAvm(stock.PlatformCode) && PanelStockExpectation.Quantity(stock.PlatformCode, stock.Available, stock.SafetyStock) == 0;
    }

    // The build read the stock after SoldOutAsync did: a change saved in between may have raised it, and only a 0 goes without the wait.
    public static bool WaitsAfterAll(PriceInventoryDraft draft) => draft.Lines.Any(line => line is { Quantity: > 0, QuantityOmitted: false });
}
