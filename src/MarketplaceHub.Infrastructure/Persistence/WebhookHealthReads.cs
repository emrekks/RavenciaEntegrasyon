using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The stores whose order notifications arrive, for the scheduler: it polls those less often. One store at a time:
// ScheduledJobProducer.WebhookHealthyAsync.
internal static class WebhookHealthReads
{
    internal static async Task<HashSet<Guid>> HealthyConnectionsAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var subscriptions = await db.WebhookSubscriptions.AcrossTenants("WebhookSubscription@WebhookHealthReads.HealthyConnectionsAsync").AsNoTracking()
            .Where(x => x.Status == "ACTIVE" && x.ExternalSubscriptionId != null)
            .Select(x => new { x.TenantId, x.ConnectionId, x.LastReceivedAt, x.VerifiedAt })
            .ToListAsync(cancellationToken);
        var healthy = new HashSet<Guid>();
        foreach (var subscription in subscriptions)
        {
            using var part = db.ServeTenant(subscription.TenantId);
            var health = await db.SyncCursors.AsNoTracking()
                .Where(x => x.TenantId == subscription.TenantId && x.ConnectionId == subscription.ConnectionId && x.ResourceType == WebhookPollingPolicy.HealthCursorResource)
                .Select(x => x.OpaqueCursor)
                .FirstOrDefaultAsync(cancellationToken);
            if (WebhookPollingPolicy.IsHealthy(subscription.LastReceivedAt, subscription.VerifiedAt, ScheduledJobProducer.WebhookGaps(health), now,
                    await ScheduledJobProducer.UnnotifiedOrderAsync(db, subscription.TenantId, subscription.ConnectionId, subscription.LastReceivedAt ?? subscription.VerifiedAt, now, cancellationToken)))
                healthy.Add(subscription.ConnectionId);
        }
        return healthy;
    }
}
