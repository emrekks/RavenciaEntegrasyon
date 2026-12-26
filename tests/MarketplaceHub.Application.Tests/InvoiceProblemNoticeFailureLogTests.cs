using System.Collections.Concurrent;
using System.Data.Common;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Xunit;
using State = MarketplaceHub.Application.InvoiceProblemNoticePolicy.State;

namespace MarketplaceHub.Application.Tests;

// ARC-002 / COD-001 (audit 6 Dec 2026): the bell's invoice problem notices swallowed every failure without a trace. They
// still never fail the invoice flow, but each swallowed failure is now a warning, at most one a minute for each step; and
// the synchronous SaveChanges runs the one save path instead of a hand-kept copy of it. No database is needed here: the
// connection is refused before it opens. The warnings are rate-limited process-wide: the class runs in the collection of
// the PostgreSQL notice tests that break a notice on purpose, never beside them.
[Collection("postgres-integration")]
public sealed class InvoiceProblemNoticeFailureLogTests
{
    [Fact]
    public void ARepeatedFailureIsLoggedOnceAMinuteAndTheNextWarningCountsTheOnesBetween()
    {
        var log = new RateLimitedLog(TimeSpan.FromMinutes(1));
        Assert.True(log.TryEnter(1_000, out var unlogged));
        Assert.Equal(0, unlogged);
        Assert.False(log.TryEnter(2_000, out _));
        Assert.False(log.TryEnter(60_999, out _));
        Assert.True(log.TryEnter(61_000, out unlogged));
        Assert.Equal(2, unlogged);
        Assert.False(log.TryEnter(61_001, out _));
        Assert.True(log.TryEnter(200_000, out unlogged));
        Assert.Equal(1, unlogged);
    }

    // The notice of a refusal "no invoice needed" (the reads of its earlier sends and of its order fail) and its write (the database refuses): the call
    // returns as before, and each failing step leaves one warning; the same steps failing again within the minute do not.
    [Fact]
    public async Task ANoticeStepThatFailsIsLoggedAndTheCallStillReturns()
    {
        InvoiceProblemNotices.ResetFailureLogs();
        var logs = new CapturedLogs();
        await using var db = RefusedContext(logs);
        var change = new InvoiceProblemNotices.Change(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), State.CreationRefused,
            InvoiceStatus.Rejected, InvoiceNoInvoiceDuePolicy.CancelledCode, null, [], EnteredProblem: true);

        // The second one carries a provider reference: its earlier sends are not read, its order is (the first is an unknown result by then).
        var referenced = change with { InvoiceId = Guid.CreateVersion7(), ExternalReference = "reference" };

        await InvoiceProblemNotices.RecordAsync(db, [change, referenced]);

        Assert.Equal(new[] { InvoiceProblemNotices.EarlierSendsStep, InvoiceProblemNotices.NoInvoiceDueStep, InvoiceProblemNotices.WriteStep }.Order(StringComparer.Ordinal),
            logs.Warnings.Select(x => StepOf(x.Message)).Order(StringComparer.Ordinal));
        Assert.All(logs.Warnings, x => Assert.IsType<InvalidOperationException>(x.Exception));

        await InvoiceProblemNotices.RecordAsync(db, [change, referenced]);
        Assert.Equal(3, logs.Warnings.Count);
    }

    // The earlier sends cannot be read: a refusal is then announced as an unknown result, and an open notice of that result stays open.
    [Fact]
    public async Task EarlierSendsThatCannotBeRead_LeaveTheResultUnknown()
    {
        InvoiceProblemNotices.ResetFailureLogs();
        await using var db = RefusedContext(new CapturedLogs());
        var closing = new InvoiceProblemNoticePolicy.Closing("t", "m", PanelNotificationSeverities.Success);
        var change = new InvoiceProblemNotices.Change(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), State.CreationRefused,
            InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED", null, [(State.ResultUnknown, closing), (State.DeliveryFailed, closing)], EnteredProblem: true);

        var announced = await InvoiceProblemNotices.WithEarlierSendsAsync(db, change);

        Assert.Equal(State.ResultUnknown, announced.Raise);
        Assert.Equal([State.DeliveryFailed], announced.Close.Select(close => close.Item1));
    }

    // Before: SaveChanges(bool) was its own copy of the save (EF's synchronous save, its synchronous interceptors). Now it
    // runs SaveChangesAsync: the guards run (a job without its metadata is refused) and the save reaches EF's asynchronous path.
    [Fact]
    public void TheSynchronousSaveRunsTheAsynchronousSavePath()
    {
        var seen = new ConcurrentQueue<string>();
        using var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=never-opened")
            .AddInterceptors(new StopAtSave(seen)).Options);
        var job = new IntegrationJob { Id = Guid.CreateVersion7(), TenantId = Guid.CreateVersion7(), JobType = "PRODUCT_SYNC", PayloadJson = "{}", PayloadHash = "h", JobDedupKey = "d", EffectIdempotencyKey = "e", CorrelationId = "c" };
        db.IntegrationJobs.Add(job);

        // The guards of the one save path run for the synchronous save too: a job built by hand, without its metadata, is refused before EF is reached.
        Assert.Throws<InvalidOperationException>(() => db.SaveChanges());
        Assert.Empty(seen);
        Assert.Equal("jobs", job.ResourceType);

        // With its metadata the save goes on and reaches EF's asynchronous path (what this test is about).
        job.Stamped();
        Assert.Equal("stopped", Assert.Throws<SaveStopped>(() => db.SaveChanges()).Message);
        Assert.Equal(["async"], seen.ToArray());
        Assert.Equal("products", job.ResourceType);
    }

    private static string StepOf(string message) =>
        message.Split(' ')[message.Split(' ').ToList().IndexOf("step") + 1];

    private static AppDbContext RefusedContext(CapturedLogs logs) =>
        TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=never-opened")
            .UseLoggerFactory(logs.Factory).AddInterceptors(new RefuseConnection()).Options);

    private sealed class RefuseConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("connection refused by the test");

        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
            throw new InvalidOperationException("connection refused by the test");
    }

    private sealed class SaveStopped() : Exception("stopped");

    private sealed class StopAtSave(ConcurrentQueue<string> seen) : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            seen.Enqueue("sync");
            throw new SaveStopped();
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            seen.Enqueue("async");
            throw new SaveStopped();
        }
    }

    // The warnings InvoiceProblemNotices writes (EF's own log lines are left out).
    internal sealed class CapturedLogs
    {
        private readonly ConcurrentQueue<(string Message, Exception? Exception)> warnings = new();

        public CapturedLogs() => Factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(new Provider(warnings)));

        public ILoggerFactory Factory { get; }

        public List<(string Message, Exception? Exception)> Warnings => [.. warnings];

        private sealed class Provider(ConcurrentQueue<(string, Exception?)> warnings) : ILoggerProvider
        {
            public ILogger CreateLogger(string categoryName) => new Logger(categoryName == typeof(InvoiceProblemNotices).FullName ? warnings : null);
            public void Dispose() { }
        }

        private sealed class Logger(ConcurrentQueue<(string, Exception?)>? warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => warnings is not null;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (warnings is not null && logLevel == LogLevel.Warning) warnings.Enqueue((formatter(state, exception), exception));
            }
        }
    }
}
