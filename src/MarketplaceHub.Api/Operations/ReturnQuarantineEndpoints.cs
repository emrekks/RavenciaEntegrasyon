using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Operations;

// İadeler › Okunamayan İadeler (ReturnQuarantinePolicy): the return claims the return read could not take in, with
// "Görüldü". As with the order quarantine, the list and its count are readable by every signed-in role and the action is
// for the owner and administrators; the panel shows its link and the action only to them.
public static class ReturnQuarantineEndpoints
{
    public static IEndpointRouteBuilder MapReturnQuarantineEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/return-quarantine").WithGates(ApiGate.SignedIn, ApiGate.Elevated);
        // Open rows, newest sighting first; includeResolved adds the rows resolved in the last 30 days.
        api.MapGet("", async (HttpContext http, ReturnQuarantineService quarantine, bool? includeResolved) =>
            Tenant(http) is { } tenant
                ? Results.Ok(await quarantine.ListAsync(tenant.TenantId, includeResolved == true, http.RequestAborted))
                : Unauthorized(http)).Produces<ReturnQuarantinePageView>();
        api.MapGet("/count", async (HttpContext http, ReturnQuarantineService quarantine) =>
            Tenant(http) is { } tenant
                ? Results.Ok(await quarantine.CountAsync(tenant.TenantId, http.RequestAborted))
                : Unauthorized(http)).Produces<ReturnQuarantineCountView>();
        api.MapPost("/seen", async (HttpContext http, ReturnQuarantineService quarantine, ReturnQuarantineSeenCommand command) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            return Result(http, await quarantine.MarkSeenAsync(tenant.TenantId, tenant.UserId, command, http.TraceIdentifier, http.RequestAborted));
        }).RequireIdempotencyKey().Produces<ReturnQuarantineSeenResult>();
        return endpoints;
    }
}
