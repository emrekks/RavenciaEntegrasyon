using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The database question of the API's webhook route gate (ARC-004): does this address belong to an active subscription of a
// connection that may receive deliveries? There is no tenant filter on purpose: the public connection id and the hash of the
// route token are the address, and the tenant is found from the subscription afterwards (MarketplaceWebhookService checks
// the same again, with the signature or credentials).
public sealed class WebhookRouteLookup(AppDbContext db)
{
    private const string ActiveSubscription = "ACTIVE";

    public Task<bool> IsActiveRouteAsync(Guid connectionPublicId, string routeTokenHash, CancellationToken cancellationToken) =>
        (from connection in db.PlatformConnections.AsNoTracking()
         join subscription in db.WebhookSubscriptions.AsNoTracking() on new { connection.TenantId, ConnectionId = connection.Id } equals new { subscription.TenantId, subscription.ConnectionId }
         where (subscription.RoutePublicId == connectionPublicId || (subscription.RoutePublicId == null && connection.PublicId == connectionPublicId))
             && (connection.PlatformCode == PlatformCodes.Trendyol || connection.PlatformCode == PlatformCodes.Shopify || connection.PlatformCode == PlatformCodes.Hepsiburada)
             && MarketplaceWebhookService.AnsweringConnectionStatuses.Contains(connection.Status)
             && subscription.Status == ActiveSubscription && subscription.RouteTokenHash == routeTokenHash
         select subscription.Id).AnyAsync(cancellationToken);
}
