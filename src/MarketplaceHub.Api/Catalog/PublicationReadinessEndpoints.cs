using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Catalog;

public static class PublicationReadinessEndpoints
{
    internal static void Map(RouteGroupBuilder api)
    {
        // What the publish windows ask before a store can be chosen: Yayınla's own build, run without sending. Read only (no job, no
        // write, no marketplace call).
        api.MapPost("/products/publication-readiness", async (PublicationReadinessRequest command, HttpContext http, IPublicationReadinessService service) =>
            Tenant(http) is { } tenant ? Result(await service.ReadAsync(tenant.TenantId, command, http.RequestAborted), Results.Ok) : Unauthorized(http))
            .Produces<PublicationReadinessView>().Idempotent(WriteReasons.ReadOnly);
        // The bulk publish window's product read: many cards in one request instead of one each. Read only.
        api.MapPost("/products/views", async (ProductViewsRequest command, HttpContext http, IProductViewsReader reader) =>
            Tenant(http) is { } tenant ? Result(CostProfitVisibility.ForRole(await reader.ReadManyAsync(tenant.TenantId, command, http.RequestAborted), tenant.Role), Results.Ok) : Unauthorized(http))
            .Produces<ProductViewsAnswer>().Idempotent(WriteReasons.ReadOnly);
    }

    // A refused publication carries the same gap the window shows (`gap`), beside the problem's own code and sentence.
    internal static async Task<IResult> RefusedAsync(HttpContext http, IPublicationReadinessService service, Guid tenantId, Guid productId, ServiceError refusal) =>
        ApiProblems.Of(null, refusal, await service.GapOfAsync(tenantId, productId, refusal, http.RequestAborted) is { } gap ? new Dictionary<string, object?> { ["gap"] = gap } : null);
}
