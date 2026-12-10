using MarketplaceHub.Api.Common;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Catalog;

// The picture writes that name a card or its rows: the request is read here, the rows are written by ProductMediaWriteService.
public static partial class CatalogEndpoints
{
    private static async Task<IResult> RegisterProductMediaUrlAsync(RegisterProductMediaUrl command, HttpContext http, ProductMediaWriteService media)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var keyFailure = RequireIdempotency(http); if (keyFailure is not null) return keyFailure;
        var result = await media.RegisterUrlAsync(tenant.TenantId, command.ProductId, command.VariantId, command.Url, command.MediaRole, command.SortOrder, command.AltText, http.RequestAborted);
        if (!result.Succeeded) return Problem(http, result.Error!);
        var (row, url) = (result.Value!.Media, result.Value.Url);
        return Results.Created($"/api/v1/products/{command.ProductId:D}", new { row.Id, row.ProductId, row.VariantId, row.FileAssetId, url, row.MediaRole, row.SortOrder, row.AltText, row.Status });
    }

    private static async Task<IResult> ClearProductMediaAsync(Guid productId, HttpContext http, ProductMediaWriteService media)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var keyFailure = RequireIdempotency(http); if (keyFailure is not null) return keyFailure;
        var result = await media.ClearAsync(tenant.TenantId, productId, http.RequestAborted);
        return result.Succeeded ? Results.NoContent() : Problem(http, result.Error!);
    }

    private static async Task<IResult> DeleteProductMediaItemsAsync([FromBody] DeleteProductMediaItemsCommand command, HttpContext http, ProductMediaWriteService media)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var keyFailure = RequireIdempotency(http); if (keyFailure is not null) return keyFailure;
        var result = await media.DeleteItemsAsync(tenant.TenantId, command.MediaIds, http.RequestAborted);
        return result.Succeeded ? Results.Ok(new { deletedCount = result.Value }) : Problem(http, result.Error!);
    }

    private static async Task<IResult> DeleteProductMediaItemAsync([FromBody] DeleteProductMediaItemCommand command, HttpContext http, ProductMediaWriteService media)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (RequireIdempotency(http) is { } keyFailure) return keyFailure;
        if (!TryIfMatch(http, out var expectedVersion, out var versionFailure)) return versionFailure!;

        var (result, staleVersion) = await media.DeleteItemAsync(tenant.TenantId, command.ProductId, expectedVersion, command.Url, http.RequestAborted);
        if (staleVersion is { } current) http.Response.Headers.ETag = $"\"v{current}\"";
        if (!result.Succeeded) return Problem(http, result.Error!);
        var deleted = result.Value!;
        http.Response.Headers.ETag = $"\"v{deleted.Version}\"";
        return Results.Ok(new { deletedCount = deleted.DeletedCount, version = deleted.Version, productVersions = deleted.ProductVersions });
    }
}
