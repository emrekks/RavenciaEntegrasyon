using System.Security.Cryptography;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A document uploaded by hand to an existing invoice (ARC-004). The endpoint reads the form between the two steps, as it
// always did: the invoice is looked up first (a missing one answers 404 before the file is read), the file is read and
// checked after, and only then is the document stored. It runs on the request's own context and keeps the order of the
// endpoint: the file's duplicate check, the stored file before its file row, the file row, the document row, the Shopify
// completion and the audit line in one save, and the stored file committed only once that save went through. Every query
// and write is filtered by the tenant id it is given.
public sealed class InvoiceDocumentUploadService(AppDbContext db, IPrivateFileStorage storage, TimeProvider timeProvider)
{
    public const long MaximumBytes = 10 * 1024 * 1024;

    // The invoice (tracked: a Shopify invoice is completed by the upload) and the platform of its provider connection.
    public sealed class UploadTarget
    {
        internal UploadTarget(Invoice invoice, string? providerPlatform)
        {
            Invoice = invoice;
            ProviderPlatform = providerPlatform;
        }

        internal Invoice Invoice { get; }

        internal string? ProviderPlatform { get; }
    }

    public sealed record UploadedDocument(Guid Id, string DocumentType, string? Sha256, DateTimeOffset CreatedAt, bool Duplicate);

    public static string? DetectMimeType(byte[] bytes) => bytes.Length >= 5 && bytes[..5].SequenceEqual("%PDF-"u8.ToArray()) ? "application/pdf"
        : bytes.Length >= 3 && bytes[..3].SequenceEqual(new byte[] { 0xFF, 0xD8, 0xFF }) ? "image/jpeg"
        : bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) ? "image/png"
        : null;

    // Null when the tenant has no such invoice.
    public async Task<UploadTarget?> FindTargetAsync(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == invoiceId, cancellationToken);
        if (invoice is null) return null;
        var providerPlatform = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == invoice.ProviderConnectionId)
            .Select(x => x.PlatformCode)
            .SingleOrDefaultAsync(cancellationToken);
        return new UploadTarget(invoice, providerPlatform);
    }

    // The bytes are 1 to 10 MiB and their type is a PDF, a JPEG or a PNG (mimeType), checked by the endpoint.
    public async Task<UploadedDocument> StoreAsync(Guid tenantId, Guid userId, UploadTarget target, byte[] bytes, string mimeType, string fileName, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = target.Invoice;
        var id = invoice.Id;
        var providerPlatform = target.ProviderPlatform;
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var existing = await db.InvoiceDocuments.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == id && x.DocumentType == "MANUAL_UPLOAD" && x.Sha256 == hash, cancellationToken);
        if (existing is not null)
        {
            if (providerPlatform == PlatformCodes.Shopify && invoice.Status != InvoiceStatus.Completed)
            {
                var duplicateNow = timeProvider.GetUtcNow();
                InvoiceStatusTransition.SetStatus(invoice, InvoiceStatus.Completed);
                invoice.IssuedAt ??= duplicateNow;
                invoice.UpdatedAt = duplicateNow;
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
            }
            return new(existing.Id, existing.DocumentType, existing.Sha256, existing.CreatedAt, Duplicate: true);
        }

        var assetId = Guid.CreateVersion7();
        var extension = mimeType switch { "application/pdf" => ".pdf", "image/jpeg" => ".jpg", _ => ".png" };
        await using var buffer = new MemoryStream(bytes, writable: false);
        // The file gets its final name only after its row is saved (disposing it uncommitted removes it).
        await using var staged = await storage.StageAsync(tenantId, $"{assetId:N}{extension}", mimeType, buffer, MaximumBytes, cancellationToken);
        var stored = staged.RelativePath;
        var now = timeProvider.GetUtcNow();
        var document = new InvoiceDocument { Id = Guid.CreateVersion7(), TenantId = tenantId, InvoiceId = id, DocumentType = "MANUAL_UPLOAD", FileAssetId = assetId, Sha256 = hash, CreatedAt = now };
        db.FileAssets.Add(new FileAsset
        {
            Id = assetId,
            TenantId = tenantId,
            Classification = "INVOICE_DOCUMENT_MANUAL",
            RelativePath = stored,
            OriginalNameSafe = Path.GetFileName(fileName),
            MimeType = mimeType,
            SizeBytes = bytes.LongLength,
            Sha256 = hash,
            Status = "ACTIVE",
            CreatedAt = now
        });
        db.InvoiceDocuments.Add(document);
        if (providerPlatform == PlatformCodes.Shopify)
        {
            InvoiceStatusTransition.SetStatus(invoice, InvoiceStatus.Completed);
            invoice.IssuedAt ??= now;
            invoice.UpdatedAt = now;
            invoice.BumpVersion();
        }
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = userId,
            Action = "INVOICE_DOCUMENT_MANUAL_UPLOAD",
            TargetType = "Invoice",
            TargetId = id.ToString("D"),
            Reason = $"{mimeType}:{bytes.LongLength}",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        staged.Commit();
        return new(document.Id, document.DocumentType, document.Sha256, document.CreatedAt, Duplicate: false);
    }
}
