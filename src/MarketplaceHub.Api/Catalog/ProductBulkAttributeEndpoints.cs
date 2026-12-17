using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Catalog;

// One category attribute on whole models (the publish gaps' window, 17 Dec 2026): beside Toplu Değer Ata (/products/bulk-field),
// with its gate (owner and administrators), limit and Idempotency-Key; and the overwrite preview of Toplu Değer Ata (/products/bulk-field/preview).
public static class ProductBulkAttributeEndpoints
{
    public static RouteGroupBuilder MapProductBulkAttributeEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/products/bulk-attribute", async (BulkProductAttributeCommand command, HttpContext http, ProductBulkAttributeService attributes) =>
            Tenant(http) is { } tenant && RequireIdempotency(http) is null ? Result(await attributes.SetAsync(tenant.TenantId, command, http.RequestAborted, tenant.UserId, http.TraceIdentifier), Results.Ok) : MissingContext(http))
            .RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<BulkProductAttributeResult>();
        // How many of the selected models Toplu Değer Ata would write over, for its confirmation; it changes nothing.
        api.MapPost("/products/bulk-field/preview", async (BulkProductFieldPreviewCommand command, HttpContext http, ProductBulkFieldPreviewService preview) =>
            Tenant(http) is { } tenant ? Result(await preview.PreviewAsync(tenant.TenantId, command, http.RequestAborted), Results.Ok) : Unauthorized(http))
            .RequireGate(ApiGate.Elevated).Produces<BulkProductFieldPreview>().Idempotent(WriteReasons.ReadOnly);
        return api;
    }
}
