using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Worker.WorkerJobDispatch;

namespace MarketplaceHub.Worker;

// Class split W5: the run of a leased job, taken out of the Worker: the quota hand-back before the run (through LaneRuntime, which
// keeps the parks), the run with its log scope, timeout, lease heartbeat and shutdown rules (a write finishes, anything else goes
// back to the queue; a long write is handed over), the outcome written with retries while the lease is held, the learned quota
// buckets and the bucket owners written beside the slot. A singleton in DI (WorkerRegistration) over the root services and the one
// lane runtime, so the hand-over delay and the bucket owner gate are one per process, as they were one per Worker. The lanes and
// the single-job mode call ExecuteLeasedJobAsync; it never calls back into them or into the Worker.
internal sealed class LeasedJobRunner(IServiceScopeFactory scopeFactory, ILogger<Worker> logger, IConfiguration configuration, WorkerHeartbeat heartbeat, LaneRuntime lanes)
{
    private readonly WorkerHeartbeat heartbeat = heartbeat;

    // The wait before the hand-over (a test steps it instead of the clock).
    internal Func<TimeSpan, CancellationToken, Task> ShutdownHandoverDelay { get; set; } = (delay, token) => Task.Delay(delay, token);

    // Queue phase 0: which connection used which quota bucket (the quota card's tenant scope), written only for a pair not
    // written in the last few hours. The write runs beside the slot, never in it: the slot is released at once whatever the
    // database does (review of 27 Nov 2026). One write at a time; a pair whose write is skipped (another is running, or the
    // worker is stopping) stays due and goes with a later job. A failure is logged once and never touches the job.
    private readonly SemaphoreSlim bucketOwnerWrites = new(1, 1);

    // Waits between completion attempts: about one and a half minutes in all, inside the two-minute lease
    // the heartbeat keeps renewing.
    internal static readonly TimeSpan[] CompletionRetryDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15)];

    // lane: the lane that leased the job (its queue wait is recorded once the job really runs, never for a park).
    internal async Task ExecuteLeasedJobAsync(LeasedJob job, CancellationToken stoppingToken, string? lane = null)
    {
        // Every line logged while the job runs (processor, adapters, lease service) carries its context.
        using var logScope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["JobId"] = job.Id,
            ["JobType"] = job.JobType,
            ["TenantId"] = job.TenantId,
            ["ConnectionId"] = job.ConnectionId,
            ["CorrelationId"] = job.CorrelationId
        });
        // Queue phase 3: a job whose quota would keep it waiting in this slot goes back to the queue before anything of its run
        // happens (no lock, no request, no write), parked until its token is expected.
        if (!lanes.SingleJob && !stoppingToken.IsCancellationRequested
            && MarketplaceHub.Infrastructure.Jobs.QuotaParkDecision.For(lanes.QuotaAwareWork, lanes.QuotaLinesForPark,
                lanes.QuotaPressureForPark, job, DateTimeOffset.UtcNow, lanes.ParksOf(job.Id)) is { } park
            && await lanes.ParkForQuotaAsync(job, park))
            return;
        if (lane is not null) lanes.RecordQueueWait(job, lane);
        using var activity = MarketplaceHub.Infrastructure.Telemetry.MarketplaceHubTelemetry.Source.StartActivity($"job {job.JobType}");
        activity?.SetTag("job.id", job.Id).SetTag("job.type", job.JobType).SetTag("connection.id", job.ConnectionId).SetTag("correlation.id", job.CorrelationId);
        var executionStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        // A job that writes to a marketplace or the invoice provider is not cancelled by a shutdown that begins
        // while it runs: cancelled mid-request, the write may still happen while the job can only record an
        // unknown outcome. It finishes (its heartbeat keeps the lease) and records its real outcome while the
        // lane loop, and so the host's shutdown timeout, waits for it. Its timeout and a lost lease still cancel
        // it; a job leased just as shutdown began is still cancelled before it starts and released.
        var finishesOnShutdown = FinishOnShutdown(job.JobType) && !stoppingToken.IsCancellationRequested;
        var shutdown = finishesOnShutdown ? CancellationToken.None : stoppingToken;
        using var shutdownNotice = finishesOnShutdown
            ? stoppingToken.Register(() => logger.LogInformation("Job {JobId} ({JobType}) writes externally; shutdown waits for it to finish", job.Id, job.JobType))
            : default;
        // KUYRUK-1: what the shutdown may still stop in such a job is a marketplace request that has not got its quota token
        // (never sent); that request ends as a local quota wait, and the job is handed back to the queue below.
        using var shutdownSignal = finishesOnShutdown ? MarketplaceHub.Infrastructure.Jobs.JobShutdownSignal.Enter(stoppingToken) : null;
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        // How long the job type may run (and the setting that changes it) is kept in the job type registry.
        execution.CancelAfter(MarketplaceHub.Infrastructure.Jobs.JobTypeRegistry.TimeoutFor(job.JobType, configuration));
        using var heartbeatStop = StopLeaseHeartbeatOnExecutionTimeout(job.JobType)
            ? CancellationTokenSource.CreateLinkedTokenSource(shutdown, execution.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var heartbeat = MaintainLeaseAsync(job, execution, heartbeatStop.Token);
        JobExecutionResult? result = null;
        // The tenant was closed while the job ran (TenantGate): nothing was sent since, and the job waits in the queue unspent.
        var tenantClosed = false;
        // Queue phase 4: a write still running near the shutdown deadline is handed over (ShutdownHandover), never cancelled.
        using var runEnded = new CancellationTokenSource();
        var handover = finishesOnShutdown && lanes.Resilience.ShutdownHandover && MarketplaceHub.Infrastructure.Jobs.ShutdownHandover.Applies(job.JobType)
            ? HandOverOnShutdownAsync(job, heartbeatStop, heartbeat, stoppingToken, runEnded.Token)
            : Task.CompletedTask;

        // The quota buckets this run takes tokens from, learned for quota-aware leasing (QuotaPressure).
        // Queue phase 0: the scope also names the job (an order it stores records it) and adds up its token waits.
        using var quotaScope = MarketplaceHub.Infrastructure.Jobs.JobQuotaScope.Enter(job.Id, lanes.QuotaAwareWork.Enabled && lanes.QuotaAwareWork.IsBackground(job.JobType, job.Priority, job.TriggerType));
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            // ARC-011 F2: the job's scope serves the job's tenant (the tenant filter, when Database:TenantFilter:Enforce is on).
            scope.ServiceProvider.GetService<TenantQueryScope>()?.Use(job.TenantId);
            result = await DispatchAsync(scope.ServiceProvider, job, execution.Token);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (OperationCanceledException exception)
        {
            logger.LogWarning(exception, "Job {JobId} execution timed out or was cancelled outside shutdown", job.Id);
            result = JobExecutionResult.Retry(
                "JOB_EXECUTION_CANCELLED",
                "İşlem geçici olarak iptal edildi ve yeniden denenecek.",
                RetryDelayAfterOrderReadTimeout(job.JobType));
        }
        catch (TenantClosedException) { tenantClosed = true; }
        catch (Exception exception)
        {
            logger.LogError(exception, "Job {JobId} execution failed", job.Id);
            result = ExceptionResult(exception);
        }
        runEnded.Cancel();
        await handover;
        LearnQuotaBuckets(job, quotaScope.Keys);
        var run = RunFacts(quotaScope);

        try
        {
            // The heartbeat keeps running until the outcome is written: a completion that has to be retried
            // must not let the lease expire, or the reaper would run a finished job (and its marketplace
            // write) again. A heartbeat that already ended with false lost the lease.
            var leaseHeld = !heartbeat.IsCompleted || await heartbeat;
            var outcome = OutcomeTag(leaseHeld, result);
            var jobTags = new System.Diagnostics.TagList { { "job.type", job.JobType }, { "outcome", outcome } };
            MarketplaceHub.Infrastructure.Telemetry.MarketplaceHubTelemetry.JobsCompleted.Add(1, jobTags);
            MarketplaceHub.Infrastructure.Telemetry.MarketplaceHubTelemetry.JobDuration.Record(System.Diagnostics.Stopwatch.GetElapsedTime(executionStarted).TotalSeconds, jobTags);
            activity?.SetTag("job.outcome", outcome).SetTag("job.error_code", result?.ErrorCode);
            // Cancellation during shutdown can also surface as a transient Retry (e.g. a cancelled HTTP/DB call).
            // A job that finished despite the shutdown was not cancelled by it and records its real outcome, unless the
            // shutdown stopped one of its requests before the quota token and it ended to be retried (KUYRUK-1).
            var quotaWaitsStopped = shutdownSignal?.QuotaWaitsStopped ?? 0;
            if (quotaWaitsStopped > 0)
                logger.LogInformation("Job {JobId} ({JobType}): shutdown stopped {Count} marketplace request(s) still waiting for quota; they were not sent", job.Id, job.JobType, quotaWaitsStopped);
            if (ReleasesOnShutdown(leaseHeld, shutdown.IsCancellationRequested, quotaWaitsStopped > 0, result))
            {
                await ReleaseAsync(job, "on shutdown");
                return;
            }
            if (leaseHeld && tenantClosed)
            {
                await ReleaseAsync(job, "because its tenant is closed");
                return;
            }
            if (!leaseHeld || result is null)
            {
                logger.LogWarning("Job {JobId} stopped without completion because its lease could not be confirmed", job.Id);
                return;
            }

            // A job that finished just as shutdown began still records its real outcome.
            var completed = await CompleteWithRetryAsync(
                token => lanes.LeaseWriteAsync(job.TenantId, jobs => jobs.CompleteAsync(job.Id, job.LeaseToken, result, token, run)),
                () => heartbeat.IsCompleted && !heartbeat.Result,
                (exception, attempt) => logger.LogWarning(exception, "Job {JobId} completion attempt {Attempt} failed; retrying while the lease is held", job.Id, attempt),
                delay => Task.Delay(delay, CancellationToken.None));
            if (completed is null)
                logger.LogError("Job {JobId} completion could not be written; lease expiry will recover it", job.Id);
            else if (!completed.Value)
                logger.LogError("Job {JobId} completion was fenced because the lease owner or expiry no longer matched", job.Id);
            else
            {
                logger.LogInformation("Job {JobId} ({JobType}) completed with {CompletionKind}; error {ErrorCode}", job.Id, job.JobType, result.Kind, result.ErrorCode ?? "none");
                lanes.WaitLedger.BackoffRecorded(job, result, DateTimeOffset.UtcNow);
            }
        }
        finally
        {
            heartbeatStop.Cancel();
            await heartbeat;
            lanes.WaitLedger.RunEnded(job.Id, DateTimeOffset.UtcNow);
            RecordBucketOwnersInBackground(job, quotaScope.Keys, stoppingToken);
        }
    }

    // Queue phase 0: the run's rate-limit token waits for its attempt row.
    internal static JobAttemptRun RunFacts(MarketplaceHub.Infrastructure.Jobs.JobQuotaScope.Scope scope) =>
        new(MarketplaceHub.Infrastructure.Jobs.JobWaitLedger.Milliseconds(scope.TokenWait), scope.TokenWaits);

    private void RecordBucketOwnersInBackground(LeasedJob job, IReadOnlyCollection<string> keys, CancellationToken stoppingToken)
    {
        if (job.ConnectionId is not { } connectionId || keys.Count == 0) return;
        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<string> due;
        try { due = MarketplaceHub.Infrastructure.Jobs.QuotaBucketOwners.Due(connectionId, keys, now); }
        catch (Exception exception) { lanes.RecordingFailed("quota-bucket-owners", exception); return; }
        if (due.Count == 0) return;
        StartInBackground(bucketOwnerWrites, async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await MarketplaceHub.Infrastructure.Jobs.QuotaBucketOwners.RecordAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), connectionId, due, now, token);
        }, exception => lanes.RecordingFailed("quota-bucket-owners", exception), stoppingToken);
    }

    // Starts the write without waiting for it, at most one at a time (gate), never while the worker stops, within 5 s.
    // True when it started; false when it was skipped.
    internal static bool StartInBackground(SemaphoreSlim gate, Func<CancellationToken, Task> write, Action<Exception> failed, CancellationToken stoppingToken)
    {
        if (stoppingToken.IsCancellationRequested || !gate.Wait(0)) return false;
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await write(timeout.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception) { failed(exception); }
            finally { gate.Release(); }
        }, CancellationToken.None);
        return true;
    }

    // A job that writes to a marketplace or the invoice provider (shutdown-protected) is never held for its quota: its path
    // and timing stay exactly as they were. Every other job of a connection teaches the buckets it used.
    internal void LearnQuotaBuckets(LeasedJob job, IReadOnlyCollection<string> keys)
    {
        // Quota-aware work (queue phase 3) reads the same learned buckets for its release.
        if (!(lanes.QuotaAwareLeasing.Enabled || lanes.QuotaAwareWork.Enabled) || job.ConnectionId is not { } connectionId || FinishOnShutdown(job.JobType)) return;
        MarketplaceHub.Infrastructure.Jobs.QuotaPressure.Shared.Learn(connectionId, job.JobType, keys);
    }

    // Whether a run that ended during shutdown goes back to the queue (ReleaseAsync: no attempt spent) instead of
    // recording its outcome. A job the shutdown cancelled goes back when it has no outcome or one to be retried. A write job
    // (not cancelled by the shutdown) goes back only when the shutdown stopped one of its requests before the quota token
    // (KUYRUK-1: nothing of that request was sent) and the job ended to be retried; any other outcome it reached is recorded.
    internal static bool ReleasesOnShutdown(bool leaseHeld, bool cancelledByShutdown, bool quotaWaitStoppedByShutdown, JobExecutionResult? result) =>
        leaseHeld
        && (cancelledByShutdown && (result is null || result.Kind == JobCompletionKind.Retry)
            || quotaWaitStoppedByShutdown && result is { Kind: JobCompletionKind.Retry });

    // Distinct metric outcomes: a deferral (lock busy, conflict) and a finished slice are not failed retries.
    internal static string OutcomeTag(bool leaseHeld, JobExecutionResult? result) =>
        !leaseHeld ? "lease-lost"
        : result is null ? "no-result"
        : result.Continues ? "continued"
        : result.Kind == JobCompletionKind.Retry && result.RefundAttempt ? "deferred"
        : result.Kind switch
        {
            JobCompletionKind.Succeeded => "succeeded",
            JobCompletionKind.Retry => "retry",
            JobCompletionKind.Blocked => "blocked",
            JobCompletionKind.ManualReview => "manual-review",
            _ => "dead"
        };

    // Writes the outcome, retrying a failed write (a database blip, a timeout) with backoff while the lease is
    // still held. True: written; false: fenced (the lease belongs to someone else or expired); null: gave up.
    internal static async Task<bool?> CompleteWithRetryAsync(Func<CancellationToken, Task<bool>> complete, Func<bool> leaseLost, Action<Exception, int> onFailure, Func<TimeSpan, Task> wait)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                return await complete(timeout.Token);
            }
            catch (Exception exception)
            {
                onFailure(exception, attempt);
                if (attempt > CompletionRetryDelays.Length || leaseLost()) return null;
                await wait(CompletionRetryDelays[attempt - 1]);
                if (leaseLost()) return null;
            }
        }
    }

    // Shutdown cancels the running job; hand it straight back to the queue instead of waiting
    // for lease expiry, so a deploy neither delays it by minutes nor burns one of its attempts.
    // A job whose tenant was closed goes back the same way.
    private async Task ReleaseAsync(LeasedJob job, string why)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (await lanes.LeaseWriteAsync(job.TenantId, jobs => jobs.ReleaseAsync(job.TenantId, job.Id, job.LeaseToken, timeout.Token)))
                logger.LogInformation("Job {JobId} ({JobType}) released back to the queue {Why}", job.Id, job.JobType, why);
            else
                logger.LogWarning("Job {JobId} could not be released {Why}; lease expiry will recover it", job.Id, why);
        }
        catch (Exception exception) when (LaneRuntime.LeaseWriteFault(exception))
        {
            logger.LogWarning(exception, "Job {JobId} release {Why} failed; lease expiry will recover it", job.Id, why);
        }
    }

    // Queue phase 4 (ShutdownHandover): once the shutdown began, waits ShutdownHandoverAfter; a write still running then stops
    // its heartbeat and is marked for hand-over under its lease token (its lease cut to ShutdownHandover.LeaseAfterMark). The
    // run itself goes on and may still complete normally; ends at once when the run ends first.
    internal async Task HandOverOnShutdownAsync(LeasedJob job, CancellationTokenSource heartbeatStop, Task<bool> heartbeat, CancellationToken stoppingToken, CancellationToken runEnded)
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (stoppingToken.Register(() => stopped.TrySetResult()))
        using (runEnded.Register(() => stopped.TrySetCanceled(runEnded)))
        {
            try { await stopped.Task; }
            catch (OperationCanceledException) { return; }
        }
        try { await ShutdownHandoverDelay(lanes.Resilience.ShutdownHandoverAfter, runEnded); }
        catch (OperationCanceledException) { return; }
        if (runEnded.IsCancellationRequested) return;
        // The heartbeat would lengthen the lease again; a renewal in flight ends before the mark is written.
        heartbeatStop.Cancel();
        if (!await heartbeat) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (await lanes.LeaseWriteAsync(job.TenantId, jobs => jobs.MarkShutdownHandoverAsync(job.TenantId, job.Id, job.LeaseToken, MarketplaceHub.Infrastructure.Jobs.ShutdownHandover.LeaseAfterMark, timeout.Token)))
                logger.LogWarning("Job {JobId} ({JobType}) still writes {After} s into the shutdown; handed over: it completes normally if it finishes in time, otherwise the next worker re-queues it without spending an attempt and reads back what it sent",
                    job.Id, job.JobType, lanes.Resilience.ShutdownHandoverAfter.TotalSeconds);
            else
                logger.LogWarning("Job {JobId} ({JobType}) could not be marked for hand-over (its lease is no longer this run's); lease expiry recovers it as before", job.Id, job.JobType);
        }
        catch (Exception exception) when (LaneRuntime.LeaseWriteFault(exception))
        {
            logger.LogWarning(exception, "Job {JobId} hand-over mark failed; lease expiry recovers it as before", job.Id);
        }
    }

    internal static bool IsOrderReadSyncJob(string jobType) => MarketplaceHub.Infrastructure.Jobs.JobTypeRegistry.IsOrderReadSync(jobType);

    internal static bool IsProductCatalogSyncJob(string jobType) => MarketplaceHub.Infrastructure.Jobs.JobTypeRegistry.IsProductCatalogSync(jobType);

    internal static TimeSpan? RetryDelayAfterOrderReadTimeout(string jobType) =>
        MarketplaceHub.Infrastructure.Jobs.JobTypeRegistry.For(jobType).RetryAfterTimeout;

    internal static bool IsOrderInvoiceReconciliationJob(string jobType) => MarketplaceHub.Infrastructure.Jobs.JobTypeRegistry.IsOrderInvoiceReconciliation(jobType);

    internal static bool StopLeaseHeartbeatOnExecutionTimeout(string jobType) => MarketplaceHub.Infrastructure.Jobs.JobTypeRegistry.For(jobType).StopHeartbeatOnTimeout;

    internal static bool FinishOnShutdown(string jobType) => MarketplaceHub.Infrastructure.Jobs.JobTypeRegistry.IsShutdownProtected(jobType);

    private async Task<bool> MaintainLeaseAsync(LeasedJob job, CancellationTokenSource execution, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(JobRetryPolicy.HeartbeatInterval(JobRetryPolicy.DefaultLeaseDuration));
        var lastRenewal = DateTimeOffset.UtcNow;
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                bool renewed;
                try
                {
                    renewed = await lanes.LeaseWriteAsync(job.TenantId, jobs => jobs.HeartbeatAsync(job.TenantId, job.Id, job.LeaseToken, JobRetryPolicy.DefaultLeaseDuration, cancellationToken));
                }
                catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    && JobRetryPolicy.KeepRunningAfterHeartbeatFailure(DateTimeOffset.UtcNow - lastRenewal, JobRetryPolicy.DefaultLeaseDuration))
                {
                    logger.LogWarning(exception, "Job {JobId} heartbeat failed; the lease is still valid, retrying at the next tick", job.Id);
                    continue;
                }
                if (renewed)
                {
                    lastRenewal = DateTimeOffset.UtcNow;
                    heartbeat.Touch();
                    continue;
                }

                logger.LogError("Job {JobId} lost its lease; cancelling local execution", job.Id);
                execution.Cancel();
                return false;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Job {JobId} heartbeat failed; cancelling local execution", job.Id);
            execution.Cancel();
            return false;
        }

        return true;
    }
}
