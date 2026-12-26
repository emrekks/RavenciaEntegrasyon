using System.Collections.Concurrent;
using MarketplaceHub.Worker;
using Npgsql;
using Xunit;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// The failure modes of the scheduler leadership: checks that fail once or twice, a lock that is really gone, the wait that grows with
// each loss, a lock held by a stranger, a loop that cannot start, and the real Worker at start with the lock busy or switched off.
public sealed partial class SchedulerLeadershipPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task ACheckThatFailsTwiceAndThenWorks_DoesNotEndTheLeadershipOrRestartTheLoops()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var loops = new Loops(2);
        var log = new ListLogger();
        var probes = 0;
        using var stopping = new CancellationTokenSource();
        await using var election = new SchedulerLeadership(scratch.ConnectionString, Settings(), log)
        {
            VerifyProbe = (_, _) => Interlocked.Increment(ref probes) <= 2 ? Task.FromException(new TimeoutException("simulated")) : Task.CompletedTask
        };
        var run = election.RunAsync(loops.Functions, _ => Task.CompletedTask, stopping.Token);
        await Eventually(() => Volatile.Read(ref probes) >= 6, "two failed checks and then good ones");

        Assert.True(election.IsLeader);
        Assert.All(loops.Started, count => Assert.Equal(1, count));
        Assert.All(loops.Cancelled, count => Assert.Equal(0, count));
        Assert.Equal(2, log.Messages.Count(message => message.StartsWith("Scheduler lock check failed")));
        Assert.DoesNotContain(log.Messages, message => message.StartsWith("Scheduler leadership lost"));
        Assert.Empty(election.LossDelays);

        await stopping.CancelAsync();
        await run.WaitAsync(Patience);
    }

    [PostgreSqlFact]
    public async Task ACheckThatKeepsFailingOnAnOpenConnection_EndsTheLeadershipAtTheThird()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var loops = new Loops(1);
        var log = new ListLogger();
        var probes = 0;
        using var stopping = new CancellationTokenSource();
        // Only the first leadership's checks fail; after the loss the worker leads again with working checks.
        await using var election = new SchedulerLeadership(scratch.ConnectionString, Settings(), log)
        {
            VerifyProbe = (_, _) => Interlocked.Increment(ref probes) <= SchedulerLeadership.VerifyFailuresToLose ? Task.FromException(new TimeoutException("simulated")) : Task.CompletedTask
        };
        var run = election.RunAsync(loops.Functions, _ => Task.CompletedTask, stopping.Token);
        await Eventually(() => loops.Started[0] == 2 && election.IsLeader, "the leadership ends at the third failure and is taken again");

        Assert.Equal(SchedulerLeadership.VerifyFailuresToLose, log.Messages.Count(message => message.StartsWith("Scheduler lock check failed")) + 1);
        Assert.Contains(log.Messages, message => message.StartsWith("Scheduler leadership lost: the lock connection failed"));
        Assert.Equal(1, loops.Cancelled[0]);

        await stopping.CancelAsync();
        await run.WaitAsync(Patience);
    }

    [PostgreSqlFact]
    public async Task AReallyLostLock_EndsTheLeadershipAtTheFirstCheck()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var loops = new Loops(1);
        var log = new ListLogger();
        var unlocked = 0;
        using var stopping = new CancellationTokenSource();
        await using var election = new SchedulerLeadership(scratch.ConnectionString, Settings(), log)
        {
            // The lock is given up inside the leader's own session, once: the connection stays fine, the lock is gone.
            VerifyProbe = async (connection, _) =>
            {
                if (Interlocked.Exchange(ref unlocked, 1) == 1) return;
                await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection);
                command.Parameters.AddWithValue("key", SchedulerLeadership.LockKey);
                await command.ExecuteScalarAsync();
            }
        };
        var run = election.RunAsync(loops.Functions, _ => Task.CompletedTask, stopping.Token);
        await Eventually(() => loops.Started[0] == 2 && election.IsLeader, "the leadership ends and is taken again");

        Assert.Contains(log.Messages, message => message.StartsWith("Scheduler leadership lost: the lock is no longer held by its session"));
        Assert.DoesNotContain(log.Messages, message => message.StartsWith("Scheduler lock check failed"));

        await stopping.CancelAsync();
        await run.WaitAsync(Patience);
    }

    [PostgreSqlFact]
    public async Task LossesInARow_WaitLongerEachTime_AndALongLeadershipStartsTheCountAgain()
    {
        Assert.Equal(new[] { 5, 10, 20, 40, 60, 60 }, new[] { 1, 2, 3, 4, 5, 9 }.Select(losses => (int)SchedulerLeadership.BackoffAfter(losses, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60)).TotalSeconds));

        await using var scratch = await ScratchDatabase.CreateAsync();
        var loops = new Loops(1);
        using var stopping = new CancellationTokenSource();
        await using var election = new SchedulerLeadership(scratch.ConnectionString, Settings(), new ListLogger());
        var run = election.RunAsync(loops.Functions, _ => Task.CompletedTask, stopping.Token);
        await Eventually(() => loops.Started[0] == 1, "the worker leads");
        Assert.Equal(1, await scratch.KillLockHolderAsync());
        await Eventually(() => loops.Started[0] == 2 && election.IsLeader, "the worker leads again");
        Assert.Equal(1, await scratch.KillLockHolderAsync());
        await Eventually(() => loops.Started[0] == 3 && election.IsLeader, "the worker leads a third time");
        Assert.Equal(new[] { TimeSpan.FromSeconds(0.2), TimeSpan.FromSeconds(0.4) }, election.LossDelays);
        await stopping.CancelAsync();
        await run.WaitAsync(Patience);

        // With a leadership that counts as stable after 0.3 s, each loss is the first of its row.
        var steady = new Loops(1);
        using var stoppingSteady = new CancellationTokenSource();
        await using var stable = new SchedulerLeadership(scratch.ConnectionString, Settings(stableSeconds: 0.3), new ListLogger());
        var runSteady = stable.RunAsync(steady.Functions, _ => Task.CompletedTask, stoppingSteady.Token);
        await Eventually(() => steady.Started[0] == 1 && stable.LeadershipAge >= TimeSpan.FromSeconds(0.3), "the worker has led for longer than the stable time");
        Assert.Equal(1, await scratch.KillLockHolderAsync());
        await Eventually(() => steady.Started[0] == 2 && stable.LeadershipAge >= TimeSpan.FromSeconds(0.3), "the worker leads again, for longer than the stable time");
        Assert.Equal(1, await scratch.KillLockHolderAsync());
        await Eventually(() => steady.Started[0] == 3 && stable.IsLeader, "the worker leads a third time");
        Assert.Equal(new[] { TimeSpan.FromSeconds(0.2), TimeSpan.FromSeconds(0.2) }, stable.LossDelays);
        await stoppingSteady.CancelAsync();
        await runSteady.WaitAsync(Patience);
    }

    [PostgreSqlFact]
    public async Task AStrangerHoldingTheLock_IsReportedOnceAMinuteAfterTheWarnTime()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        await using var stranger = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(scratch.ConnectionString) { Pooling = false }.ConnectionString);
        await stranger.OpenAsync();
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", stranger))
        {
            hold.Parameters.AddWithValue("key", SchedulerLeadership.LockKey);
            await hold.ExecuteScalarAsync();
        }
        var loops = new Loops(1);
        var log = new ListLogger();
        using var stopping = new CancellationTokenSource();
        await using var election = new SchedulerLeadership(scratch.ConnectionString, Settings(heldWarnSeconds: 0.5), log);
        var run = election.RunAsync(loops.Functions, _ => Task.CompletedTask, stopping.Token);
        await Eventually(() => log.Messages.Any(message => message.StartsWith("Scheduler lock held elsewhere for ")), "the follower says who it waits for");
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.Single(log.Messages, message => message.StartsWith("Scheduler lock held elsewhere for "));
        Assert.False(election.IsLeader);
        Assert.Equal(0, loops.Started[0]);

        // The stranger lets go: this worker leads, and the next refusal would start counting afresh.
        await stranger.CloseAsync();
        await Eventually(() => election.IsLeader && loops.Started[0] == 1, "the worker takes the freed lock");
        await stopping.CancelAsync();
        await run.WaitAsync(Patience);
    }

    // Two workers are the normal state: the one that stands by behind a live leader says so once and warns of nothing.
    [PostgreSqlFact]
    public async Task AWorkerStandingByBehindALiveLeader_SaysSoOnceAndDoesNotWarn()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var log = new ListLogger();
        using var stopping = new CancellationTokenSource();
        await using var leading = new SchedulerLeadership(scratch.ConnectionString, Settings(), new ListLogger());
        var first = leading.RunAsync(new Loops(1).Functions, _ => Task.CompletedTask, stopping.Token);
        await Eventually(() => leading.IsLeader, "the first worker leads");
        await using var follower = new SchedulerLeadership(scratch.ConnectionString, Settings(heldWarnSeconds: 0.5), log);
        var second = follower.RunAsync(new Loops(1).Functions, _ => Task.CompletedTask, stopping.Token);

        await Eventually(() => log.Messages.Any(message => message.StartsWith("Another worker leads the scheduler")), "the second worker says it stands by");
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.Single(log.Messages, message => message.StartsWith("Another worker leads the scheduler"));
        Assert.DoesNotContain(log.Messages, message => message.StartsWith("Scheduler lock held elsewhere for "));
        await stopping.CancelAsync();
        await Task.WhenAll(first, second).WaitAsync(Patience);
    }

    [PostgreSqlFact]
    public async Task ALoopThatCannotBeStarted_EndsTheElectionWithAConfigurationErrorAndGivesTheLockBack()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var polite = new Loops(1);
        using var stopping = new CancellationTokenSource();
        Func<CancellationToken, Task> broken = _ => throw new InvalidOperationException("bad setting");
        await using var election = new SchedulerLeadership(scratch.ConnectionString, Settings(), new ListLogger());

        var thrown = await Assert.ThrowsAsync<LoopStartFailedException>(() => election.RunAsync([.. polite.Functions, broken], _ => Task.CompletedTask, stopping.Token).WaitAsync(Patience));

        Assert.IsType<InvalidOperationException>(thrown.InnerException);
        Assert.Equal(1, polite.Started[0]);
        Assert.Equal(1, polite.Cancelled[0]);
        Assert.False(election.IsLeader);
        Assert.Equal(0, await scratch.LockHoldersAsync());
    }

    // The startup recovery is the leader's: with the lock busy it waits, and runs once when the worker takes the lock over.
    [PostgreSqlFact]
    public async Task AWorkerThatFindsTheLockBusyAtStart_DefersTheRecoveryAndRunsItOnceWhenItLeads()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(migrate: true);
        var calls = new ConcurrentDictionary<string, int>();
        var log = new ListLogger<WorkerService>();
        var stranger = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(scratch.ConnectionString) { Pooling = false }.ConnectionString);
        await stranger.OpenAsync();
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", stranger))
        {
            hold.Parameters.AddWithValue("key", SchedulerLeadership.LockKey);
            await hold.ExecuteScalarAsync();
        }

        var worker = NewWorker(scratch, "late", calls, log);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await Eventually(() => log.Messages.Any(message => message.StartsWith("Another worker leads the scheduler")), "the worker defers its startup recovery");
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.DoesNotContain(log.Messages, message => message.Contains("startup recovery completed"));
            Assert.Empty(calls);

            await stranger.DisposeAsync();
            await Eventually(() => log.Messages.Any(message => message.Contains("startup recovery completed")), "the recovery runs when the worker leads");
            await Eventually(() => calls.Values.Sum() >= 3, "the worker schedules as the leader");
            Assert.Single(log.Messages, message => message.Contains("startup recovery completed"));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            await stranger.DisposeAsync();
        }
    }

    [PostgreSqlFact]
    public async Task WithLeadershipSwitchedOff_TheWorkerRunsTheLoopsWithoutAnyLock()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(migrate: true);
        var calls = new ConcurrentDictionary<string, int>();
        var log = new ListLogger<WorkerService>();
        var worker = NewWorker(scratch, "off", calls, log, new Dictionary<string, string?> { ["Worker:Leadership:Enabled"] = "false" });
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await Eventually(() => calls.Values.Sum() >= 3, "the scheduler loop runs");
            await Eventually(() => log.Messages.Any(message => message.StartsWith("Lane wait alerts are on")), "the other leader loops start too");
            Assert.Equal(0, await scratch.LockHoldersAsync());
            Assert.Contains(log.Messages, message => message.StartsWith("Scheduler leadership is off"));
            Assert.Single(log.Messages, message => message.Contains("startup recovery completed"));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // Second worker A6: a leader whose scheduler loop is stuck (it never finishes a pass, so it never pulses) gives the lock up
    // once the pulse is older than the progress timeout; the worker whose loop pulses takes it and keeps it.
    [PostgreSqlFact]
    public async Task ALeaderWhoseSchedulerMakesNoProgress_GivesTheLockToAWorkerThatPulses()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var stuckLog = new ListLogger();
        using var stopping = new CancellationTokenSource();
        var settings = Settings() with { ProgressTimeout = TimeSpan.FromSeconds(1) };
        await using var stuck = new SchedulerLeadership(scratch.ConnectionString, settings, stuckLog);
        await using var healthy = new SchedulerLeadership(scratch.ConnectionString, settings, new ListLogger());
        Func<CancellationToken, Task> neverPulses = token => Task.Delay(Timeout.Infinite, token);
        Func<CancellationToken, Task> pulses = async token =>
        {
            while (true)
            {
                healthy.Pulse();
                await Task.Delay(TimeSpan.FromMilliseconds(100), token);
            }
        };
        var first = stuck.RunAsync([neverPulses], _ => Task.CompletedTask, stopping.Token);
        await Eventually(() => stuck.IsLeader, "the stuck worker leads first");
        var second = healthy.RunAsync([pulses], _ => Task.CompletedTask, stopping.Token);

        await Eventually(() => healthy.IsLeader, "the pulsing worker takes the lock");
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.True(healthy.IsLeader);
        Assert.False(stuck.IsLeader);
        Assert.Contains(stuckLog.Messages, message => message.StartsWith("The scheduler loop has made no progress"));
        Assert.Contains(stuckLog.Messages, message => message.StartsWith("Scheduler leadership lost: no scheduler progress"));

        await stopping.CancelAsync();
        await Task.WhenAll(first, second).WaitAsync(Patience);
    }
}
