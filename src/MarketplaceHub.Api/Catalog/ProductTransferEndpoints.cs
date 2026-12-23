using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Catalog;

// The products page's export and import: the summary is a read (every signed-in role), the export (cost prices) is for
// the roles that work in the panel (SEC-009); the upload
// preview and the apply are catalog work (the "products" rule). The preview writes nothing; only apply does, and an apply
// that changes stock, store or panel prices or brands takes the owner or an administrator (SEC-003, ProductTransferPriceGuard).
internal static class ProductTransferEndpoints
{
    private const long MultipartOverhead = 128 * 1024;

    /// <summary>The media type of an Excel workbook the API writes.</summary>
    public const string XlsxMediaType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public static RouteGroupBuilder MapProductTransferEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/products/transfer/summary", SummaryAsync).Produces<ProductTransferSummaryView>();
        // The workbook carries every variant's cost price: for the roles that work in the panel, not READONLY (SEC-009).
        api.MapGet("/products/transfer/export.xlsx", ExportAsync).RequireGate(ApiGate.Working).WithExportLimit().ProducesFile(XlsxMediaType);
        api.MapPost("/products/transfer/import", PreviewAsync).DisableAntiforgery().Produces<ProductTransferImportPreview>().Idempotent("reads the uploaded file and answers a preview; it stores nothing");
        api.MapPost("/products/transfer/apply", ApplyAsync).RequireIdempotencyKey().Produces<ProductTransferApplyResult>();
        return api;
    }

    private static async Task<IResult> SummaryAsync(HttpContext http, IProductTransferService service)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        return Result(await service.SummaryAsync(tenant.TenantId, http.RequestAborted));
    }

    // missing=cost or missing=desi lists only the variants still without that value.
    private static async Task<IResult> ExportAsync(string? missing, Guid? brandId, Guid? categoryId, HttpContext http, IProductTransferService service, TimeProvider timeProvider)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        ProductTransferExportFilter? filter = missing?.Trim().ToLowerInvariant() switch
        {
            null or "" => ProductTransferExportFilter.All,
            "cost" => ProductTransferExportFilter.MissingCost,
            "desi" => ProductTransferExportFilter.MissingDesi,
            _ => null
        };
        if (filter is null) return Problem(http, new("PRODUCT_TRANSFER_FILTER_INVALID", "missing yalnız cost ya da desi olabilir.", 400));
        var result = await service.ExportAsync(tenant.TenantId, filter.Value, brandId, categoryId, http.RequestAborted);
        if (!result.Succeeded) return ApiProblems.Of(http, result.Error!);
        http.Response.Headers.CacheControl = "no-store";
        return Results.File(result.Value!, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ExportFileName(filter.Value, timeProvider.GetUtcNow()));
    }

    // The date in the name is the Istanbul day, as in the panel's other workbooks.
    internal static string ExportFileName(ProductTransferExportFilter filter, DateTimeOffset now)
    {
        var name = filter switch
        {
            ProductTransferExportFilter.MissingCost => "urunler-maliyet-eksik",
            ProductTransferExportFilter.MissingDesi => "urunler-desi-eksik",
            _ => "urunler"
        };
        return $"{name}-{now.ToOffset(TurkeyClock.Offset).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)}.xlsx";
    }

    private static async Task<IResult> PreviewAsync(HttpContext http, IProductTransferService service)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var sizeFeature = http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = ProductTransferService.MaximumFileBytes + MultipartOverhead;
        if (http.Request.ContentLength is > ProductTransferService.MaximumFileBytes + MultipartOverhead)
            return Problem(http, new("PRODUCT_TRANSFER_FILE_SIZE", "Dosya en fazla 10 MiB olabilir.", 413));
        if (!http.Request.HasFormContentType) return Problem(http, new("PRODUCT_TRANSFER_FORM_REQUIRED", "multipart/form-data biçiminde bir .xlsx ya da .csv dosyası gönderilmelidir.", 400));
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var file = form.Files.GetFile("file");
        if (file is null || file.Length <= 0) return Problem(http, new("PRODUCT_TRANSFER_FILE_REQUIRED", "Ürün dosyasını seçin.", 400));
        if (file.Length > ProductTransferService.MaximumFileBytes) return Problem(http, new("PRODUCT_TRANSFER_FILE_SIZE", "Dosya en fazla 10 MiB olabilir.", 413));
        var extension = Path.GetExtension(Path.GetFileName(file.FileName));
        if (!string.Equals(extension, ".xlsx", StringComparison.OrdinalIgnoreCase) && !string.Equals(extension, ".csv", StringComparison.OrdinalIgnoreCase))
            return Problem(http, new("PRODUCT_TRANSFER_EXTENSION_INVALID", "Yalnız .xlsx ya da .csv dosyası kabul edilir.", 415));
        // fields: the fields to write, comma separated (ProductTransferFields.All); cost and desi when not given.
        string[] fields = string.IsNullOrWhiteSpace(form["fields"])
            ? [ProductTransferFields.Cost, ProductTransferFields.Desi]
            : form["fields"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(field => field.ToUpperInvariant()).Distinct().ToArray();
        await using var input = file.OpenReadStream();
        return Result(await service.PreviewAsync(tenant.TenantId, file.FileName, input, fields, http.RequestAborted));
    }

    private static async Task<IResult> ApplyAsync(ApplyProductTransferCommand command, HttpContext http, IProductTransferService service)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (RequireIdempotency(http) is { } missingKey) return missingKey;
        // SEC-003: stock, store prices, panel prices and brands reach the marketplaces as Toplu Değer Ata's writes do, so
        // an apply carrying any of them takes the same Elevated role; the rest of the file stays the catalogue roles' work.
        if (ProductTransferPriceGuard.NeedsElevatedRole(command) && !RoleAuthorizationMiddleware.IsElevated(tenant.Role))
            return ApiProblems.Of(http, ProductTransferPriceGuard.RoleRefusalCode, ProductTransferPriceGuard.RoleRefusalMessage, StatusCodes.Status403Forbidden);
        return Result(await service.ApplyAsync(tenant.TenantId, tenant.UserId, command, http.TraceIdentifier, http.RequestAborted));
    }

}
