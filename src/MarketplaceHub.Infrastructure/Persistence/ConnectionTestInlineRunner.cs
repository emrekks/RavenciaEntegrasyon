using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-007 F1 (9 Dec 2026): "Bağlantıyı Test Et" in the panel. The API used to call the job processor itself, with no job row
// behind it: the test was missing from İşlem Takibi and ignored the queue's lease rules. The test is now a job like any
// other: it is added already leased to this request (IJobLeaseService.AddLeased), the processor runs, and the job is closed
// with the outcome. What the caller is answered stays the processor's own result.
//
// Why leased from the start and not queued and then leased (as InvoiceInlineRunner does): a queued, runnable job wakes the
// worker's lanes at once (the insert trigger notifies), and a worker that leases it first would run the test where the caller
// cannot see its result. A job that is born leased is never runnable for a worker; the one lease is this call's.
//
// The test only reads (the marketplace's identity and capability answers) and records its outcome on the connection and its
// capabilities, so running it twice is harmless; that is why a request whose server dies mid-test can leave the job to the
// reaper: the lease runs out (JobRetryPolicy.DefaultLeaseDuration) and the worker runs the test again (MaxAttempts 2).
//
// The request makes one try. The result goes back to the caller and the job records it:
// - a refused or failed test ends the job BLOCKED / DEAD with the test's code (a transient fault is DEAD, not retried: the
//   worker's own automatic retest of a failing connection, ScheduledJobProducer, is the retry);
// - a test that did not run, or was refused for quota or an open circuit (a deferral, among them a connection that already
//   runs a test: the processor's lock answers busy), is CANCELLED with its code; nothing runs it again.
// A worker runs the test a second time (read-only, from the queue) only when the request does not finish it: the server dies
// or shuts down mid-test, the request budget runs out, or the processor throws unexpectedly (the job goes back for one more
// try). Today's answer and the connection's state are unchanged; the quota backoff a refused test asks for is not recorded
// (the owner's click is not a background job to hold back), so a test is never refused by an earlier failure.
public sealed class ConnectionTestInlineRunner(AppDbContext db, IJobLeaseService leases, IMarketplaceJobProcessor marketplaceProcessor, IInvoicingJobProcessor invoicingProcessor, TimeProvider timeProvider) : IConnectionTestInlineRunner
{
    // One more than the try the request makes: only a lost lease (the server died mid-test) uses it.
    internal const int MaximumAttempts = 2;

    public async Task<JobExecutionResult> RunAsync(Guid tenantId, Guid connectionId, string jobType, bool marketplace, string correlationId, CancellationToken cancellationToken)
    {
        var leased = leases.AddLeased(new IntegrationJobRequest(tenantId, connectionId, jobType, "{}", $"user:connection-test:{connectionId:N}:{Guid.NewGuid():N}", correlationId, timeProvider.GetUtcNow())
        {
            Priority = JobPriorityPolicy.For(jobType, userInitiated: true),
            TriggerType = "user",
            MaxAttempts = MaximumAttempts
        }, JobRetryPolicy.DefaultLeaseDuration);
        await db.SaveChangesAsync(cancellationToken);
        // The completion reads the row again; the tracked copies of this save would hide what it writes.
        db.ChangeTracker.Clear();

        JobExecutionResult result;
        try
        {
            // No job id on purpose: the answer of a busy connection stays the one this call always gave.
            result = marketplace
                ? await marketplaceProcessor.ProcessAsync(leased.TenantId, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, cancellationToken)
                : await invoicingProcessor.ProcessAsync(leased.TenantId, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Server shutdown or the request budget's hard stop: the test did not finish, so it goes back to the queue for the
            // worker (İşlem Takibi shows it), like an invoice step; the caller is answered by the budget's own 503.
            await CompleteQuietlyAsync(leased, JobExecutionResult.Deferred("INLINE_BUDGET_EXHAUSTED", "İstek süre sınırında tamamlanamadı; test sıraya geri alındı ve kısa süre içinde yeniden çalışacak.", TimeSpan.FromSeconds(5)));
            throw;
        }
        catch (Exception)
        {
            await CompleteQuietlyAsync(leased, JobExecutionResult.Retry("INLINE_EXECUTION_FAILED", "Geçici bir hata oluştu; test otomatik olarak yeniden denenecek."));
            throw;
        }

        var recorded = result with { BackOffConnection = false };
        if (result is { Kind: JobCompletionKind.Retry, RefundAttempt: true })
        {
            // A deferral (the connection's lock was busy, quota or an open circuit refused the call): the test did not
            // complete, the caller has the answer, and nothing queues it again.
            await leases.CompleteAsync(leased.Id, leased.LeaseToken, recorded, CancellationToken.None);
            await CancelQueuedAsync(leased.Id, result);
        }
        else
            await leases.CompleteAsync(leased.Id, leased.LeaseToken,
                result.Kind == JobCompletionKind.Retry ? JobExecutionResult.Dead(result.ErrorCode ?? "CONNECTION_TEST_FAILED", result.ErrorSummary, result.RemoteRequestId) : recorded,
                CancellationToken.None);
        return result;
    }

    private async Task CompleteQuietlyAsync(LeasedJob leased, JobExecutionResult result)
    {
        try { await leases.CompleteAsync(leased.Id, leased.LeaseToken, result, CancellationToken.None); }
        catch (Exception) { /* the lease runs out and the worker takes the test then */ }
    }

    // Closes a job whose test did not run, with the answer the caller got; one the worker took meanwhile is left alone.
    private async Task CancelQueuedAsync(Guid jobId, JobExecutionResult answer)
    {
        try
        {
            db.ChangeTracker.Clear();
            var job = await db.IntegrationJobs.SingleOrDefaultAsync(x => x.Id == jobId, CancellationToken.None);
            if (job is null || job.Status is not (JobStatus.Pending or JobStatus.RetryScheduled)) return;
            JobStateMachine.Cancel(db, job, timeProvider.GetUtcNow(), answer.ErrorCode, answer.ErrorSummary, JobEvent.Publish);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException) { /* the worker leased it first: its run is the test */ }
    }
}
