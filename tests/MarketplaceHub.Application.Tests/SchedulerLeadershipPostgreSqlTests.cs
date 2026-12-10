using System.Collections.Concurrent;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using MarketplaceHub.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// Big job 4, F1: the scheduler leadership (a PostgreSQL session advisory lock on a connection of its own) against a real
// PostgreSQL. Each test works in a database of its own (advisory locks are per database), created and dropped here.
[Collection("postgres-integration")]
public sealed partial class SchedulerLeadershipPostgreSqlTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static SchedulerLeadershipSettings Settings(double retrySeconds = 0.2, double checkSeconds = 0.2, double graceSeconds = 3, double heldWarnSeconds = 120, double stableSeconds = 60) =>
        new(true, TimeSpan.FromSeconds(retrySeconds), TimeSpan.FromSeconds(checkSeconds), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(graceSeconds), TimeSpan.FromSeconds(60),
            TimeSpan.FromSeconds(heldWarnSeconds), TimeSpan.FromSeconds(stableSeconds), TimeSpan.FromSeconds(60));

    [PostgreSqlFact]
    public async Task OneWorker_LeadsRunsEveryLoopAndGivesTheLockBackAtShutdown()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var log = new ListLogger();
        var loops = new Loops(3);
        using var stopping = new CancellationTokenSource();
        await using var election = new SchedulerLeadership(scratch.ConnectionString, Settings(), log);

        var run = election.RunAsync(loops.Functions, _ => Task.CompletedTask, stopping.Token);
        await Eventually(() => loops.Started.All(count => count == 1), "every loop starts once");
        Assert.True(election.IsLeader);
        Assert.Equal(1, await scratch.LockHoldersAsync());
        Assert.Equal("marketplacehub-scheduler-leader", await scratch.ApplicationNameOfLockHolderAsync());

        await stopping.CancelAsync();
        await run.WaitAsync(Patience);
        Assert.False(election.IsLeader);
        Assert.All(loops.Cancelled, count => Assert.Equal(1, count));
        Assert.Equal(0, await scratch.LockHoldersAsync());
        Assert.Contains(log.Messages, message => message.StartsWith("Scheduler leadership acquired"));
        Assert.Contains(log.Messages, message => message == "Scheduler leadership released");
    }

    [PostgreSqlFact]
    public async Task TwoWorkers_OnlyOneRunsTheLoops()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var first = new Loops(2);
        var second = new Loops(2);
        using var stopping = new CancellationTokenSource();
        await using var electionOne = new SchedulerLeadership(scratch.ConnectionString, Settings(), new ListLogger());
        await using var electionTwo = new SchedulerLeadership(scratch.ConnectionString, Settings(), new ListLogger());
        var runs = new[]
        {
            electionOne.RunAsync(first.Functions, _ => Task.CompletedTask, stopping.Token),
            electionTwo.RunAsync(second.Functions, _ => Task.CompletedTask, stopping.Token)
        };

        await Eventually(() => first.Started.All(count => count == 1) || second.Started.All(count => count == 1), "one worker leads");
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.True(electionOne.IsLeader ^ electionTwo.IsLeader, "exactly one leader");
        var leaderLoops = electionOne.IsLeader ? first : second;
        var followerLoops = electionOne.IsLeader ? second : first;
        Assert.All(leaderLoops.Started, count => Assert.Equal(1, count));
        Assert.All(followerLoops.Started, count => Assert.Equal(0, count));
        Assert.Equal(1, await scratch.LockHoldersAsync());

        await stopping.CancelAsync();
        await Task.WhenAll(runs).WaitAsync(Patience);
        Assert.Equal(0, await scratch.LockHoldersAsync());
    }

    [PostgreSqlFact]
    public async Task WhenTheLeadersConnectionIsKilled_TheOtherWorkerTakesOverWithinSeconds()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var first = new Loops(2);
        var second = new Loops(2);
        var followerLog = new ListLogger();
        using var stopping = new CancellationTokenSource();
        // The first worker is slower to try again, so the other one wins the free lock.
        await using var leading = new SchedulerLeadership(scratch.ConnectionString, Settings(retrySeconds: 1.5), new ListLogger());
        var runLeading = leading.RunAsync(first.Functions, _ => Task.CompletedTask, stopping.Token);
        await Eventually(() => first.Started.All(count => count == 1), "the first worker leads");
        await using var following = new SchedulerLeadership(scratch.ConnectionString, Settings(retrySeconds: 0.1), followerLog);
        var runFollowing = following.RunAsync(second.Functions, _ => Task.CompletedTask, stopping.Token);
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.All(second.Started, count => Assert.Equal(0, count));

        var killedAt = DateTime.UtcNow;
        Assert.Equal(1, await scratch.KillLockHolderAsync());
        await Eventually(() => second.Started.All(count => count == 1), "the other worker takes over");
        var tookOver = DateTime.UtcNow - killedAt;
        Assert.True(tookOver < TimeSpan.FromSeconds(10), $"took {tookOver.TotalSeconds:0.0} s");
        Assert.True(following.IsLeader);
        // The killed leader noticed, stopped its loops and does not lead alongside the new leader.
        await Eventually(() => first.Cancelled.All(count => count == 1), "the old leader's loops stop");
        Assert.False(leading.IsLeader);
        Assert.Equal(1, await scratch.LockHoldersAsync());
        Assert.Contains(followerLog.Messages, message => message.StartsWith("Scheduler leadership acquired after "));

        await stopping.CancelAsync();
        await Task.WhenAll(runLeading, runFollowing).WaitAsync(Patience);
        Assert.Equal(0, await scratch.LockHoldersAsync());
    }

    [PostgreSqlFact]
    public async Task WhenTheLockConnectionDies_TheSameWorkerLeadsAgainWithNewLoops()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var loops = new Loops(2);
        var log = new ListLogger();
        var recoveries = 0;
        using var stopping = new CancellationTokenSource();
        await using var election = new SchedulerLeadership(scratch.ConnectionString, Settings(), log);
        var run = election.RunAsync(loops.Functions, _ => { Interlocked.Increment(ref recoveries); return Task.CompletedTask; }, stopping.Token);
        await Eventually(() => loops.Started.All(count => count == 1), "the worker leads");

        Assert.Equal(1, await scratch.KillLockHolderAsync());
        await Eventually(() => loops.Started.All(count => count == 2), "the same worker leads again");
        Assert.All(loops.Cancelled, count => Assert.Equal(1, count));
        Assert.True(election.IsLeader);
        Assert.Equal(2, recoveries);
        Assert.Contains(log.Messages, message => message.StartsWith("Scheduler leadership lost"));
        Assert.Equal(1, await scratch.LockHoldersAsync());

        await stopping.CancelAsync();
        await run.WaitAsync(Patience);
        Assert.Equal(0, await scratch.LockHoldersAsync());
    }

    [PostgreSqlFact]
    public async Task ALoopThatIgnoresCancellation_DoesNotKeepTheWorkerFromLeadingAgain()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var log = new ListLogger();
        var stubborn = 0;
        var polite = new Loops(1);
        using var stopping = new CancellationTokenSource();
        Func<CancellationToken, Task> ignoresCancellation = async _ => { Interlocked.Increment(ref stubborn); await Task.Delay(TimeSpan.FromSeconds(40)); };
        await using var election = new SchedulerLeadership(scratch.ConnectionString, Settings(graceSeconds: 1), log);
        var run = election.RunAsync([ignoresCancellation, .. polite.Functions], _ => Task.CompletedTask, stopping.Token);
        await Eventually(() => Volatile.Read(ref stubborn) == 1 && polite.Started[0] == 1, "the worker leads");

        Assert.Equal(1, await scratch.KillLockHolderAsync());
        await Eventually(() => polite.Started[0] == 2 && election.IsLeader, "the worker leads again despite the loop that does not stop");
        Assert.Contains(log.Messages, message => message.Contains("did not stop within"));

        await stopping.CancelAsync();
        await run.WaitAsync(Patience);
    }

    [PostgreSqlFact]
    public async Task ALoopThatFails_GivesTheLeadershipUpAndTheLoopsStartAnew()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var failures = 0;
        var polite = new Loops(1);
        using var stopping = new CancellationTokenSource();
        Func<CancellationToken, Task> failsOnce = _ => Interlocked.Increment(ref failures) == 1 ? Task.FromException(new InvalidOperationException("boom")) : Task.Delay(Timeout.Infinite, stopping.Token);
        await using var election = new SchedulerLeadership(scratch.ConnectionString, Settings(), new ListLogger());
        var run = election.RunAsync([failsOnce, .. polite.Functions], _ => Task.CompletedTask, stopping.Token);
        await Eventually(() => polite.Started[0] == 2 && election.IsLeader, "the loops start again after the failed one");
        Assert.Equal(2, Volatile.Read(ref failures));
        await stopping.CancelAsync();
        await run.WaitAsync(Patience);
    }

    [PostgreSqlFact]
    public async Task AnUnreachableDatabase_IsNotLeaderAndEveryTryIsAnswered()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var unreachable = new NpgsqlConnectionStringBuilder(scratch.ConnectionString) { Port = FreePort(), Timeout = 3 }.ConnectionString;
        await using var election = new SchedulerLeadership(unreachable, Settings(), new ListLogger());
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Assert.Equal(LeadershipAttempt.Unavailable, await election.TryAcquireAsync(CancellationToken.None));
            Assert.False(election.IsLeader);
        }
        Assert.False(await election.VerifyAsync(CancellationToken.None));
    }

    [PostgreSqlFact]
    public async Task ARunningElectionToldToStopWhileTheDatabaseIsUnreachable_EndsAtOnce()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        var unreachable = new NpgsqlConnectionStringBuilder(scratch.ConnectionString) { Port = FreePort(), Timeout = 3 }.ConnectionString;
        var loops = new Loops(1);
        using var stopping = new CancellationTokenSource();
        await using var election = new SchedulerLeadership(unreachable, Settings(), new ListLogger());
        var run = election.RunAsync(loops.Functions, _ => Task.CompletedTask, stopping.Token);
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        await stopping.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, loops.Started[0]);
    }

    // The real Worker twice over one database: only the scheduler leader calls the producer; when it stops, the other worker takes
    // over, runs the startup recovery then and keeps scheduling. A single worker produces by the same loop (it calls the producer
    // as soon as it is up).
    [PostgreSqlFact]
    public async Task TwoWorkers_OnlyTheLeaderProducesScheduledJobs_AndTheOtherTakesOverWhenItStops()
    {
        await using var scratch = await ScratchDatabase.CreateAsync(migrate: true);

        var single = new ConcurrentDictionary<string, int>();
        var only = NewWorker(scratch, "single", single);
        await only.StartAsync(CancellationToken.None);
        await Eventually(() => single.Values.Sum() >= 3, "one worker keeps calling the producer");
        await only.StopAsync(CancellationToken.None);
        Assert.Equal(0, await scratch.LockHoldersAsync());

        var calls = new ConcurrentDictionary<string, int>();
        var one = NewWorker(scratch, "one", calls);
        var two = NewWorker(scratch, "two", calls);
        await one.StartAsync(CancellationToken.None);
        await two.StartAsync(CancellationToken.None);
        await Eventually(() => calls.Values.Sum() >= 3, "the leader keeps calling the producer");
        var leader = calls.ContainsKey("one") ? "one" : "two";
        var follower = leader == "one" ? "two" : "one";
        Assert.False(calls.ContainsKey(follower), "the follower produced scheduled jobs while the leader was alive");
        Assert.Equal(1, await scratch.LockHoldersAsync());

        await (leader == "one" ? one : two).StopAsync(CancellationToken.None);
        await Eventually(() => calls.TryGetValue(follower, out var count) && count >= 2, "the other worker takes over and keeps scheduling");
        await (follower == "one" ? one : two).StopAsync(CancellationToken.None);
        Assert.Equal(0, await scratch.LockHoldersAsync());
    }

    private static WorkerService NewWorker(ScratchDatabase scratch, string name, ConcurrentDictionary<string, int> calls, ILogger<WorkerService>? logger = null, Dictionary<string, string?>? settings = null)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(new NpgsqlConnectionStringBuilder(scratch.ConnectionString) { MaxPoolSize = 40 }.ConnectionString).Options;
        var services = new ServiceCollection()
            .AddScoped(_ => new AppDbContext(options))
            .AddSingleton(new TokenHasher(System.Text.Encoding.UTF8.GetBytes("scheduler-leadership-test-key-32-bytes")))
            .AddSingleton(TimeProvider.System)
            .AddScoped<IJobLeaseService>(provider => new JobLeaseService(provider.GetRequiredService<AppDbContext>(), provider.GetRequiredService<TokenHasher>(), TimeProvider.System))
            .AddSingleton<IMarketplaceJobProcessor>(new IdleProcessor())
            .AddSingleton<IScheduledJobProducer>(new CountingProducer(name, calls))
            .BuildServiceProvider();
        var values = new Dictionary<string, string?>
        {
            ["Worker:EnableScheduler"] = "true",
            ["Worker:SchedulerScanSeconds"] = "1",
            ["Worker:Leadership:RetrySeconds"] = "1",
            ["Worker:Leadership:CheckSeconds"] = "1",
            ["Worker:HealthFile"] = Path.Combine(Path.GetTempPath(), $"mh-leadership-{Guid.NewGuid():N}")
        };
        foreach (var (key, value) in settings ?? []) values[key] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new WorkerService(services.GetRequiredService<IServiceScopeFactory>(), logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkerService>.Instance, configuration, new Lifetime());
    }

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < until)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"Not reached within {Patience.TotalSeconds:0} s: {what}");
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    // Loops that run until cancelled, counting their starts and their cancellations.
    private sealed class Loops
    {
        private readonly int[] started;
        private readonly int[] cancelled;

        public Loops(int count)
        {
            started = new int[count];
            cancelled = new int[count];
            Functions = [.. Enumerable.Range(0, count).Select<int, Func<CancellationToken, Task>>(index => async token =>
            {
                Interlocked.Increment(ref started[index]);
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { Interlocked.Increment(ref cancelled[index]); throw; }
            })];
        }

        public IReadOnlyList<Func<CancellationToken, Task>> Functions { get; }
        public IReadOnlyList<int> Started => Snapshot(started);
        public IReadOnlyList<int> Cancelled => Snapshot(cancelled);

        private static int[] Snapshot(int[] counts) => [.. Enumerable.Range(0, counts.Length).Select(index => Volatile.Read(ref counts[index]))];
    }

    private sealed class CountingProducer(string name, ConcurrentDictionary<string, int> calls) : IScheduledJobProducer
    {
        public Task<int> EnqueueDueAsync(CancellationToken cancellationToken)
        {
            calls.AddOrUpdate(name, 1, (_, count) => count + 1);
            return Task.FromResult(0);
        }

        public Task<ServiceResult<Guid>> RunNowAsync(Guid tenantId, Guid connectionId, string resourceType, string correlationId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class IdleProcessor : IMarketplaceJobProcessor
    {
        public Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken, Guid? jobId = null) =>
            throw new NotSupportedException();
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private class ListLogger : ILogger
    {
        private readonly ConcurrentQueue<string> messages = new();
        public IReadOnlyList<string> Messages => [.. messages];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => messages.Enqueue(formatter(state, exception));
    }

    private sealed class ListLogger<T> : ListLogger, ILogger<T>;

    // A database of its own (advisory locks belong to one database), with the migrations when the real worker needs them.
    private sealed class ScratchDatabase : IAsyncDisposable
    {
        private readonly string name;
        private readonly string adminConnectionString;

        private ScratchDatabase(string name, string adminConnectionString, string connectionString)
        {
            this.name = name;
            this.adminConnectionString = adminConnectionString;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<ScratchDatabase> CreateAsync(bool migrate = false)
        {
            var baseConnection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"));
            var name = $"mh_leader_{Guid.NewGuid():N}"[..40];
            var admin = new NpgsqlConnectionStringBuilder(baseConnection.ConnectionString) { Database = "postgres", Pooling = false }.ConnectionString;
            await using (var connection = new NpgsqlConnection(admin))
            {
                await connection.OpenAsync();
                await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
                await create.ExecuteNonQueryAsync();
            }
            var connectionString = new NpgsqlConnectionStringBuilder(baseConnection.ConnectionString) { Database = name }.ConnectionString;
            var scratch = new ScratchDatabase(name, admin, connectionString);
            if (migrate)
            {
                await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options);
                await db.Database.MigrateAsync();
            }
            return scratch;
        }

        public Task<int> LockHoldersAsync() => ScalarAsync<int>(
            "SELECT count(*)::int FROM pg_locks WHERE locktype = 'advisory' AND granted AND database = (SELECT oid FROM pg_database WHERE datname = @name) AND ((classid::bigint << 32) | objid::bigint) = @key");

        public Task<string?> ApplicationNameOfLockHolderAsync() => ScalarAsync<string?>(
            "SELECT a.application_name FROM pg_locks l JOIN pg_stat_activity a USING (pid) WHERE l.locktype = 'advisory' AND l.database = (SELECT oid FROM pg_database WHERE datname = @name) AND ((l.classid::bigint << 32) | l.objid::bigint) = @key");

        // pg_terminate_backend of the session that holds the lock; how many sessions it ended.
        public Task<int> KillLockHolderAsync() => ScalarAsync<int>(
            "SELECT count(pg_terminate_backend(pid))::int FROM pg_locks WHERE locktype = 'advisory' AND granted AND database = (SELECT oid FROM pg_database WHERE datname = @name) AND ((classid::bigint << 32) | objid::bigint) = @key");

        private async Task<T> ScalarAsync<T>(string sql)
        {
            await using var connection = new NpgsqlConnection(adminConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("name", name);
            command.Parameters.AddWithValue("key", SchedulerLeadership.LockKey);
            var value = await command.ExecuteScalarAsync();
            return value is null or DBNull ? default! : (T)value;
        }

        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            await using var connection = new NpgsqlConnection(adminConnectionString);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
