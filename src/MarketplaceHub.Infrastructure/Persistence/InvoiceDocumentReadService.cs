using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The reads the invoice endpoints made on their own (ARC-004): the document a public link names, the latest document of an
// invoice and the provider connection of the invoice an enqueue route works on. Every query is filtered by the tenant id it
// is given (the public link's token carries its own).
public sealed class InvoiceDocumentReadService(AppDbContext db)
{
    // The permanent URL stored on the document the link's token names; null when there is no such document or it has none.
    public Task<string?> PermanentUrlAsync(Guid tenantId, Guid invoiceId, Guid documentId, CancellationToken cancellationToken) =>
        db.InvoiceDocuments.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.InvoiceId == invoiceId && x.Id == documentId)
            .Select(x => x.PermanentUrl).SingleOrDefaultAsync(cancellationToken);

    // Whether every marketplace link of the invoice was removed (G10): the public link then stops answering.
    public Task<bool> IsWithdrawnAsync(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken) =>
        InvoiceDocumentLink.IsWithdrawnAsync(db, tenantId, invoiceId, cancellationToken);

    // The newest document of the invoice, whatever its type: provider documents are typed as PDF, whereas manually uploaded
    // PDF files are intentionally stored as MANUAL_UPLOAD; both are valid invoice documents.
    public Task<Guid?> LatestDocumentIdAsync(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken) =>
        db.InvoiceDocuments.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.InvoiceId == invoiceId)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);

    // The provider connection of the tenant's invoice; null when the tenant has no such invoice.
    public Task<PlatformConnection?> ProviderConnectionOfInvoiceAsync(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken) =>
        (from invoice in db.Invoices.AsNoTracking()
         join provider in db.PlatformConnections.AsNoTracking() on new { invoice.TenantId, Id = invoice.ProviderConnectionId } equals new { provider.TenantId, provider.Id }
         where invoice.TenantId == tenantId && invoice.Id == invoiceId
         select provider).SingleOrDefaultAsync(cancellationToken);
}
