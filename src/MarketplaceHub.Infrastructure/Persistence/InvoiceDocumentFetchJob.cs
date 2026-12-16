using System.Security.Cryptography;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The document job (INVOICE_DOCUMENT_FETCH): reads an issued invoice's document at the provider, stores it with its file and its
// permanent link, and queues the invoice's marketplace delivery. It writes nothing at the provider. Moved out of InvoicingJobProcessor
// unchanged (slice I-h); DI builds it (AddInvoicingJobClasses) on the scope's context, provider port, file store and clock. A run that
// stops throws a JobProcessingException with its result, which the processor's ProcessAsync returns.
internal sealed class InvoiceDocumentFetchJob(AppDbContext db, IInvoiceProviderPort provider, IPrivateFileStorage files, TimeProvider timeProvider, InvoiceFollowUpJobs followUpJobs)
{
    // Why the run's method answered false, as in InvoicingJobProcessor; reset at the start of every RunAsync.
    private JobExecutionResult? rejection;

    // One run of the job: what its method answered, with its named refusal, which the processor (or the stage probe) takes over.
    internal async Task<InvoiceDeliveryRun> RunAsync(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        rejection = null;
        var succeeded = await FetchDocument(tenantId, connectionId, payloadJson, correlationId, cancellationToken);
        return new(succeeded, rejection, null);
    }

    private bool Rejected(string code, string summary)
    {
        rejection = JobExecutionResult.Blocked(code, summary);
        return false;
    }

    private async Task<bool> FetchDocument(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await InvoiceJobLookups.FindInvoice(db, tenantId, payloadJson, cancellationToken);
        if (invoice is null || invoice.ProviderConnectionId != connectionId || string.IsNullOrWhiteSpace(invoice.ExternalReference))
            return Rejected("INVOICE_NOT_AT_PROVIDER", "Fatura bulunamadı, başka bir e-Fatura bağlantısına ait ya da sağlayıcıda kaydı yok; belge okunmadı.");
        // A fetch started by the delivery retry (InvoiceDeliveryAutoRetryPolicy) carries its attempt's key; the
        // delivery after the document is keyed by it, so an earlier "after-document" job does not block it.
        var retryKey = InvoiceDeliveryRetryReader.ReadRetryKey(payloadJson);
        var result = await provider.GetDocumentAsync(Context(tenantId, connectionId, correlationId, $"document:{invoice.Id:N}"), new(invoice.ExternalReference, invoice.EttnUuid, invoice.InvoiceType), "PDF", cancellationToken);
        // An invoice in the owner's review keeps the reason it waits for; the document is still stored.
        var inReview = invoice.Status == InvoiceStatus.ManualReview;
        if (!result.IsSuccess)
        {
            if (!inReview) InvoiceStatusTransition.SetErrorCode(invoice, result.Error!.Code);
            invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion(); await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(result.Error!);
        }
        var document = result.Value!; var hash = Convert.ToHexString(SHA256.HashData(document.Content));
        var existing = await db.InvoiceDocuments.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.DocumentType == document.DocumentKind && x.Sha256 == hash, cancellationToken);
        if (existing is not null)
        {
            existing.PermanentUrl ??= document.PermanentUrl; if (!inReview) InvoiceStatusTransition.ClearError(invoice); invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
            await followUpJobs.QueueMarketplaceDeliveryAfterDocument(tenantId, invoice, existing.PermanentUrl, correlationId, cancellationToken, retryKey);
            await db.SaveChangesAsync(cancellationToken); return true;
        }
        await using var content = new MemoryStream(document.Content, writable: false); var assetId = Guid.CreateVersion7();
        var stored = await files.SaveAsync(tenantId, $"{assetId:N}-{Path.GetFileName(document.FileName)}", document.MimeType, content, document.Content.LongLength, cancellationToken);
        db.FileAssets.Add(new FileAsset
        {
            Id = assetId,
            TenantId = tenantId,
            Classification = "INVOICE_DOCUMENT",
            RelativePath = stored,
            OriginalNameSafe = Path.GetFileName(document.FileName),
            MimeType = document.MimeType,
            SizeBytes = document.Content.LongLength,
            Sha256 = hash,
            Status = "ACTIVE",
            CreatedAt = timeProvider.GetUtcNow()
        });
        db.InvoiceDocuments.Add(new InvoiceDocument
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            InvoiceId = invoice.Id,
            DocumentType = document.DocumentKind,
            FileAssetId = assetId,
            Sha256 = hash,
            ExternalDocumentId = document.ExternalDocumentId,
            PermanentUrl = document.PermanentUrl,
            CreatedAt = timeProvider.GetUtcNow()
        });
        if (!inReview) InvoiceStatusTransition.ClearError(invoice);
        invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
        await followUpJobs.QueueMarketplaceDeliveryAfterDocument(tenantId, invoice, document.PermanentUrl, correlationId, cancellationToken, retryKey);
        await db.SaveChangesAsync(cancellationToken); return true;
    }

    // The adapter context of a call, as InvoicingJobProcessor.Context builds it (two minutes from the clock's now).
    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotencyKey) =>
        new(tenantId, connectionId, correlationId, idempotencyKey, timeProvider.GetUtcNow().AddMinutes(2), Operation: IntegrationOperation.Manual);
}
