using System.Security.Cryptography;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Invoicing;

// Faturalar › Manuel Belge Ekle: the form is read and checked here (what needs no database), the order, the idempotency
// record, the rows and the stored PDF are handled by ManualOrderInvoiceDocumentService.
public static partial class InvoicingEndpoints
{
    private static async Task<IResult> CreateManualOrderInvoiceDocumentAsync(HttpContext http, ManualOrderInvoiceDocumentService documents, IConfiguration configuration)
    {
        const long maximumBytes = ManualOrderInvoiceDocumentService.MaximumPdfBytes;
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (RequireIdempotency(http) is { } idempotencyFailure) return idempotencyFailure;
        if (!http.Request.HasFormContentType) return Problem(http, new("INVOICE_DOCUMENT_FORM_REQUIRED", "multipart/form-data body gereklidir.", 400));
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        if (!Guid.TryParse(form["orderId"], out var orderId)) return Problem(http, new("INVOICE_ORDER_REQUIRED", "Sipariş kimliği gereklidir.", 400));
        var found = await documents.FindOrderAsync(tenant.TenantId, orderId, http.RequestAborted);
        if (!found.Succeeded) return Problem(http, found.Error!);
        var order = found.Value!.Order;
        var connection = found.Value.Connection;

        var file = form.Files.GetFile("file");
        var externalUrl = form["invoiceUrl"].ToString().Trim();
        if ((file is null) == string.IsNullOrWhiteSpace(externalUrl))
            return Problem(http, new("INVOICE_DOCUMENT_SOURCE_REQUIRED", "Bir PDF dosyası veya herkese açık HTTPS fatura bağlantısı girin.", 422));
        if (!string.IsNullOrWhiteSpace(externalUrl)
            && (externalUrl.Length > 4096 || !IsPublicHttpsInvoiceUrl(externalUrl)))
            return Problem(http, new("INVOICE_DOCUMENT_URL_INVALID", "Fatura bağlantısı geçerli, herkese açık HTTPS adresi olmalıdır.", 422));
        var invoiceNumber = form["invoiceNumber"].ToString().Trim();
        if (invoiceNumber.Length > 64) return Problem(http, new("INVOICE_NUMBER_INVALID", "Fatura numarası en fazla 64 karakter olabilir.", 422));
        // Trendyol takes the link of a micro-export invoice only with its GİB number; a domestic package's link is
        // sent without a number Trendyol would refuse (the number is optional there). An order whose kind the one rule
        // (MicroExportRule) cannot tell needs the number too: the delivery sends it in the micro-export form.
        if (connection.PlatformCode == PlatformCodes.Trendyol
            && InvoiceIssuePolicy.NeedsMicroExportInvoiceFields(MicroExportRule.Classify(connection.PlatformCode, order.StoreFrontCode, order.CustomerSnapshotJson))
            && !InvoiceIssuePolicy.IsGibInvoiceNumber(invoiceNumber))
            return Problem(http, new("INVOICE_NUMBER_INVALID", "Mikro ihracat faturası için GİB biçiminde fatura numarası gerekli: 3 harf/rakam ve 13 rakam (örnek: ABC2026000000045).", 422));
        // n11 takes an invoice link only with its 16-character number (3 letters or digits and 13 digits).
        if (connection.PlatformCode == PlatformCodes.N11 && !string.IsNullOrWhiteSpace(invoiceNumber) && !InvoiceIssuePolicy.IsGibInvoiceNumber(invoiceNumber))
            return Problem(http, new("INVOICE_NUMBER_INVALID", "N11 fatura numarasını GİB biçiminde bekler: 3 harf/rakam ve 13 rakam (örnek: ABC2026000000045).", 422));
        // n11, Pazarama and PTT AVM take only links that end in a document extension (pdf, png, jpeg); an uploaded PDF
        // is sent under its .pdf link.
        if (!string.IsNullOrWhiteSpace(externalUrl) && ManualInvoiceDeliveryPolicy.RequiresDocumentExtension(connection.PlatformCode)
            && !ManualInvoiceDeliveryPolicy.HasDocumentExtension(externalUrl))
            return Problem(http, new("INVOICE_DOCUMENT_URL_INVALID", "Bu pazaryeri fatura bağlantısının pdf, png veya jpeg dosyasına işaret etmesini ister.", 422));
        DateTimeOffset? issuedAt = null;
        if (!string.IsNullOrWhiteSpace(form["issuedAt"]))
        {
            if (!DateTimeOffset.TryParse(form["issuedAt"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
                return Problem(http, new("INVOICE_DATE_INVALID", "Fatura tarihi geçerli bir tarih olmalıdır.", 422));
            issuedAt = parsed.ToUniversalTime();
        }

        byte[]? bytes = null;
        string? sha256 = null;
        if (file is not null)
        {
            if (file.Length <= 0) return Problem(http, new("INVOICE_DOCUMENT_FILE_REQUIRED", "PDF dosyası boş olamaz.", 400));
            if (file.Length > maximumBytes) return Problem(http, new("INVOICE_DOCUMENT_TOO_LARGE", "Fatura PDF dosyası en fazla 10 MiB olabilir.", 413));
            await using var input = file.OpenReadStream();
            await using var buffer = new MemoryStream((int)file.Length);
            await input.CopyToAsync(buffer, http.RequestAborted);
            bytes = buffer.ToArray();
            if (bytes.LongLength != file.Length || bytes.LongLength > maximumBytes) return Problem(http, new("INVOICE_DOCUMENT_SIZE_MISMATCH", "Dosya boyutu doğrulanamadı.", 422));
            if (InvoiceDocumentUploadService.DetectMimeType(bytes) != "application/pdf") return Problem(http, new("INVOICE_DOCUMENT_TYPE_UNSUPPORTED", "Manuel platform iletimi için yalnız PDF dosyası kabul edilir.", 415));
            sha256 = Convert.ToHexString(SHA256.HashData(bytes));
        }

        var saved = await documents.SaveAsync(tenant.TenantId, tenant.UserId,
            new ManualOrderInvoiceDocumentService.DocumentRequest(orderId, order.ConnectionId, http.Request.Headers["Idempotency-Key"].ToString(), externalUrl, invoiceNumber, issuedAt,
                bytes, sha256, file?.FileName, configuration["Marketplace:PublicBaseUrl"] ?? string.Empty, RoleAuthorizationMiddleware.IsElevated(tenant.Role), http.TraceIdentifier),
            http.RequestAborted);
        if (!saved.Succeeded) return Problem(http, saved.Error!);
        var document = saved.Value!;
        return Results.Ok(new { document.Id, document.DocumentType, document.DocumentUrl, document.InvoiceNumber, document.Status, duplicate = document.Duplicate });
    }
}
