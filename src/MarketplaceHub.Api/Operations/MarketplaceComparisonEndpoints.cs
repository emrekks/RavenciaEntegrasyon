using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Operations;

// İşlem Takibi › Pazaryeri Karşılaştırması: started by hand only (the owner and administrators). The start queues one
// background read per chosen marketplace; nothing here writes to a marketplace or to the panel's stock.
public static class MarketplaceComparisonEndpoints
{
    public static IEndpointRouteBuilder MapMarketplaceComparisonEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/marketplace-comparisons").WithGates(ApiGate.Elevated, ApiGate.Elevated);
        // The start window: the active connections, each with the fields its read can give and whether a run is under way.
        api.MapGet("/options", async (HttpContext http, IMarketplaceComparisonService service) =>
            Tenant(http) is { } tenant ? Results.Ok(await service.OptionsAsync(tenant.TenantId, http.RequestAborted)) : Unauthorized(http))
            .Produces<IReadOnlyList<MarketplaceComparisonConnectionOption>>();
        // Each connection's newest run, newest first, with its progress and totals and how many older ones there are.
        api.MapGet("", async (HttpContext http, IMarketplaceComparisonService service) =>
            Tenant(http) is { } tenant ? Results.Ok(await service.RunsAsync(tenant.TenantId, http.RequestAborted)) : Unauthorized(http))
            .Produces<IReadOnlyList<MarketplaceComparisonRunView>>();
        // A connection's older results, newest first, a page at a time.
        api.MapGet("/history", async (HttpContext http, IMarketplaceComparisonService service, Guid connectionId, int? page, int? pageSize) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var request = NumberedPageRequest.From(page, pageSize);
            return Results.Ok(await service.HistoryAsync(tenant.TenantId, connectionId, request.Page, request.PageSize, http.RequestAborted));
        }).Produces<MarketplaceComparisonRunPage>();
        api.MapPost("", async (StartMarketplaceComparisonCommand command, HttpContext http, IMarketplaceComparisonService service) =>
            Tenant(http) is { } tenant && RequireIdempotency(http) is null
                ? Result(await service.StartAsync(tenant.TenantId, tenant.UserId, command, http.Request.Headers["Idempotency-Key"].ToString(),
                    http.TraceIdentifier, http.RequestAborted),
                    value => Results.Accepted("/api/v1/marketplace-comparisons", value))
                : MissingContext(http))
            .RequireIdempotencyKey().Produces<MarketplaceComparisonStarted>(StatusCodes.Status202Accepted);
        api.MapGet("/{runId:guid}", async (Guid runId, HttpContext http, IMarketplaceComparisonService service) =>
            Tenant(http) is { } tenant ? Result(await service.RunAsync(tenant.TenantId, runId, http.RequestAborted), Results.Ok) : Unauthorized(http))
            .Produces<MarketplaceComparisonRunView>();
        api.MapPost("/{runId:guid}/cancel", async (Guid runId, HttpContext http, IMarketplaceComparisonService service) =>
            Tenant(http) is { } tenant ? Result(await service.CancelAsync(tenant.TenantId, runId, http.RequestAborted), Results.Ok) : Unauthorized(http))
            .Idempotent("asks the run to stop; asking again changes nothing").Produces<MarketplaceComparisonRunView>();
        // The run's rows: outcomes a comma list (default: everything but SAME), direction for the stock, search a code or title,
        // field only the rows where that field differs.
        api.MapGet("/{runId:guid}/rows", async (Guid runId, HttpContext http, IMarketplaceComparisonService service, int? page, int? pageSize, string? outcomes, string? direction, string? search, string? field) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var request = NumberedPageRequest.From(page, pageSize);
            return Result(await service.RowsAsync(tenant.TenantId, runId, new MarketplaceComparisonRowQuery(List(outcomes), direction, search, field), request.Page, request.PageSize, http.RequestAborted), Results.Ok);
        }).Produces<MarketplaceComparisonRowPage>();
        // The same rows grouped by model (brand + model code) and colour, the listings without a panel match apart.
        api.MapGet("/{runId:guid}/groups", async (Guid runId, HttpContext http, IMarketplaceComparisonService service, string? outcomes, string? direction, string? search, string? field) =>
            Tenant(http) is { } tenant ? Result(await service.GroupsAsync(tenant.TenantId, runId, new MarketplaceComparisonRowQuery(List(outcomes), direction, search, field), http.RequestAborted), Results.Ok) : Unauthorized(http))
            .Produces<MarketplaceComparisonGroups>();
        api.MapGet("/{runId:guid}/export.xlsx", async (Guid runId, HttpContext http, IMarketplaceComparisonService service, string? outcomes, string? direction, string? search, string? field) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var result = await service.ExportAsync(tenant.TenantId, runId, new MarketplaceComparisonRowQuery(List(outcomes), direction, search, field), http.RequestAborted);
            if (!result.Succeeded) return ApiProblems.Of(http, result.Error!);
            http.Response.Headers.CacheControl = "no-store";
            return Results.File(result.Value!.Content, ProductTransferEndpoints.XlsxMediaType, result.Value.FileName);
        }).WithExportLimit().ProducesFile(ProductTransferEndpoints.XlsxMediaType);
        return endpoints;
    }
}
