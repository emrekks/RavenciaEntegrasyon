using System.Net;
using System.Net.Sockets;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Invoicing;

// The delivery of a manual order document and the downloads of its PDF: the request and the answer are here, the rows are
// read and written by ManualOrderInvoiceDocumentService.
public static partial class InvoicingEndpoints
{
    internal static async Task<IResult> QueueManualOrderInvoiceDeliveryAsync(Guid id, HttpContext http, ManualOrderInvoiceDocumentService documents)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (RequireIdempotency(http) is { } idempotencyFailure) return idempotencyFailure;
        var result = await documents.QueueDeliveryAsync(tenant.TenantId, tenant.UserId, id, http.Request.Headers["Idempotency-Key"].ToString(), http.TraceIdentifier, http.RequestAborted);
        if (!result.Succeeded) return Problem(http, result.Error!);
        var queued = result.Value!;
        if (queued.JobIds.Count == 0) return Results.Ok(new { documentId = queued.DocumentId, jobIds = Array.Empty<Guid>(), message = "Belge seçili paketlerin tamamında zaten doğrulanmış." });
        return Results.Accepted($"/api/v1/jobs/{queued.JobIds[0]:D}", new { documentId = queued.DocumentId, jobIds = queued.JobIds, queuedPackageCount = queued.JobIds.Count, inspectionOnlyPackageCount = queued.InspectionOnlyCount });
    }

    private static async Task<IResult> OpenManualOrderInvoiceDocumentAsync(Guid id, HttpContext http, ManualOrderInvoiceDocumentService documents, IPrivateFileStorage storage)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var row = await documents.FindServedPdfAsync(tenant.TenantId, id, http.RequestAborted);
        if (row is null) return Results.NotFound();
        // An invoice PDF carries the buyer's personal data: no browser or proxy keeps a copy (as Stream() and the public link).
        http.Response.Headers.CacheControl = "private, no-store";
        return await PdfFileAsync(storage, tenant.TenantId, row.RelativePath, row.MimeType, row.OriginalNameSafe ?? $"invoice-{id:N}.pdf", http);
    }

    private static async Task<IResult> OpenPublicManualOrderInvoiceDocumentAsync(string token, HttpContext http, IDataProtectionProvider protection, IServiceScopeFactory scopes, IPrivateFileStorage storage)
    {
        if (!ManualOrderInvoiceDocumentLink.TryRead(protection, token, out var tenantId, out var documentId)) return Results.NotFound();
        var expectedPath = $"/api/v1/public/manual-invoice-documents/{token}/content";
        // In a scope of the link's own tenant (as OpenPublicInvoiceDocumentAsync).
        await using var scope = scopes.CreateTenantScope(tenantId);
        var row = await scope.ServiceProvider.GetRequiredService<ManualOrderInvoiceDocumentService>().FindPublicPdfAsync(tenantId, documentId, http.RequestAborted);
        if (row is null || !Uri.TryCreate(row.DocumentUrl, UriKind.Absolute, out var storedUri)
            || !string.Equals(storedUri.AbsolutePath, expectedPath, StringComparison.Ordinal)
            || !string.IsNullOrEmpty(storedUri.Query)
            || !string.IsNullOrEmpty(storedUri.Fragment)) return Results.NotFound();
        LogPublicInvoiceDocumentOpened(http, "manual", tenantId, documentId);
        // Invoices carry personal data: not kept by shared caches or the browser (A17).
        http.Response.Headers.CacheControl = "private, no-store";
        return await PdfFileAsync(storage, tenantId, row.RelativePath, row.MimeType, row.OriginalNameSafe ?? $"invoice-{documentId:N}.pdf", http);
    }

    // The stored PDF; "not found" when its file is gone, as the provider documents' links answer.
    private static async Task<IResult> PdfFileAsync(IPrivateFileStorage storage, Guid tenantId, string path, string mimeType, string name, HttpContext http)
    {
        try { return Results.File(await storage.OpenReadAsync(tenantId, path, http.RequestAborted), mimeType, name, enableRangeProcessing: false); }
        catch (FileNotFoundException) { return Results.NotFound(); }
    }

    // G10: the public invoice links have no expiry on purpose. The marketplaces keep the link they were given (Trendyol's
    // invoiceLink, the n11 .pdf form) and show it to the buyer for as long as the order is listed; an expiring link would
    // leave the buyer without the invoice. A link is withdrawn by removing it (link revocation clears the stored URL),
    // and every opening is logged here so a leaked link's use can be traced. The token (a bearer secret) is never logged:
    // not here, and not in the request path every event of the request carries (SecretPathEnricher masks it).
    private static void LogPublicInvoiceDocumentOpened(HttpContext http, string kind, Guid tenantId, Guid documentId) =>
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MarketplaceHub.InvoiceLinks")
            .LogInformation("Public {Kind} invoice document {DocumentId} of tenant {TenantId} opened from {ClientNetwork} (pdf alias: {PdfAlias}).",
                kind, documentId, tenantId, MarketplaceHub.Api.Security.ClientNetwork.PartitionKey(http),
                http.Request.Path.Value?.EndsWith("/" + InvoiceDocumentLink.PdfFileName, StringComparison.Ordinal) == true);

    private static bool IsPublicHttpsInvoiceUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.IsLoopback) return false;

        var host = uri.Host.TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)) return false;
        if (!IPAddress.TryParse(host, out var address)) return true;
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.None) || address.Equals(IPAddress.IPv6None)) return false;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            return !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal && !address.IsIPv6Multicast
                && (bytes[0] & 0xfe) != 0xfc;
        }
        var octets = address.GetAddressBytes();
        return octets[0] is not 0 and not 10 and not 127
            && !(octets[0] == 169 && octets[1] == 254)
            && !(octets[0] == 172 && octets[1] is >= 16 and <= 31)
            && !(octets[0] == 192 && octets[1] == 168)
            && octets[0] < 224;
    }
}
