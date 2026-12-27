using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-007 (9 Dec 2026): the one way the API runs a job inside a request that has asked for it (the panel's connection test, the
// instant order refresh): the job is added already leased to the request (IJobLeaseService.AddLeased), the work runs, and the
// job is closed with the outcome. The caller is answered with the work's own result; only a text that promises another try, true
// of a queued job, says instead that nothing repeats this one (InlineAdapterMessages).
//
// Why leased from the start and not queued and then leased (as InvoiceInlineRunner does): a queued, runnable job wakes the
// worker's lanes at once (the insert trigger notifies), and a worker that leases it first would run the work where the caller
// cannot see its result. A job that is born leased is never runnable for a worker; the one lease is this call's. If the server
// dies, the lease runs out (JobRetryPolicy.DefaultLeaseDuration) and the reaper hands the job back to the worker.
//
// The request makes one try. The result goes back to the caller and the job records it:
// - a refused or failed run ends the job BLOCKED / DEAD with the work's code (a transient fault is DEAD, not retried);
// - a run that did not start, or was refused for quota or an open circuit (a deferral, among them a connection whose lock is
//   busy), is CANCELLED with its code; nothing runs it again.
// A worker runs the job a second time (from the queue) only when the request does not finish it: the server dies or shuts down
// mid-run, the request budget runs out, or the work throws unexpectedly (the job goes back for one more try, MaximumAttempts 2).
// The quota backoff a refused run asks for is not recorded (the owner's click is not a background job to hold back, and the
// run never recorded one before it was a job), so a click is never refused by an earlier failure.
internal sealed class InlineJobRunner(AppDbContext db, IJobLeaseService leases, TimeProvider timeProvider)
{
    // One more than the try the request makes: only a lost lease (the server died mid-run) uses it.
    internal const int MaximumAttempts = 2;

    // A step of a request (here and in InvoiceInlineRunner) that failed unexpectedly. The summary says what happened only: its readers (the
    // dialog, the job's line with the time of the next try, the bell of a job that stopped) say what follows.
    internal const string FaultCode = "INLINE_EXECUTION_FAILED";
    internal const string FaultSummary = "Geçici bir sunucu hatası oluştu.";

    public async Task<JobExecutionResult> RunAsync(IntegrationJobRequest request, Func<LeasedJob, Task<JobExecutionResult>> run, CancellationToken cancellationToken, InlineRunSecrets.RunSecrets? secrets = null)
    {
        // A closed tenant starts nothing: no job is written for it.
        if (await TenantGate.IsClosedAsync(db, request.TenantId, cancellationToken)) return JobExecutionResult.Blocked(TenantGate.ClosedCode, TenantGate.ClosedSummary);
        var leased = leases.AddLeased(request with { TriggerType = "user", MaxAttempts = MaximumAttempts }, JobRetryPolicy.DefaultLeaseDuration);
        await db.SaveChangesAsync(cancellationToken);
        // The completion reads the row again; the tracked copies of this save would hide what it writes.
        db.ChangeTracker.Clear();

        JobExecutionResult result;
        try
        {
            result = await run(leased);
        }
        catch (OperationCanceledException)
        {
            // Server shutdown or the request budget's hard stop: the work did not finish, so it goes back to the queue for the
            // worker (İşlem Takibi shows it), like an invoice step; the caller is answered by the budget's own 503.
            await CompleteQuietlyAsync(leased, JobExecutionResult.Deferred("INLINE_BUDGET_EXHAUSTED", "İstek süre sınırında tamamlanamadı; işlem sıraya geri alındı ve kısa süre içinde yeniden çalışacak.", TimeSpan.FromSeconds(5)));
            throw;
        }
        catch (TenantClosedException)
        {
            // Closed while the step ran: the job waits for the reopening, without what the stopped step left unsaved.
            db.ChangeTracker.Clear();
            await CompleteQuietlyAsync(leased, JobExecutionResult.Deferred(TenantGate.ClosedCode, TenantGate.ClosedSummary, TimeSpan.FromMinutes(1)));
            throw;
        }
        catch (Exception)
        {
            await CompleteQuietlyAsync(leased, JobExecutionResult.Retry(FaultCode, FaultSummary));
            throw;
        }

        if (result.Kind != JobCompletionKind.Succeeded && result.ErrorSummary is { } summary)
            result = result with { ErrorSummary = InlineAdapterMessages.Translate(summary, result.RetryAfter) };

        // What goes into the queue is the result with the run's secret values masked (a marketplace's refusal can quote what it was
        // sent); the caller is answered with the result as it came.
        var queued = result with { BackOffConnection = false, ErrorSummary = secrets is null ? result.ErrorSummary : InlineRunSecrets.Masked(result.ErrorSummary, secrets) };
        if (result is { Kind: JobCompletionKind.Retry, RefundAttempt: true })
        {
            // A deferral: the work did not complete, the caller has the answer, and nothing queues it again.
            await leases.CompleteAsync(leased.Id, leased.LeaseToken, queued, CancellationToken.None);
            await CancelQueuedAsync(leased.TenantId, leased.Id, queued);
        }
        else
            await leases.CompleteAsync(leased.Id, leased.LeaseToken,
                result.Kind == JobCompletionKind.Retry ? JobExecutionResult.Dead(queued.ErrorCode ?? "INLINE_RUN_FAILED", queued.ErrorSummary, queued.RemoteRequestId) : queued,
                CancellationToken.None);
        return result;
    }

    private async Task CompleteQuietlyAsync(LeasedJob leased, JobExecutionResult result)
    {
        try { await leases.CompleteAsync(leased.Id, leased.LeaseToken, result, CancellationToken.None); }
        catch (Exception) { /* the lease runs out and the worker takes the job then */ }
    }

    // Closes a job whose work did not run, with the answer the caller got; one the worker took meanwhile is left alone.
    private async Task CancelQueuedAsync(Guid tenantId, Guid jobId, JobExecutionResult answer)
    {
        try
        {
            db.ChangeTracker.Clear();
            var job = await JobStateMachine.JobOf(db, tenantId, jobId).SingleOrDefaultAsync(CancellationToken.None);
            if (job is null || job.Status is not (JobStatus.Pending or JobStatus.RetryScheduled)) return;
            JobStateMachine.Cancel(db, job, timeProvider.GetUtcNow(), answer.ErrorCode, answer.ErrorSummary, JobEvent.Publish);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException) { /* the worker leased it first: its run is the work */ }
    }
}
