using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The reads the invoice endpoints made on their own (ARC-004): the document a public link names, the latest document of an
// invoice and the provider connection of the invoice an enqueue route works on. Every query is filtered by the tenant id it
// is given (the public link's token carries its own).
public sealed class InvoiceDocumentReadService(AppDbContext db, IPrivateFileStorage files)
{
    // The permanent URL stored on the document the link's token names; null when there is no such document or it has none.
    public Task<string?> PermanentUrlAsync(Guid tenantId, Guid invoiceId, Guid documentId, CancellationToken cancellationToken) =>
        db.InvoiceDocuments.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.InvoiceId == invoiceId && x.Id == documentId)
            .Select(x => x.PermanentUrl).SingleOrDefaultAsync(cancellationToken);

    // Whether every marketplace link of the invoice was removed (G10): the public link then stops answering.
    public Task<bool> IsWithdrawnAsync(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken) =>
        InvoiceDocumentLink.IsWithdrawnAsync(db, tenantId, invoiceId, cancellationToken);

    // The document a public link names, for the buyer: it opens whatever today's state of the store or of E-Faturam is (a failed test, a
    // store taken out of use), because the marketplace keeps showing the link it was given. The caller has checked the token, the stored
    // link and that it was not withdrawn. The panel's own downloads also stay closed for a hidden or deleted store (InvoiceReadableConnections).
    public async Task<ServiceResult<(Stream Content, string MimeType, string FileName)>> OpenPublicAsync(Guid tenantId, Guid invoiceId, Guid documentId, CancellationToken cancellationToken)
    {
        var row = await (from document in db.InvoiceDocuments.AsNoTracking()
                         join asset in db.FileAssets.AsNoTracking() on new { document.TenantId, Id = document.FileAssetId } equals new { asset.TenantId, asset.Id }
                         where document.TenantId == tenantId && document.InvoiceId == invoiceId && document.Id == documentId
                         select new { asset.RelativePath, asset.MimeType, asset.OriginalNameSafe }).SingleOrDefaultAsync(cancellationToken);
        return row is null ? InvoicingResults.NotFound<(Stream, string, string)>()
            : ServiceResult<(Stream, string, string)>.Ok((await files.OpenReadAsync(tenantId, row.RelativePath, cancellationToken), row.MimeType, row.OriginalNameSafe ?? $"invoice-{documentId:N}"));
    }

    // The invoice's document behind "Mali Sağlayıcı Belgesini Aç": the newest one the provider gave (typed as PDF); a file uploaded by
    // hand (MANUAL_UPLOAD) only when there is none. The upload stays in the invoice's own document list.
    public Task<Guid?> LatestDocumentIdAsync(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken) =>
        db.InvoiceDocuments.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.InvoiceId == invoiceId)
            .OrderBy(x => x.DocumentType == "MANUAL_UPLOAD").ThenByDescending(x => x.CreatedAt)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);

    // The provider connection of the tenant's invoice; null when the tenant has no such invoice.
    public Task<PlatformConnection?> ProviderConnectionOfInvoiceAsync(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken) =>
        (from invoice in db.Invoices.AsNoTracking()
         join provider in db.PlatformConnections.AsNoTracking() on new { invoice.TenantId, Id = invoice.ProviderConnectionId } equals new { provider.TenantId, provider.Id }
         where invoice.TenantId == tenantId && invoice.Id == invoiceId
         select provider).SingleOrDefaultAsync(cancellationToken);
}
