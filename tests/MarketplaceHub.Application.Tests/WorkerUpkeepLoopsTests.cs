using System.Collections.Concurrent;
using System.Reflection;
using MarketplaceHub.Application;
using MarketplaceHub.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// The upkeep loops (WorkerUpkeepLoops) and the periodic loop under them (WorkerPeriodic), built directly, without a Worker.
// The failure line and loop name of every upkeep loop are pinned through the worker in WorkerUpkeepLoopsCharacterizationTests.
public sealed class WorkerUpkeepLoopsTests
{
    // A webhook upkeep pass reactivates the passive webhooks and retries the connections' webhooks, one line for each count.
    [Fact]
    public async Task AWebhookUpkeepPassLogsWhatItReactivatedAndRetried()
    {
        var logger = new ListLogger();
        var notifications = DispatchProxy.Create<IInstantNotificationService, CountingNotifications>();
        var services = new ServiceCollection().AddSingleton(notifications).BuildServiceProvider();
        var upkeep = new WorkerUpkeepLoops(services.GetRequiredService<IServiceScopeFactory>(), logger, new ConfigurationBuilder().Build());
        var memory = new PeriodicMemory();
        memory.Use();
        memory.Record("webhook-upkeep", DateTimeOffset.UtcNow - TimeSpan.FromDays(2));
        using var stopping = new CancellationTokenSource();

        var loop = upkeep.RunWebhookUpkeepAsync(stopping.Token);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (logger.Lines.Count < 2 && DateTime.UtcNow < until) await Task.Delay(10);
        await stopping.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["Reactivated 2 passive marketplace webhook(s)", "Closed or reopened 3 webhook(s) of passive or reactivated connections"],
            logger.Lines.Select(line => line.Message));
        Assert.All(logger.Lines, line => Assert.Equal(LogLevel.Information, line.Level));
        Assert.Equal(["ReactivatePassiveAsync", "RetryConnectionWebhooksAsync"], ((CountingNotifications)(object)notifications).Calls);
        Assert.True(loop.IsCompletedSuccessfully);
    }

    [Fact]
    public void TheJobRetentionStepsCoverEveryStepTheToleratedOneIncluded()
    {
        Assert.Equal(18, WorkerUpkeepLoops.JobRetentionSteps.Count);
        Assert.Equal(WorkerUpkeepLoops.JobRetentionSteps.Count, WorkerUpkeepLoops.JobRetentionSteps.Distinct(StringComparer.Ordinal).Count());
        Assert.Subset(WorkerUpkeepLoops.JobRetentionSteps.ToHashSet(StringComparer.Ordinal), WorkerUpkeepLoops.TolerantJobRetentionSteps.ToHashSet(StringComparer.Ordinal));
    }

    // Without a first-pass delay the first pass comes one period after the start, not at once.
    [Fact]
    public async Task APeriodicLoopWithoutAFirstPassDelayWaitsOnePeriodFirst()
    {
        var passes = 0;
        using var stopping = new CancellationTokenSource();
        var started = DateTime.UtcNow;
        var firstPassAt = DateTime.MaxValue;
        var loop = WorkerPeriodic.RunPeriodicAsync(null, TimeSpan.FromMilliseconds(300), _ =>
        {
            if (Interlocked.Increment(ref passes) == 1) firstPassAt = DateTime.UtcNow;
            stopping.Cancel();
            return Task.CompletedTask;
        }, _ => { }, stopping.Token);

        await loop.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, passes);
        Assert.True(firstPassAt - started >= TimeSpan.FromMilliseconds(250), $"first pass after {(firstPassAt - started).TotalMilliseconds} ms");
        Assert.True(loop.IsCompletedSuccessfully);
    }

    // A pass cancelled by the shutdown is not remembered as a pass: the next leadership still runs the loop when it is due.
    [Fact]
    public async Task APassCancelledByTheShutdownIsNotRemembered()
    {
        var memory = new PeriodicMemory();
        memory.Use();
        using var stopping = new CancellationTokenSource();
        var loop = WorkerPeriodic.RunPeriodicAsync(TimeSpan.Zero, TimeSpan.FromHours(1), async token =>
        {
            await stopping.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
        }, _ => throw new InvalidOperationException("not a failure"), stopping.Token, "cancelled-pass");

        await loop.WaitAsync(TimeSpan.FromSeconds(10));

        // Never passed: a restart counts from the loop's first start (its first-pass wait of zero is over), not from a pass an
        // hour away.
        Assert.Equal(TimeSpan.Zero, memory.Remaining("cancelled-pass", TimeSpan.Zero, TimeSpan.FromHours(1), DateTimeOffset.UtcNow));
        Assert.True(loop.IsCompletedSuccessfully);
    }

    public class CountingNotifications : DispatchProxy
    {
        public ConcurrentQueue<string> Calls { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Enqueue(targetMethod!.Name);
            return targetMethod.Name switch
            {
                nameof(IInstantNotificationService.ReactivatePassiveAsync) => Task.FromResult(2),
                nameof(IInstantNotificationService.RetryConnectionWebhooksAsync) => Task.FromResult(3),
                _ => throw new NotSupportedException(targetMethod.Name)
            };
        }
    }

    private sealed class ListLogger : ILogger<WorkerService>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> lines = new();
        public IReadOnlyList<(LogLevel Level, string Message)> Lines => [.. lines];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => lines.Enqueue((logLevel, formatter(state, exception)));
    }
}
