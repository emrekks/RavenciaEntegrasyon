using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingJobProcessor
{
    private async Task<bool> Reconcile(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is not null && invoice.ProviderConnectionId == connectionId && string.IsNullOrWhiteSpace(invoice.ExternalReference)
            && invoice.Status == InvoiceStatus.UnknownResult)
            return await SettleUncertainSubmission(tenantId, connectionId, invoice, payloadJson, correlationId, cancellationToken);
        if (invoice is null || invoice.ProviderConnectionId != connectionId || string.IsNullOrWhiteSpace(invoice.ExternalReference))
            return Rejected("INVOICE_NOT_AT_PROVIDER", "Fatura bulunamadı, başka bir e-Fatura bağlantısına ait ya da sağlayıcıda kaydı yok; durum okunmadı.");
        await CloseSupersededStartedAttemptsAsync(tenantId, invoice, cancellationToken);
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
                    InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, ManualDocumentPresentCode);
                    break;
                }
                InvoiceStatusTransition.Move(invoice, InvoiceStatus.Accepted, null);
                await EnqueueAutomaticJob(tenantId, connectionId, invoice.Id, InvoicingJobTypes.InvoiceDocumentFetch, "after-acceptance", correlationId, cancellationToken);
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
                await EnqueueAutomaticJob(tenantId, connectionId, invoice.Id, InvoicingJobTypes.InvoiceDocumentFetch, "after-acceptance", correlationId, cancellationToken);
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

    // The closing code of a submission attempt left STARTED by a run that lost to a later, accepted attempt of the same invoice.
    internal const string SupersededAttemptCode = "INVOICE_SUBMISSION_SUPERSEDED";

    // 12 Dec 2026: a run that lost the submission to another run can leave its attempt STARTED for good. Once the invoice is
    // issued (IsIssuedState, the one definition Submit's "issued by another run" uses, with the provider's reference) and a
    // later attempt of it was accepted, such an attempt is closed as UNKNOWN (its own answer was never recorded; the invoice
    // exists under the same UUID either way) with SupersededAttemptCode. Nothing else of the invoice changes; an invoice in
    // any other state keeps its attempts as they are.
    private async Task CloseSupersededStartedAttemptsAsync(Guid tenantId, Invoice invoice, CancellationToken cancellationToken)
    {
        if (!IsIssuedState(invoice.Status) || string.IsNullOrWhiteSpace(invoice.ExternalReference)) return;
        var attempts = await db.InvoiceSubmissionAttempts.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id)
            .Select(x => new { x.Id, x.Outcome, x.AttemptNumber }).ToListAsync(cancellationToken);
        var lastAccepted = attempts.Where(x => x.Outcome == "SUCCEEDED").Select(x => (int?)x.AttemptNumber).Max();
        var candidates = attempts.Where(x => x.Outcome == "STARTED" && x.AttemptNumber < lastAccepted).Select(x => x.Id).ToArray();
        if (candidates.Length == 0) return;
        // Locked and read again: an attempt another writer closed meanwhile (its own run's answer, the owner's statement)
        // keeps that outcome; only one still STARTED is closed here.
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var stillStarted = await db.InvoiceSubmissionAttempts.FromSqlInterpolated($"""
            SELECT * FROM billing.invoice_submission_attempts
            WHERE "TenantId" = {tenantId} AND "Id" = ANY({candidates}) AND "Outcome" = 'STARTED'
            FOR UPDATE
            """).ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        foreach (var attempt in stillStarted)
        {
            attempt.Outcome = "UNKNOWN";
            attempt.ErrorCode = SupersededAttemptCode;
            attempt.CompletedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    // Whether the read just filled the invoice number or ETTN the invoice lacked.
    private bool ReferencesFilled(Invoice invoice)
    {
        var entry = db.Entry(invoice);
        return entry.Property(x => x.InvoiceNumber).IsModified || entry.Property(x => x.EttnUuid).IsModified;
    }

    private async Task<bool> Cancel(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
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
        // The fence before the request (as Submit's STARTED save, 12 Dec 2026). A run that took this job over after an earlier
        // run's lease ran out does not send while that run's request may still be in flight: its trace is younger than the
        // invoice's last outcome save and than CancellationInFlightWindow. It waits as a pending cancellation does.
        var now = timeProvider.GetUtcNow();
        if (await CancellationRequestInFlightAsync(invoice, now, cancellationToken))
            throw new JobProcessingException(JobExecutionResult.Retry("INVOICE_CANCELLATION_REMOTE_PENDING", "E-Arşiv iptal isteği henüz nihai duruma ulaşmadı.", TimeSpan.FromMinutes(2)));
        // The trace of this request and a move of the invoice's version are saved before it leaves: a run that read the invoice
        // before another run's trace or outcome (it froze past its lease) fails here on the version and sends nothing.
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            Action = CancellationRequestSentAction,
            TargetType = "Invoice",
            TargetId = invoice.Id.ToString("D"),
            Reason = "efaturam-cancellation-request",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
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
                await EnqueueAutomaticJob(tenantId, connectionId, invoice.Id, InvoicingJobTypes.InvoiceReconcile, CancellationReconcileSuffix(correlationId), correlationId, cancellationToken);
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

    // The audit row saved right before an e-Archive cancellation request leaves (Cancel's fence).
    internal const string CancellationRequestSentAction = "EFATURAM_CANCELLATION_REQUEST_SENT";

    // How long a cancellation request without an outcome save counts as possibly still in flight. Longer than a lease
    // (JobRetryPolicy.DefaultLeaseDuration, 2 minutes) many times over; after it a run of the job asks the provider again.
    internal static readonly TimeSpan CancellationInFlightWindow = TimeSpan.FromMinutes(10);

    // Whether a cancellation request of this invoice went out and no outcome was saved since: every outcome save moves the
    // invoice's UpdatedAt past the request's trace (the trace save itself leaves UpdatedAt as it was).
    private async Task<bool> CancellationRequestInFlightAsync(Invoice invoice, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var target = invoice.Id.ToString("D");
        var lastOutcome = invoice.UpdatedAt.ToUniversalTime();
        var windowStart = now.Add(-CancellationInFlightWindow).ToUniversalTime();
        return await db.AuditLogs.AsNoTracking().AnyAsync(x => x.TenantId == invoice.TenantId && x.Action == CancellationRequestSentAction
            && x.TargetType == "Invoice" && x.TargetId == target && x.CreatedAt > lastOutcome && x.CreatedAt > windowStart, cancellationToken);
    }

    // One reconcile per cancellation request (its correlation id); a retry of the same cancellation job keeps the key.
    internal static string CancellationReconcileSuffix(string correlationId) => $"after-cancellation:{Hash(correlationId)[..16]}";

    private async Task EnqueueAutomaticJob(Guid tenantId, Guid connectionId, Guid invoiceId, string jobType, string suffix, string correlationId, CancellationToken cancellationToken)
    {
        var dedup = $"{jobType}:{invoiceId}:{suffix}";
        // The key first, then the delivery hold, then the priority lookup: a key already taken costs no further query.
        if (await Jobs.JobEnqueuer.KeyTakenAsync(db, tenantId, jobType, dedup, cancellationToken)) return;
        // At most one delivery job of an invoice waits, runs or sits in review at a time, whatever key started it: a
        // later trigger adds none next to it. The owner's own retry (its key carries "delivery-retry:manual:") is not held
        // by a job in review, only by one that still runs.
        if (jobType == InvoicingJobTypes.MarketplaceDelivery
            && await InvoiceDeliveryJobHygiene.AutomaticDeliveryHeldAsync(db, tenantId, invoiceId, null,
                reviewHolds: !suffix.Contains(":delivery-retry:manual:", StringComparison.Ordinal), cancellationToken)) return;
        var payload = JsonSerializer.Serialize(new { invoiceId });
        // Status check, document and marketplace delivery follow a submission the user waits for, so they run in
        // the user lane, at the pace of that submission: a single click's chain stays ahead of a bulk confirmation,
        // and a bulk (or scheduler-started) chain yields to single user actions.
        var needle = invoiceId.ToString();
        var submitPriority = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.InvoiceSubmit && job.PayloadJson.Contains(needle))
            .OrderByDescending(job => job.CreatedAt)
            .Select(job => (int?)job.Priority)
            .FirstOrDefaultAsync(cancellationToken);
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, jobType, payload, dedup, correlationId, timeProvider.GetUtcNow()) { Priority = JobPriorityPolicy.ForFollowUp(submitPriority), TriggerType = "user" });
    }
}
