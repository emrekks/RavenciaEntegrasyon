using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Operations;

// İadeler › Okunamayan İadeler (ReturnQuarantinePolicy): the return claims the return read could not take in, with
// "Görüldü". The list, its count and the action are for the owner and administrators, as the order quarantine's.
public static class ReturnQuarantineEndpoints
{
    public static IEndpointRouteBuilder MapReturnQuarantineEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/return-quarantine").WithGates(ApiGate.SignedIn, ApiGate.Elevated);
        // Open rows, newest sighting first; includeResolved adds the rows resolved in the last 30 days.
        api.MapGet("", async (HttpContext http, AppDbContext db, TimeProvider timeProvider, bool? includeResolved) =>
            Tenant(http) is { } tenant
                ? Results.Ok(await ReturnQuarantineActions.ListAsync(db, tenant.TenantId, timeProvider.GetUtcNow(), includeResolved == true, http.RequestAborted))
                : Unauthorized(http)).Produces<ReturnQuarantinePageView>();
        api.MapGet("/count", async (HttpContext http, AppDbContext db) =>
            Tenant(http) is { } tenant
                ? Results.Ok(await ReturnQuarantineActions.CountAsync(db, tenant.TenantId, http.RequestAborted))
                : Unauthorized(http)).Produces<ReturnQuarantineCountView>();
        api.MapPost("/seen", async (HttpContext http, AppDbContext db, TimeProvider timeProvider, ReturnQuarantineSeenCommand command) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            return Result(http, await ReturnQuarantineActions.MarkSeenAsync(db, tenant.TenantId, tenant.UserId, command, timeProvider.GetUtcNow(), http.TraceIdentifier, http.RequestAborted));
        }).RequireIdempotencyKey().Produces<ReturnQuarantineSeenResult>();
        return endpoints;
    }
}
