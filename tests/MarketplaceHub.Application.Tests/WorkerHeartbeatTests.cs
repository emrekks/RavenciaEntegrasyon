using System.Globalization;
using System.Reflection;
using MarketplaceHub.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// The worker's health signal (WorkerHeartbeat, moved out of Worker unchanged): the heartbeat file, the last database contact and
// the watchdog that stops the host. These run without PostgreSQL. The watchdog's tick is at least ten seconds (the stale limit
// is clamped to 30 seconds or more and a third of it is the tick), so the two watchdog cases share one ten-second wait.
// Not covered here: the database-contact-stale branch (it needs the 30 second minimum to pass without a Touch).
public sealed class WorkerHeartbeatTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "heartbeat-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    [Fact]
    public void TouchCreatesTheDirectoryAndWritesAnIsoTimestamp()
    {
        var file = Path.Combine(root, "nested", "beat");
        var logger = new ListLogger();
        var heartbeat = new WorkerHeartbeat(Config(("Worker:HealthFile", file)), logger, new StubLifetime());
        var before = DateTimeOffset.UtcNow;

        heartbeat.Touch();

        var text = File.ReadAllText(file);
        var written = DateTimeOffset.ParseExact(text, "O", CultureInfo.InvariantCulture);
        Assert.InRange(written, before.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Equal(TimeSpan.Zero, written.Offset);
        Assert.Empty(logger.Lines);
    }

    [Fact]
    public void TouchUpdatesTheLastDatabaseContact()
    {
        var heartbeat = new WorkerHeartbeat(Config(("Worker:HealthFile", Path.Combine(root, "beat"))), new ListLogger(), new StubLifetime());
        var first = heartbeat.LastDatabaseContact;
        // The contact is kept in whole milliseconds of the wall clock: wait until it has moved on instead of guessing a sleep.
        SpinWait.SpinUntil(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > first.ToUnixTimeMilliseconds());

        heartbeat.Touch();

        Assert.True(heartbeat.LastDatabaseContact > first);
    }

    [Fact]
    public void AFileThatCannotBeWrittenLogsAWarningKeepsTheContactAndDoesNotThrow()
    {
        Directory.CreateDirectory(root);
        var blocker = Path.Combine(root, "blocker");
        File.WriteAllText(blocker, "a file where a directory is needed");
        var logger = new ListLogger();
        var heartbeat = new WorkerHeartbeat(Config(("Worker:HealthFile", Path.Combine(blocker, "beat"))), logger, new StubLifetime());
        var first = heartbeat.LastDatabaseContact;
        // The contact is kept in whole milliseconds of the wall clock: wait until it has moved on instead of guessing a sleep.
        SpinWait.SpinUntil(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > first.ToUnixTimeMilliseconds());

        heartbeat.Touch();

        var line = Assert.Single(logger.Lines);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal("Worker health heartbeat file could not be updated", line.Message);
        Assert.NotNull(line.Exception);
        Assert.True(heartbeat.LastDatabaseContact > first);
    }

    [Fact]
    public void TheStaleLimitIsClampedBetweenThirtyAndNineHundredSeconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(120), new WorkerHeartbeat(Config(), new ListLogger(), new StubLifetime()).StaleAfter);
        Assert.Equal(TimeSpan.FromSeconds(30), new WorkerHeartbeat(Config(("Worker:HealthStaleAfterSeconds", "1")), new ListLogger(), new StubLifetime()).StaleAfter);
        Assert.Equal(TimeSpan.FromSeconds(900), new WorkerHeartbeat(Config(("Worker:HealthStaleAfterSeconds", "5000")), new ListLogger(), new StubLifetime()).StaleAfter);
    }

    [Fact]
    public async Task TheWorkerRoutesItsHealthFileTouchThroughTheHeartbeat()
    {
        var file = Path.Combine(root, "worker-beat");
        var worker = WorkerGraph.Create(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkerService>.Instance, Config(("Worker:HealthFile", file)), null!);

        ((WorkerHeartbeat)typeof(WorkerService).GetField("heartbeat", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(worker)!).Touch();

        Assert.True(DateTimeOffset.TryParseExact(await File.ReadAllTextAsync(file), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
    }

    // Both cases run their ten-second tick side by side. A dispatcher that stopped turning stops the host with exit code 1
    // and a critical log; a fresh dispatcher and a fresh contact leave the watchdog running (it ends only by cancellation).
    [Fact]
    public async Task TheWatchdogStopsTheHostOnAStaleDispatcherAndLeavesAHealthyWorkerAlone()
    {
        var staleLifetime = new StubLifetime();
        var staleLogger = new ListLogger();
        var stale = new WorkerHeartbeat(Config(("Worker:HealthStaleAfterSeconds", "30")), staleLogger, staleLifetime);
        var healthyLifetime = new StubLifetime();
        var healthy = new WorkerHeartbeat(Config(("Worker:HealthStaleAfterSeconds", "30")), new ListLogger(), healthyLifetime);
        using var cancel = new CancellationTokenSource();
        var previousExitCode = Environment.ExitCode;
        try
        {
            Environment.ExitCode = 0;
            var healthyRun = healthy.RunWatchdogAsync(() => DateTimeOffset.UtcNow, cancel.Token);
            await stale.RunWatchdogAsync(() => DateTimeOffset.UtcNow.AddHours(-1), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(40));

            Assert.Equal(1, Environment.ExitCode);
            Assert.Equal(1, staleLifetime.StopCalls);
            var line = Assert.Single(staleLogger.Lines);
            Assert.Equal(LogLevel.Critical, line.Level);
            Assert.StartsWith("The dispatcher has not turned for ", line.Message);
            Assert.EndsWith(" seconds; stopping so the container can restart", line.Message);

            Assert.Equal(0, healthyLifetime.StopCalls);
            Assert.False(healthyRun.IsCompleted);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => healthyRun);
            Assert.Equal(0, healthyLifetime.StopCalls);
        }
        finally
        {
            Environment.ExitCode = previousExitCode;
        }
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(item => item.Key, item => (string?)item.Value)).Build();

    private sealed class StubLifetime : IHostApplicationLifetime
    {
        public int StopCalls;
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Interlocked.Increment(ref StopCalls);
    }

    private sealed class ListLogger : ILogger<WorkerService>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception), exception));
    }
}
