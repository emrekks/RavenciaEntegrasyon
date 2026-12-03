using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Operations;

// Siparişler › Okunamayan Siparişler (OrderQuarantinePolicy): the orders the panel could not take in, with "Yeniden Oku"
// (queues a read of the one order by its number; never writes to the marketplace) and "Görüldü". The list, its count and
// the two actions are for the owner and administrators (the roles that can act on a row, as its bell notice is).
public static class OrderQuarantineEndpoints
{
    public static IEndpointRouteBuilder MapOrderQuarantineEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/order-quarantine").WithGates(ApiGate.SignedIn, ApiGate.Elevated);
        // Open rows, newest sighting first; includeResolved adds the rows resolved in the last 30 days.
        api.MapGet("", async (HttpContext http, AppDbContext db, TimeProvider timeProvider, bool? includeResolved) =>
            Tenant(http) is { } tenant
                ? Results.Ok(await OrderQuarantineActions.ListAsync(db, tenant.TenantId, timeProvider.GetUtcNow(), includeResolved == true, http.RequestAborted))
                : Unauthorized(http)).Produces<OrderQuarantinePageView>();
        api.MapGet("/count", async (HttpContext http, AppDbContext db, TimeProvider timeProvider) =>
            Tenant(http) is { } tenant
                ? Results.Ok(await OrderQuarantineActions.CountAsync(db, tenant.TenantId, timeProvider.GetUtcNow(), http.RequestAborted))
                : Unauthorized(http)).Produces<OrderQuarantineCountView>();
        api.MapPost("/{id:guid}/reread", async (Guid id, HttpContext http, AppDbContext db, IMarketplaceSalesService sales, TimeProvider timeProvider) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            return Result(http, await OrderQuarantineActions.RereadAsync(db, sales, tenant.TenantId, tenant.UserId, id, timeProvider.GetUtcNow(), http.TraceIdentifier, http.RequestAborted));
        }).RequireIdempotencyKey().Produces<OrderQuarantineRereadResult>();
        api.MapPost("/seen", async (HttpContext http, AppDbContext db, TimeProvider timeProvider, OrderQuarantineSeenCommand command) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            return Result(http, await OrderQuarantineActions.MarkSeenAsync(db, tenant.TenantId, tenant.UserId, command, timeProvider.GetUtcNow(), http.TraceIdentifier, http.RequestAborted));
        }).RequireIdempotencyKey().Produces<OrderQuarantineSeenResult>();
        return endpoints;
    }
}
