using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Catalog;

// One category attribute on whole models (the publish gaps' window, 17 Dec 2026): beside Toplu Değer Ata (/products/bulk-field),
// with its gate (owner and administrators), limit and Idempotency-Key.
public static class ProductBulkAttributeEndpoints
{
    public static RouteGroupBuilder MapProductBulkAttributeEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/products/bulk-attribute", async (BulkProductAttributeCommand command, HttpContext http, ProductBulkAttributeService attributes) =>
            Tenant(http) is { } tenant && RequireIdempotency(http) is null ? Result(await attributes.SetAsync(tenant.TenantId, command, http.RequestAborted, tenant.UserId, http.TraceIdentifier), Results.Ok) : MissingContext(http))
            .RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<BulkProductAttributeResult>();
        return api;
    }
}
