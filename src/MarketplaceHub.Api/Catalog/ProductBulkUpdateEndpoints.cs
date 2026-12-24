using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Catalog;

// The products list's Ürün Bilgilerini Güncelle over many cards (owner, 19 Dec 2026: the list head's Toplu İşlemler over a whole
// filter). The window sent one request a card and store (POST /products/{id}/update-jobs and
// /products/{id}/connections/{connectionId}/price-inventory-sync-jobs): a filter of a thousand cards on six stores was some twelve
// thousand requests, past the 1,800 a minute a network may send. Here up to MaxItems of them go in one request. Each item runs
// as its single request does (but Hepsiburada's Ürün Adı and Açıklama, HepsiburadaNarrowContent.BulkEnabled): the same service call in a scope of its own, with the same gates (both write switches, the
// composer's checks, the Trendyol attribute rule, a draft never goes) and the same dedup, in the order given; each answers with its
// own status, job and notes, and one refused item leaves the others queued. The request's correlation id (X-Correlation-ID) is the
// send's, so İşlem Takibi lists the send as one. Item i takes the request's Idempotency-Key with ":i" as its own.
public sealed record ProductBulkUpdateCommand(IReadOnlyList<ProductBulkUpdateItem>? Items);
// Kind PRODUCT: the product information (Fields as the single request takes them, SendGroupId for a Trendyol group); PRICE_INVENTORY:
// the price and/or stock part (both when left out).
public sealed record ProductBulkUpdateItem(Guid ProductId, Guid ConnectionId, string? Kind, IReadOnlyList<string>? Fields = null, Guid? SendGroupId = null, bool? Price = null, bool? Stock = null);
public sealed record ProductBulkUpdateView(IReadOnlyList<ProductBulkUpdateResult> Items);
// Status: 202 with the job, or the single request's error status with its code and message.
public sealed record ProductBulkUpdateResult(int Status, string? Code, string? Message, Guid? JobId, IReadOnlyList<ProductUpdateSkippedVariant>? SkippedVariants = null,
    IReadOnlyList<string>? LeftOutValues = null, ProductUpdateHeld? Held = null);

public static class ProductBulkUpdateEndpoints
{
    internal const int MaxItems = 50;
    internal const string ProductKind = "PRODUCT";
    internal const string PriceInventoryKind = "PRICE_INVENTORY";

    internal static void Map(RouteGroupBuilder api)
    {
        // Before Gönder: which cards can go (ProductUpdateReadinessView). Read only.
        api.MapPost("/products/update-readiness", async (ProductUpdateReadinessRequest command, HttpContext http, IProductUpdatePreviewService service) =>
            Tenant(http) is { } tenant ? Result(await service.ReadinessAsync(tenant.TenantId, command, http.RequestAborted), Results.Ok) : Unauthorized(http))
            .Produces<ProductUpdateReadinessView>().Idempotent(WriteReasons.ReadOnly);
        api.MapPost("/products/bulk-update-jobs", async (ProductBulkUpdateCommand command, HttpContext http, IServiceScopeFactory scopes, ILoggerFactory loggers) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } keyFailure) return keyFailure;
            var items = command.Items ?? [];
            if (items.Count == 0) return ApiProblems.Of(http, "VALIDATION_FAILED", "Gönderilecek güncelleme yok.", 422);
            // The whole body is checked before any item runs: a missing id or an unknown kind refuses the request.
            if (items.Any(item => item is null || item.ProductId == Guid.Empty || item.ConnectionId == Guid.Empty || item.Kind is not (ProductKind or PriceInventoryKind)))
                return ApiProblems.Of(http, "INVALID_REQUEST_BODY", "Güncellemelerden biri eksik ya da okunamadı; sayfayı yenileyip yeniden deneyin.", 400);
            if (items.Count > MaxItems) return ApiProblems.Of(http, "VALIDATION_FAILED", $"Tek istekte en fazla {MaxItems} güncelleme gönderilebilir.", 422);
            var key = http.Request.Headers["Idempotency-Key"].ToString();
            var logger = loggers.CreateLogger("MarketplaceHub.Api.Catalog.ProductBulkUpdate");
            var results = new List<ProductBulkUpdateResult>(items.Count);
            for (var index = 0; index < items.Count; index++)
                results.Add(await RunItemAsync(scopes, logger, tenant.TenantId, items[index], $"{key}:{index}", http.TraceIdentifier, http.RequestAborted));
            return Results.Ok(new ProductBulkUpdateView(results));
        }).Produces<ProductBulkUpdateView>().RequireIdempotencyKey();
    }

    // One item in its own scope, as its single request would run; an unexpected failure answers that item alone (as a 500 of its
    // request did) and the next item still runs; the request being aborted stops them all.
    private static async Task<ProductBulkUpdateResult> RunItemAsync(IServiceScopeFactory scopes, ILogger logger, Guid tenantId, ProductBulkUpdateItem item, string key, string correlationId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (item.Kind == ProductKind)
            {
                var queued = await scope.ServiceProvider.GetRequiredService<ICatalogService>().EnqueueProductUpdateWithNoticesAsync(tenantId, item.ProductId, item.ConnectionId, key, correlationId,
                    cancellationToken, item.Fields, item.SendGroupId, bulk: true);
                return queued.Succeeded
                    ? new(StatusCodes.Status202Accepted, null, null, queued.Value!.JobId, queued.Value.SkippedVariants, queued.Value.LeftOutValues, queued.Value.Held) : Refused(queued.Error!);
            }
            var accepted = await scope.ServiceProvider.GetRequiredService<IInventoryService>().EnqueueProductPriceInventorySyncAsync(tenantId, item.ProductId, item.ConnectionId, key, correlationId,
                cancellationToken, item.Price ?? true, item.Stock ?? true);
            return accepted.Succeeded ? new(StatusCodes.Status202Accepted, null, null, accepted.Value) : Refused(accepted.Error!);
        }
        catch (ArgumentException exception)
        {
            if (!RequestArgumentError.IsRequestCheck(exception)) logger.LogError(exception, "Bulk product update item {ProductId} on {ConnectionId} refused an argument", item.ProductId, item.ConnectionId);
            var (code, message) = RequestArgumentError.From(exception);
            return new(StatusCodes.Status400BadRequest, code, message, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Bulk product update item {ProductId} on {ConnectionId} failed", item.ProductId, item.ConnectionId);
            return new(StatusCodes.Status500InternalServerError, "INTERNAL_ERROR", "Beklenmeyen bir hata oluştu; yeniden deneyin.", null);
        }
    }

    private static ProductBulkUpdateResult Refused(ServiceError error) => new(error.Status, error.Code, error.Message, null);
}
