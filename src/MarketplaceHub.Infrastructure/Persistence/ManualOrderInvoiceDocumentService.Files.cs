using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class ManualOrderInvoiceDocumentService
{
    public sealed record ServedPdf(string RelativePath, string MimeType, string? OriginalNameSafe);

    public sealed record PublicPdf(string RelativePath, string MimeType, string? OriginalNameSafe, string DocumentUrl);

    // The stored file of the tenant's own manual document, while its file is active (a replaced PDF is archived and not served).
    public Task<ServedPdf?> FindServedPdfAsync(Guid tenantId, Guid documentId, CancellationToken cancellationToken) =>
        (from document in db.ManualOrderInvoiceDocuments.AsNoTracking()
         join asset in db.FileAssets.AsNoTracking() on new { document.TenantId, Id = document.FileAssetId } equals new { asset.TenantId, Id = (Guid?)asset.Id }
         where document.TenantId == tenantId && document.Id == documentId && asset.Status == "ACTIVE"
         select new ServedPdf(asset.RelativePath, asset.MimeType, asset.OriginalNameSafe)).SingleOrDefaultAsync(cancellationToken);

    // The same for the public link: the tenant and the document come from the link's token, and the document must be a current PDF.
    public Task<PublicPdf?> FindPublicPdfAsync(Guid tenantId, Guid documentId, CancellationToken cancellationToken) =>
        (from document in db.ManualOrderInvoiceDocuments.AsNoTracking()
         join asset in db.FileAssets.AsNoTracking() on new { document.TenantId, Id = document.FileAssetId } equals new { asset.TenantId, Id = (Guid?)asset.Id }
         where document.TenantId == tenantId && document.Id == documentId && document.DocumentType == "PDF"
             && document.Status == "ACTIVE" && asset.Status == "ACTIVE"
         select new PublicPdf(asset.RelativePath, asset.MimeType, asset.OriginalNameSafe, document.DocumentUrl)).SingleOrDefaultAsync(cancellationToken);
}
