using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class InvoicingJobProcessor(AppDbContext db, IInvoiceProviderPort provider, TimeProvider timeProvider, InvoiceDueScan dueScan,
    ManualOrderInvoiceDelivery manualOrderDelivery, MarketplaceInvoiceDelivery marketplaceDelivery, InvoiceReconcileJob reconcileJob, InvoiceCancellationJob cancellationJob,
    InvoiceSubmissionJob submissionJob, InvoiceDocumentFetchJob documentFetchJob, InvoiceStageProbeJob stageProbeJob,
    StoreClaims storeClaims) : IInvoicingJobProcessor
{
    public bool SubmissionNotSent(Guid invoiceId) => submissionJob.NotSentInvoiceId == invoiceId;
    // Why the run's method answered false (ARC-006); reset at the start of every ProcessAsync.
    private JobExecutionResult? rejection;

    private bool Rejected(string code, string summary)
    {
        rejection = JobExecutionResult.Blocked(code, summary);
        return false;
    }

    // A run that ends as a success with its own note (COD-006: returned, no longer thrown as a JobProcessingException): the
    // method answers true at once, nothing after it runs (no other package of the invoice is delivered) and the job ends
    // with this result. Reset at the start of every ProcessAsync.
    private JobExecutionResult? finished;

    // A run of one of the job classes (submission, status read, document, delivery, cancellation, stage probe), as if this class had made
    // it: the refusal it named, the note it ended with, its answer. What the run did not set stays as it was, as before.
    private bool TakeOver(InvoiceDeliveryRun run)
    {
        rejection = run.Rejection ?? rejection;
        finished = run.Finished ?? finished;
        return run.Succeeded;
    }

    public async Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        if (jobType != InvoicingJobTypes.InvoiceDueScan && connectionId is null)
            return JobExecutionResult.Blocked("CONNECTION_REQUIRED", "Job requires a provider connection.");
        if (connectionId is Guid connection
            && jobType is not InvoicingJobTypes.ConnectionTest and not InvoicingJobTypes.StageCapabilityProbe
            && !await db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connection && (x.Status == "ACTIVE" || x.Status == "VERIFIED"), cancellationToken))
            return JobExecutionResult.Blocked("CONNECTION_INACTIVE", "Bağlantı pasif veya gizli olduğu için işlem çalıştırılmadı.");
        rejection = finished = null;
        if (jobType == InvoicingJobTypes.ConnectionTest && IsOwnTest(payloadJson) && !await StillNeedsOwnTest(tenantId, connectionId!.Value, payloadJson, cancellationToken))
            return JobExecutionResult.SuccessWithNote("CONNECTION_RECOVERY_NOT_NEEDED", "Bağlantı artık otomatik yeniden test kapsamında değil; test çalıştırılmadı.");
        try
        {
            var succeeded = jobType switch
            {
                InvoicingJobTypes.ConnectionTest => await TestConnection(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.InvoiceSubmit => TakeOver(await submissionJob.RunAsync(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken)),
                InvoicingJobTypes.InvoiceReconcile => TakeOver(await reconcileJob.RunAsync(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken)),
                InvoicingJobTypes.InvoiceDocumentFetch => TakeOver(await documentFetchJob.RunAsync(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken)),
                InvoicingJobTypes.MarketplaceDelivery => TakeOver(await marketplaceDelivery.RunAsync(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken)),
                InvoicingJobTypes.ManualOrderInvoiceDelivery => await manualOrderDelivery.DeliverManualOrderInvoiceDocument(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken),
                InvoicingJobTypes.InvoiceCancellation => TakeOver(await cancellationJob.RunAsync(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken)),
                InvoicingJobTypes.InvoiceDueScan => await dueScan.ScanDue(tenantId, cancellationToken),
                InvoicingJobTypes.StageCapabilityProbe => TakeOver(await stageProbeJob.RunAsync(tenantId, connectionId!.Value, payloadJson, correlationId, cancellationToken)),
                // ARC-006: a type this processor does not run dies as the worker's own router would, not as a refusal.
                _ => throw new JobProcessingException(JobExecutionResult.Dead("UNSUPPORTED_JOB_TYPE", $"Unsupported job type: {jobType}"))
            };
            // ARC-006: a refusal that named itself (Rejected) keeps its code; the rest stay F4, still Blocked as before. A run that
            // finished with its own note (Finished) ends with it.
            var result = succeeded
                ? finished ?? JobExecutionResult.Success()
                : rejection ?? JobExecutionResult.Blocked("F4_JOB_REJECTED", $"{jobType}: fatura işlemi, verisi ya da faturanın şu anki durumu nedeniyle yapılmadı.");
            await CloseSettledWaitingDeliveryJobs(tenantId, jobType, payloadJson);
            return result;
        }
        catch (JobProcessingException exception)
        {
            await CloseSettledWaitingDeliveryJobs(tenantId, jobType, payloadJson);
            return exception.Result;
        }
    }

    // After a job of an invoice ran, the invoice's other delivery jobs that still wait are closed at once when the invoice
    // went to review or was cancelled, or its delivery was confirmed (InvoiceDeliveryJobHygiene). Housekeeping only: it
    // reads what was saved, writes with guarded updates, and a failure here never changes the job's own result.
    private async Task CloseSettledWaitingDeliveryJobs(Guid tenantId, string jobType, string payloadJson)
    {
        if (jobType is not (InvoicingJobTypes.InvoiceSubmit or InvoicingJobTypes.InvoiceReconcile or InvoicingJobTypes.InvoiceDocumentFetch
                or InvoicingJobTypes.MarketplaceDelivery or InvoicingJobTypes.InvoiceCancellation)) return;
        if (InvoiceDeliveryRecoveryRules.DeliveryJobTarget(payloadJson) is not { } target) return;
        try
        {
            await InvoiceDeliveryJobHygiene.CloseWaitingJobsAsync(db, tenantId, target.InvoiceId, timeProvider.GetUtcNow(), CancellationToken.None);
        }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception)) { }
    }

    // A test the panel queued by itself (ConnectionAutoRecoveryPolicy, ConnectionRetestPolicy), not one the owner asked for.
    private static bool IsOwnTest(string payloadJson) => ConnectionAutoRecoveryPolicy.IsRecoveryPayload(payloadJson) || ConnectionRetestPolicy.IsRetestPayload(payloadJson);

    // Such a test queued before the connection was tested by hand or taken out of use says nothing any more (as MarketplaceJobProcessor):
    // a recovery test needs a connection in use that carries an error, a draft's retest one that is still a draft.
    private async Task<bool> StillNeedsOwnTest(Guid tenantId, Guid connectionId, string payloadJson, CancellationToken cancellationToken)
    {
        var state = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId)
            .Select(x => new { x.Status, x.LastErrorCode }).SingleOrDefaultAsync(cancellationToken);
        return ConnectionRetestPolicy.IsRetestPayload(payloadJson) ? state?.Status == "DRAFT" : ConnectionAutoRecoveryPolicy.IsEligible(state?.Status, state?.LastErrorCode);
    }

    private async Task<bool> TestConnection(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == "TRENDYOL_EFATURAM", cancellationToken);
        if (connection is null) return Rejected("INVOICE_PROVIDER_CONNECTION_NOT_FOUND", "E-Faturam bağlantısı bulunamadı; bağlantı testi yapılmadı.");
        var now = timeProvider.GetUtcNow();
        connection.LastTestedAt = now;
        var result = await provider.TestConnectionAsync(Context(tenantId, connectionId, correlationId, "connection-test"), cancellationToken);
        connection.LastErrorCode = result.Error?.Code;
        connection.LastErrorClass = result.Error?.Class.ToString();
        // The account is this workspace's, or another one's (the installation's store directory).
        if (result.IsSuccess && await storeClaims.AfterTestAsync(connection, null, cancellationToken) is { } usedElsewhere)
        {
            storeClaims.Refuse(connection, usedElsewhere);
            result = AdapterResult<ConnectionIdentity>.Failure(usedElsewhere, result.RateLimit);
        }
        else if (result.IsSuccess)
        {
            connection.LastSuccessAt = now;
            // A passing test makes the provider ready to use. Creating an invoice stays a separate, confirmed action gated by the write switch.
            if (connection.Status is "DRAFT" or "VERIFIED") connection.Status = "ACTIVE";
            var capability = await db.PlatformCapabilities.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Code == InvoicingCapabilities.ConnectionTest, cancellationToken);
            if (capability is not null)
            {
                capability.SupportLevel = CapabilitySupportLevel.Supported;
                capability.SourceUrl = "https://developers.trendyolefaturam.com/OpenApi/Auth/sign-in";
                capability.SourceVersion = "1.0.0";
                capability.EvidenceNote = "Resmî sign-in sözleşmesi ve yapılandırılmış test hesabıyla x-access-token kanıtı.";
                capability.VerifiedAt = now;
                capability.BumpVersion();
            }
        }
        // Only a refused credential takes the connection out of use. A test that could not be made (network, timeout, 5xx, rate limit) or
        // was answered with anything else says nothing about the keys: its error is recorded and the connection keeps working. Nor does
        // a test the panel queued by itself, which nobody asked for: a passing fault of the sign-in must not stop the invoices by itself.
        else if (result.Error!.Class == AdapterErrorClass.Authentication && !IsOwnTest(payloadJson))
        {
            // One the reopening of its tenant tests stays passive until the owner activates it: a draft would be tested, and activated, by itself.
            if (connection.ReopenState is null) connection.Status = "DRAFT";
            connection.LastSuccessAt = null;
        }
        connection.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        if (!result.IsSuccess) throw JobProcessingException.FromAdapter(result.Error!);
        return true;
    }

    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotencyKey, IntegrationOperation operation = IntegrationOperation.Manual) =>
        new(tenantId, connectionId, correlationId, idempotencyKey, timeProvider.GetUtcNow().AddMinutes(2), Operation: operation);
}
