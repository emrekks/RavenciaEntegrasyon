using System.Collections.Concurrent;
using MarketplaceHub.Application;
using MarketplaceHub.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The scheduler leader loops (SchedulerLeaderLoops, class split W4) built directly, without a Worker. What the Worker sees of
// them (startup recovery lines and counts, the scheduler loop, a loop that cannot start) is pinned through the worker in
// SchedulerLeaderLoopsCharacterizationTests.
public sealed class SchedulerLeaderLoopsTests
{
    // The leadership is decided once per object: the startup recovery and the later loop start share it, and log it once.
    // A second object (a second worker in the same process, as the two-worker tests run) decides its own.
    [Fact]
    public async Task TheLeadershipIsDecidedOncePerObject_AndEveryLoopIsStartedWithoutALockWhenItIsOff()
    {
        var (loops, logger) = NewLoops(new CountingProducer(0), ("Worker:Leadership:Enabled", "false"));
        var started = new ConcurrentBag<int>();
        using var stopping = new CancellationTokenSource();

        await loops.RecoverAtStartupAsLeaderAsync(stopping.Token);
        var running = loops.RunSchedulerLeadershipAsync([.. Enumerable.Range(1, 3).Select<int, Func<CancellationToken, Task>>(index => async token =>
        {
            started.Add(index);
            await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
        })], stopping.Token);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (started.Count < 3 && DateTime.UtcNow < until) await Task.Delay(10);
        await stopping.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([1, 2, 3], started.Order());
        Assert.Single(logger.Lines, line => line.StartsWith("Scheduler leadership is off", StringComparison.Ordinal));
        Assert.Single(logger.Lines, line => line.StartsWith("Worker startup recovery completed", StringComparison.Ordinal));

        var (other, otherLogger) = NewLoops(new CountingProducer(0), ("Worker:Leadership:Enabled", "false"));
        await other.RecoverAtStartupAsLeaderAsync(CancellationToken.None);
        Assert.Single(otherLogger.Lines, line => line.StartsWith("Scheduler leadership is off", StringComparison.Ordinal));
    }

    // The due recheck the Worker's due-time wake waits on is the object's own and stays the same object; a pass that enqueued
    // jobs completes the wait that was taken before it.
    [Fact]
    public async Task APassThatEnqueuedJobsCompletesTheDueRecheckWaitTakenBeforeIt()
    {
        var producer = new CountingProducer(5);
        var (loops, logger) = NewLoops(producer, ("Worker:SchedulerScanSeconds", "30"));
        var signal = loops.DueRecheck;
        Assert.Same(signal, loops.DueRecheck);
        var wait = signal.Current;
        using var stopping = new CancellationTokenSource();

        var loop = loops.RunSchedulerAsync(stopping.Token);
        await wait.WaitAsync(TimeSpan.FromSeconds(10));
        await stopping.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(1, producer.Passes);
        Assert.Equal(["Enqueued 5 scheduled integration jobs"], logger.Lines);
        Assert.False(signal.Current.IsCompleted, "a pulse arms a new wait");
    }

    // The policy upkeep with a producer that is not the scheduled job producer (a test double, another host) does nothing and
    // logs nothing; the loop ends with the stop.
    [Fact]
    public async Task ThePolicyUpkeepLeavesAnotherProducerAlone()
    {
        var (loops, logger) = NewLoops(new CountingProducer(0));
        using var stopping = new CancellationTokenSource();
        var loop = loops.RunPolicyMaintenanceAsync(stopping.Token);
        await stopping.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(logger.Lines);
    }

    private static (SchedulerLeaderLoops Loops, ListLogger Logger) NewLoops(CountingProducer producer, params (string Key, string Value)[] values)
    {
        var services = new ServiceCollection()
            .AddSingleton<IJobLeaseService>(new SchedulerLeaderLoopsCharacterizationTests.FakeLeases(new ConcurrentQueue<string>(), reaped: 0))
            .AddSingleton<IScheduledJobProducer>(producer)
            .BuildServiceProvider();
        var settings = new Dictionary<string, string?> { ["Worker:HealthFile"] = Path.Combine(Path.GetTempPath(), $"mh-leader-loops-{Guid.NewGuid():N}") };
        foreach (var (key, value) in values) settings[key] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var logger = new ListLogger();
        var lifetime = new SchedulerLeaderLoopsCharacterizationTests.CountingLifetime();
        var heartbeat = new WorkerHeartbeat(configuration, logger, lifetime);
        return (new SchedulerLeaderLoops(services.GetRequiredService<IServiceScopeFactory>(), logger, configuration, lifetime, heartbeat), logger);
    }

    private sealed class CountingProducer(int count) : IScheduledJobProducer
    {
        private int passes;
        public int Passes => Volatile.Read(ref passes);

        public Task<int> EnqueueDueAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref passes);
            return Task.FromResult(count);
        }

        public Task<ServiceResult<Guid>> RunNowAsync(Guid tenantId, Guid connectionId, string resourceType, string correlationId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class ListLogger : ILogger<MarketplaceHub.Worker.Worker>
    {
        private readonly ConcurrentQueue<string> lines = new();
        public IReadOnlyList<string> Lines => [.. lines];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => lines.Enqueue(formatter(state, exception));
    }
}
