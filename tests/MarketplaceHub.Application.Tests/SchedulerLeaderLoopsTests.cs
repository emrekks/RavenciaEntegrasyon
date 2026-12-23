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
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopping = new CancellationTokenSource();

        await loops.RecoverAtStartupAsLeaderAsync(stopping.Token);
        var running = loops.RunSchedulerLeadershipAsync([.. Enumerable.Range(1, 3).Select<int, Func<CancellationToken, Task>>(index => async token =>
        {
            started.Add(index);
            if (started.Count == 3) allStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
        })], stopping.Token);
        await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await stopping.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal([1, 2, 3], started.Order());
        Assert.Single(logger.Lines, line => line.StartsWith("Scheduler leadership is off", StringComparison.Ordinal));
        Assert.Single(logger.Lines, line => line.StartsWith("Worker startup recovery completed", StringComparison.Ordinal));

        var (other, otherLogger) = NewLoops(new CountingProducer(0), ("Worker:Leadership:Enabled", "false"));
        await other.RecoverAtStartupAsLeaderAsync(CancellationToken.None);
        Assert.Single(otherLogger.Lines, line => line.StartsWith("Scheduler leadership is off", StringComparison.Ordinal));
    }

    // The due recheck the Worker's due-time wake waits on is the object's own and stays the same object; a pass that enqueued
    // jobs completes the wait that was taken before it. The second pass is held until the stop, so the stop lands inside a pass.
    [Fact]
    public async Task APassThatEnqueuedJobsCompletesTheDueRecheckWaitTakenBeforeIt()
    {
        var producer = new SchedulerLeaderLoopsCharacterizationTests.FakeProducer(new ConcurrentQueue<string>(), 5, SchedulerLeaderLoopsCharacterizationTests.FakeProducer.Hold);
        var (loops, logger) = NewLoops(producer, ("Worker:SchedulerScanSeconds", "1"));
        var signal = loops.DueRecheck;
        Assert.Same(signal, loops.DueRecheck);
        var wait = signal.Current;
        using var stopping = new CancellationTokenSource();

        var loop = loops.RunSchedulerAsync(stopping.Token);
        await wait.WaitAsync(TimeSpan.FromSeconds(30));
        await producer.Held.WaitAsync(TimeSpan.FromSeconds(30));
        await stopping.CancelAsync();
        // Stopped inside a pass: the pass's cancellation is swallowed and the loop returns.
        await loop.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(loop.IsCompletedSuccessfully);
        Assert.Equal(2, producer.Passes);
        Assert.Equal(["Enqueued 5 scheduled integration jobs"], logger.Lines);
        Assert.False(signal.Current.IsCompleted, "a pulse arms a new wait");
    }

    // How the loop ends on a stop depends on where the stop finds it, and both endings are what the loop has always done
    // (RunSchedulerAsync before and after the class split): inside a pass (or between the pass and the wait) the loop sees the
    // stop at its checks and returns; inside the wait between passes Task.Delay throws and the loop ends cancelled. What is
    // guaranteed: it ends promptly and never faults. Here the stop lands at no chosen point.
    [Fact]
    public async Task AStopAtAnyMomentEndsTheLoopPromptly_CompletedOrCancelled_NeverFaulted()
    {
        var producer = new CountingProducer(0);
        var (loops, _) = NewLoops(producer, ("Worker:SchedulerScanSeconds", "30"));
        using var stopping = new CancellationTokenSource();

        var loop = loops.RunSchedulerAsync(stopping.Token);
        await stopping.CancelAsync();
        try { await loop.WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (OperationCanceledException) { }

        Assert.True(loop.IsCompletedSuccessfully || loop.IsCanceled, $"the loop ended {loop.Status}");
        Assert.False(loop.IsFaulted);
    }

    // The policy upkeep with a producer that is not the scheduled job producer (a test double, another host) does nothing and
    // logs nothing; the loop ends with the stop.
    [Fact]
    public async Task ThePolicyUpkeepLeavesAnotherProducerAlone()
    {
        // The loop's last pass is long ago, so its first pass is due at once instead of after five minutes.
        var memory = new PeriodicMemory();
        memory.Record("policy-maintenance", DateTimeOffset.UtcNow.AddDays(-1));
        memory.Use();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producer = new CountingProducer(0);
        var (loops, logger) = NewLoops(producer, asked.SetResult);
        using var stopping = new CancellationTokenSource();
        var loop = loops.RunPolicyMaintenanceAsync(stopping.Token);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await stopping.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(0, producer.Passes);
        Assert.Empty(logger.Lines);
    }

    private static (SchedulerLeaderLoops Loops, ListLogger Logger) NewLoops(IScheduledJobProducer producer, params (string Key, string Value)[] values) =>
        NewLoops(producer, null, values);

    private static (SchedulerLeaderLoops Loops, ListLogger Logger) NewLoops(IScheduledJobProducer producer, Action? producerAsked, params (string Key, string Value)[] values)
    {
        var services = new ServiceCollection()
            .AddSingleton<IJobLeaseService>(new SchedulerLeaderLoopsCharacterizationTests.FakeLeases(new ConcurrentQueue<string>(), reaped: 0))
            .AddTransient(_ =>
            {
                producerAsked?.Invoke();
                return producer;
            })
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
