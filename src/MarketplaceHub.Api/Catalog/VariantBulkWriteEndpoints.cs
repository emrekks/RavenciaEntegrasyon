using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Catalog;

// Many variants' panel prices, stock counts and offer prices in one request (VariantBulkWriteCommand, written by
// VariantBulkWriteService in a few transactions): the products page's Toplu Düzenleme Kaydet, and the filter-wide bulk
// price and stock actions. Gate as the single writes it replaces (Operations); the Idempotency-Key replays the answer.
public static class VariantBulkWriteEndpoints
{
    public static RouteGroupBuilder MapVariantBulkWriteEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/variants/bulk-writes", async (VariantBulkWriteCommand command, HttpContext http, IVariantBulkWriteService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } keyFailure) return keyFailure;
            return Result(http, await service.WriteAsync(tenant.TenantId, tenant.UserId, command, http.Request.Headers["Idempotency-Key"].ToString(), http.TraceIdentifier, http.RequestAborted));
        }).Produces<VariantBulkWriteView>().RequireIdempotencyKey();
        return api;
    }
}
