using MarketplaceHub.Api.Common;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Catalog;

// The family reorder of the product pictures: the request is read here, the rows are written by ProductMediaWriteService.
public static partial class CatalogEndpoints
{
    private static Task<IResult> ReorderProductFamilyMediaAsync([FromBody] ReorderProductFamilyMediaCommand command, HttpContext http, ProductMediaWriteService media) =>
        command.UrlsInOrder is null
            ? ReorderProductFamilyMediaLegacyAsync(command, http, media)
            : ReorderProductFamilyMediaByUrlAsync(command, http, media);

    private static async Task<IResult> ReorderProductFamilyMediaByUrlAsync(ReorderProductFamilyMediaCommand command, HttpContext http, ProductMediaWriteService media)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var keyFailure = RequireIdempotency(http); if (keyFailure is not null) return keyFailure;
        return ReorderAnswer(http, await media.ReorderByUrlAsync(tenant.TenantId, command.ProductId, command.UrlsInOrder, http.RequestAborted));
    }

    private static async Task<IResult> ReorderProductFamilyMediaLegacyAsync(ReorderProductFamilyMediaCommand command, HttpContext http, ProductMediaWriteService media)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var keyFailure = RequireIdempotency(http); if (keyFailure is not null) return keyFailure;
        return ReorderAnswer(http, await media.ReorderLegacyAsync(tenant.TenantId, command.ProductId, command.SourceIndex, command.TargetIndex, http.RequestAborted));
    }

    private static IResult ReorderAnswer(HttpContext http, MarketplaceHub.Application.ServiceResult<ProductMediaWriteService.Reordered> result) =>
        result.Succeeded
            ? Results.Ok(new { changedProductCount = result.Value!.ChangedProductCount, changedGalleryCount = result.Value.ChangedGalleryCount })
            : Problem(http, result.Error!);
}
