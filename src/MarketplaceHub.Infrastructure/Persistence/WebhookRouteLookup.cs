using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Persistence;

// The database questions about a webhook address (ARC-004), asked before any tenant is known and so past the tenant filter: the public
// connection id and the hash of the route token are the address, and the tenant is found from it. The delivery is then taken in a scope
// of that tenant (TenantScopedWebhookService), where MarketplaceWebhookService checks the address again, with the signature or credentials.
public sealed class WebhookRouteLookup(AppDbContext db, OwnWebhookAddresses? own = null)
{
    private const string ActiveSubscription = "ACTIVE";

    // The tenant whose active subscription, of a connection that may receive deliveries, this address belongs to; null for none.
    public async Task<Guid?> ActiveRouteTenantAsync(Guid connectionPublicId, string routeTokenHash, CancellationToken cancellationToken)
    {
        if (own is not null) await own.RefreshAsync(db, cancellationToken);
        return await (from connection in db.PlatformConnections.AcrossTenants("PlatformConnection@WebhookRouteLookup.ActiveRouteTenantAsync").AsNoTracking()
                      join subscription in db.WebhookSubscriptions.AsNoTracking() on new { connection.TenantId, ConnectionId = connection.Id } equals new { subscription.TenantId, subscription.ConnectionId }
                      where (subscription.RoutePublicId == connectionPublicId || (subscription.RoutePublicId == null && connection.PublicId == connectionPublicId))
                          && (connection.PlatformCode == PlatformCodes.Trendyol || connection.PlatformCode == PlatformCodes.Shopify || connection.PlatformCode == PlatformCodes.Hepsiburada)
                          && MarketplaceWebhookService.AnsweringConnectionStatuses.Contains(connection.Status)
                          && subscription.Status == ActiveSubscription && subscription.RouteTokenHash == routeTokenHash
                      select (Guid?)connection.TenantId).FirstOrDefaultAsync(cancellationToken);
    }

    // The tenant of the receiving connection the public id of an address names, whatever its token; null for an address that names none.
    public Task<Guid?> ReceivingTenantAsync(Guid connectionPublicId, CancellationToken cancellationToken) =>
        MarketplaceWebhookService.Receiving(db, db.PlatformConnections.AcrossTenants("PlatformConnection@WebhookRouteLookup.ReceivingTenantAsync"), connectionPublicId)
            .Select(x => (Guid?)x.TenantId).FirstOrDefaultAsync(cancellationToken);
}

// The webhook service behind the public hook address: finds the address's tenant first and hands the call to MarketplaceWebhookService in a
// new DI scope of that tenant, whoever sends the request. An address that names nothing costs the lookups alone.
public sealed class TenantScopedWebhookService(IServiceScopeFactory scopes, WebhookRouteLookup routes, Security.TokenHasher hasher) : IMarketplaceWebhookService
{
    public async Task<ServiceResult<bool>> ReceiveAsync(Guid connectionPublicId, string routeToken, ReadOnlyMemory<byte> rawBody, IReadOnlyDictionary<string, string> headers, string correlationId, CancellationToken cancellationToken)
    {
        var tenant = await routes.ActiveRouteTenantAsync(connectionPublicId, hasher.Hash(routeToken), cancellationToken) ?? await routes.ReceivingTenantAsync(connectionPublicId, cancellationToken);
        if (tenant is not { } known) return MarketplaceWebhookService.NotFound();
        await using var scope = scopes.CreateTenantScope(known);
        return await scope.ServiceProvider.GetRequiredService<MarketplaceWebhookService>().ReceiveAsync(connectionPublicId, routeToken, rawBody, headers, correlationId, cancellationToken);
    }

    public async Task<string?> NoteRouteRefusedAsync(Guid connectionPublicId, string routeToken, CancellationToken cancellationToken)
    {
        if (await routes.ReceivingTenantAsync(connectionPublicId, cancellationToken) is not { } tenant) return null;
        await using var scope = scopes.CreateTenantScope(tenant);
        return await scope.ServiceProvider.GetRequiredService<MarketplaceWebhookService>().NoteRouteRefusedAsync(connectionPublicId, routeToken, cancellationToken);
    }
}
