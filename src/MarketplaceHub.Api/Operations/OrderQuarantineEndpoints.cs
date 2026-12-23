using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Operations;

// Siparişler › Okunamayan Siparişler (OrderQuarantinePolicy): the orders the panel could not take in, with "Yeniden Oku"
// (queues a read of the one order by its number; never writes to the marketplace) and "Görüldü". The list and its count are
// readable by every signed-in role, READONLY included; the two actions are for the owner and administrators (the roles that
// can act on a row, as its bell notice is). The panel shows its link and the actions only to them.
public static class OrderQuarantineEndpoints
{
    public static IEndpointRouteBuilder MapOrderQuarantineEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/order-quarantine").WithGates(ApiGate.SignedIn, ApiGate.Elevated);
        // Open rows, newest sighting first; includeResolved adds the rows resolved in the last 30 days.
        api.MapGet("", async (HttpContext http, OrderQuarantineService quarantine, bool? includeResolved) =>
            Tenant(http) is { } tenant
                ? Results.Ok(await quarantine.ListAsync(tenant.TenantId, includeResolved == true, http.RequestAborted))
                : Unauthorized(http)).Produces<OrderQuarantinePageView>();
        api.MapGet("/count", async (HttpContext http, OrderQuarantineService quarantine) =>
            Tenant(http) is { } tenant
                ? Results.Ok(await quarantine.CountAsync(tenant.TenantId, http.RequestAborted))
                : Unauthorized(http)).Produces<OrderQuarantineCountView>();
        api.MapPost("/{id:guid}/reread", async (Guid id, HttpContext http, OrderQuarantineService quarantine) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            return Result(http, await quarantine.RereadAsync(tenant.TenantId, tenant.UserId, id, http.TraceIdentifier, http.RequestAborted));
        }).RequireIdempotencyKey().Produces<OrderQuarantineRereadResult>();
        api.MapPost("/seen", async (HttpContext http, OrderQuarantineService quarantine, OrderQuarantineSeenCommand command) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            return Result(http, await quarantine.MarkSeenAsync(tenant.TenantId, tenant.UserId, command, http.TraceIdentifier, http.RequestAborted));
        }).RequireIdempotencyKey().Produces<OrderQuarantineSeenResult>();
        return endpoints;
    }
}
