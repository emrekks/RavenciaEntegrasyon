using System.Collections.Concurrent;
using System.Reflection;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// Pins the scheduler leader's part of the worker before it leaves the Worker class (class split W4): the startup recovery
// (reap first, then the first scheduling pass, the counts in one line, a failure logged and never raised), the leadership
// decision without a lock, the scheduler loop (a pass that enqueued jobs logs the count, asks the due-time wake to read again
// and touches the heartbeat; a failed pass is logged and the loop goes on) and a loop that cannot start (critical line, the
// host is stopped, the error goes on). The worker's members are found on the worker or on one of the objects it holds, so
// the tests read the same before and after the move.
public sealed class SchedulerLeaderLoopsCharacterizationTests
{
    [Fact]
    public async Task TheStartupRecoveryWithoutALock_ReapsThenSchedules_AndLogsBothCounts()
    {
        var calls = new ConcurrentQueue<string>();
        var (worker, logger, _) = NewWorker(new FakeLeases(calls, reaped: 3), new FakeProducer(calls, 4), ("Worker:Leadership:Enabled", "false"));
        var heartbeat = (MarketplaceHub.Worker.WorkerHeartbeat)Find(worker, "heartbeat");
        var healthFile = (string)RegistrationTestHosts.Field(heartbeat, "healthFile")!;
        Assert.False(File.Exists(healthFile));

        await Invoke(worker, "RecoverAtStartupAsLeaderAsync", CancellationToken.None);

        Assert.Equal(["reap", "enqueue"], calls);
        Assert.Equal(
        [
            "Scheduler leadership is off (Worker:Leadership:Enabled=false): this worker runs the scheduler loops without taking a lock",
            "Worker startup recovery completed; reaped 3 expired jobs and enqueued 4 due jobs"
        ], logger.Lines.Select(line => line.Message));
        Assert.All(logger.Lines, line => Assert.Equal(LogLevel.Information, line.Level));
        // The heartbeat was touched: it writes the health file.
        Assert.True(File.Exists(healthFile));
        Assert.Equal(true, Find(worker, "startupRecoveryDone"));
    }

    [Fact]
    public async Task AStartupRecoveryThatFails_IsLoggedAndNotRaised_AndACancelledOneSaysNothing()
    {
        var (failing, failingLog, _) = NewWorker(new FakeLeases(new ConcurrentQueue<string>(), reaped: 0, fail: true), new FakeProducer(new ConcurrentQueue<string>(), 1),
            ("Worker:Leadership:Enabled", "false"));
        await Invoke(failing, "RecoverAtStartupAsLeaderAsync", CancellationToken.None);
        var error = Assert.Single(failingLog.Lines, line => line.Level == LogLevel.Error);
        Assert.Equal("Worker startup recovery failed; normal recovery loops will retry", error.Message);
        Assert.IsType<TimeoutException>(error.Exception);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var (stopped, stoppedLog, _) = NewWorker(new FakeLeases(new ConcurrentQueue<string>(), reaped: 0, cancel: true), new FakeProducer(new ConcurrentQueue<string>(), 1),
            ("Worker:Leadership:Enabled", "false"));
        await Invoke(stopped, "RecoverAtStartupAsLeaderAsync", cancelled.Token);
        Assert.DoesNotContain(stoppedLog.Lines, line => line.Message.Contains("startup recovery", StringComparison.Ordinal));
    }

    // Leadership on, but no PostgreSQL connection string to take the lock on: the worker runs the recovery without a lock.
    [Fact]
    public async Task WithoutAConnectionStringTheLeadershipIsSkipped_AndTheRecoveryRunsAtOnce()
    {
        var calls = new ConcurrentQueue<string>();
        var (worker, logger, _) = NewWorker(new FakeLeases(calls, reaped: 0), new FakeProducer(calls, 0));

        await Invoke(worker, "RecoverAtStartupAsLeaderAsync", CancellationToken.None);

        Assert.Equal(
        [
            "Scheduler leadership needs a PostgreSQL connection string: this worker runs the scheduler loops without taking a lock",
            "Worker startup recovery completed; reaped 0 expired jobs and enqueued 0 due jobs"
        ], logger.Lines.Select(line => line.Message));
        Assert.Equal(["reap", "enqueue"], calls);
    }

    [Fact]
    public async Task ASchedulerPassThatEnqueuedJobs_AsksTheDueWakeToReadAgain_AndAFailedPassDoesNotEndTheLoop()
    {
        var calls = new ConcurrentQueue<string>();
        // First pass: 2 jobs; second: fails; the third is held until the stop.
        var producer = new FakeProducer(calls, 2, FakeProducer.Fail, FakeProducer.Hold);
        var (worker, logger, _) = NewWorker(new FakeLeases(calls, reaped: 0), producer, ("Worker:SchedulerScanSeconds", "1"));
        var dueRecheck = (MarketplaceHub.Worker.JobWakeSignal)Find(worker, "dueRecheck");
        var pulsed = dueRecheck.Current;
        using var stopping = new CancellationTokenSource();

        var loop = worker.SchedulerLoops().Single(entry => entry.Name == "RunSchedulerAsync").Run(stopping.Token);
        await producer.Held.WaitAsync(TimeSpan.FromSeconds(30));
        await stopping.CancelAsync();
        // Stopped inside a pass: the pass's cancellation is swallowed and the loop returns. (Stopped in the wait between passes
        // it ends cancelled instead; both are how the loop has always ended, see SchedulerLeaderLoopsTests.)
        await loop.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(3, calls.Count(call => call == "enqueue"));
        Assert.True(pulsed.IsCompleted, "the pass that enqueued jobs pulses the due recheck");
        Assert.Equal(["Enqueued 2 scheduled integration jobs"], logger.Lines.Where(line => line.Level == LogLevel.Information).Select(line => line.Message));
        var error = Assert.Single(logger.Lines, line => line.Level == LogLevel.Error);
        Assert.Equal("Worker scheduler loop failed", error.Message);
        Assert.True(loop.IsCompletedSuccessfully);
    }

    // A pass that enqueued nothing leaves the due-time wake alone.
    [Fact]
    public async Task ASchedulerPassThatEnqueuedNothing_DoesNotPulseTheDueRecheck()
    {
        var calls = new ConcurrentQueue<string>();
        var producer = new FakeProducer(calls, 0, FakeProducer.Hold);
        var (worker, _, _) = NewWorker(new FakeLeases(calls, reaped: 0), producer, ("Worker:SchedulerScanSeconds", "1"));
        var pulsed = ((MarketplaceHub.Worker.JobWakeSignal)Find(worker, "dueRecheck")).Current;
        using var stopping = new CancellationTokenSource();

        var loop = worker.SchedulerLoops().Single(entry => entry.Name == "RunSchedulerAsync").Run(stopping.Token);
        await producer.Held.WaitAsync(TimeSpan.FromSeconds(30));
        await stopping.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(2, producer.Passes);
        Assert.False(pulsed.IsCompleted);
    }

    // A loop that throws before its first await is a configuration error: the worker logs it as critical, stops the host and
    // lets the error end the worker's run.
    [Fact]
    public async Task ALoopThatCannotStart_StopsTheHost()
    {
        var calls = new ConcurrentQueue<string>();
        var (worker, logger, lifetime) = NewWorker(new FakeLeases(calls, reaped: 0), new FakeProducer(calls, 0), ("Worker:Leadership:Enabled", "false"));
        IReadOnlyList<Func<CancellationToken, Task>> loops = [_ => throw new InvalidOperationException("bad setting")];

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => Invoke(worker, "RunSchedulerLeadershipAsync", loops, CancellationToken.None));

        Assert.Equal("LoopStartFailedException", failure.GetType().Name);
        var critical = Assert.Single(logger.Lines, line => line.Level == LogLevel.Critical);
        Assert.Equal("A scheduler loop could not be started; the worker stops", critical.Message);
        Assert.Equal(1, lifetime.Stops);
    }

    private static (WorkerService Worker, ListLogger Logger, CountingLifetime Lifetime) NewWorker(FakeLeases leases, FakeProducer producer, params (string Key, string Value)[] values)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql().Options;
        var services = new ServiceCollection()
            .AddScoped(_ => new AppDbContext(options))
            .AddSingleton<IJobLeaseService>(leases)
            .AddSingleton<IScheduledJobProducer>(producer)
            .BuildServiceProvider();
        var settings = new Dictionary<string, string?> { ["Worker:HealthFile"] = Path.Combine(Path.GetTempPath(), $"mh-leader-loops-{Guid.NewGuid():N}") };
        foreach (var (key, value) in values) settings[key] = value;
        var logger = new ListLogger();
        var lifetime = new CountingLifetime();
        var worker = WorkerGraph.Create(services.GetRequiredService<IServiceScopeFactory>(), logger, new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), lifetime);
        return (worker, logger, lifetime);
    }

    // A member of the worker, or of an object of the worker's own assembly that the worker holds.
    private static (object Owner, MemberInfo Member) Locate(object worker, string name)
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var owners = new[] { worker }.Concat(worker.GetType().GetFields(all).Select(field => field.GetValue(worker))
            .Where(value => value is not null && value.GetType().Assembly == typeof(WorkerService).Assembly).Cast<object>());
        foreach (var owner in owners)
        {
            if (owner.GetType().GetField(name, all) is { } field) return (owner, field);
            if (owner.GetType().GetMethod(name, all) is { } method) return (owner, method);
        }
        throw new InvalidOperationException($"Neither the worker nor an object it holds has {name}.");
    }

    private static object Find(object worker, string name)
    {
        var (owner, member) = Locate(worker, name);
        return ((FieldInfo)member).GetValue(owner)!;
    }

    private static Task Invoke(object worker, string name, params object[] arguments)
    {
        var (owner, member) = Locate(worker, name);
        try { return (Task)((MethodInfo)member).Invoke(owner, arguments)!; }
        catch (TargetInvocationException exception) { return Task.FromException(exception.InnerException!); }
    }

    internal sealed class FakeLeases(ConcurrentQueue<string> calls, int reaped, bool fail = false, bool cancel = false) : IJobLeaseService
    {
        public Task<LeasedJob?> TryLeaseAsync(TimeSpan leaseDuration, int? maximumPriority, int? minimumPriority, CancellationToken cancellationToken,
            string? onlyJobType = null, Guid? onlyJobId = null, string[]? includedJobTypes = null, string[]? excludedJobTypes = null,
            JobQuotaHold? quotaHold = null, JobFairness? fairness = null, JobBulkhead? bulkhead = null, JobAttemptStart? attemptStart = null,
            JobConnectionCap? connectionCap = null, JobDeferral? deferral = null, JobQuotaPark? quotaPark = null, JobLaneSlots? laneSlots = null) => Task.FromResult<LeasedJob?>(null);

        public Task<bool> HeartbeatAsync(Guid tenantId, Guid jobId, string leaseToken, TimeSpan extension, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> CompleteAsync(Guid jobId, string leaseToken, JobExecutionResult result, CancellationToken cancellationToken, JobAttemptRun? run = null) => Task.FromResult(true);
        public Task<bool> ReleaseAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> ParkForQuotaAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<int> ReapExpiredAsync(CancellationToken cancellationToken)
        {
            calls.Enqueue("reap");
            if (cancel) cancellationToken.ThrowIfCancellationRequested();
            return fail ? Task.FromException<int>(new TimeoutException("database unreachable")) : Task.FromResult(reaped);
        }
    }

    // Answers each pass with the next count (the last one repeats); -1 fails the pass.
    // Answers each pass with the next count (the last one repeats); Fail fails the pass; Hold keeps the pass running until the
    // stop and then ends it with the stop's cancellation, so a test knows exactly where the loop is when it stops it.
    internal sealed class FakeProducer(ConcurrentQueue<string> calls, params int[] counts) : IScheduledJobProducer
    {
        public const int Fail = -1;
        public const int Hold = -2;
        private readonly TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int pass;

        public int Passes => Volatile.Read(ref pass);

        // Completes when a pass is being held.
        public Task Held => held.Task;

        public async Task<int> EnqueueDueAsync(CancellationToken cancellationToken)
        {
            calls.Enqueue("enqueue");
            var count = counts[Math.Min(Interlocked.Increment(ref pass) - 1, counts.Length - 1)];
            if (count == Fail) throw new InvalidOperationException("scheduler pass failed");
            if (count != Hold) return count;
            held.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public Task<ServiceResult<Guid>> RunNowAsync(Guid tenantId, Guid connectionId, string resourceType, string correlationId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    internal sealed class CountingLifetime : IHostApplicationLifetime
    {
        private int stops;
        public int Stops => Volatile.Read(ref stops);
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Interlocked.Increment(ref stops);
    }

    internal sealed class ListLogger : ILogger<WorkerService>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> lines = new();
        public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Lines => [.. lines];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => lines.Enqueue((logLevel, formatter(state, exception), exception));
    }
}
