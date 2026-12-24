using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The status read job (INVOICE_RECONCILE): reads an issued invoice at the provider and records what it says (accepted, refused,
// cancelled, still pending), settles a submission whose answer was lost by the same read, and settles a cancellation that waits. It
// writes nothing at the provider. Moved out of InvoicingJobProcessor unchanged (slice I-g); DI builds it (AddInvoicingJobClasses) on
// the scope's context, provider port and clock. A run that stops throws a JobProcessingException with its result, which the
// processor's ProcessAsync returns.
internal sealed class InvoiceReconcileJob(AppDbContext db, IInvoiceProviderPort provider, TimeProvider timeProvider, InvoiceFollowUpJobs followUpJobs)
{
    // Why the run's method answered false, as in InvoicingJobProcessor; reset at the start of every RunAsync.
    private JobExecutionResult? rejection;

    // One run of the job: what its method answered, with its named refusal, which the processor takes over.
    internal async Task<InvoiceDeliveryRun> RunAsync(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        rejection = null;
        var succeeded = await Reconcile(tenantId, connectionId, payloadJson, correlationId, cancellationToken);
        return new(succeeded, rejection, null);
    }

    private bool Rejected(string code, string summary)
    {
        rejection = JobExecutionResult.Blocked(code, summary);
        return false;
    }

    private async Task<bool> Reconcile(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await InvoiceJobLookups.FindInvoice(db, tenantId, payloadJson, cancellationToken);
        if (invoice is not null && invoice.ProviderConnectionId == connectionId && string.IsNullOrWhiteSpace(invoice.ExternalReference)
            && invoice.Status == InvoiceStatus.UnknownResult)
            return await SettleUncertainSubmission(tenantId, connectionId, invoice, payloadJson, correlationId, cancellationToken);
        if (invoice is { SequencePurpose: "REPLACED", Status: InvoiceStatus.CancelledLocal, LastErrorCode: InvoiceReplacedDraftRead.RedraftedCode }
                or { SequencePurpose: "REPLACED", Status: InvoiceStatus.ManualReview, LastErrorCode: InvoiceReplacedDraftRead.FoundCode } && invoice.ProviderConnectionId == connectionId)
            return await ReadReplacedDraft(tenantId, connectionId, invoice, correlationId, cancellationToken);
        if (invoice is null || invoice.ProviderConnectionId != connectionId || string.IsNullOrWhiteSpace(invoice.ExternalReference))
            return Rejected("INVOICE_NOT_AT_PROVIDER", "Fatura bulunamadı, başka bir e-Fatura bağlantısına ait ya da sağlayıcıda kaydı yok; durum okunmadı.");
        await InvoiceRunFences.CloseSupersededStartedAttemptsAsync(db, timeProvider, tenantId, invoice, cancellationToken);
        var cancellationPending = invoice.Status == InvoiceStatus.CancellationPending;
        var result = await provider.QueryStatusAsync(Context(tenantId, connectionId, correlationId, $"reconcile:{invoice.Id:N}"), new(invoice.ExternalReference, invoice.EttnUuid, invoice.InvoiceType), cancellationToken);
        if (!result.IsSuccess)
        {
            // An invoice whose creation answer could not be read keeps saying so (E-Faturam's answer is awaited) until
            // a read settles it; the failed read is on the job.
            // An invoice in the owner's review keeps the reason it waits for; so does a refused one (B14A-05 third review): a
            // failed read changes nothing that is known about it (its REMOTE_STATUS_* code, its re-issue action, its watch).
            if (!(invoice.Status == InvoiceStatus.UnknownResult && invoice.LastErrorCode == InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode)
                && invoice.Status is not (InvoiceStatus.ManualReview or InvoiceStatus.Rejected))
                InvoiceStatusTransition.SetErrorCode(invoice, result.Error!.Code);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
            throw JobProcessingException.FromAdapter(result.Error!);
        }

        var remote = result.Value!;
        invoice.InvoiceNumber ??= remote.InvoiceNumber;
        invoice.EttnUuid ??= remote.EttnUuid;
        // ManualReview belongs to the owner: a reconcile records what the provider says (number, ETTN) and nothing else.
        if (invoice.Status == InvoiceStatus.ManualReview)
        {
            if (ReferencesFilled(invoice))
            {
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
            }
            return true;
        }
        switch (remote.CanonicalStatus)
        {
            case "ACCEPTED" when cancellationPending:
                InvoiceStatusTransition.ClearError(invoice);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.Retry("INVOICE_CANCELLATION_REMOTE_PENDING", "E-Arşiv iptal isteği henüz nihai duruma ulaşmadı.", TimeSpan.FromMinutes(2)));
            case "ACCEPTED" when invoice.Status == InvoiceStatus.Rejected && invoice.SequencePurpose == "SALE":
                // B14A-05 (second review): the order's one invoice, refused earlier and never replaced, is now accepted:
                // it continues as an accepted invoice (document, then marketplace delivery). Third review: unless the order
                // got a manual invoice document or a hand-set "uploaded" meanwhile (as the draft refuses, CreateDraftAsync):
                // a delivery would replace that link on n11 / Pazarama, so it goes to the owner instead.
                if (await db.ManualOrderInvoiceDocuments.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.OrderId == invoice.OrderId && x.Status == "ACTIVE", cancellationToken)
                    || (await db.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == tenantId && x.OrderId == invoice.OrderId).Select(x => x.ManualInvoiceStatus).ToListAsync(cancellationToken))
                        .Any(MarketplaceInvoiceStatePolicy.IsManuallyUploaded))
                {
                    InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceDeliveryRecoveryRules.ManualDocumentPresentCode);
                    break;
                }
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.Accepted, null);
                await followUpJobs.EnqueueAutomaticJob(tenantId, connectionId, invoice.Id, InvoicingJobTypes.InvoiceDocumentFetch, "after-acceptance", correlationId, cancellationToken);
                break;
            case not ("REJECTED" or "CANCELLED") when invoice.Status == InvoiceStatus.Rejected && invoice.SequencePurpose != "SALE":
                // B14A-05: the provider now reads a refused invoice the owner replaced as anything but refused or cancelled
                // (accepted, or back in processing): two valid invoices may exist. Never silent: it goes to the owner's
                // review with a notice, though the record left the order's sale slot (the bell watches sale invoices only).
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceProviderRejectionPolicy.RejectedNowAcceptedCode);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                await InvoiceProblemNotices.RecordAsync(db, [new InvoiceProblemNotices.Change(tenantId, invoice.Id, invoice.OrderId, InvoiceProblemNoticePolicy.State.ReviewRequired,
                    invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, [], EnteredProblem: true)]);
                throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceProviderRejectionPolicy.RejectedNowAcceptedCode,
                    $"E-Faturam daha önce reddettiği ve yerine yenisi kesilen bu faturayı şimdi {remote.CanonicalStatus} ({remote.RawStatus}) gösteriyor; sipariş için iki geçerli fatura olabilir. Fatura incelemenize alındı."));
            case "ACCEPTED" when invoice.Status is not (InvoiceStatus.Submitted or InvoiceStatus.UnknownResult or InvoiceStatus.Accepted):
                // The provider still says accepted, but the invoice is already past acceptance (on its way to or on the
                // marketplace, or failed there): a reconcile never sends it back to Accepted. Only the number and ETTN
                // it may have lacked are kept.
                if (ReferencesFilled(invoice)) break;
                return true;
            case "ACCEPTED":
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.Accepted, null);
                await followUpJobs.EnqueueAutomaticJob(tenantId, connectionId, invoice.Id, InvoicingJobTypes.InvoiceDocumentFetch, "after-acceptance", correlationId, cancellationToken);
                break;
            case "REJECTED":
                InvoiceStatusTransition.Move(invoice, cancellationPending ? InvoiceStatus.CancellationRejected : InvoiceStatus.Rejected, $"REMOTE_STATUS_{remote.RawStatus}");
                break;
            case "CANCELLED":
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.Cancelled, null);
                // The cancelled invoice's link stays on the marketplace until it is removed there.
                await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, invoice, timeProvider.GetUtcNow(), cancellationToken);
                break;
            case "PENDING" when !remote.IsTerminal:
                InvoiceStatusTransition.Move(invoice, cancellationPending ? InvoiceStatus.CancellationPending : InvoiceStatus.Submitted, null);
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                // A just-submitted invoice is checked again after 10, 30 and 60 seconds without using
                // attempts; after five minutes the normal two-minute retry takes over.
                var pendingFor = timeProvider.GetUtcNow() - (invoice.IssuedAt ?? invoice.UpdatedAt);
                if (!cancellationPending && InvoicePendingPolicy.QuickRecheck(pendingFor) is { } quick)
                    throw new JobProcessingException(JobExecutionResult.Deferred("INVOICE_REMOTE_PENDING", "Fatura sağlayıcıda işleniyor; birkaç saniye içinde yeniden kontrol edilecek.", quick));
                throw new JobProcessingException(JobExecutionResult.Retry(cancellationPending ? "INVOICE_CANCELLATION_REMOTE_PENDING" : "INVOICE_REMOTE_PENDING", "Fatura sağlayıcıda işlenmeye devam ediyor.", TimeSpan.FromMinutes(2)));
            default:
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, "REMOTE_STATUS_MAPPING_REQUIRED");
                invoice.UpdatedAt = timeProvider.GetUtcNow();
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
                throw new JobProcessingException(JobExecutionResult.ManualReview("REMOTE_STATUS_MAPPING_REQUIRED", $"Eşlenmemiş uzak fatura durumu: {remote.RawStatus}."));
        }

        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        // Cancelled or refused at the provider: its delivery jobs stopped for review close at once.
        await InvoiceDeliveryJobHygiene.CloseStoppedJobsAfterCancellationAsync(db, tenantId, invoice.Id, invoice.Status, invoice.UpdatedAt, correlationId, cancellationToken);
        return true;
    }

    // The daily watch of a draft set aside on the owner's "Sağlayıcıda Fatura Yok" (InvoiceReplacedDraftRead). Not there: nothing
    // changes. There after all: the old record goes to the owner's review, and closes once the provider reads it as cancelled (or faulty).
    // The order's new invoice is never written from here.
    private async Task<bool> ReadReplacedDraft(Guid tenantId, Guid connectionId, Invoice invoice, string correlationId, CancellationToken cancellationToken)
    {
        var answer = await InvoiceReplacedDraftRead.ReadAsync(db, provider, Context(tenantId, connectionId, correlationId, $"replaced-draft-read:{invoice.Id:N}"), invoice, cancellationToken);
        if (answer.Outcome == InvoiceReplacedDraftRead.Outcome.Unread) throw JobProcessingException.FromAdapter(answer.Error!);
        if (invoice.LastErrorCode == InvoiceReplacedDraftRead.FoundCode)
        {
            if (answer.Outcome == InvoiceReplacedDraftRead.Outcome.Void) await InvoiceReplacedDraftRead.CloseFoundAsync(db, invoice, answer, timeProvider.GetUtcNow(), cancellationToken);
            return true;
        }
        if (answer.Outcome != InvoiceReplacedDraftRead.Outcome.Found) return true;
        await InvoiceReplacedDraftRead.RecordFoundAsync(db, invoice, answer, timeProvider.GetUtcNow(), cancellationToken);
        throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceReplacedDraftRead.FoundCode,
            "Kapatılan eski fatura E-Faturam'da kesilmiş görünüyor; sipariş için iki geçerli fatura olabilir. Siparişin Faturalar satırı uyarıyor; fazla olanı E-Faturam portalında iptal edin."));
    }

    // Whether the read just filled the invoice number or ETTN the invoice lacked.
    private bool ReferencesFilled(Invoice invoice)
    {
        var entry = db.Entry(invoice);
        return entry.Property(x => x.InvoiceNumber).IsModified || entry.Property(x => x.EttnUuid).IsModified;
    }

    // A submission whose answer was lost, read by the UUID its attempt sent (GET getEArchiveStatus /
    // getOutgoingEInvoiceStatus only; nothing is ever posted from here):
    // - found: the provider issued it; its reference is recorded and the normal status read takes over;
    // - "not found" (the documented 404) at least NotFoundSettleDelay after the send: not issued. The invoice stays
    //   uncertain with that code; a new submission still needs the operator's confirmation;
    // - an attempt from before the UUID was sent: nothing to read, the operator checks the provider portal.
    private async Task<bool> SettleUncertainSubmission(Guid tenantId, Guid connectionId, Invoice invoice, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var attempt = await db.InvoiceSubmissionAttempts
            .Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id)
            .OrderByDescending(x => x.AttemptNumber)
            .FirstOrDefaultAsync(cancellationToken);
        var uuid = attempt?.Outcome == "UNKNOWN" ? InvoiceProviderIdentityPolicy.UuidToRead(attempt.ExternalReference) : null;
        if (attempt is null || uuid is null) return false;
        var result = await provider.QueryStatusAsync(Context(tenantId, connectionId, correlationId, $"uncertain-read:{invoice.Id:N}"), new(uuid, uuid, invoice.InvoiceType), cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (!result.IsSuccess)
        {
            if (result.Error!.Code != InvoiceProviderIdentityPolicy.NotFoundAtProviderCode) throw JobProcessingException.FromAdapter(result.Error);
            if (!InvoiceProviderIdentityPolicy.NotFoundIsSettled(attempt.StartedAt, now))
                throw new JobProcessingException(JobExecutionResult.Retry(InvoiceProviderIdentityPolicy.NotFoundAtProviderCode,
                    "E-Faturam faturayı henüz göstermiyor; birkaç dakika sonra yeniden okunacak.", InvoiceProviderIdentityPolicy.NotFoundSettleDelay));
            // On a connection where the provider was seen to keep its own reference instead of our UUID, "not found by
            // UUID" does not mean "not issued" (scan D-2): the invoice is left uncertain under a code that says so.
            var notFoundCode = await db.OperationalIssues.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.DedupeKey == InvoiceProviderIdentityPolicy.UuidMismatchIssueKey(connectionId), cancellationToken)
                ? InvoiceProviderIdentityPolicy.UuidNotHonouredCode
                : InvoiceProviderIdentityPolicy.NotFoundAtProviderCode;
            if (invoice.LastErrorCode != notFoundCode)
            {
                InvoiceStatusTransition.SetErrorCode(invoice, notFoundCode);
                invoice.UpdatedAt = now;
                invoice.BumpVersion();
                await db.SaveChangesAsync(cancellationToken);
            }
            return true;
        }
        InvoiceStatusTransition.SetExternalReference(invoice, uuid);
        invoice.EttnUuid ??= result.Value!.EttnUuid ?? uuid;
        invoice.InvoiceNumber ??= result.Value!.InvoiceNumber;
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
        // B14A-06 (second review): an earlier attempt of another day may have been the one that created it (the owner's
        // "no invoice at the provider" was wrong), so the document may carry that day's date while the panel holds the
        // last stamp. No read answers the issue date (getEArchiveStatus / getOutgoingEInvoiceStatus: status, gibStatus,
        // invoiceUuid only), so the date stays unverified: the invoice goes to the owner, nothing goes to the marketplace.
        var earlierStarts = await db.InvoiceSubmissionAttempts.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.Id != attempt.Id)
            .Where(InvoiceBillingRules.MayHaveIssued)
            .Select(x => x.StartedAt)
            .ToListAsync(cancellationToken);
        if (invoice.IssuedAt is { } stamp && earlierStarts.Any(started => !InvoiceIssueDatePolicy.SameDay(started, stamp)))
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceIssueDatePolicy.IssueDateUnverifiedCode);
            await db.SaveChangesAsync(cancellationToken);
            throw new JobProcessingException(JobExecutionResult.ManualReview(InvoiceIssueDatePolicy.IssueDateUnverifiedCode, InvoiceIssueDatePolicy.IssueDateUnverifiedMessage));
        }
        await db.SaveChangesAsync(cancellationToken);
        return await Reconcile(tenantId, connectionId, payloadJson, correlationId, cancellationToken);
    }

    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotencyKey) =>
        new(tenantId, connectionId, correlationId, idempotencyKey, timeProvider.GetUtcNow().AddMinutes(2), Operation: IntegrationOperation.Manual);
}
