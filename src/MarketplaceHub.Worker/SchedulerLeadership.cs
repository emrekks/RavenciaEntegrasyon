using System.Diagnostics;
using System.Diagnostics.Metrics;
using MarketplaceHub.Infrastructure.Telemetry;
using Npgsql;

namespace MarketplaceHub.Worker;

// Big job 4, F1. Which worker runs the scheduler and the upkeep loops (the "scheduler loops" of Worker.AddSchedulerLoops)
// when more than one worker runs on the same database: the one that holds this PostgreSQL session advisory lock. The others
// only lease and run jobs, and keep trying for the lock. With one worker the lock is always free, so that worker is always the
// leader and does what it did before.
//   - The lock sits on a connection of its own (not from the pool: Pooling=false), so the connection is never handed to other
//     work and closing it, or the process or the connection dying, drops the lock at once on the server.
//   - The leader checks the lock every Worker:Leadership:CheckSeconds (a ping that also reads pg_locks). A failed check, a lock
//     that is gone or a loop that failed ends the leadership: the loops are cancelled, the connection is dropped and the worker
//     tries for the lock again (it may well win it again). Nothing here can stop scheduling for good: every failure path ends in
//     "not leader, try again in Worker:Leadership:RetrySeconds".
//   - The lock narrows double scheduling, it does not make it impossible (the old leader notices its loss at its next check;
//     for that time two workers may schedule). The job dedup keys (IX_jobs_TenantId_JobType_JobDedupKey) stay the backstop.
internal sealed class SchedulerLeadership(string connectionString, SchedulerLeadershipSettings settings, ILogger logger) : IAsyncDisposable
{
    // pg_try_advisory_lock key: "RVSCHEDU" as ASCII (the realtime outbox lease uses "RVAVENCI", the Drive copy "OFFSITE1").
    internal const long LockKey = 0x5256534348454455L;

    private const string TryLockSql = "SELECT pg_try_advisory_lock(@key)";
    private const string UnlockSql = "SELECT pg_advisory_unlock(@key)";
    // The lock of this session is still granted (pg_locks splits a bigint key in classid, high half, and objid, low half).
    private const string HeldSql = "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid() AND granted AND objsubid = 1 AND ((classid::bigint << 32) | objid::bigint) = @key)";
    // The server drops a session whose client has vanished without closing the socket (the default waits two hours).
    private const string KeepAliveSql = "SET tcp_keepalives_idle = 10; SET tcp_keepalives_interval = 5; SET tcp_keepalives_count = 3";

    // How many leaders live in this process (a test runs several); the is_leader gauge reads it.
    private static int leadersInProcess;
    private static readonly ObservableGauge<int> LeaderGauge = MarketplaceHubTelemetry.Meter.CreateObservableGauge(
        "marketplacehub.scheduler.is_leader", () => Volatile.Read(ref leadersInProcess) > 0 ? 1 : 0, description: "1 while this worker holds the scheduler leadership.");

    // Precise initialisation: the gauge exists from the first leadership object on.
    static SchedulerLeadership() { }

    private NpgsqlConnection? connection;
    private CancellationTokenSource? leadership;
    private volatile bool leader;
    // The last moment this worker knew a leader existed (another worker's lock refused it, or it was the leader itself).
    private long leaderSeenAt;
    private long lastUnavailableLog;

    public bool IsLeader => leader;

    // Tries once for the lock. Acquired: this worker is the leader now (also when it already was).
    public async Task<LeadershipAttempt> TryAcquireAsync(CancellationToken cancellationToken)
    {
        if (leader) return LeadershipAttempt.Acquired;
        try
        {
            connection ??= await OpenAsync(cancellationToken);
            await using var command = TryLockCommand(connection);
            if (await command.ExecuteScalarAsync(cancellationToken) is not true)
            {
                leaderSeenAt = Stopwatch.GetTimestamp();
                return LeadershipAttempt.HeldElsewhere;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            await DropConnectionAsync();
            NoteUnavailable(exception);
            return LeadershipAttempt.Unavailable;
        }
        var now = Stopwatch.GetTimestamp();
        var gap = leaderSeenAt == 0 ? (TimeSpan?)null : Stopwatch.GetElapsedTime(leaderSeenAt, now);
        leader = true;
        leaderSeenAt = now;
        leadership = new CancellationTokenSource();
        Interlocked.Increment(ref leadersInProcess);
        MarketplaceHubTelemetry.SchedulerLeadershipChanges.Add(1, new TagList { { "event", "acquired" } });
        if (gap is { } seen) MarketplaceHubTelemetry.SchedulerLeaderlessGap.Record(seen.TotalSeconds);
        if (gap is { } seenGap) logger.LogInformation("Scheduler leadership acquired after {Seconds} s without a leader", Math.Round(seenGap.TotalSeconds, 1));
        else logger.LogInformation("Scheduler leadership acquired");
        return LeadershipAttempt.Acquired;
    }

    // Leader only: is the lock still held by this session? A failed command, a timeout or a missing lock ends the leadership.
    public async Task<bool> VerifyAsync(CancellationToken cancellationToken)
    {
        if (!leader) return false;
        try
        {
            await using var command = HeldCommand(connection!);
            if (await command.ExecuteScalarAsync(cancellationToken) is true)
            {
                leaderSeenAt = Stopwatch.GetTimestamp();
                return true;
            }
            await LoseAsync("the lock is no longer held by its session");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            await LoseAsync($"the lock connection failed ({exception.GetType().Name}: {exception.Message})");
        }
        return false;
    }

    // Election loop until shutdown. onAcquired runs after each acquisition, before the loops start (the worker's startup recovery
    // runs there the first time). The loops run until the leadership ends, then they are cancelled and, when it is taken again,
    // started anew (each loop begins with its first-pass delay, as after a worker start).
    public async Task RunAsync(IReadOnlyList<Func<CancellationToken, Task>> loops, Func<CancellationToken, Task> onAcquired, CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (await TryAcquireAsync(stoppingToken) != LeadershipAttempt.Acquired)
                    {
                        await Task.Delay(settings.Retry, stoppingToken);
                        continue;
                    }
                    await LeadAsync(loops, onAcquired, stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    // Whatever surprise this is, it never ends the election: the leadership is given up and tried for again.
                    logger.LogError(exception, "Scheduler leadership loop failed unexpectedly; it starts over");
                    await LoseAsync("an unexpected failure");
                }
                // A short pause also before taking the lock again after a loss: the connection or the database may be mid-recovery.
                if (!leader && !stoppingToken.IsCancellationRequested) await Task.Delay(settings.Retry, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            await ReleaseAsync();
        }
    }

    private async Task LeadAsync(IReadOnlyList<Func<CancellationToken, Task>> loops, Func<CancellationToken, Task> onAcquired, CancellationToken stoppingToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(leadership!.Token, stoppingToken);
        var running = new List<Task>();
        try
        {
            try { await onAcquired(linked.Token); }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Scheduler leadership hook failed; the leader loops start anyway");
            }
            foreach (var loop in loops) running.Add(Start(loop, linked.Token));
            while (leader && !stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(settings.Check, stoppingToken);
                if (!await VerifyAsync(stoppingToken)) break;
                var failed = running.FirstOrDefault(task => task.IsFaulted);
                if (failed is not null)
                {
                    logger.LogError(failed.Exception!.GetBaseException(), "A scheduler loop failed; the leadership is given up and taken again so the loops start anew");
                    await LoseAsync("a leader loop failed");
                }
            }
        }
        finally
        {
            await linked.CancelAsync();
            await WaitForLoopsAsync(running);
        }
    }

    private static Task Start(Func<CancellationToken, Task> loop, CancellationToken token)
    {
        try { return loop(token); }
        catch (Exception exception) { return Task.FromException(exception); }
    }

    // The loops end at their next cancellation check; one that does not end in time is left behind (it holds a cancelled token
    // and the next leadership starts new ones) rather than keeping the worker from ever leading again.
    private async Task WaitForLoopsAsync(List<Task> running)
    {
        if (running.Count == 0) return;
        var all = Task.WhenAll(running);
        var grace = Task.Delay(settings.StopGrace);
        if (await Task.WhenAny(all, grace) == all) return;
        logger.LogWarning("{Running} scheduler loop(s) did not stop within {Seconds} s of the end of the leadership; they are left to end on their own", running.Count(task => !task.IsCompleted), settings.StopGrace.TotalSeconds);
    }

    // Gives the lock back on purpose (shutdown) and closes the session.
    public async Task ReleaseAsync()
    {
        if (leader && connection is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await using var command = UnlockCommand(connection);
                await command.ExecuteScalarAsync(timeout.Token);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Scheduler lock was not released by hand; closing its connection releases it");
            }
            EndLeadership("released");
            logger.LogInformation("Scheduler leadership released");
        }
        await DropConnectionAsync();
    }

    public async ValueTask DisposeAsync() => await ReleaseAsync();

    private async Task LoseAsync(string reason)
    {
        if (!leader) return;
        EndLeadership("lost");
        logger.LogWarning("Scheduler leadership lost: {Reason}; this worker tries for the lock again in {Seconds} s", reason, settings.Retry.TotalSeconds);
        await DropConnectionAsync();
    }

    private void EndLeadership(string what)
    {
        leader = false;
        leaderSeenAt = Stopwatch.GetTimestamp();
        Interlocked.Decrement(ref leadersInProcess);
        MarketplaceHubTelemetry.SchedulerLeadershipChanges.Add(1, new TagList { { "event", what } });
        try { leadership?.Cancel(); }
        catch (Exception exception) { logger.LogWarning(exception, "A scheduler loop failed while the leadership was cancelled"); }
    }

    // The failure to take the lock is logged at most once a minute; a long leaderless spell is a warning, a short one is not.
    private void NoteUnavailable(Exception exception)
    {
        var now = Stopwatch.GetTimestamp();
        if (lastUnavailableLog != 0 && Stopwatch.GetElapsedTime(lastUnavailableLog, now) < TimeSpan.FromMinutes(1)) return;
        lastUnavailableLog = now;
        var leaderless = leaderSeenAt == 0 ? (TimeSpan?)null : Stopwatch.GetElapsedTime(leaderSeenAt, now);
        if (leaderless > settings.LeaderlessWarnAfter)
            logger.LogWarning(exception, "The scheduler has had no leader for {Seconds} s: this worker cannot reach the database to take the lock (tried again every {Retry} s)", Math.Round(leaderless.Value.TotalSeconds), settings.Retry.TotalSeconds);
        else
            logger.LogInformation(exception, "Scheduler lock could not be tried now ({Error}); tried again in {Retry} s", exception.Message, settings.Retry.TotalSeconds);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
            ApplicationName = "marketplacehub-scheduler-leader",
            KeepAlive = 10,
            Timeout = (int)settings.CommandTimeout.TotalSeconds,
            CommandTimeout = (int)settings.CommandTimeout.TotalSeconds
        };
        var opened = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await opened.OpenAsync(cancellationToken);
            try
            {
                await using var keepAlive = new NpgsqlCommand(KeepAliveSql, opened);
                await keepAlive.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "The scheduler lock session could not set its TCP keepalive; a vanished leader is then noticed by the server only at the operating system's default");
            }
            return opened;
        }
        catch
        {
            await opened.DisposeAsync();
            throw;
        }
    }

    private static NpgsqlCommand TryLockCommand(NpgsqlConnection on) => WithKey(new NpgsqlCommand(TryLockSql, on));

    private static NpgsqlCommand HeldCommand(NpgsqlConnection on) => WithKey(new NpgsqlCommand(HeldSql, on));

    private static NpgsqlCommand UnlockCommand(NpgsqlConnection on) => WithKey(new NpgsqlCommand(UnlockSql, on));

    private static NpgsqlCommand WithKey(NpgsqlCommand command)
    {
        command.Parameters.AddWithValue("key", LockKey);
        return command;
    }

    // Closing a connection that is not pooled ends its session on the server, and with it the lock.
    private async Task DropConnectionAsync()
    {
        var dropped = connection;
        connection = null;
        if (dropped is null) return;
        try { await dropped.DisposeAsync(); }
        catch (Exception exception) { logger.LogDebug(exception, "The scheduler lock connection was already broken when it was closed"); }
    }
}

internal enum LeadershipAttempt { Acquired, HeldElsewhere, Unavailable }

// Worker:Leadership:* (Enabled=false gives every worker the loops, as before leadership existed).
internal sealed record SchedulerLeadershipSettings(bool Enabled, TimeSpan Retry, TimeSpan Check, TimeSpan CommandTimeout, TimeSpan StopGrace, TimeSpan LeaderlessWarnAfter)
{
    public static SchedulerLeadershipSettings From(IConfiguration configuration) => new(
        configuration.GetValue("Worker:Leadership:Enabled", true),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:Leadership:RetrySeconds", 5), 1, 60)),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:Leadership:CheckSeconds", 5), 1, 30)),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:Leadership:CommandTimeoutSeconds", 10), 3, 60)),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:Leadership:StopGraceSeconds", 20), 1, 35)),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:Leadership:LeaderlessWarnSeconds", 60), 10, 3600)));
}
