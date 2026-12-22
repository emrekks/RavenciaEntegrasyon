using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// Pins the nine upkeep loops of the scheduler leader before they leave the Worker class (class split W1): each loop's
// name under which its timing is remembered, the service its pass resolves first, and the error line a failed pass
// writes. Every loop is marked overdue in the periodic memory, so a loop whose name changed would wait for its first-pass
// delay (minutes) and the test would time out. The passes run with no services registered, so each one fails at once.
public sealed class WorkerUpkeepLoopsCharacterizationTests
{
    public static TheoryData<string, string, string, string> UpkeepLoops => new()
    {
        { "RunJobRetentionAsync", "job-retention", "JobRetentionService", "Job retention pass failed" },
        { "RunIssueRetentionAsync", "issue-retention", "OperationalIssueRetentionService", "Issue retention pass failed" },
        { "RunIssueSyncAsync", "issue-sync", "OperationalIssueSync", "Issue sync pass failed" },
        { "RunWebhookUpkeepAsync", "webhook-upkeep", "IInstantNotificationService", "Webhook upkeep pass failed" },
        { "RunExternalEffectSweepAsync", "external-effect-sweep", "ExternalEffectSweep", "External effect sweep failed" },
        { "RunJobFailureAlertsAsync", "job-failure-alerts", "AppDbContext", "Job failure alert pass failed" },
        { "RunPushNotificationsAsync", "push-notifications", "PushSender", "Push notification pass failed" },
        { "RunProductModelScanAsync", "product-model-scan", "AppDbContext", "Product model scan failed" },
        { "RunReturnCardColumnsRepairAsync", "return-card-columns", "AppDbContext", "Return card columns repair failed" },
        { "RunProductWarrantyRepairAsync", "product-warranty", "AppDbContext", "Product warranty check failed" },
    };

    [Theory]
    [MemberData(nameof(UpkeepLoops))]
    public async Task AnOverdueUpkeepLoopRunsAtOnceAndLogsAFailedPassUnderItsOwnMessage(string method, string loopName, string firstService, string failure)
    {
        var logger = new ListLogger();
        var worker = WorkerGraph.Create(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), logger,
            new ConfigurationBuilder().Build(), null!);
        var run = worker.SchedulerLoops().Single(loop => loop.Name == method).Run;
        var memory = new MarketplaceHub.Worker.PeriodicMemory();
        memory.Use();
        memory.Record(loopName, DateTimeOffset.UtcNow - TimeSpan.FromDays(2));
        using var stopping = new CancellationTokenSource();

        var loop = run(stopping.Token);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!logger.Lines.Any(line => line.Level == LogLevel.Error) && DateTime.UtcNow < until) await Task.Delay(10);
        await stopping.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10));

        var error = Assert.Single(logger.Lines, line => line.Level == LogLevel.Error);
        Assert.Equal(failure, error.Message);
        Assert.IsType<InvalidOperationException>(error.Exception);
        Assert.Contains(firstService, error.Exception!.Message, StringComparison.Ordinal);
        Assert.True(loop.IsCompletedSuccessfully);
        // The failed pass is remembered under the loop's name, so a restarted leadership does not run it again at once.
        Assert.True(memory.Remaining(loopName, null, TimeSpan.FromDays(1), DateTimeOffset.UtcNow) > TimeSpan.FromHours(23));
    }

    // The job retention loop reads its five history periods once, at loop start, before any pass.
    [Fact]
    public async Task TheJobRetentionLoopNamesEachHistoryTablesPeriodAtStart()
    {
        var logger = new ListLogger();
        var worker = WorkerGraph.Create(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), logger,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [MarketplaceHub.Infrastructure.Persistence.HistoryRetentionPolicy.SettingName(MarketplaceHub.Infrastructure.Persistence.HistoryRetentionPolicy.AuditLogs)] = "abc",
                [MarketplaceHub.Infrastructure.Persistence.HistoryRetentionPolicy.SettingName(MarketplaceHub.Infrastructure.Persistence.HistoryRetentionPolicy.AiUsageLogs)] = MarketplaceHub.Infrastructure.Persistence.HistoryRetentionPolicy.NeverPurge,
            }).Build(), null!);
        using var stopping = new CancellationTokenSource();
        new MarketplaceHub.Worker.PeriodicMemory().Use();

        var loop = worker.SchedulerLoops().Single(entry => entry.Name == "RunJobRetentionAsync").Run(stopping.Token);
        await stopping.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(10));

        var history = logger.Lines.Where(line => line.Message.StartsWith("History retention: ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(5, history.Length);
        Assert.Equal(LogLevel.Error, history[0].Level);
        Assert.EndsWith("is kept forever", history[0].Message, StringComparison.Ordinal);
        Assert.Equal(LogLevel.Information, history[1].Level);
        Assert.EndsWith("is kept forever", history[1].Message, StringComparison.Ordinal);
        Assert.Equal("History retention: inventory.channel_price_history keeps 730 days", history[2].Message);
        Assert.Equal("History retention: catalog.product_change_entries keeps 730 days", history[3].Message);
        // The order status history has no default period: kept forever unless the owner sets one.
        Assert.Equal("History retention: sales.order_status_history is kept forever", history[4].Message);
        Assert.True(loop.IsCompletedSuccessfully);
    }

    private sealed class ListLogger : ILogger<WorkerService>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> lines = new();
        public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Lines => [.. lines];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => lines.Enqueue((logLevel, formatter(state, exception), exception));
    }
}
