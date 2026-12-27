using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Worker;

// Class split W6: the two wakes of the lanes, taken out of the Worker: the notification listener (a job queued or ended wakes the
// lanes that can lease it) and the due-time wake (a job that becomes runnable only because time passes). They wake the lanes the
// lane runtime set up (LaneRuntime: the wake router, the flexible pool, the dispatcher) and read again when the scheduler leader
// enqueued jobs (SchedulerLeaderLoops.DueRecheck). A singleton in DI (WorkerRegistration), one per process as it was one per Worker.
internal sealed class LaneWakeLoops(IServiceScopeFactory scopeFactory, ILogger<Worker> logger, LaneRuntime lanes, SchedulerLeaderLoops leaderLoops)
{
    // Pulsed on every job notification: the due-time wake reads the next due moment again.
    private readonly JobWakeSignal wakeSignal = new();

    // The scheduler leader's signal that a pass enqueued jobs (SchedulerLeaderLoops owns it): the due-time wake reads again.
    private readonly JobWakeSignal dueRecheck = leaderLoops.DueRecheck;

    private static readonly TimeSpan DueRecheckDebounce = TimeSpan.FromSeconds(1);

    // Holds one dedicated connection that LISTENs for runnable jobs and wakes the idle lanes.
    // Any failure only costs latency: the lanes keep polling while the listener reconnects.
    internal async Task RunJobNotificationListenerAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                string connectionString;
                await using (var scope = scopeFactory.CreateAsyncScope())
                    connectionString = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetConnectionString()
                        ?? throw new InvalidOperationException("The database connection string is not configured.");
                var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, KeepAlive = 30 };
                await using var connection = new NpgsqlConnection(builder.ConnectionString);
                await connection.OpenAsync(stoppingToken);
                // KUYRUK-6: the payload names the job, so only the lanes that can lease it wake (one slot each).
                connection.Notification += (_, notification) =>
                {
                    wakeSignal.Pulse();
                    if (lanes.Dispatcher is { } running) running.Route(notification.Payload);
                    else lanes.WakeRouter.Route(notification.Payload);
                };
                await using (var listen = new NpgsqlCommand($"LISTEN {IntegrationJobNotifications.Channel}", connection))
                    await listen.ExecuteNonQueryAsync(stoppingToken);
                logger.LogInformation("Listening for runnable job notifications on {Channel}", IntegrationJobNotifications.Channel);
                // Jobs queued while the listener was down are picked up right away.
                wakeSignal.Pulse();
                lanes.WakeRouter.WakeAll();
                lanes.Dispatcher?.CensusSoon();
                while (!stoppingToken.IsCancellationRequested)
                    await connection.WaitAsync(TimeSpan.FromSeconds(30), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Job notification listener failed; lanes keep polling while it reconnects");
                try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
                catch (OperationCanceledException) { }
            }
        }
    }

    // A job that becomes runnable only because time passes (a retry's or deferred job's AvailableAt, the end of
    // its connection's quota backoff) changes no row at that moment, so no notification announces it. This loop
    // reads the next such moment and wakes the lanes then. It reads again after every notification (debounced)
    // and scheduler pass that enqueued jobs, and at least every JobIdleWait.Maximum, so the lanes' idle wait can
    // be long without a due job waiting for it.
    internal async Task RunDueJobWakeAsync(CancellationToken stoppingToken)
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
                    if (lanes.FlexibleLanes) dueSince = await NoteDueWorkAsync(dueSince, stoppingToken);
                    lanes.WakeRouter.WakeAll();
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
            if (due.Count > 0 && lanes.Dispatcher is { } running) running.NoteDue(due);
            else if (due.Count > 0) lanes.WakeRouter.NoteDue(due);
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
              AND NOT EXISTS (SELECT 1 FROM iam.tenants closed_tenant WHERE closed_tenant."Id" = job."TenantId" AND closed_tenant."Status" = {TenantGate.ClosedStatus})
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
}
