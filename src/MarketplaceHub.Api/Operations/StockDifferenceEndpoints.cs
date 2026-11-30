using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Operations;

// İşlem Takibi › Stok Farkları (phase A): what the stock checks found, read only. No route here writes anything; the
// correcting actions are a later phase with their own (Elevated) routes.
public static class StockDifferenceEndpoints
{
    public static IEndpointRouteBuilder MapStockDifferenceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/stock-differences").WithGates(ApiGate.SignedIn, ApiGate.Elevated);
        // One card per active connection: compared, matching, different by direction, seen once, held, not comparable,
        // unmatched listings, the last completed read and whether a read is under way.
        api.MapGet("/summary", async (HttpContext http, IStockDifferenceService service) =>
            Tenant(http) is { } tenant ? Results.Ok(await service.SummaryAsync(tenant.TenantId, http.RequestAborted)) : Unauthorized(http))
            .Produces<IReadOnlyList<StockDifferenceSummaryView>>();
        // The rows: states and directions are comma lists (default states DIFFERENT,PENDING); platforms a comma list of
        // platform codes; search a model code, stock code, barcode or title. Marketplace-higher rows first.
        api.MapGet("", async (HttpContext http, IStockDifferenceService service, int? page, int? pageSize, Guid? connectionId, string? platforms, string? states, string? directions, string? search) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var request = NumberedPageRequest.From(page, pageSize);
            var result = await service.ListAsync(tenant.TenantId, new StockDifferenceQuery(connectionId, List(platforms), List(states), List(directions), search), request.Page, request.PageSize, http.RequestAborted);
            return Results.Ok(result);
        }).Produces<StockDifferencePage<StockDifferenceRowView>>();
        // The listings no panel variant could be tied to (or more than one could), never dropped.
        api.MapGet("/unmatched", async (HttpContext http, IStockDifferenceService service, int? page, int? pageSize, Guid? connectionId) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var request = NumberedPageRequest.From(page, pageSize);
            return Results.Ok(await service.UnmatchedAsync(tenant.TenantId, connectionId, request.Page, request.PageSize, http.RequestAborted));
        }).Produces<StockDifferencePage<StockUnmatchedListingView>>();
        // The list under the same filters as an Excel workbook, the unmatched listings on a second sheet.
        api.MapGet("/export.xlsx", async (HttpContext http, IStockDifferenceService service, Guid? connectionId, string? platforms, string? states, string? directions, string? search) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var export = await service.ExportAsync(tenant.TenantId, new StockDifferenceQuery(connectionId, List(platforms), List(states), List(directions), search), http.RequestAborted);
            http.Response.Headers.CacheControl = "no-store";
            return Results.File(export.Content, ProductTransferEndpoints.XlsxMediaType, $"stok-farklari-{DateTime.UtcNow:yyyyMMdd}.xlsx");
        }).WithExportLimit().ProducesFile(ProductTransferEndpoints.XlsxMediaType);
        return endpoints;
    }
}
