using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Worker;

internal sealed partial class Worker
{
    private async Task RunLeaseLaneAsync(string lane, int? maximumPriority, int? minimumPriority, LaneWakeSignal laneWake, CancellationToken stoppingToken, string? onlyJobType = null, bool reapExpiredLeases = false, string[]? includedJobTypes = null, string[]? excludedJobTypes = null, JobBulkhead? bulkhead = null,
        LaneSlotPool? pool = null, string? laneName = null, bool ownSlot = true, Action? leased = null)
    {
        await RunSlotAsync(laneWake, token => LeaseThroughPoolAsync(pool, laneName ?? lane, ownSlot, async () =>
        {
            // Queue phase 0: the lane and whether this slot is borrowed (legacy lanes never borrow) go on the attempt row.
            var job = await LeaseNextAsync(maximumPriority, minimumPriority, token, onlyJobType, reapExpiredLeases, includedJobTypes, excludedJobTypes, bulkhead,
                AttemptStart(laneName ?? LaneName(lane), pool is null ? false : !ownSlot));
            // Health is refreshed only after a successful lease database cycle.
            // A live process that cannot reach the database must not remain healthy.
            heartbeat.Touch();
            return job;
        }, async job =>
        {
            await ExecuteLeasedJobAsync(job, stoppingToken, lane);
        }, leased), exception => logger.LogError(exception, "Worker {Lane} lease loop failed", lane), stoppingToken);
    }

    // A slot leases only with room in the pool (flexible lane model; no pool: always), and gives the room back when it found
    // nothing, failed, or its job ended. It tells the pool what its poll found: a job (NoteWork), or nothing (NoteNoWork, with
    // the lane's epoch read before the poll, so a notification, a job's end or a hold's end during the poll is not undone by its
    // stale answer). Only the release of a job that ran wakes other lanes' slots. leased: called when the poll found a job
    // (the lane's borrowing slots are woken), after the pool knows it.
    internal static async Task<Func<Task>?> LeaseThroughPoolAsync(LaneSlotPool? pool, string lane, bool ownSlot, Func<Task<LeasedJob?>> lease, Func<LeasedJob, Task> run, Action? leased = null)
    {
        if (pool is not null && !pool.TryClaim(lane, ownSlot, polls: ownSlot)) return null;
        var epoch = pool?.Epoch(lane) ?? 0;
        LeasedJob? job;
        try
        {
            job = await lease();
        }
        catch
        {
            if (ownSlot) pool?.PollEnded(lane);
            pool?.Release(lane, ownSlot, ranJob: false);
            throw;
        }
        // While an own slot polls, the lane's borrowing slots wait for its answer (LaneSlotPool.TryClaim): it is noted before
        // the poll ends, so no borrowing slot reads the queue in between.
        if (job is null) pool?.NoteNoWork(lane, epoch);
        else pool?.NoteWork(lane);
        if (ownSlot) pool?.PollEnded(lane);
        if (job is null)
        {
            pool?.Release(lane, ownSlot, ranJob: false);
            return null;
        }
        // Only now, with the job noted and the poll ended: a borrowing slot woken earlier was refused and its wake lost.
        leased?.Invoke();
        return async () =>
        {
            try
            {
                await run(job);
            }
            finally
            {
                pool?.Release(lane, ownSlot, ranJob: true);
            }
        };
    }

    // The startup log names the lane model, so a switch (Worker__LaneModel) shows in the logs.
    private void LogLaneModel(LaneSlotPool? pool)
    {
        if (pool is null)
            logger.LogInformation("Lane model is legacy: each lane leases on its own slots only (Worker:LaneModel=flexible, the default, lets a busy lane borrow idle slots)");
        else
            logger.LogInformation("Lane model is flexible: {Total} slots in one pool, each lane keeps its own slots and borrows idle ones; lanes that never lend: {Protected}; borrow limits: {Limits}",
                pool.Total, string.Join(", ", pool.ProtectedLanes), pool.BorrowLimits.Count == 0 ? "none" : string.Join(", ", pool.BorrowLimits.Select(item => $"{item.Key}={item.Value}")));
    }

    // One lease slot of a lane: lease and run jobs until none is left, then wait for a wake of its lane (or the idle delay)
    // and poll again. lease returns how to run the job it leased, or null when the queue had nothing for the lane.
    // KUYRUK-6 (review A): PostgreSQL delivers identical notifications of one transaction once, so a scheduler pass that
    // queues the same job type for many connections wakes one slot per lane. A slot whose wait ended by a wake and that
    // then finds a job wakes the next idle slot, so the wake travels on until a slot finds nothing.
    internal static async Task RunSlotAsync(LaneWakeSignal laneWake, Func<CancellationToken, Task<Func<Task>?>> lease, Action<Exception> onFailure, CancellationToken stoppingToken,
        TimeSpan? firstDelay = null, Func<TimeSpan, bool, TimeSpan>? nextDelay = null, Func<Task, TimeSpan, CancellationToken, Task<bool>>? wait = null)
    {
        var first = firstDelay ?? JobIdleWait.First;
        nextDelay ??= JobIdleWait.Next;
        // The idle wait (tests run it on a simulated clock).
        wait ??= JobWakeSignal.WaitAsync;
        var idleDelay = first;
        var wokenLast = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            // Registered before the poll, so a wake that comes between the poll and the wait is not lost.
            var wake = laneWake.Register();
            var idle = false;
            try
            {
                var run = await lease(stoppingToken);
                if (run is not null)
                {
                    // A wake this slot got while it polled goes to the lane's next idle slot, and so does the wake that
                    // ended its last wait: more jobs of the same notification may be waiting.
                    laneWake.Leave(wake, forward: true);
                    if (wokenLast) laneWake.WakeOne();
                    wokenLast = false;
                    await run();
                    idleDelay = first;
                    continue;
                }
                idle = true;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                onFailure(exception);
                idleDelay = first;
            }
            if (!idle) laneWake.Leave(wake, forward: true);
            wokenLast = false;

            if (!stoppingToken.IsCancellationRequested)
            {
                // Polling stays as the fallback; a notification for a job this lane can lease, or the due-time wake when a
                // waiting job's time comes, ends the wait early.
                var woken = await wait(wake.Woken, idleDelay, stoppingToken);
                if (idle) laneWake.Leave(wake, forward: false);
                idleDelay = nextDelay(idleDelay, woken);
                wokenLast = woken;
            }
            else if (idle) laneWake.Leave(wake, forward: false);
        }
    }

    // How long the job waited to be leased (a free slot, its connection's lock group or a quota backoff). A long
    // wait is logged so a slow webhook ingest can be traced to what held its group.
    private void RecordQueueWait(LeasedJob job, string lane)
    {
        var wait = job.QueueWait ?? TimeSpan.Zero;
        MarketplaceHub.Infrastructure.Telemetry.MarketplaceHubTelemetry.JobQueueWait.Record(wait.TotalSeconds,
            new System.Diagnostics.TagList { { "job.type", job.JobType }, { "lane", LaneName(lane) } });
        if (wait >= LongQueueWait)
            logger.LogInformation("Job {JobId} ({JobType}) leased by {Lane} lane after waiting {WaitSeconds} s in the queue", job.Id, job.JobType, lane, Math.Round(wait.TotalSeconds, 1));
        else
            logger.LogInformation("Job {JobId} leased by {Lane} lane", job.Id, lane);
    }

    internal static string LaneName(string slot) => slot.Split('#', '+')[0];

    // A job that becomes runnable only because time passes (a retry's or deferred job's AvailableAt, the end of
    // its connection's quota backoff) changes no row at that moment, so no notification announces it. This loop
    // reads the next such moment and wakes the lanes then. It reads again after every notification (debounced)
    // and scheduler pass that enqueued jobs, and at least every JobIdleWait.Maximum, so the lanes' idle wait can
    // be long without a due job waiting for it.
    private async Task RunDueJobWakeAsync(CancellationToken stoppingToken)
    {
        // Flexible lanes: the jobs that became due since this moment are told to their lanes' pool before the wake.
        var dueSince = DateTimeOffset.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            var recheck = Task.WhenAny(wakeSignal.Current, dueRecheck.Current);
            DateTimeOffset? nextDue = null;
            var delay = JobIdleWait.Maximum;
            try
            {
                var now = DateTimeOffset.UtcNow;
                nextDue = await NextDueAsync(now, stoppingToken);
                delay = JobIdleWait.UntilDue(nextDue, now);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Next due job time could not be read; lanes keep polling");
            }

            try
            {
                if (await JobWakeSignal.WaitAsync(recheck, delay, stoppingToken))
                    await Task.Delay(DueRecheckDebounce, stoppingToken);
                // Pulsed whether the wait ended by time or by a notification: the moment read above has passed
                // either way, and the next read only looks at later ones.
                if (nextDue is { } due && due <= DateTimeOffset.UtcNow + JobIdleWait.MinimumDueWait)
                {
                    if (laneModel.Flexible) dueSince = await NoteDueWorkAsync(dueSince, stoppingToken);
                    wakeRouter.WakeAll();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }

    // Flexible lanes (23 Nov scan): a job that becomes due raises no notification, so its lane was never told it has work and
    // did not want its lent slot back: borrowers kept taking every freed slot and the job waited for the borrowed work to end.
    // The lanes that can lease a job due since the last look are told now. Returns the moment the next look starts from (the
    // same one when the read failed, so nothing due meanwhile is missed).
    private async Task<DateTimeOffset> NoteDueWorkAsync(DateTimeOffset since, CancellationToken stoppingToken)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var due = await BecameDueAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), since, now, stoppingToken);
            if (due.Count > 0 && dispatcher is not null) dispatcher.NoteDue(due);
            else if (due.Count > 0) wakeRouter.NoteDue(due);
            return now;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Jobs that became due could not be read; their lanes are only woken");
            return since;
        }
    }

    // The job types and priorities of the queued jobs that became leasable in (since, now]: their AvailableAt passed, or a
    // quota backoff of their connection ended (any lock group: a lane told of work it cannot lease finds nothing on its next
    // poll and stops wanting).
    internal static async Task<IReadOnlyCollection<(string JobType, int Priority)>> BecameDueAsync(AppDbContext db, DateTimeOffset since, DateTimeOffset now, CancellationToken cancellationToken)
    {
        since = since.ToUniversalTime();
        now = now.ToUniversalTime();
        var rows = await db.Database.SqlQuery<DueJobKind>($"""
            SELECT DISTINCT job."JobType", job."Priority"
            FROM integration.jobs job
            WHERE job."Status" IN ('PENDING', 'RETRY_SCHEDULED')
              AND job."AttemptCount" < job."MaxAttempts"
              AND job."AvailableAt" <= {now}
              AND (job."AvailableAt" > {since}
                OR EXISTS (
                    SELECT 1 FROM integration.connection_backoffs backoff
                    WHERE backoff."ConnectionId" = job."ConnectionId" AND backoff."Until" > {since} AND backoff."Until" <= {now}))
            """).ToListAsync(cancellationToken);
        return [.. rows.Select(row => (row.JobType, row.Priority))];
    }

    internal sealed class DueJobKind
    {
        public string JobType { get; set; } = "";
        public int Priority { get; set; }
    }

    // The earliest future moment a queued job becomes leasable: its AvailableAt, or the end of a quota backoff
    // that may hold jobs of that connection back.
    private async Task<DateTimeOffset?> NextDueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Database.SqlQuery<DateTimeOffset?>($"""
            SELECT LEAST(
                (SELECT min(job."AvailableAt") FROM integration.jobs job
                 WHERE job."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND job."AvailableAt" > {now}
                   AND job."AttemptCount" < job."MaxAttempts"),
                (SELECT min(backoff."Until") FROM integration.connection_backoffs backoff WHERE backoff."Until" > {now})) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    private async Task<LeasedJob?> LeaseNextAsync(int? maximumPriority, int? minimumPriority, CancellationToken cancellationToken, string? onlyJobType = null, bool reapExpiredLeases = false, string[]? includedJobTypes = null, string[]? excludedJobTypes = null, JobBulkhead? bulkhead = null,
        JobAttemptStart? attemptStart = null, JobConnectionCap? connectionCap = null, JobDeferral? deferral = null)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobLeaseService>();
        var reaped = reapExpiredLeases && !singleJobId.HasValue ? await jobs.ReapExpiredAsync(cancellationToken) : 0;
        if (reaped > 0) logger.LogWarning("Reaped {Count} expired job leases", reaped);
        var now = DateTimeOffset.UtcNow;
        var hold = singleJobId.HasValue ? null : QuotaHoldNow(now);
        var fairness = singleJobId.HasValue ? null : FairnessNow();
        var job = await jobs.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, maximumPriority, minimumPriority, cancellationToken, onlyJobType ?? singleJobType, singleJobId, includedJobTypes, excludedJobTypes, hold,
            fairness, singleJobId.HasValue ? null : bulkhead, attemptStart ?? AttemptStart(null, null), singleJobId.HasValue ? null : connectionCap, singleJobId.HasValue ? null : deferral,
            singleJobId.HasValue ? null : QuotaParkNow(now));
        if (job?.ConnectionId is { } connectionId) MarketplaceHub.Infrastructure.Jobs.ConnectionLeaseClock.Shared.Record(connectionId, now);
        // Queue phase 0: while it runs, its connection's other jobs of its lock group wait for it.
        if (job is not null) waitLedger.RunStarted(job.Id, job.ConnectionId, job.LockGroup, DateTimeOffset.UtcNow);
        return job;
    }

    // The fairness order the lease gets now (null when connection fairness is off): when each connection was last served.
    internal JobFairness? FairnessNow() => fairnessSettings.Enabled
        ? MarketplaceHub.Infrastructure.Jobs.ConnectionLeaseClock.Shared.Fairness(fairnessSettings.Aging)
        : null;

    // The startup log names the modes, so a rollback (Worker__Fairness__Enabled=false, Worker__Bulkhead__Enabled=false) shows.
    private void LogFairnessAndBulkheads()
    {
        if (fairnessSettings.Enabled)
            logger.LogInformation("Connection fairness is on: within a priority the connection with fewer running jobs, then the one served longest ago, goes first; a job runnable for {AgingMinutes} min goes ahead; user actions keep their order",
                fairnessSettings.Aging.TotalMinutes);
        else
            logger.LogInformation("Connection fairness is off: jobs are leased by priority, tenant load and age");
        if (bulkheads.Enabled)
            logger.LogInformation("Marketplace bulkheads are on: classes {Classes}; lane caps {LaneCaps}",
                string.Join(", ", bulkheads.ClassCaps.Select(item => $"{item.Key}={item.Value}")),
                bulkheads.LaneCaps.Count == 0 ? "none" : string.Join(", ", bulkheads.LaneCaps.Select(item => $"{item.Key}={item.Value}")));
        else
            logger.LogInformation("Marketplace bulkheads are off");
    }
}
