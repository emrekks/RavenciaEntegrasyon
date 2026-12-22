using System.Data;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Telemetry;
using Npgsql;

namespace MarketplaceHub.Worker;

// Big job 4, F1. Which worker runs the scheduler and the upkeep loops (the "scheduler loops" of Worker.SchedulerLoops)
// when more than one worker runs on the same database: the one that holds this PostgreSQL session advisory lock. The others
// only lease and run jobs, and keep trying for the lock. With one worker the lock is always free, so that worker is always the
// leader and does what it did before.
//   - The lock sits on a connection of its own (not from the pool: Pooling=false), so the connection is never handed to other
//     work and closing it, or the process or the connection dying, drops the lock at once on the server.
//   - The leader checks the lock every Worker:Leadership:CheckSeconds (a ping that also reads pg_locks). A lock that is gone, or
//     a connection that is broken (the server has then dropped the lock), ends the leadership at once. A check that merely fails
//     or times out on a connection that is still open is allowed to fail twice in a row; the third ends it. A loop that failed
//     ends it too. Then the loops are cancelled, the connection is dropped and the worker tries for the lock again (it may well
//     win it again) after a wait that doubles with each loss in a row, up to Worker:Leadership:MaxBackoffSeconds, and starts over
//     after a leadership that lasted Worker:Leadership:StableSeconds. Nothing here can stop scheduling for good: every failure
//     path ends in "not leader, try again".
//   - The lock narrows double scheduling, it does not make it impossible (the old leader notices its loss at its next check;
//     for that time two workers may schedule). The job dedup keys (IX_jobs_TenantId_JobType_JobDedupKey) stay the backstop.
//   - Progress pulse (second worker A6): the scheduler loop pulses after every pass, failed or not (Pulse). A leader whose
//     pulse is older than Worker:Leadership:ProgressTimeoutSeconds (default 600; 0 = off) gives the lock up as for a failed loop:
//     a loop stuck in a call that never returns no longer keeps the other workers from scheduling. With one worker this only
//     restarts the loops of a stuck scheduler; a working one pulses every Worker:SchedulerScanSeconds.
internal sealed class SchedulerLeadership(string connectionString, SchedulerLeadershipSettings settings, ILogger logger) : IAsyncDisposable
{
    // pg_try_advisory_lock key: "RVSCHEDU" as ASCII (the realtime outbox lease uses "RVAVENCI", the Drive copy "OFFSITE1").
    internal const long LockKey = 0x5256534348454455L;
    private const string LeaderApplicationName = "marketplacehub-scheduler-leader";
    // Checks in a row that may fail on an open connection before the leadership is given up (the last one gives it up).
    internal const int VerifyFailuresToLose = 3;

    private const string TryLockSql = "SELECT pg_try_advisory_lock(@key)";
    private const string UnlockSql = "SELECT pg_advisory_unlock(@key)";
    // The lock of this session is still granted (pg_locks splits a bigint key in classid, high half, and objid, low half).
    private const string HeldSql = "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid() AND granted AND objsubid = 1 AND ((classid::bigint << 32) | objid::bigint) = @key)";
    // The server drops a session whose client has vanished without closing the socket (the default waits two hours).
    private const string KeepAliveSql = "SET tcp_keepalives_idle = 10; SET tcp_keepalives_interval = 5; SET tcp_keepalives_count = 3";

    // How many leaders live in this process (a test runs several); the is_leader gauge reads it.
    private static int leadersInProcess;
    // Since when this process has been refused the lock by another session (a timestamp; 0 while it leads or has not been refused).
    private static long heldElsewhereSince;
    private static readonly ObservableGauge<int> LeaderGauge = MarketplaceHubTelemetry.Meter.CreateObservableGauge(
        "marketplacehub.scheduler.is_leader", () => Volatile.Read(ref leadersInProcess) > 0 ? 1 : 0, description: "1 while this worker holds the scheduler leadership.");
    private static readonly ObservableGauge<double> HeldElsewhereGauge = MarketplaceHubTelemetry.Meter.CreateObservableGauge(
        "marketplacehub.scheduler.lock_held_elsewhere", HeldElsewhereSeconds,
        unit: "s", description: "How long another session has held the scheduler lock while this worker was refused it (0: not refused).");

    // Precise initialisation: the gauges exist from the first leadership object on.
    static SchedulerLeadership() { }

    private static double HeldElsewhereSeconds()
    {
        var since = Volatile.Read(ref heldElsewhereSince);
        return since == 0 ? 0 : Stopwatch.GetElapsedTime(since).TotalSeconds;
    }

    private NpgsqlConnection? connection;
    private CancellationTokenSource? leadership;
    private volatile bool leader;
    // The last moment this worker knew a leader existed (another worker's lock refused it, or it was the leader itself).
    private long leaderSeenAt;
    private long lastUnavailableLog;
    private long leaderSince;
    private long lastHeldWarning;
    // This worker has said that it stands by behind a live leader (said once, until that changes).
    private bool standingBy;
    private int verifyFailures;
    private int lossesInARow;
    // The scheduler loop's last pulse (a Stopwatch timestamp); set when the leadership is taken and after its start-up hook.
    private long lastProgress;
    private TimeSpan retryAfterLoss = settings.Retry;
    private readonly List<TimeSpan> lossDelays = [];

    public bool IsLeader => leader;

    // How long this leadership has lasted (zero when not leader).
    internal TimeSpan LeadershipAge => leader ? Stopwatch.GetElapsedTime(leaderSince) : TimeSpan.Zero;

    // The scheduler loop finished a pass (whether it enqueued, found nothing or failed): the leader is making progress.
    public void Pulse() => Volatile.Write(ref lastProgress, Stopwatch.GetTimestamp());

    // How long since the last pulse (zero when not leader).
    internal TimeSpan SinceProgress => leader ? Stopwatch.GetElapsedTime(Volatile.Read(ref lastProgress)) : TimeSpan.Zero;

    // Test seam: called at the start of every check of the lock (the connection and the number of failed checks in a row so far).
    internal Func<NpgsqlConnection, int, Task>? VerifyProbe { get; set; }

    // The waits chosen after each loss of the leadership (a test reads the doubling).
    internal IReadOnlyList<TimeSpan> LossDelays => [.. lossDelays];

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
                await NoteHeldElsewhereAsync(connection, cancellationToken);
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
        leaderSince = now;
        Volatile.Write(ref lastProgress, now);
        lastHeldWarning = 0;
        standingBy = false;
        verifyFailures = 0;
        Volatile.Write(ref heldElsewhereSince, 0);
        leadership = new CancellationTokenSource();
        Interlocked.Increment(ref leadersInProcess);
        MarketplaceHubTelemetry.SchedulerLeadershipChanges.Add(1, new TagList { { "event", "acquired" } });
        if (gap is { } seenGap) MarketplaceHubTelemetry.SchedulerLeaderlessGap.Record(seenGap.TotalSeconds);
        if (gap is { } seenGapLog) logger.LogInformation("Scheduler leadership acquired after {Seconds} s without a leader", Math.Round(seenGapLog.TotalSeconds, 1));
        else logger.LogInformation("Scheduler leadership acquired");
        return LeadershipAttempt.Acquired;
    }

    // Leader only: is the lock still held by this session? A lock that is gone or a broken connection ends the leadership at
    // once; a failed or timed out check on an open connection counts, and the VerifyFailuresToLose-th in a row ends it.
    public async Task<bool> VerifyAsync(CancellationToken cancellationToken)
    {
        if (!leader) return false;
        try
        {
            if (VerifyProbe is { } probe) await probe(connection!, verifyFailures);
            await using var command = HeldCommand(connection!);
            if (await command.ExecuteScalarAsync(cancellationToken) is true)
            {
                verifyFailures = 0;
                leaderSeenAt = Stopwatch.GetTimestamp();
                return true;
            }
            await LoseAsync("the lock is no longer held by its session");
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            verifyFailures++;
            if (connection is { State: ConnectionState.Open } && verifyFailures < VerifyFailuresToLose)
            {
                logger.LogWarning(exception, "Scheduler lock check failed ({Count} of {Limit} in a row); the connection is open, so this worker stays the leader", verifyFailures, VerifyFailuresToLose);
                return true;
            }
            await LoseAsync($"the lock connection failed ({exception.GetType().Name}: {exception.Message})");
            return false;
        }
    }

    // Election loop until shutdown. onAcquired runs after each acquisition, before the loops start (the worker's startup recovery
    // runs there the first time). The loops run until the leadership ends, then they are cancelled and, when it is taken again,
    // started anew (a loop's timing is kept across the rounds by PeriodicMemory). A loop that cannot even be started (a setting it
    // cannot read) is a configuration error: the exception ends the election and the worker, as it ended the worker before.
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
                catch (Exception exception) when ((exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested) && exception is not LoopStartFailedException)
                {
                    // Whatever surprise this is, it never ends the election: the leadership is given up and tried for again.
                    logger.LogError(exception, "Scheduler leadership loop failed unexpectedly; it starts over");
                    await LoseAsync("an unexpected failure");
                }
                // A pause also before taking the lock again after a loss: the connection or the database may be mid-recovery.
                if (!leader && !stoppingToken.IsCancellationRequested) await Task.Delay(retryAfterLoss, stoppingToken);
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
            // The start-up recovery may take a while; the progress clock starts with the loops.
            Pulse();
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
                else if (settings.ProgressTimeout > TimeSpan.Zero && SinceProgress > settings.ProgressTimeout)
                {
                    logger.LogError("The scheduler loop has made no progress for {Seconds} s (Worker:Leadership:ProgressTimeoutSeconds {Limit}); the leadership is given up so a worker that can schedule takes it",
                        Math.Round(SinceProgress.TotalSeconds), settings.ProgressTimeout.TotalSeconds);
                    await LoseAsync("no scheduler progress");
                }
            }
        }
        finally
        {
            await linked.CancelAsync();
            await WaitForLoopsAsync(running);
        }
    }

    internal static Task Start(Func<CancellationToken, Task> loop, CancellationToken token)
    {
        try { return loop(token); }
        catch (Exception exception) { throw new LoopStartFailedException(loop.Method.Name, exception); }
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
            catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception) || exception is OperationCanceledException)
            {
                logger.LogWarning(exception, "Scheduler lock was not released by hand; closing its connection releases it");
            }
            EndLeadership("released");
            logger.LogInformation("Scheduler leadership released");
        }
        await DropConnectionAsync();
    }

    public async ValueTask DisposeAsync() => await ReleaseAsync();

    // The wait before the lock is tried for again after the n-th loss in a row: the base wait doubled each time, up to the cap.
    internal static TimeSpan BackoffAfter(int lossesInARow, TimeSpan retry, TimeSpan cap) =>
        lossesInARow <= 1 ? retry : TimeSpan.FromTicks(Math.Min(cap.Ticks, retry.Ticks * (1L << Math.Min(lossesInARow - 1, 20))));

    private async Task LoseAsync(string reason)
    {
        if (!leader) return;
        // A leadership that lasted long enough was a success: the count of losses in a row starts again.
        if (Stopwatch.GetElapsedTime(leaderSince) >= settings.StableAfter) lossesInARow = 0;
        lossesInARow++;
        retryAfterLoss = BackoffAfter(lossesInARow, settings.Retry, settings.MaxBackoff);
        lossDelays.Add(retryAfterLoss);
        EndLeadership("lost");
        logger.LogWarning("Scheduler leadership lost: {Reason}; this worker tries for the lock again in {Seconds} s (loss {Losses} in a row)", reason, Math.Round(retryAfterLoss.TotalSeconds, 1), lossesInARow);
        await DropConnectionAsync();
    }

    private void EndLeadership(string what)
    {
        leader = false;
        leaderSeenAt = Stopwatch.GetTimestamp();
        verifyFailures = 0;
        Interlocked.Decrement(ref leadersInProcess);
        MarketplaceHubTelemetry.SchedulerLeadershipChanges.Add(1, new TagList { { "event", what } });
        try { leadership?.Cancel(); }
        // Cancel throws only what the token's callbacks threw (AggregateException) or that the source was disposed.
        catch (Exception exception) when (exception is AggregateException or ObjectDisposedException) { logger.LogWarning(exception, "A scheduler loop failed while the leadership was cancelled"); }
    }

    // Another session holds the lock. Refused for Worker:Leadership:HeldWarnMinutes, a worker looks once a minute at who holds it.
    // A leader that is checking its lock is the normal state of a second worker and is said once. Anyone else (a session left behind:
    // a vanished leader, a stray psql) keeps the scheduler from running and is a warning every minute, as is a holder it cannot read.
    private async Task NoteHeldElsewhereAsync(NpgsqlConnection open, CancellationToken cancellationToken)
    {
        var now = Stopwatch.GetTimestamp();
        leaderSeenAt = now;
        if (Volatile.Read(ref heldElsewhereSince) == 0) Volatile.Write(ref heldElsewhereSince, now);
        var held = Stopwatch.GetElapsedTime(Volatile.Read(ref heldElsewhereSince), now);
        if (held < settings.HeldWarnAfter) return;
        if (lastHeldWarning != 0 && Stopwatch.GetElapsedTime(lastHeldWarning, now) < TimeSpan.FromMinutes(1)) return;
        lastHeldWarning = now;
        if (await HeldByLiveLeaderAsync(open, cancellationToken))
        {
            if (!standingBy) logger.LogInformation("Another worker leads the scheduler; this worker stands by and only runs jobs");
            standingBy = true;
            return;
        }
        standingBy = false;
        logger.LogWarning("Scheduler lock held elsewhere for {Minutes} min: another session holds it (another worker, or a session left behind); this worker only runs jobs", Math.Round(held.TotalMinutes, 1));
    }

    // The leader's connection says something at every check of its lock (Check, at most 30 s apart); one silent for longer than this
    // belongs to a leader that is gone.
    private static readonly TimeSpan LeaderSilentAfter = TimeSpan.FromMinutes(2);
    private const string LiveLeaderSql = """
        SELECT EXISTS (SELECT 1 FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid
            WHERE l.locktype = 'advisory' AND l.granted AND l.objsubid = 1 AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND ((l.classid::bigint << 32) | l.objid::bigint) = @key AND a.application_name = @leader AND a.state_change > clock_timestamp() - @silent)
        """;

    private async Task<bool> HeldByLiveLeaderAsync(NpgsqlConnection open, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new NpgsqlCommand(LiveLeaderSql, open) { CommandTimeout = (int)settings.CommandTimeout.TotalSeconds };
            command.Parameters.AddWithValue("key", LockKey);
            command.Parameters.AddWithValue("leader", LeaderApplicationName);
            command.Parameters.AddWithValue("silent", LeaderSilentAfter);
            return await command.ExecuteScalarAsync(cancellationToken) is true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug(exception, "The holder of the scheduler lock could not be read");
            return false;
        }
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
            ApplicationName = LeaderApplicationName,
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
            catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception))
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
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception) || exception is IOException or System.Net.Sockets.SocketException or TimeoutException or OperationCanceledException)
        {
            logger.LogDebug(exception, "The scheduler lock connection was already broken when it was closed");
        }
    }
}

internal enum LeadershipAttempt { Acquired, HeldElsewhere, Unavailable }

// A leader loop could not be started (it threw before its first await): a configuration error, not a lost lock.
internal sealed class LoopStartFailedException(string loop, Exception inner) : Exception($"Scheduler loop {loop} could not be started: {inner.Message}", inner);

// Worker:Leadership:* (Enabled=false gives every worker the loops, as before leadership existed).
internal sealed record SchedulerLeadershipSettings(bool Enabled, TimeSpan Retry, TimeSpan Check, TimeSpan CommandTimeout, TimeSpan StopGrace, TimeSpan LeaderlessWarnAfter,
    TimeSpan HeldWarnAfter, TimeSpan StableAfter, TimeSpan MaxBackoff)
{
    // Worker:Leadership:ProgressTimeoutSeconds (default 600, 60..3600; 0 or less = no progress check): the oldest scheduler pulse
    // the leader keeps the lock with.
    public TimeSpan ProgressTimeout { get; init; } = DefaultProgressTimeout;
    public static readonly TimeSpan DefaultProgressTimeout = TimeSpan.FromMinutes(10);

    internal static TimeSpan ProgressTimeoutFrom(IConfiguration configuration)
    {
        var seconds = configuration.GetValue("Worker:Leadership:ProgressTimeoutSeconds", (int)DefaultProgressTimeout.TotalSeconds);
        return seconds <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Clamp(seconds, 60, 3600));
    }

    public static SchedulerLeadershipSettings From(IConfiguration configuration) => new(
        configuration.GetValue("Worker:Leadership:Enabled", true),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:Leadership:RetrySeconds", 5), 1, 60)),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:Leadership:CheckSeconds", 5), 1, 30)),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:Leadership:CommandTimeoutSeconds", 10), 3, 60)),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:Leadership:StopGraceSeconds", 20), 1, 35)),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:Leadership:LeaderlessWarnSeconds", 60), 10, 3600)),
        TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("Worker:Leadership:HeldWarnMinutes", 2), 1, 1440)),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:Leadership:StableSeconds", 60), 5, 3600)),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:Leadership:MaxBackoffSeconds", 60), 1, 600)))
    {
        ProgressTimeout = ProgressTimeoutFrom(configuration)
    };
}
