using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Catalog;

// The price writes of one Kaydet of the products page's Toplu Düzenleme window, in one request (owner report 15 Dec 2026:
// 24 sale prices over six marketplaces were 162 requests one after another, about 16 s on live; each was 10–40 ms on the
// server, the rest was the round trips). A cell is what the window sent for one price draft: the variant's panel price
// (PATCH /variants/{id}/default-prices) and then the offers of the marketplaces that follow it, or one marketplace's own
// offer (PATCH /channel-offers/{id}). Each write runs exactly as that request does: the same service call in a scope of
// its own (its own database context and save), at the version the window loaded, in the order given. So the saved rows,
// the change log and every queued marketplace send (their dedup keys included) are what the single requests leave, and
// so is the partial outcome: a refused panel price skips its cell's offers, a refused offer leaves the rest saved; each
// write answers with its own status and message.
// LEGACY since 19 Dec 2026: the window saves through POST /variants/bulk-writes (VariantBulkWriteService); this endpoint stays only
// for tabs opened before that release. Remove it (its records and route here, its OpenAPI and authorization-matrix lines and
// QuickEditPriceSavePostgreSqlTests' calls of it; RunQuickEditWriteAsync stays, the cost writes run through it) on or after
// 9 Jan 2027, once the caddy journal shows no call for seven days (/prod-logs journal caddy --since 168h --grep price-writes).
public sealed record QuickEditPriceWritesCommand(IReadOnlyList<QuickEditPriceCell> Cells);
public sealed record QuickEditPriceCell(QuickEditVariantPriceWrite? VariantPrice, IReadOnlyList<QuickEditOfferPriceWrite>? Offers);
public sealed record QuickEditVariantPriceWrite(Guid VariantId, long ExpectedVersion, decimal ListPrice, decimal SalePrice, string? Reason = null);
public sealed record QuickEditOfferPriceWrite(Guid OfferId, long ExpectedVersion, UpdateChannelOfferCommand Command);
public sealed record QuickEditPriceWritesView(IReadOnlyList<QuickEditPriceCellResult> Cells);
// VariantPrice is null when the cell had none; a skipped offer (its panel price refused) has no result.
public sealed record QuickEditPriceCellResult(QuickEditWriteResult? VariantPrice, IReadOnlyList<QuickEditWriteResult> Offers);
// Status is the one the single request would have answered (200, or its error's status) with its code and message.
public sealed record QuickEditWriteResult(Guid Id, int Status, string? Code, string? Message, long? Version);

public static partial class CatalogEndpoints
{
    internal const int MaxQuickEditPriceCells = 200;
    internal const int MaxQuickEditPriceWrites = 2000;

    private static void MapQuickEditPriceWrites(RouteGroupBuilder api) =>
        api.MapPost("/variants/price-writes", async (QuickEditPriceWritesCommand command, HttpContext http, IServiceScopeFactory scopes, ILoggerFactory loggers) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } keyFailure) return keyFailure;
            var cells = command.Cells ?? [];
            if (cells.Count == 0) return ApiProblems.Of(http, "VALIDATION_FAILED", "Kaydedilecek fiyat yok.", 422);
            // The whole body is checked before any write runs (review 15 Dec 2026): a missing cell, offer, id or command
            // refuses the request, so it never stops half-way after earlier writes were saved.
            if (cells.Any(cell => cell is null || cell.VariantPrice is { VariantId: var variantId } && variantId == Guid.Empty
                    || (cell.Offers ?? []).Any(offer => offer is null || offer.OfferId == Guid.Empty || offer.Command is null)))
                return ApiProblems.Of(http, "INVALID_REQUEST_BODY", "Fiyat hücrelerinden biri eksik ya da okunamadı; sayfayı yenileyip yeniden deneyin.", 400);
            if (cells.Count > MaxQuickEditPriceCells || cells.Sum(cell => (cell.VariantPrice is null ? 0 : 1) + (cell.Offers?.Count ?? 0)) > MaxQuickEditPriceWrites)
                return ApiProblems.Of(http, "VALIDATION_FAILED", $"Tek seferde en fazla {MaxQuickEditPriceCells} fiyat hücresi kaydedilebilir.", 422);
            if (cells.Any(cell => cell.VariantPrice is null && (cell.Offers?.Count ?? 0) == 0))
                return ApiProblems.Of(http, "VALIDATION_FAILED", "Boş fiyat hücresi gönderildi.", 422);
            var logger = loggers.CreateLogger("MarketplaceHub.Api.Catalog.QuickEditPriceWrites");
            var results = new List<QuickEditPriceCellResult>(cells.Count);
            foreach (var cell in cells)
            {
                QuickEditWriteResult? panel = null;
                if (cell.VariantPrice is { } price)
                {
                    panel = await RunQuickEditWriteAsync(scopes, logger, price.VariantId, price.ExpectedVersion, async services =>
                    {
                        var result = await services.GetRequiredService<ICatalogService>().UpdateVariantDefaultPricesAsync(tenant.TenantId, tenant.UserId, price.VariantId, price.ExpectedVersion,
                            new UpdateVariantDefaultPricesCommand(price.ListPrice, price.SalePrice, price.Reason), http.TraceIdentifier, http.RequestAborted);
                        return (result.Error, result.Value?.Version);
                    }, http.RequestAborted);
                    if (panel.Status != StatusCodes.Status200OK) { results.Add(new(panel, [])); continue; }
                }
                var offers = new List<QuickEditWriteResult>(cell.Offers?.Count ?? 0);
                foreach (var offer in cell.Offers ?? [])
                    offers.Add(await RunQuickEditWriteAsync(scopes, logger, offer.OfferId, offer.ExpectedVersion, async services =>
                    {
                        var result = await services.GetRequiredService<IInventoryService>().UpdateOfferAsync(tenant.TenantId, tenant.UserId, offer.OfferId, offer.ExpectedVersion, offer.Command, http.RequestAborted);
                        return (result.Error, result.Value?.Version);
                    }, http.RequestAborted));
                results.Add(new(panel, offers));
            }
            return Results.Ok(new QuickEditPriceWritesView(results));
        }).Produces<QuickEditPriceWritesView>().RequireIdempotencyKey();

    // One write in its own scope, as its single request would run, with the answers that request gave: no version is the
    // missing If-Match (428), a version below 1 the malformed one (400 INVALID_ETAG), an ArgumentException the group's
    // argument answer (400, WithArgumentErrorsAnswered). An unexpected failure answers that write alone (as a 500 of its
    // request did), and the next write still runs; the request being aborted stops them all.
    internal static async Task<QuickEditWriteResult> RunQuickEditWriteAsync(IServiceScopeFactory scopes, ILogger logger, Guid id, long expectedVersion,
        Func<IServiceProvider, Task<(ServiceError? Error, long? Version)>> write, CancellationToken cancellationToken)
    {
        if (expectedVersion == 0) return new(id, StatusCodes.Status428PreconditionRequired, "PRECONDITION_REQUIRED", "Kayıt, sürümü belirtilmeden değiştirilemez; sayfayı yenileyip yeniden deneyin.", null);
        if (expectedVersion < 0) return new(id, StatusCodes.Status400BadRequest, "INVALID_ETAG", "İstekteki kayıt sürümü okunamadı; sayfayı yenileyip yeniden deneyin.", null);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var (error, version) = await write(scope.ServiceProvider);
            return error is null ? new(id, StatusCodes.Status200OK, null, null, version) : new(id, error.Status, error.Code, error.Message, null);
        }
        catch (ArgumentException exception)
        {
            if (!RequestArgumentError.IsRequestCheck(exception)) logger.LogError(exception, "Quick edit price write {Id} refused an argument", id);
            var (code, message) = RequestArgumentError.From(exception);
            return new(id, StatusCodes.Status400BadRequest, code, message, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Quick edit price write {Id} failed", id);
            return new(id, StatusCodes.Status500InternalServerError, "INTERNAL_ERROR", "Beklenmeyen bir hata oluştu; yeniden deneyin.", null);
        }
    }
}
