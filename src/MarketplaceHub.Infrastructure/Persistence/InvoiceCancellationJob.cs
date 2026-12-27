using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The cancellation job (INVOICE_CANCELLATION): it CANCELS an issued e-Archive invoice at the provider, at the owner's request. The
// provider is read first, a request that no longer stands is not sent (InvoiceCancellationRequests), and the request is fenced
// (InvoiceRunFences.FenceCancellationRequestAsync): a second run waits while the first one's request may be in flight. DI builds it
// (AddInvoicingJobClasses) on the scope's context, provider port and clock. A run that stops throws a JobProcessingException with its
// result, which the processor's ProcessAsync returns.
internal sealed class InvoiceCancellationJob(AppDbContext db, IInvoiceProviderPort provider, TimeProvider timeProvider, InvoiceFollowUpJobs followUpJobs)
{
    // Why the run's method answered false, as in InvoicingJobProcessor; reset at the start of every RunAsync.
    private JobExecutionResult? rejection;

    // One run of the job: what its method answered, with its named refusal, which the processor takes over.
    internal async Task<InvoiceDeliveryRun> RunAsync(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        rejection = null;
        var succeeded = await Cancel(tenantId, connectionId, payloadJson, correlationId, cancellationToken);
        return new(succeeded, rejection, null);
    }

    private bool Rejected(string code, string summary)
    {
        rejection = JobExecutionResult.Blocked(code, summary);
        return false;
    }

    private async Task<bool> Cancel(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await InvoiceJobLookups.FindInvoice(db, tenantId, payloadJson, cancellationToken);
        if (invoice is null || invoice.ProviderConnectionId != connectionId || invoice.InvoiceType != "EARSIVFATURA" || string.IsNullOrWhiteSpace(invoice.ExternalReference))
            return Rejected("INVOICE_NOT_CANCELLABLE", "Fatura bulunamadı, başka bir e-Fatura bağlantısına ait, e-Arşiv değil ya da sağlayıcıda kaydı yok; iptal isteği gönderilmedi.");
        // The provider is read first: after a lost answer, a retry or a cancellation made in the portal, an invoice it
        // already reports cancelled is closed here and no second cancellation request is sent. An unreadable status
        // changes nothing; the cancellation request then decides.
        var current = await provider.QueryStatusAsync(Context(tenantId, connectionId, correlationId, $"cancel-check:{invoice.Id:N}"), new(invoice.ExternalReference, invoice.EttnUuid, invoice.InvoiceType), cancellationToken);
        if (current.IsSuccess && current.Value!.CanonicalStatus == "CANCELLED")
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.Cancelled, null);
            await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, invoice, timeProvider.GetUtcNow(), cancellationToken);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            await InvoiceDeliveryJobHygiene.CloseStoppedJobsAfterCancellationAsync(db, tenantId, invoice.Id, invoice.Status, invoice.UpdatedAt, correlationId, cancellationToken);
            return true;
        }
        // Only a request that still stands is sent: an old job run again cancels nothing. Checked on the invoice as read above; a
        // change saved since then fails the fence's save on the invoice's version.
        if (await InvoiceCancellationRequests.RefusalAsync(db, invoice, correlationId, cancellationToken) is { } refusal)
            return Rejected(InvoiceCancellationOutcomePolicy.RequestNotStandingCode, refusal);
        using var write = await TenantGate.BeginWriteAsync(db, tenantId, cancellationToken);
        await InvoiceRunFences.FenceCancellationRequestAsync(db, invoice, correlationId, timeProvider.GetUtcNow(), cancellationToken);
        var result = await provider.CancelAsync(Context(tenantId, connectionId, correlationId, $"cancel:{invoice.Id:N}"), new(invoice.ExternalReference, invoice.EttnUuid, "OPERATOR_CONFIRMED"), cancellationToken);
        if (result.IsSuccess)
        {
            InvoiceStatusTransition.Move(invoice, result.Value!.CanonicalStatus == "CANCELLED" ? InvoiceStatus.Cancelled : InvoiceStatus.CancellationPending, null);
            // Cancelled at once: the links sent for it must come off the marketplace, as after a reconciled cancellation.
            if (invoice.Status == InvoiceStatus.Cancelled)
                await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, invoice, timeProvider.GetUtcNow(), cancellationToken);
            if (invoice.Status == InvoiceStatus.CancellationPending)
                // Keyed per cancellation request: after a refused cancellation, a new request that the provider answers
                // "pending" must get its own reconcile, which the first request's key would otherwise block for good.
                await followUpJobs.EnqueueAutomaticJob(tenantId, connectionId, invoice.Id, InvoicingJobTypes.InvoiceReconcile, CancellationReconcileSuffix(correlationId), correlationId, cancellationToken);
        }
        else
        {
            InvoiceStatusTransition.Move(invoice, InvoiceCancellationOutcomePolicy.StatusAfterFailure(result.Error!.Class), result.Error.Code);
        }
        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        await InvoiceDeliveryJobHygiene.CloseStoppedJobsAfterCancellationAsync(db, tenantId, invoice.Id, invoice.Status, invoice.UpdatedAt, correlationId, cancellationToken);
        if (!result.IsSuccess)
        {
            var error = result.Error!;
            if (InvoiceCancellationOutcomePolicy.RetriesLater(error.Class))
                throw new JobProcessingException(JobExecutionResult.Retry(error.Code, error.SafeMessage, error.RetryAfter ?? InvoiceCancellationOutcomePolicy.RetryDelay, error.RemoteRequestId));
            throw JobProcessingException.FromAdapter(error);
        }
        return true;
    }

    // One reconcile per cancellation request (its correlation id); a retry of the same cancellation job keeps the key.
    internal static string CancellationReconcileSuffix(string correlationId) => $"after-cancellation:{InvoiceJobReadRules.Hash(correlationId)[..16]}";

    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotencyKey) =>
        new(tenantId, connectionId, correlationId, idempotencyKey, timeProvider.GetUtcNow().AddMinutes(2), Operation: IntegrationOperation.Manual);
}
