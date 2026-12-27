using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed class InvoiceInlineRunner(AppDbContext db, IJobLeaseService leases, IInvoicingJobProcessor processor, TimeProvider timeProvider, ILogger<InvoiceInlineRunner>? logger = null) : IInvoiceInlineRunner
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(6);
    private const int MaxSteps = 6;
    private static readonly string[] FollowUpJobTypes = [InvoicingJobTypes.InvoiceReconcile, InvoicingJobTypes.InvoiceDocumentFetch, InvoicingJobTypes.MarketplaceDelivery];

    // The last job this call ran and how it ended; no result: it was stopped before its end and went back to the queue.
    private sealed record Step(string JobType, JobExecutionResult? Result);

    // Nothing that fails here fails the request (16 Dec 2026): once the fiscal request may have left, a failed request reads as "the invoice
    // was not created". The caller is told what is known of the invoice, by what is stored, else by what this call itself saw.
    public async Task<InlineInvoiceOutcome> RunAsync(Guid tenantId, Guid invoiceId, Guid firstJobId, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        // The caller's budget (shared by every invoice of the request) caps this invoice's own budget.
        var ownDeadline = timeProvider.GetUtcNow().Add(Budget);
        if (deadline > ownDeadline) deadline = ownDeadline;
        Step? last = null;
        try
        {
            Guid? jobId = firstJobId;
            for (var step = 0; step < MaxSteps && jobId is not null; step++)
            {
                if (step > 0 && timeProvider.GetUtcNow() >= deadline) break;
                var leased = await leases.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, cancellationToken, null, jobId);
                // The worker (or an earlier call) already holds or finished this job.
                if (leased is null) break;
                last = new Step(leased.JobType, await RunStepAsync(invoiceId, leased, deadline, cancellationToken));
                if (last.Result is not { Succeeded: true } || timeProvider.GetUtcNow() >= deadline) break;
                jobId = await NextJobAsync(tenantId, invoiceId, deadline, cancellationToken);
            }
        }
        // Kept broad on purpose (owner, 16 Dec 2026): whatever fails here, the request is answered with what is known of the invoice.
        catch (Exception exception)
        {
            // The lease of a job or the lookup of the next one: the job still waits (or is tried by the worker once its lease runs out).
            Note(exception, invoiceId, last?.JobType);
        }
        return await DescribeAsync(tenantId, invoiceId, last);
    }

    // One job, run and closed as the worker does it. Null: stopped before its end (a server shutdown, the budget's hard stop).
    private async Task<JobExecutionResult?> RunStepAsync(Guid invoiceId, LeasedJob leased, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        JobExecutionResult result;
        try { result = await processor.ProcessAsync(leased.TenantId, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, cancellationToken); }
        catch (OperationCanceledException)
        {
            // The job goes back to the queue for the worker, as on a worker shutdown, instead of staying leased until the lease
            // expires. What the stopped step left unsaved goes first: a STARTED attempt whose save was stopped would otherwise be
            // stored with the release, and the next run would read a request that never left as one whose outcome is unknown. One
            // that did leave was stored before.
            db.ChangeTracker.Clear();
            // Kept broad on purpose: whatever the release throws, the step is noted under its own job type and RunAsync still learns that
            // it was stopped (a narrower catch would hand an unexpected fault to RunAsync's net, which knows only the step before). The
            // lease expires and the worker takes the job then.
            try { await leases.ReleaseAsync(leased.TenantId, leased.Id, leased.LeaseToken, CancellationToken.None); }
            catch (Exception exception) { Note(exception, invoiceId, leased.JobType); }
            return null;
        }
        // Closed while the step ran: the completion below puts the job back (JobLeaseService.CompleteAsync) until the reopening.
        catch (TenantClosedException) { result = JobExecutionResult.Deferred(TenantGate.ClosedCode, TenantGate.ClosedSummary, TimeSpan.FromMinutes(1)); }
        // A request that left has its STARTED attempt stored, so the next run reads the invoice by its UUID and never sends it again.
        catch (JsonException exception) { result = InvalidJobState(exception); }
        catch (ArgumentException exception) { result = InvalidJobState(exception); }
        catch (InvalidOperationException exception) when (!Jobs.InfrastructureFault.Is(exception)) { result = InvalidJobState(exception); }
        // Kept broad on purpose: the processor runs the whole job (the provider's and the marketplace's HTTP, the database, parsing),
        // and any other fault of it is a step to try again, never a failed request.
        catch (Exception exception)
        {
            Note(exception, invoiceId, leased.JobType);
            result = JobExecutionResult.Retry(InlineJobRunner.FaultCode, InlineJobRunner.FaultSummary);
        }
        // The provider usually accepts an e-archive invoice within seconds; poll the read-only status check here instead
        // of leaving it for the worker's slow retry. The poll runs while this call still holds the job's lease (scan
        // 25 Nov 2026 C-6: it used to run after the job was handed back, beside a worker that could lease it too).
        if (result.Kind == JobCompletionKind.Retry && result.ErrorCode == "INVOICE_REMOTE_PENDING" && leased.JobType == InvoicingJobTypes.InvoiceReconcile)
            result = await PollPendingAsync(invoiceId, leased, result, deadline, cancellationToken);
        // The step ran (an invoice may have been cut): its outcome is recorded whatever happens to the request. The job's end is written
        // alone, as in the worker (which closes a job over a context of its own): what a step, or one of the later status reads, left
        // unsaved when it failed goes first. Stored along with the job's end, an issued invoice would read Submitted without the status
        // read that follows it, or Accepted without its document fetch.
        // Kept broad on purpose: the completion masks the summary, records backoffs and moves the job, and whatever it throws, the step's
        // result (an invoice may have been cut) still goes back to RunAsync. As above, the lease expires and the worker goes on.
        db.ChangeTracker.Clear();
        try { await leases.CompleteAsync(leased.Id, leased.LeaseToken, result, CancellationToken.None); }
        catch (Exception exception) { Note(exception, invoiceId, leased.JobType); }
        return result;
    }

    private static JobExecutionResult InvalidJobState(Exception exception) =>
        JobExecutionResult.Blocked("INVALID_JOB_STATE", $"İşlem verisi veya mevcut durum doğrulaması başarısız oldu. ({exception.GetType().Name}: {exception.Message.ReplaceLineEndings(" ")})");

    // Not logged: a stop (shutdown, the budget's hard stop, the tenant's closing) is no fault.
    private void Note(Exception exception, Guid invoiceId, string? jobType)
    {
        if (exception is not (OperationCanceledException or TenantClosedException))
            logger?.LogError(exception, "Fatura Kes: the request's run of invoice {InvoiceId} failed around {JobType}; the worker goes on with it", invoiceId, jobType ?? "its first job");
    }

    private async Task<JobExecutionResult> PollPendingAsync(Guid invoiceId, LeasedJob job, JobExecutionResult pending, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        var result = pending;
        while (result.Kind == JobCompletionKind.Retry && result.ErrorCode == "INVOICE_REMOTE_PENDING" && timeProvider.GetUtcNow().AddSeconds(6) < deadline)
        {
            // A read that failed, or a stop of the request, leaves the job as the read before it did. Kept broad on purpose: the read is
            // the processor's whole status job (the provider's HTTP, the database, parsing), and none of its faults may fail the request.
            // A fault is logged (Note), a stop is not.
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(4), cancellationToken);
                result = await processor.ProcessAsync(job.TenantId, job.ConnectionId, job.JobType, job.PayloadJson, job.CorrelationId, cancellationToken);
            }
            catch (Exception exception)
            {
                Note(exception, invoiceId, job.JobType);
                return pending;
            }
        }
        return result;
    }

    private async Task<Guid?> NextJobAsync(Guid tenantId, Guid invoiceId, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        var needle = invoiceId.ToString();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            db.ChangeTracker.Clear();
            var now = timeProvider.GetUtcNow();
            var pending = await db.IntegrationJobs.AsNoTracking()
                .Where(job => job.TenantId == tenantId && FollowUpJobTypes.Contains(job.JobType) && job.PayloadJson.Contains(needle)
                    && (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled))
                .OrderBy(job => job.AvailableAt)
                .Select(job => new { job.Id, job.AvailableAt })
                .FirstOrDefaultAsync(cancellationToken);
            if (pending is null) return null;
            if (pending.AvailableAt <= now) return pending.Id;
            var wait = pending.AvailableAt - now;
            if (wait > MaxWait || now + wait >= deadline) return null;
            await Task.Delay(wait, cancellationToken);
        }
        return null;
    }

    private async Task<InlineInvoiceOutcome> DescribeAsync(Guid tenantId, Guid invoiceId, Step? last)
    {
        try
        {
            db.ChangeTracker.Clear();
            var invoice = await db.Invoices.AsNoTracking().Where(item => item.TenantId == tenantId && item.Id == invoiceId)
                .Select(item => new { item.Status, item.LastErrorCode, item.InvoiceNumber, item.ExternalReference }).SingleOrDefaultAsync(CancellationToken.None);
            var failure = last?.Result is { Succeeded: false } result ? result : null;
            if (invoice is null) return failure is null ? new("IN_PROGRESS", "Fatura işlemi sürüyor.") : NotIssued(failure);
            // Once the request left, what is stored says how the invoice stands, not the step after it: a document fetch, a delivery or a
            // status read that stopped does not unmake the invoice, and a lost answer is not "could not be created".
            if (IsIssued(invoice.Status, invoice.ExternalReference) || StatusUnrecognised(invoice.Status, invoice.LastErrorCode) || invoice.Status is InvoiceStatus.Submitted or InvoiceStatus.UnknownResult)
                return Describe(invoice.Status, invoice.LastErrorCode, invoice.InvoiceNumber, invoice.ExternalReference);
            if (failure?.ErrorCode == InvoiceSubmissionOutcomePolicy.StateChangedCode)
                return new(DeliveryFailedStatus, "Fatura kesildi ama kaydı bu sırada başka bir işlemle değişti; Faturalar sayfasında inceleyin.", failure.ErrorCode);
            // Its request left and no answer is stored yet: the job's next run reads the invoice by its UUID. The last attempt says so, as it
            // does for that run (InvoiceSubmissionJob.SettleOpenAttempt). An UNKNOWN one is stored with UnknownResult (told above); on an invoice
            // that is Submitting again it is the past, which the owner settled before the resend ("Sağlayıcıda Fatura Yok").
            if (invoice.Status == InvoiceStatus.Submitting && await db.InvoiceSubmissionAttempts.AsNoTracking()
                    .Where(item => item.TenantId == tenantId && item.InvoiceId == invoiceId).OrderByDescending(item => item.AttemptNumber)
                    .Select(item => item.Outcome).FirstOrDefaultAsync(CancellationToken.None) == "STARTED")
                return OutcomeOpen(failure);
            // A step that is tried again says nothing about an invoice that is no longer Submitting: its refusal (or stop) was stored before the
            // step failed, and that is what stands. One that ended for good names its reason itself.
            return failure is null || failure.Kind == JobCompletionKind.Retry && invoice.Status != InvoiceStatus.Submitting
                ? Describe(invoice.Status, invoice.LastErrorCode, invoice.InvoiceNumber, invoice.ExternalReference)
                : NotIssued(failure, invoice.LastErrorCode);
        }
        // Kept broad on purpose (owner, 16 Dec 2026): the database cannot be read, and the request is still answered.
        catch (Exception exception)
        {
            Note(exception, invoiceId, last?.JobType);
            return Unread(invoiceId, last);
        }
    }

    // The database cannot be read either: what this call itself saw.
    private InlineInvoiceOutcome Unread(Guid invoiceId, Step? last) => last switch
    {
        null => new("IN_PROGRESS", StillRunning),
        // These run only for an invoice the provider accepted.
        { JobType: InvoicingJobTypes.InvoiceDocumentFetch or InvoicingJobTypes.MarketplaceDelivery } => Describe(InvoiceStatus.MarketplacePending, null, null),
        { JobType: InvoicingJobTypes.InvoiceReconcile } or { Result.Succeeded: true } => Describe(InvoiceStatus.Submitted, null, null),
        { Result: null } when processor.SubmissionNotSent(invoiceId) => new("IN_PROGRESS", StillRunning),
        { Result: { } failure } when processor.SubmissionNotSent(invoiceId) => NotIssued(failure),
        _ => OutcomeOpen(last.Result)
    };

    // Nothing was issued: the request did not leave, or the provider refused it.
    private static InlineInvoiceOutcome NotIssued(JobExecutionResult failure, string? storedCode = null)
    {
        // The code goes apart (ErrorCode) for the panel's reasons table; the message is never the bare code.
        var code = failure.ErrorCode ?? storedCode;
        var message = failure.ErrorSummary ?? "Fatura işlemi tamamlanamadı.";
        if (failure.Kind != JobCompletionKind.Retry) return new("FAILED", message, code);
        // A summary that already says so (E-Faturam's sign-in could not be opened) is not told twice.
        if (!message.Contains("yeniden denenecek", StringComparison.Ordinal))
            message = $"{message.TrimEnd(' ', '.')}. Fatura henüz {(code == InlineJobRunner.FaultCode ? "gönderilmedi" : "kesilmedi")}; otomatik olarak yeniden denenecek.";
        return new("IN_PROGRESS", message, code);
    }

    // The fiscal request left, or may have, and no answer is stored. The job's next run, or the status read queued with the uncertainty,
    // settles it by itself; a job that stopped (a wrong state of its data) does not.
    private static InlineInvoiceOutcome OutcomeOpen(JobExecutionResult? failure) =>
        failure is null || failure.Kind == JobCompletionKind.Retry || failure.ErrorCode == InvoiceSubmissionOutcomePolicy.OutcomeUnknownCode
            ? BeingChecked(failure?.ErrorCode)
            : new(UnknownResultStatus, "Fatura kesilmiş olabilir; sonucu henüz bilinmiyor. Yeniden kesmeden önce Faturalar sayfasından kontrol edin.", failure.ErrorCode);

    private static InlineInvoiceOutcome BeingChecked(string? code) =>
        new(UnknownResultStatus, "Fatura kesilmiş olabilir; sonucu henüz bilinmiyor ve kontrol ediliyor. Kontrol bitmeden yeniden kesilmez.", code);

    private const string StillRunning = "Fatura işlemi sürüyor; sonuç birazdan güncellenecek.";

    // Scan 25 Nov 2026 C-6: a lost provider answer (UnknownResult, or a request whose answer is not stored yet) is not a failure, the
    // invoice may exist at the provider, so it reads SONUÇ BELİRSİZ and is followed like one still going; a Submitted invoice was
    // sent, not yet accepted.
    internal const string UnknownResultStatus = "UNKNOWN_RESULT";
    // Sent to the provider under its own number, the provider's answer on the invoice still awaited: it left, so it is never told as
    // "queued, will be cut" (16 Dec 2026), nor as cut yet (the provider may still refuse the document).
    internal const string SubmittedStatus = "SUBMITTED";
    // Issued at the provider, its marketplace delivery still going: the server follows it and the bell tells how it ended
    // (InvoiceProblemNoticePolicy), so the dialog does not claim it delivered.
    internal const string IssuedStatus = "ISSUED";
    // Issued at the provider, its marketplace delivery refused or stopped for review: "kesildi ama iletilemedi".
    internal const string DeliveryFailedStatus = "DELIVERY_FAILED";

    private static bool IsIssued(InvoiceStatus status, string? externalReference) =>
        status is InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.Completed
        || status == InvoiceStatus.ManualReview && !string.IsNullOrWhiteSpace(externalReference);

    // E-Faturam answered a state the panel does not map (InvoiceReconcileJob): the invoice waits for the owner, neither known as cut nor as
    // not cut, so it is told as neither (L102-1).
    private static bool StatusUnrecognised(InvoiceStatus status, string? lastErrorCode) =>
        status == InvoiceStatus.ManualReview && lastErrorCode == InvoiceProblemNoticePolicy.RemoteStatusMappingRequiredCode;

    internal static InlineInvoiceOutcome Describe(InvoiceStatus status, string? lastErrorCode, string? invoiceNumber, string? externalReference = null)
    {
        var number = string.IsNullOrWhiteSpace(invoiceNumber) ? "" : $" ({invoiceNumber})";
        return status switch
        {
            InvoiceStatus.Completed => new("COMPLETED", $"Fatura kesildi ve pazaryerine iletildi{number}."),
            InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending => new(IssuedStatus, $"Fatura kesildi{number}, pazaryerine iletiliyor; sonuç bildirimlerde görünecek."),
            InvoiceStatus.Submitted => new(SubmittedStatus, $"Fatura E-Faturam'a gönderildi{number}; sonucu bekleniyor."),
            InvoiceStatus.UnknownResult => BeingChecked(lastErrorCode),
            InvoiceStatus.MarketplaceFailed => new(DeliveryFailedStatus, $"Fatura kesildi{number} ama pazaryerine iletilemedi; Faturalar sayfasından Tekrar Gönder ile iletebilirsiniz.", lastErrorCode),
            InvoiceStatus.ManualReview when StatusUnrecognised(status, lastErrorCode) =>
                new(UnknownResultStatus, $"E-Faturam panelin tanımadığı bir durum bildirdi; faturanın{number} sonucu bilinmiyor. E-Faturam portalında ve Faturalar sayfasında inceleyin.", lastErrorCode),
            InvoiceStatus.ManualReview when !string.IsNullOrWhiteSpace(externalReference) =>
                new(DeliveryFailedStatus, $"Fatura kesildi{number} ama pazaryerine iletilmedi; Faturalar sayfasında inceleyin.", lastErrorCode),
            InvoiceStatus.Rejected or InvoiceStatus.ValidationFailed or InvoiceStatus.ManualReview =>
                new("FAILED", "Fatura oluşturulamadı; hiçbir fatura kesilmedi.", lastErrorCode),
            _ => new("IN_PROGRESS", StillRunning)
        };
    }
}
