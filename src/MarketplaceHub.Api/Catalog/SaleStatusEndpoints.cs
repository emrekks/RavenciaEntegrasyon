using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Catalog;

// "Satışa Aç / Satışa Kapat" on one marketplace (SaleStatusService), from the products page and the Pazarama connection's page: the owner and administrators only,
// like "Stok ve Fiyatı Yeniden Gönder". The preview counts from what the panel holds; the request queues one job for one store.
public static class SaleStatusEndpoints
{
    public static RouteGroupBuilder MapSaleStatusEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/products/sale-status/preview", async (SaleStatusPreviewRequest command, HttpContext http, ISaleStatusService service) =>
            Tenant(http) is { } tenant ? Result(await service.PreviewAsync(tenant.TenantId, command, http.RequestAborted), Results.Ok) : Unauthorized(http))
            .RequireGate(ApiGate.Elevated).Produces<SaleStatusPreview>().Idempotent(WriteReasons.ReadOnly);
        api.MapPost("/products/sale-status", async (SaleStatusCommand command, HttpContext http, ISaleStatusService service) =>
            Tenant(http) is { } tenant && RequireIdempotency(http) is null
                ? Accepted(await service.EnqueueAsync(tenant.TenantId, tenant.UserId, command, http.Request.Headers["Idempotency-Key"].ToString(), http.TraceIdentifier, http.RequestAborted))
                : MissingContext(http))
            .RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
        // The barcode panel on the Pazarama connection's page: up to 100 barcodes as typed, through the same service and job.
        api.MapPost("/connections/{connectionId:guid}/sale-status-jobs", async (Guid connectionId, PazaramaSaleStatusRequest command, HttpContext http, ICatalogService service) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } keyFailure) return keyFailure;
            return Accepted(await service.EnqueuePazaramaSaleStatusAsync(tenant.TenantId, connectionId, command.Barcodes ?? [], command.Close, http.Request.Headers["Idempotency-Key"].ToString(),
                http.TraceIdentifier, http.RequestAborted, tenant.UserId));
        }).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<JobAccepted>(StatusCodes.Status202Accepted);
        return api;
    }

    public sealed record PazaramaSaleStatusRequest(IReadOnlyList<string>? Barcodes, bool Close);
}
