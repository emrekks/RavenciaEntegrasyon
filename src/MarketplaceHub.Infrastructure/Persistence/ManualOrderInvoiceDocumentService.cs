using System.Data;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The owner's manual invoice document of an order (Faturalar › Manuel Belge Ekle) and its delivery to the marketplace
// (ARC-004). The endpoints read the form, check what needs no database and answer; this service reads and writes the rows.
// It runs on the request's own context (the idempotency record of the same request is saved with the rows) and keeps what
// the endpoints did, in the same order: the order checks first, the prior request of the same key, the transaction and the
// order's mutation lock, the stored PDF before its file row, the rows and the audit line in one save, and the stored file
// committed only after the transaction. Every query and write is filtered by the tenant id it is given.
public sealed partial class ManualOrderInvoiceDocumentService(AppDbContext db, IPrivateFileStorage storage, TimeProvider timeProvider, IDataProtectionProvider protection)
{
    public const long MaximumPdfBytes = 10 * 1024 * 1024;

    public sealed record DocumentOrder(Order Order, PlatformConnection Connection);

    // What the endpoint read and checked: the link or the PDF (bytes, its hash and name), the number and the date.
    public sealed record DocumentRequest(Guid OrderId, Guid ConnectionId, string IdempotencyKey, string ExternalUrl, string InvoiceNumber, DateTimeOffset? IssuedAt,
        byte[]? Bytes, string? Sha256, string? FileName, string PublicBaseUrl, bool Elevated, string CorrelationId);

    public sealed record SavedDocument(Guid Id, string DocumentType, string DocumentUrl, string? InvoiceNumber, string Status, bool Duplicate);

    // The order and its marketplace connection, once the order may take a manual document at all.
    public async Task<ServiceResult<DocumentOrder>> FindOrderAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken)
    {
        var order = await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == orderId, cancellationToken);
        if (order is null) return ServiceResult<DocumentOrder>.Fail("RESOURCE_NOT_FOUND", "Sipariş bulunamadı.", 404);
        if (!DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus)) return new(default, InvoiceWorkspaceWriteService.OrderCancelledError);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == order.ConnectionId, cancellationToken);
        if (connection is null || !ManualInvoiceDeliveryPolicy.SupportsManualDocument(connection.PlatformCode))
            return ServiceResult<DocumentOrder>.Fail("INVOICE_MARKETPLACE_UNSUPPORTED", "Manuel fatura belgesi yalnız Trendyol, Hepsiburada, Shopify, N11, Pazarama veya PttAVM siparişlerine eklenebilir.", 422);
        if (!await db.ShipmentPackages.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.OrderId == orderId && x.Status != ShipmentPackageStatus.Cancelled, cancellationToken))
            return ServiceResult<DocumentOrder>.Fail("INVOICE_PACKAGE_REQUIRED", "Siparişte etkin bir paket bulunamadı.", 422);
        return ServiceResult<DocumentOrder>.Ok(new(order, connection));
    }

    private static bool SameRequest(ManualOrderInvoiceDocument prior, DocumentRequest request) =>
        prior.OrderId == request.OrderId
            && string.Equals(prior.Sha256, request.Sha256, StringComparison.Ordinal)
            && string.Equals(prior.DocumentType == "URL" ? prior.DocumentUrl : null, string.IsNullOrWhiteSpace(request.ExternalUrl) ? null : request.ExternalUrl, StringComparison.Ordinal)
            && string.Equals(prior.InvoiceNumber, string.IsNullOrWhiteSpace(request.InvoiceNumber) ? null : request.InvoiceNumber, StringComparison.Ordinal)
            && prior.IssuedAt == request.IssuedAt;

    private static SavedDocument Answered(ManualOrderInvoiceDocument prior) => new(prior.Id, prior.DocumentType, prior.DocumentUrl, prior.InvoiceNumber, prior.Status, Duplicate: true);

    // The message is the endpoint's own, word for word (the answer does not change with the move). It holds jargon; it is named in
    // UserFacingTextTests.KnownJargonMessages and will be put in plain Turkish (the owner's decision, the text is user-facing).
    private static ServiceResult<SavedDocument> KeyReused() =>
        ServiceResult<SavedDocument>.Fail("IDEMPOTENCY_KEY_REUSED", "Aynı idempotency anahtarı farklı belge bilgileriyle kullanılamaz.", 409);

    public async Task<ServiceResult<SavedDocument>> SaveAsync(Guid tenantId, Guid userId, DocumentRequest request, CancellationToken cancellationToken)
    {
        var orderId = request.OrderId;
        var idempotencyKey = request.IdempotencyKey;
        var prior = await db.ManualOrderInvoiceDocuments.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == idempotencyKey, cancellationToken);
        if (prior is not null)
            return SameRequest(prior, request) ? ServiceResult<SavedDocument>.Ok(Answered(prior)) : KeyReused();

        await using var mutationTransaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!await InvoiceOrderMutationLock.AcquireAsync(db, tenantId, orderId, cancellationToken))
            return ServiceResult<SavedDocument>.Fail("RESOURCE_NOT_FOUND", "Sipariş bulunamadı.", 404);
        prior = await db.ManualOrderInvoiceDocuments.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == idempotencyKey, cancellationToken);
        if (prior is not null)
        {
            if (!SameRequest(prior, request)) return KeyReused();
            await mutationTransaction.CommitAsync(cancellationToken);
            return ServiceResult<SavedDocument>.Ok(Answered(prior));
        }
        // A commercial invoice the buyer rejected (E-Faturam 105) does not block it: the manual document is the way on, and the
        // rejected record steps aside in the same save (BuyerRejectedInvoices).
        if (await db.Invoices.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.OrderId == orderId
                && x.OriginalInvoiceId == null && x.SequencePurpose == "SALE"
                && !(x.Status == InvoiceStatus.Rejected && x.LastErrorCode == InvoiceProblemNoticePolicy.BuyerRejectedCode), cancellationToken))
            return ServiceResult<SavedDocument>.Fail("INVOICE_ALREADY_EXISTS", "Bu sipariş için mali fatura kaydı zaten var. Mevcut faturaya yeni belge ekleyin; siparişe ikinci belge kaydedilmedi.", 409);
        // Setting a buyer-rejected invoice aside is an invoice review decision: the owner's and the administrators' alone, as
        // "Portalda İptal Ettim" (owner's rule). An ordinary manual document stays the Working roles' work.
        if (!request.Elevated
            && await BuyerRejectedInvoices.OfOrder(db, tenantId, orderId).AnyAsync(cancellationToken))
            return ServiceResult<SavedDocument>.Fail(BuyerRejectedInvoices.ElevatedRequiredCode, BuyerRejectedInvoices.ElevatedRequiredMessage, 403);

        var bytes = request.Bytes;
        var now = timeProvider.GetUtcNow();
        var documentId = Guid.CreateVersion7();
        Guid? assetId = bytes is null ? null : Guid.CreateVersion7();
        // The PDF gets its final name only after its row is committed below (disposing it uncommitted removes it).
        await using var fileBuffer = new MemoryStream(bytes ?? [], writable: false);
        await using var stagedPdf = assetId is { } newAssetId
            ? await storage.StageAsync(tenantId, $"{newAssetId:N}.pdf", "application/pdf", fileBuffer, MaximumPdfBytes, cancellationToken)
            : null;
        string documentUrl;
        if (bytes is null || stagedPdf is null) documentUrl = request.ExternalUrl;
        else
        {
            try { documentUrl = ManualOrderInvoiceDocumentLink.Create(protection, request.PublicBaseUrl, tenantId, documentId); }
            catch (ArgumentException) { return ServiceResult<SavedDocument>.Fail("INVOICE_PUBLIC_DOCUMENT_URL_UNAVAILABLE", "Manuel PDF iletimi için herkese açık HTTPS belge sunucusu yapılandırılmalıdır.", 409); }
            db.FileAssets.Add(new FileAsset
            {
                Id = assetId!.Value,
                TenantId = tenantId,
                Classification = "INVOICE_DOCUMENT_MANUAL",
                RelativePath = stagedPdf.RelativePath,
                OriginalNameSafe = Path.GetFileName(request.FileName),
                MimeType = "application/pdf",
                SizeBytes = bytes.LongLength,
                Sha256 = request.Sha256!,
                Status = "ACTIVE",
                CreatedAt = now
            });
        }

        var activeDocuments = await db.ManualOrderInvoiceDocuments
            .Where(x => x.TenantId == tenantId && x.OrderId == orderId && x.Status == "ACTIVE")
            .ToListAsync(cancellationToken);
        foreach (var old in activeDocuments)
        {
            old.Status = "REPLACED";
            old.UpdatedAt = now;
            old.BumpVersion();
        }
        // A replaced PDF is no longer served (YENİ-01): its stored file is archived, kept on disk as a record, and its
        // public link answers 404 like any other unknown link.
        var replacedAssetIds = activeDocuments.Where(x => x.FileAssetId is not null).Select(x => x.FileAssetId!.Value).ToList();
        if (replacedAssetIds.Count > 0)
        {
            var replacedAssets = await db.FileAssets
                .Where(x => x.TenantId == tenantId && replacedAssetIds.Contains(x.Id) && x.Status == "ACTIVE")
                .ToListAsync(cancellationToken);
            foreach (var asset in replacedAssets)
            {
                asset.Status = "ARCHIVED";
                asset.ArchivedAt = now;
            }
        }
        var document = new ManualOrderInvoiceDocument
        {
            Id = documentId,
            TenantId = tenantId,
            OrderId = orderId,
            PackageId = null,
            ConnectionId = request.ConnectionId,
            InvoiceNumber = string.IsNullOrWhiteSpace(request.InvoiceNumber) ? null : request.InvoiceNumber,
            IssuedAt = request.IssuedAt,
            IdempotencyKey = idempotencyKey,
            DocumentType = bytes is null ? "URL" : "PDF",
            DocumentUrl = documentUrl,
            FileAssetId = assetId,
            Sha256 = request.Sha256,
            Status = "ACTIVE",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        };
        db.ManualOrderInvoiceDocuments.Add(document);
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = userId,
            Action = "MANUAL_ORDER_INVOICE_DOCUMENT_ADDED",
            TargetType = "Order",
            TargetId = orderId.ToString("D"),
            Reason = bytes is null ? "URL" : $"PDF:{bytes.LongLength}",
            CorrelationId = request.CorrelationId,
            CreatedAt = now
        });
        var setAside = await BuyerRejectedInvoices.SetAsideAsync(db, tenantId, orderId, userId, request.CorrelationId, now, cancellationToken);
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException) { return ServiceResult<SavedDocument>.Fail("MANUAL_INVOICE_DOCUMENT_CONFLICT", "Siparişin manuel fatura belgesi eşzamanlı olarak değişti. Sayfayı yenileyip tekrar deneyin.", 409); }
        await BuyerRejectedInvoices.CloseNoticesAsync(db, setAside);
        await mutationTransaction.CommitAsync(cancellationToken);
        stagedPdf?.Commit();
        return ServiceResult<SavedDocument>.Ok(new(document.Id, document.DocumentType, document.DocumentUrl, document.InvoiceNumber, document.Status, Duplicate: false));
    }
}
