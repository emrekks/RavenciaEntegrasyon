using System.Text.Json;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The reads the invoice jobs share: the processor and the classes taken out of it each read over their own context.
internal static class InvoiceJobLookups
{
    // The invoice a job's payload names; null when the payload cannot be read or the invoice does not exist.
    internal static async Task<Invoice?> FindInvoice(AppDbContext db, Guid tenantId, string payloadJson, CancellationToken cancellationToken)
    {
        try { using var document = JsonDocument.Parse(payloadJson); var id = document.RootElement.GetProperty("invoiceId").GetGuid(); return await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
    }
}
