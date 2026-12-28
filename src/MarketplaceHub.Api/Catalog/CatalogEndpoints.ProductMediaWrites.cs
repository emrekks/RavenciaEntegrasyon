using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Catalog;

// The picture upload and Kaydet's reconcile: the request (the form, the file) is read and checked here, the rows and the
// stored file are written by ProductMediaWriteService.
public static partial class CatalogEndpoints
{
    private static async Task<byte[]> ReadStoredBytesAsync(IPrivateFileStorage storage, Guid tenantId, string relativePath, CancellationToken cancellationToken)
    {
        await using var original = await storage.OpenReadAsync(tenantId, relativePath, cancellationToken);
        using var buffer = new MemoryStream();
        await original.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    private static async Task<IResult> UploadProductMediaAsync(HttpContext http, ProductMediaWriteService media)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http); var keyFailure = RequireIdempotency(http); if (keyFailure is not null) return keyFailure;
        if (!http.Request.HasFormContentType) return Problem(http, new("VALIDATION_FAILED", "İstek dosya yükleme biçiminde gelmedi; dosyayı seçip yeniden deneyin.", 422));
        var form = await http.Request.ReadFormAsync(http.RequestAborted); var file = form.Files.GetFile("file");
        if (file is null || !Guid.TryParse(form["productId"], out var productId)) return Problem(http, new("VALIDATION_FAILED", "file ve productId zorunludur.", 422));
        var variantId = Guid.TryParse(form["variantId"], out var parsedVariant) ? parsedVariant : (Guid?)null;
        if (!await media.ProductAndVariantExistAsync(tenant.TenantId, productId, variantId, http.RequestAborted)) return Problem(http,
            new("RESOURCE_NOT_FOUND", "Ürün veya varyant bulunamadı.", 404));
        if (file.Length is <= 0 or > MaxUploadBytes || file.ContentType is not ("image/jpeg" or "image/png")) return Problem(http, new("VALIDATION_FAILED", "Yalnız en fazla 6 MiB JPEG veya PNG kabul edilir.", 422));
        await using var input = file.OpenReadStream(); await using var buffer = new MemoryStream(); await input.CopyToAsync(buffer, http.RequestAborted); var bytes = buffer.ToArray();
        var validMagic = file.ContentType == "image/jpeg" ? bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff : bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        if (!validMagic) return Problem(http, new("VALIDATION_FAILED", "Dosya imzası MIME türüyle eşleşmiyor.", 422));
        var sortOrder = 0;
        if (form.ContainsKey("sortOrder") && (!int.TryParse(form["sortOrder"], out sortOrder) || sortOrder is < 0 or > 999))
            return Problem(http, new("PRODUCT_MEDIA_SORT_INVALID", "sortOrder 0-999 arasında olmalıdır.", 422));
        var altText = string.IsNullOrWhiteSpace(form["altText"]) ? null : form["altText"].ToString().Trim();
        var added = await media.AddUploadAsync(tenant.TenantId, productId, variantId, bytes, file.ContentType, file.FileName, sortOrder, form["mediaRole"].ToString(), altText, http.RequestAborted);
        if (!added.Succeeded) return Problem(http, added.Error!);
        var row = added.Value!;
        return Results.Created($"/api/v1/products/{productId:D}", new { row.Id, row.ProductId, row.VariantId, row.FileAssetId, row.MediaRole, row.SortOrder, row.AltText, row.Status });
    }

    private static async Task<IResult> ReconcileProductMediaAsync([FromBody] ReconcileProductMediaCommand command, HttpContext http, ProductMediaWriteService media)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var keyFailure = RequireIdempotency(http); if (keyFailure is not null) return keyFailure;
        var items = command.Items?.Select(item => new ProductMediaWriteService.ReconcileItem(item.Url, item.SortOrder)).ToList();
        var result = await media.ReconcileAsync(tenant.TenantId, command.ProductId, command.VariantId, items, command.AltText, http.RequestAborted);
        return result.Succeeded ? Results.Ok(new { productId = command.ProductId, variantId = command.VariantId, mediaCount = result.Value }) : Problem(http, result.Error!);
    }
}
