using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Marketplace;

// The bulk return decision (owner, 17 Dec 2026: "arka planda yapsın, yarıda kesilme olmaz"): recorded as a background run, one
// job per return, and answered at once with the returns queued and the ones refused before anything was queued. Each job
// sends its return as POST /returns/{id}/actions does (ReturnBulkActionJobHandler). The same gates as the other return actions.
public static class ReturnBulkEndpoints
{
    public static IEndpointRouteBuilder MapReturnBulkEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1").WithArgumentErrorsAnswered().WithGates(ApiGate.SignedIn, ApiGate.Operations);
        api.MapPost("/returns/bulk-actions", async (ReturnBulkActionCommand command, HttpContext http, IReturnBulkActionService service) => Tenant(http) is { } tenant && RequireIdempotency(http) is null
            ? EndpointHelpers.Result(await service.StartAsync(tenant.TenantId, tenant.UserId, command, OperationCorrelation(http), http.RequestAborted), Results.Ok, MarketplaceErrorStatus.ForPanel)
            : MissingContext(http)).RequireIdempotencyKey().Produces<ReturnBulkActionResult>();
        return endpoints;
    }

    // The operation the panel names (X-Operation-ID), as the other return actions take it, else the request's own id.
    private static string OperationCorrelation(HttpContext http) =>
        Guid.TryParse(http.Request.Headers["X-Operation-ID"].ToString(), out var operationId) ? $"operation-{operationId:N}" : http.TraceIdentifier;
}
