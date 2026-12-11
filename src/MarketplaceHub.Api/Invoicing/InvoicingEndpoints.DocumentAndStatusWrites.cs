using MarketplaceHub.Api.Common;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Invoicing;

// The hand-uploaded invoice document, the hand-set invoice statuses and the hidden packages: the request is read and checked
// here, the rows are read and written by InvoiceDocumentUploadService and InvoiceWorkspaceWriteService.
public static partial class InvoicingEndpoints
{
    private static async Task<IResult> UploadManualInvoiceDocumentAsync(Guid id, HttpContext http, InvoiceDocumentUploadService uploads)
    {
        const long maximumBytes = InvoiceDocumentUploadService.MaximumBytes;
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (RequireIdempotency(http) is { } idempotencyFailure) return idempotencyFailure;
        if (!http.Request.HasFormContentType) return Problem(http, new("INVOICE_DOCUMENT_FORM_REQUIRED", "multipart/form-data body gereklidir.", 400));
        var target = await uploads.FindTargetAsync(tenant.TenantId, id, http.RequestAborted);
        if (target is null) return Problem(http, new("RESOURCE_NOT_FOUND", "Fatura kaydı bulunamadı.", 404));
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var file = form.Files.GetFile("file");
        if (file is null || file.Length <= 0) return Problem(http, new("INVOICE_DOCUMENT_FILE_REQUIRED", "file alanında fatura belgesi gereklidir.", 400));
        if (file.Length > maximumBytes) return Problem(http, new("INVOICE_DOCUMENT_TOO_LARGE", "Fatura belgesi en fazla 10 MiB olabilir.", 413));

        await using var input = file.OpenReadStream();
        await using var buffer = new MemoryStream((int)file.Length);
        await input.CopyToAsync(buffer, http.RequestAborted);
        var bytes = buffer.ToArray();
        if (bytes.LongLength != file.Length || bytes.LongLength > maximumBytes) return Problem(http, new("INVOICE_DOCUMENT_SIZE_MISMATCH", "Dosya boyutu doğrulanamadı.", 422));
        var mimeType = InvoiceDocumentUploadService.DetectMimeType(bytes);
        if (mimeType is null) return Problem(http, new("INVOICE_DOCUMENT_TYPE_UNSUPPORTED", "Yalnız PDF, JPEG veya PNG fatura belgesi kabul edilir.", 415));
        var stored = await uploads.StoreAsync(tenant.TenantId, tenant.UserId, target, bytes, mimeType, file.FileName, http.TraceIdentifier, http.RequestAborted);
        return stored.Duplicate
            ? Results.Ok(new { stored.Id, stored.DocumentType, stored.Sha256, stored.CreatedAt, duplicate = true })
            : Results.Created($"/api/v1/invoices/{id:D}/documents/{stored.Id:D}/content", new { stored.Id, stored.DocumentType, stored.Sha256, stored.CreatedAt, duplicate = false });
    }

    internal static async Task<IResult> UpdateShopifyInvoiceStatusAsync(Guid id, ShopifyInvoiceStatusCommand command, HttpContext http, InvoiceWorkspaceWriteService writes)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (RequireIdempotency(http) is { } idempotencyFailure) return idempotencyFailure;
        var status = command.Status?.Trim().ToUpperInvariant();
        if (status is not ("PENDING" or "UPLOADED")) return Problem(http, new("SHOPIFY_INVOICE_STATUS_INVALID", "Shopify fatura durumu PENDING veya UPLOADED olmalıdır.", 422));
        var result = await writes.SetShopifyStatusAsync(tenant.TenantId, tenant.UserId, id, status, http.TraceIdentifier, http.RequestAborted);
        if (!result.Succeeded) return Problem(http, result.Error!);
        return Results.Ok(new { id = result.Value!.PackageId, status = status == "UPLOADED" ? "FATURA_KONTROLDE" : "FATURA_BEKLIYOR", version = result.Value.Version });
    }

    internal static async Task<IResult> UpdateInvoiceWorkspaceManualStatusAsync(InvoiceWorkspaceManualStatusCommand command, HttpContext http, InvoiceWorkspaceWriteService writes)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (RequireIdempotency(http) is { } idempotencyFailure) return idempotencyFailure;
        var status = command.Status?.Trim().ToUpperInvariant();
        if (status is not ("PENDING" or "UPLOADED")) return Problem(http, new("INVOICE_WORKSPACE_STATUS_INVALID", "Manuel fatura durumu PENDING veya UPLOADED olmalıdır.", 422));
        if (command.PackageIds is null || command.PackageIds.Count is < 1 or > 200) return Problem(http, new("INVOICE_WORKSPACE_PACKAGES_INVALID", "1 ile 200 arasında sipariş paketi seçilmelidir.", 422));
        var packageIds = command.PackageIds.Distinct().ToArray();
        if (packageIds.Length != command.PackageIds.Count) return Problem(http, new("INVOICE_WORKSPACE_PACKAGES_DUPLICATED", "Sipariş paket kimlikleri benzersiz olmalıdır.", 422));
        var result = await writes.SetManualStatusAsync(tenant.TenantId, tenant.UserId, packageIds, status, http.TraceIdentifier, http.RequestAborted);
        if (!result.Succeeded) return Problem(http, result.Error!);
        return Results.Ok(new { status, updatedCount = result.Value!.UpdatedCount, reopenedCount = result.Value.ReopenedCount });
    }

    private static async Task<IResult> UpdateInvoiceWorkspaceHiddenAsync(InvoiceWorkspaceHiddenCommand command, HttpContext http, InvoiceWorkspaceWriteService writes)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (RequireIdempotency(http) is { } idempotencyFailure) return idempotencyFailure;
        if (command.PackageIds is null || command.PackageIds.Count is < 1 or > 200) return Problem(http, new("INVOICE_WORKSPACE_PACKAGES_INVALID", "1 ile 200 arasında sipariş paketi seçilmelidir.", 422));
        var packageIds = command.PackageIds.Distinct().ToArray();
        if (packageIds.Length != command.PackageIds.Count) return Problem(http, new("INVOICE_WORKSPACE_PACKAGES_DUPLICATED", "Sipariş paket kimlikleri benzersiz olmalıdır.", 422));
        var result = await writes.SetHiddenAsync(tenant.TenantId, tenant.UserId, packageIds, command.Hidden, http.TraceIdentifier, http.RequestAborted);
        if (!result.Succeeded) return Problem(http, result.Error!);
        return Results.Ok(new { hidden = command.Hidden, updatedCount = packageIds.Length, hiddenCount = result.Value });
    }
}
