using System.Diagnostics.Metrics;
using System.Reflection;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-002 closing work (phase A): the failure policy and the time budget of every step of SaveHooks.Pipeline are one table
// (SaveHookPolicies). The matrix is a literal here, so changing what a step does when it fails changes this file with it; the steps
// whose policy is more than "the save fails" name the test that shows it, and the ones that have none are listed as gaps (the list
// only shrinks). The budget part: a step over its budget is counted and warned about once a minute.
public sealed class SaveHookPoliciesArchitectureTests
{
    private static readonly (string Step, SaveHookFailure Failure)[] Matrix =
    [
        ("ChangeDetection", SaveHookFailure.Throws),
        ("AppendOnlyGuard", SaveHookFailure.Rejects),
        ("TenantWriteGuard", SaveHookFailure.Rejects),
        ("IntegrationJobMetadataCheck", SaveHookFailure.Rejects),
        ("OrderBuyerTypeCheck", SaveHookFailure.Rejects),
        ("OrderCustomerSearchNameCheck", SaveHookFailure.Rejects),
        ("ReaddressedOfferMarksCheck", SaveHookFailure.Throws),
        ("SyncCursorProgress", SaveHookFailure.Throws),
        ("DataChangeOutbox", SaveHookFailure.Throws),
        ("ReturnCardColumnsBefore", SaveHookFailure.ThrowsInTransactionElseLogged),
        ("ProductModelLinkCapture", SaveHookFailure.Throws),
        ("CatalogListGenerationBump", SaveHookFailure.Throws),
        ("InvoiceProblemCapture", SaveHookFailure.SwallowedAndLogged),
        ("ProductModelLock", SaveHookFailure.Throws),
        ("ProductModelGiveNewCards", SaveHookFailure.Throws),
        ("EntityFrameworkWrite", SaveHookFailure.Throws),
        ("CatalogListGenerationBumpAfter", SaveHookFailure.Throws),
        ("ReturnCardColumnsAfter", SaveHookFailure.ThrowsInTransactionElseLogged),
        ("ProductModelLinkAfterSave", SaveHookFailure.ThrowsInTransactionElseRecordedAsIssue),
        ("ProductModelSettleFresh", SaveHookFailure.Throws),
        ("DeferredModelValuesRefresh", SaveHookFailure.RecordedAsIssue),
        ("InvoiceProblemRecord", SaveHookFailure.SwallowedAndLogged),
        ("GivenModelFieldsForget", SaveHookFailure.Bookkeeping),
        ("ProductModelFreshForget", SaveHookFailure.Bookkeeping),
        ("ModelMirrorReportForget", SaveHookFailure.Bookkeeping),
        ("CommitDeferredModelValuesRefresh", SaveHookFailure.RecordedAsIssue),
        ("CommitInvoiceProblemFlush", SaveHookFailure.SwallowedAndLogged),
        ("InvoiceProblemSavepoints", SaveHookFailure.Bookkeeping),
        ("InvoiceProblemDrop", SaveHookFailure.Bookkeeping),
    ];

    // Steps whose failure policy is more than "the save fails" and that no test shows at work yet (a policy written from the code; a test
    // is the way off this list). ProductModelLinkAfterSave's branch outside a transaction is not shown either: it is covered by the
    // in-transaction test of the same step only.
    private static readonly string[] Gaps = ["DeferredModelValuesRefresh", "CommitDeferredModelValuesRefresh", "CommitInvoiceProblemFlush"];

    [Fact]
    public void Every_step_of_the_pipeline_has_exactly_one_policy_and_the_matrix_is_the_pinned_one()
    {
        Assert.Equal(SaveHooks.Pipeline.Select(x => x.Name), SaveHookPolicies.All.Select(x => x.Step));
        Assert.Equal(Matrix.Select(x => (x.Step, x.Failure)), SaveHookPolicies.All.Select(x => (x.Step, x.Failure)));
        Assert.All(SaveHookPolicies.All, policy =>
        {
            Assert.True(policy.BudgetMs > 0, $"{policy.Step} has no budget");
            Assert.False(string.IsNullOrWhiteSpace(policy.Behaviour), $"{policy.Step} does not say what it does");
        });
        // The write is the one step allowed the longest.
        Assert.Equal(SaveHookPolicies.All.Max(x => x.BudgetMs), SaveHookPolicies.Of("EntityFrameworkWrite").BudgetMs);
    }

    [Fact]
    public void A_policy_that_is_more_than_the_save_failing_names_its_test_or_is_a_listed_gap()
    {
        var notDefault = SaveHookPolicies.All.Where(x => x.Failure is SaveHookFailure.ThrowsInTransactionElseLogged or SaveHookFailure.ThrowsInTransactionElseRecordedAsIssue
            or SaveHookFailure.RecordedAsIssue or SaveHookFailure.SwallowedAndLogged).ToList();
        var uncovered = notDefault.Where(x => x.CoveredBy is null).Select(x => x.Step).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(Gaps.Order(StringComparer.Ordinal), uncovered);
        // A covering test exists (Type.Method of the test project); a renamed test is a stale claim.
        var assembly = typeof(SaveHookPoliciesArchitectureTests).Assembly;
        foreach (var policy in SaveHookPolicies.All.Where(x => x.CoveredBy is not null))
        {
            var parts = policy.CoveredBy!.Split('.');
            var type = assembly.GetTypes().SingleOrDefault(x => x.Name == parts[0]);
            Assert.True(type is not null, $"{policy.Step}: test class {parts[0]} not found");
            Assert.True(type!.GetMethod(parts[1], BindingFlags.Public | BindingFlags.Instance) is not null, $"{policy.Step}: test {policy.CoveredBy} not found");
        }
    }

    // The budget warning: one a minute for each step, the next reporting how many slower runs it did not log.
    [Fact]
    public void A_step_over_its_budget_warns_once_a_minute_and_counts_the_rest()
    {
        SaveHookBudget.Forget();
        var logger = new RecordingLogger();
        const string step = "SaveHookPoliciesArchitectureTests-step";
        Assert.True(SaveHookBudget.Warn(step, TimeSpan.FromMilliseconds(700), 500, 1_000, logger));
        Assert.False(SaveHookBudget.Warn(step, TimeSpan.FromMilliseconds(800), 500, 5_000, logger));
        Assert.False(SaveHookBudget.Warn(step, TimeSpan.FromMilliseconds(900), 500, 30_000, logger));
        Assert.True(SaveHookBudget.Warn(step, TimeSpan.FromMilliseconds(600), 500, 61_001, logger));
        Assert.Equal(2, logger.Messages.Count);
        Assert.Contains("took 700 ms", logger.Messages[0], StringComparison.Ordinal);
        Assert.Contains("(0 slower runs", logger.Messages[0], StringComparison.Ordinal);
        Assert.Contains("(2 slower runs", logger.Messages[1], StringComparison.Ordinal);
        // The message names the step and the times and nothing else.
        Assert.DoesNotContain("tenant", logger.Messages[1], StringComparison.OrdinalIgnoreCase);
        SaveHookBudget.Forget();
    }

    [Fact]
    public void A_run_over_its_budget_is_counted_by_step()
    {
        SaveHookBudget.Forget();
        const string step = "SaveHookPoliciesArchitectureTests-counted";
        var counted = new List<string?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Name == "marketplacehub.persistence.save_hook.over_budget") meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            lock (counted) counted.Add(tags.ToArray().Where(x => x.Key == "hook").Select(x => x.Value as string).SingleOrDefault());
        });
        listener.Start();

        SaveHookBudget.Exceeded(step, TimeSpan.FromSeconds(2), 500, null);

        lock (counted) Assert.Equal(1, counted.Count(x => x == step));
        SaveHookBudget.Forget();
    }

    // The first save of a process pays its cold start: its steps over budget are counted but log no warning; every later save warns.
    [Fact]
    public void The_first_save_of_the_process_counts_but_does_not_warn()
    {
        SaveHookBudget.Forget();
        const string step = "SaveHookPoliciesArchitectureTests-cold";
        var factory = new RecordingLoggerFactory();
        using var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=model-only").UseLoggerFactory(factory).Options);
        var counted = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Name == "marketplacehub.persistence.save_hook.over_budget") meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            if (tags.ToArray().Any(x => x.Key == "hook" && x.Value as string == step)) Interlocked.Increment(ref counted);
        });
        listener.Start();

        db.ColdSave = true;
        SaveHookBudget.Exceeded(step, TimeSpan.FromSeconds(2), 500, db);
        Assert.Equal(1, counted);
        Assert.DoesNotContain(factory.Logger.Messages, x => x.Contains(step, StringComparison.Ordinal));

        db.ColdSave = false;
        SaveHookBudget.Exceeded(step, TimeSpan.FromSeconds(2), 500, db);
        Assert.Equal(2, counted);
        Assert.Contains(factory.Logger.Messages, x => x.Contains(step, StringComparison.Ordinal));
        SaveHookBudget.Forget();
    }

    // Whether a save is the process's first is decided when its first step starts; a second save (here: of the same context) never is.
    [Fact]
    public void Only_one_save_of_the_process_is_its_first()
    {
        using var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=model-only").Options);
        using (SaveHooks.Time(SaveHooks.ChangeDetection, db)) { }
        using (SaveHooks.Time(SaveHooks.ChangeDetection, db)) { }
        Assert.False(db.ColdSave);
        // Another step does not decide it.
        db.ColdSave = true;
        using (SaveHooks.Time(SaveHooks.AppendOnlyGuard, db)) { }
        Assert.True(db.ColdSave);
    }

    // The measurement and the warning run when a step ends, also while the step's own exception is on its way: a logger factory that
    // throws must neither replace that exception nor fail a step that went well.
    private static AppDbContext ContextWithThrowingLogging()
    {
        // Armed once the context exists: EF itself asks the factory for a logger while it builds its services.
        var factory = new ThrowingLoggerFactory();
        var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=model-only").UseLoggerFactory(factory).Options);
        factory.Armed = true;
        return db;
    }

    [Fact]
    public void A_failing_warning_never_fails_a_step_that_went_well()
    {
        SaveHookBudget.Forget();
        using var db = ContextWithThrowingLogging();
        var before = SaveHookBudget.Swallowed;

        using (new SaveHookTiming("SaveHookPoliciesArchitectureTests-throwing-logger", null, db, budgetMs: 0)) Thread.Sleep(2);

        Assert.True(SaveHookBudget.Swallowed > before, "the warning path did not run (or did not fail): the test proves nothing");
        SaveHookBudget.Forget();
    }

    [Fact]
    public void A_failing_warning_never_replaces_the_exception_of_the_step()
    {
        SaveHookBudget.Forget();
        using var db = ContextWithThrowingLogging();
        var before = SaveHookBudget.Swallowed;

        var thrown = Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            using (new SaveHookTiming("SaveHookPoliciesArchitectureTests-throwing-logger", null, db, budgetMs: 0))
            {
                Thread.Sleep(2);
                throw new InvalidOperationException("the step's own failure");
            }
        }));

        Assert.Equal("the step's own failure", thrown.Message);
        Assert.True(SaveHookBudget.Swallowed > before);
        SaveHookBudget.Forget();
    }

    private sealed class ThrowingLoggerFactory : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider) { }

        public bool Armed { get; set; }

        public ILogger CreateLogger(string categoryName) => Armed ? throw new InvalidOperationException("logger factory failure") : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Dispose() { }
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        public RecordingLogger Logger { get; } = new();

        public void AddProvider(ILoggerProvider provider) { }

        public ILogger CreateLogger(string categoryName) => Logger;

        public void Dispose() { }
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
