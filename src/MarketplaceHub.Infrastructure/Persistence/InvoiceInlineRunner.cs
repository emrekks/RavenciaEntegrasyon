using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed class InvoiceInlineRunner(AppDbContext db, IJobLeaseService leases, IInvoicingJobProcessor processor, TimeProvider timeProvider) : IInvoiceInlineRunner
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(6);
    private const int MaxSteps = 6;
    private static readonly string[] FollowUpJobTypes = [InvoicingJobTypes.InvoiceReconcile, InvoicingJobTypes.InvoiceDocumentFetch, InvoicingJobTypes.MarketplaceDelivery];

    public async Task<InlineInvoiceOutcome> RunAsync(Guid tenantId, Guid invoiceId, Guid firstJobId, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        // The caller's budget (shared by every invoice of the request) caps this invoice's own budget.
        var ownDeadline = timeProvider.GetUtcNow().Add(Budget);
        if (deadline > ownDeadline) deadline = ownDeadline;
        var jobId = firstJobId;
        for (var step = 0; step < MaxSteps; step++)
        {
            if (step > 0 && timeProvider.GetUtcNow() >= deadline) break;
            var leased = await leases.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, cancellationToken, null, jobId);
            if (leased is null)
            {
                // The worker (or an earlier call) already holds or finished this job.
                if (step == 0) return await DescribeAsync(tenantId, invoiceId, null, cancellationToken);
                break;
            }
            JobExecutionResult result;
            try { result = await processor.ProcessAsync(leased.TenantId, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, cancellationToken); }
            catch (OperationCanceledException)
            {
                // Server shutdown or the budget's hard stop: the job goes back to the queue for the worker,
                // as on a worker shutdown, instead of staying leased until the lease expires. What the stopped step left
                // unsaved goes first: a STARTED attempt whose save was stopped would otherwise be stored with the release, and the
                // next run would read a request that never left as one whose outcome is unknown. One that did leave was stored before.
                db.ChangeTracker.Clear();
                try { await leases.ReleaseAsync(leased.Id, leased.LeaseToken, CancellationToken.None); }
                catch (Exception) { /* the lease expires and the worker takes the job then */ }
                throw;
            }
            // A request that left has its STARTED attempt stored, so the next run reads the invoice by its UUID and never sends it again.
            catch (Exception exception) when (exception is System.Text.Json.JsonException or ArgumentException
                || exception is InvalidOperationException invalid && !Jobs.InfrastructureFault.Is(invalid))
            {
                result = JobExecutionResult.Blocked("INVALID_JOB_STATE", $"İşlem verisi veya mevcut durum doğrulaması başarısız oldu. ({exception.GetType().Name}: {exception.Message.ReplaceLineEndings(" ")})");
            }
            catch (Exception)
            {
                result = JobExecutionResult.Retry(InlineJobRunner.FaultCode, InlineJobRunner.FaultSummary);
            }
            // The provider usually accepts an e-archive invoice within seconds; poll the read-only status check here instead
            // of leaving it for the worker's slow retry. The poll runs while this call still holds the job's lease (scan
            // 25 Nov 2026 C-6: it used to run after the job was handed back, beside a worker that could lease it too).
            if (result.Kind == JobCompletionKind.Retry && result.ErrorCode == "INVOICE_REMOTE_PENDING" && leased.JobType == InvoicingJobTypes.InvoiceReconcile)
            {
                try { result = await PollPendingAsync(leased, result, deadline, cancellationToken); }
                catch (OperationCanceledException)
                {
                    await CloseAsync(leased, result);
                    throw;
                }
            }
            // The step ran (an invoice may have been cut): its outcome is recorded whatever happens to the request.
            await CloseAsync(leased, result);
            if (!result.Succeeded) return await DescribeAsync(tenantId, invoiceId, result, cancellationToken);
            if (timeProvider.GetUtcNow() >= deadline) break;

            var next = await NextJobAsync(tenantId, invoiceId, deadline, cancellationToken);
            if (next is null) break;
            jobId = next.Value;
        }
        return await DescribeAsync(tenantId, invoiceId, null, cancellationToken);
    }

    // The job's end alone, as in the worker (which closes a job over a context of its own). What a step, or one of the later status reads,
    // left unsaved when it failed goes first: stored along with the job's end, an issued invoice would read Submitted without the status
    // read that follows it, or Accepted without its document fetch.
    private async Task CloseAsync(LeasedJob job, JobExecutionResult result)
    {
        db.ChangeTracker.Clear();
        await leases.CompleteAsync(job.Id, job.LeaseToken, result, CancellationToken.None);
    }

    private async Task<JobExecutionResult> PollPendingAsync(LeasedJob job, JobExecutionResult pending, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        var result = pending;
        while (result.Kind == JobCompletionKind.Retry && result.ErrorCode == "INVOICE_REMOTE_PENDING" && timeProvider.GetUtcNow().AddSeconds(6) < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(4), cancellationToken);
            try { result = await processor.ProcessAsync(job.TenantId, job.ConnectionId, job.JobType, job.PayloadJson, job.CorrelationId, cancellationToken); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return pending; }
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

    private async Task<InlineInvoiceOutcome> DescribeAsync(Guid tenantId, Guid invoiceId, JobExecutionResult? failure, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var invoice = await db.Invoices.AsNoTracking().Where(item => item.TenantId == tenantId && item.Id == invoiceId)
            .Select(item => new { item.Status, item.LastErrorCode, item.InvoiceNumber, item.ExternalReference }).SingleOrDefaultAsync(cancellationToken);
        // A step after the issue (the document fetch, the delivery) that stopped does not unmake the invoice: it reads as
        // issued and not delivered, never as "could not be created".
        if (failure is not null && (invoice is null || !IsIssued(invoice.Status, invoice.ExternalReference)))
        {
            var code = failure.ErrorCode ?? invoice?.LastErrorCode;
            var retrying = failure.Kind == JobCompletionKind.Retry;
            // The code goes apart (ErrorCode) for the panel's reasons table; the message is never the bare code.
            var message = failure.ErrorSummary ?? "Fatura işlemi tamamlanamadı.";
            // A summary that already says so (E-Faturam's sign-in could not be opened) is not told twice.
            if (retrying && !message.Contains("yeniden denenecek", StringComparison.Ordinal)) message = $"{message} Otomatik olarak yeniden denenecek.";
            return new(retrying ? "IN_PROGRESS" : "FAILED", message, code);
        }
        if (invoice is null) return new("IN_PROGRESS", "Fatura işlemi sürüyor.");
        return Describe(invoice.Status, invoice.LastErrorCode, invoice.InvoiceNumber, invoice.ExternalReference);
    }

    // Scan 25 Nov 2026 C-6: a lost provider answer (UnknownResult) is not a failure, the invoice may exist at the provider,
    // so it reads SONUÇ BELİRSİZ and is followed like one still going; a Submitted invoice was sent, not yet accepted.
    internal const string UnknownResultStatus = "UNKNOWN_RESULT";
    // Issued at the provider, its marketplace delivery still going: the server follows it and the bell tells how it ended
    // (InvoiceProblemNoticePolicy), so the dialog does not claim it delivered.
    internal const string IssuedStatus = "ISSUED";
    // Issued at the provider, its marketplace delivery refused or stopped for review: "kesildi ama iletilemedi".
    internal const string DeliveryFailedStatus = "DELIVERY_FAILED";

    private static bool IsIssued(InvoiceStatus status, string? externalReference) =>
        status is InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.Completed
        || status == InvoiceStatus.ManualReview && !string.IsNullOrWhiteSpace(externalReference);

    internal static InlineInvoiceOutcome Describe(InvoiceStatus status, string? lastErrorCode, string? invoiceNumber, string? externalReference = null)
    {
        var number = string.IsNullOrWhiteSpace(invoiceNumber) ? "" : $" ({invoiceNumber})";
        return status switch
        {
            InvoiceStatus.Completed => new("COMPLETED", $"Fatura kesildi ve pazaryerine iletildi{number}."),
            InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending => new(IssuedStatus, $"Fatura kesildi{number}, pazaryerine iletiliyor; sonuç bildirimlerde görünecek."),
            InvoiceStatus.Submitted => new("IN_PROGRESS", $"Fatura E-Faturam'a gönderildi{number}; sonucu bekleniyor."),
            InvoiceStatus.UnknownResult => new(UnknownResultStatus, "Sonuç belirsiz: E-Faturam'ın cevabı alınamadı; fatura sağlayıcıda oluşmuş olabilir, kontrol edilmeden yeniden kesilmez.", lastErrorCode),
            InvoiceStatus.MarketplaceFailed => new(DeliveryFailedStatus, $"Fatura kesildi{number} ama pazaryerine iletilemedi; Faturalar sayfasından Tekrar Gönder ile iletebilirsiniz.", lastErrorCode),
            InvoiceStatus.ManualReview when !string.IsNullOrWhiteSpace(externalReference) =>
                new(DeliveryFailedStatus, $"Fatura kesildi{number} ama pazaryerine iletilmedi; Faturalar sayfasında inceleyin.", lastErrorCode),
            InvoiceStatus.Rejected or InvoiceStatus.ValidationFailed or InvoiceStatus.ManualReview =>
                new("FAILED", "Fatura oluşturulamadı; hiçbir fatura kesilmedi.", lastErrorCode),
            _ => new("IN_PROGRESS", "Fatura işlemi sürüyor; sonuç birazdan güncellenecek.")
        };
    }
}
