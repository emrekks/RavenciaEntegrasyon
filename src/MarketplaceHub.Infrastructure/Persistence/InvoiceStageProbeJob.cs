using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The stage probe (EFATURAM_STAGE_CAPABILITY_PROBE): on the fixed E-Faturam Stage test account it sends one test invoice, reads its
// status and fetches its document, each step only where it is still needed, and records the three capabilities as verified. Moved out of
// InvoicingJobProcessor unchanged (slice I-h); DI builds it (AddInvoicingJobClasses) on the scope's context and clock, over the scope's
// submission, status read and document jobs. A step that stops throws its JobProcessingException, which the processor's ProcessAsync returns.
internal sealed class InvoiceStageProbeJob(AppDbContext db, TimeProvider timeProvider, InvoiceSubmissionJob submissionJob, InvoiceReconcileJob reconcileJob, InvoiceDocumentFetchJob documentFetchJob)
{
    // The note a step ended with, as in InvoicingJobProcessor; reset at the start of every RunAsync.
    private JobExecutionResult? finished;

    // One run of the job: what its method answered; it names no refusal of its own. The processor takes it over.
    internal async Task<InvoiceDeliveryRun> RunAsync(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        finished = null;
        var succeeded = await StageCapabilityProbe(tenantId, connectionId, payloadJson, correlationId, cancellationToken);
        return new(succeeded, null, finished);
    }

    // A step whose answer the probe does not use (the submit, reconcile and document reads): its refusal is its own, so it is dropped
    // and never names a later, unrelated refusal of the probe. The note it ended with stays, as before.
    private async Task Unchecked(Task<InvoiceDeliveryRun> step) => finished = (await step).Finished ?? finished;

    private async Task<bool> StageCapabilityProbe(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await InvoiceJobLookups.FindInvoice(db, tenantId, payloadJson, cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == "TRENDYOL_EFATURAM", cancellationToken);
        if (invoice is null || connection is null || !string.Equals(connection.Environment, "STAGE", StringComparison.OrdinalIgnoreCase) || invoice.ProviderConnectionId != connectionId || invoice.InvoiceType != "EARSIVFATURA") return false;
        if (!string.Equals(connection.ExternalStoreId, "Ravencia - Ravencia", StringComparison.Ordinal))
            throw new JobProcessingException(JobExecutionResult.Blocked("STAGE_INVOICE_FIXTURE_REQUIRED", "Canary yalnız sabitlenmiş E-Faturam Stage test hesabında çalışır."));
        if (invoice.Status == InvoiceStatus.Submitting && string.IsNullOrWhiteSpace(invoice.ExternalReference)) await Unchecked(submissionJob.RunAsync(tenantId, connectionId, payloadJson, correlationId, cancellationToken, true));
        invoice = await InvoiceJobLookups.FindInvoice(db, tenantId, payloadJson, cancellationToken);
        if (invoice is null) return false;
        if (invoice.Status == InvoiceStatus.Submitted) await Unchecked(reconcileJob.RunAsync(tenantId, connectionId, payloadJson, correlationId, cancellationToken));
        invoice = await InvoiceJobLookups.FindInvoice(db, tenantId, payloadJson, cancellationToken);
        if (invoice is null || invoice.Status != InvoiceStatus.Accepted) return false;
        if (!await db.InvoiceDocuments.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.DocumentType == "PDF", cancellationToken))
            await Unchecked(documentFetchJob.RunAsync(tenantId, connectionId, payloadJson, correlationId, cancellationToken));
        var checksum = await db.InvoiceDocuments.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.DocumentType == "PDF")
            .OrderByDescending(x => x.CreatedAt).Select(x => x.Sha256).FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(checksum)) return false;
        var now = timeProvider.GetUtcNow();
        foreach (var code in new[] { InvoicingCapabilities.InvoiceSubmit, InvoicingCapabilities.InvoiceStatusRead, InvoicingCapabilities.InvoiceDocumentRead })
        {
            var capability = await db.PlatformCapabilities.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Code == code, cancellationToken);
            if (capability is null) continue;
            capability.SupportLevel = CapabilitySupportLevel.Supported;
            capability.SourceUrl = code == InvoicingCapabilities.InvoiceSubmit ? "https://developers.trendyolefaturam.com/OpenApi/eAr%C5%9Fiv/create-e-archive"
                : code == InvoicingCapabilities.InvoiceStatusRead ? "https://developers.trendyolefaturam.com/OpenApi/eAr%C5%9Fiv/get-e-archive-status"
                : "https://developers.trendyolefaturam.com/OpenApi/Di%C4%9Fer/get-permanent-document-download-url";
            capability.SourceVersion = "1.0.0"; capability.Environment = connection.Environment; capability.StoreScope = connection.ExternalStoreId;
            capability.EvidenceNote = $"Auditli Stage Test Order E-Arşiv canary submit/status/PDF zinciri başarıyla doğrulandı; private fixture SHA-256 kaydedildi.";
            capability.FixtureChecksum = checksum; capability.VerifiedAt = now; capability.BumpVersion();
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                Action = "EFATURAM_STAGE_CAPABILITY_PROBE_SUCCEEDED",
                TargetType = "PlatformCapability",
                TargetId = capability.Id.ToString("D"),
                Reason = $"{code}:invoice:{invoice.Id:D}",
                CorrelationId = correlationId,
                CreatedAt = now
            });
        }
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }
}
