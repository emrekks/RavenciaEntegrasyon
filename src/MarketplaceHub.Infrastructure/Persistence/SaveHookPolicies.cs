using MarketplaceHub.Infrastructure.Telemetry;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-002 closing work (phase A, 10 Dec 2026): what each step of SaveHooks.Pipeline does when it FAILS, and how long it may take. Both
// were implicit before: the failure policy was three different ones spread over AppDbContext, ReturnCardColumns, InvoiceProblemNotices
// and ProductModelLinks, and the duration histogram had no limit. This is the one table; SaveHookPoliciesArchitectureTests pins it
// against the pipeline (every step has exactly one row, and the matrix itself is a literal there), and names the test that shows each
// non-default policy at work.
internal enum SaveHookFailure
{
    // The step exists to refuse: it throws InvalidOperationException before anything is written (a guard or a check).
    Rejects,
    // A failure fails the save: nothing of it stands, the steps of the failure phase run and the exception reaches the caller.
    Throws,
    // Inside a transaction (the caller's, or the one the save opened) a failure fails the save with it; outside one it is logged and the
    // save goes on (the step's columns are a cache, the repair pass writes them later).
    ThrowsInTransactionElseLogged,
    // Inside a transaction a failure fails the save and rolls its transaction back; outside one it is recorded as an open
    // PRODUCT_MODEL_LINK_FAILED issue and the save stands.
    ThrowsInTransactionElseRecordedAsIssue,
    // After the commit: a failure is recorded as an open PRODUCT_MODEL_LINK_FAILED issue; the commit already stands and the next save or
    // the nightly model scan recomputes what the step would have written.
    RecordedAsIssue,
    // Every failure is swallowed and logged (a warning, at most one a minute for each step): the invoice flow the step reports on never
    // fails because of it.
    SwallowedAndLogged,
    // In-memory bookkeeping that cannot fail on the data (a flag, a list, a counter): the failure phase and the commit hooks only take
    // back or settle what the save held.
    Bookkeeping,
}

// BudgetMs: the longest a run of the step may take before the save logs a warning (SaveHookBudget), an alarm line and nothing more.
// Set 10 Dec 2026 as start values and kept as the standing ones on 21 Dec 2026 (the save-hook-budgets measurement family closed): from
// 18 to 21 Dec, after the 17 Dec ChangeDetection split and the cold-save rule, the API logged no over-budget warning and the worker 6,
// all on 50 ms steps (at most 69 ms, four in the nightly 21:00Z passes), none on a step of 250 ms or more. Live has no exporter for the
// histogram, so the steps' typical times are unknown and a tighter budget would be a guess. CoveredBy: the test that
// shows a non-default policy happening (Type.Method in the test project); null for a policy that has none yet (the gap list of the
// architecture test names them).
internal sealed record SaveHookPolicy(string Step, SaveHookFailure Failure, int BudgetMs, string Behaviour, string? CoveredBy = null);

internal static class SaveHookPolicies
{
    private const int Memory = 50;
    private const int OneQuery = 500;
    private const int Several = 1000;
    private const int Write = 5000;
    // The change detection grows with the rows a context tracks (a worker save may track thousands).
    private const int Tracker = 250;

    public static readonly IReadOnlyList<SaveHookPolicy> All =
    [
        new(SaveHooks.ChangeDetection, SaveHookFailure.Throws, Tracker, "Entity Framework's own change detection, once; a failure (a key conflict) fails the save as it did inside the first guard."),
        new(SaveHooks.AppendOnlyGuard, SaveHookFailure.Rejects, Memory, "Throws before any step has added or changed anything.", "SaveHookTracePostgreSqlTests.AFailedWrite_RunsTheFailureSteps_AndAThrowingGuardRunsNone"),
        new(SaveHooks.TenantWriteGuard, SaveHookFailure.Rejects, Memory,
             "Throws for another tenant's row, or one moved to another tenant, once Database:TenantWriteGuard says enforce; until then it only counts and a failure of its own is counted too.",
             "TenantIsolationChecksPostgreSqlTests.Enforced_a_save_of_another_tenants_row_or_a_moved_row_is_refused_before_anything_is_written"),
        new(SaveHooks.IntegrationJobMetadataCheck, SaveHookFailure.Rejects, Memory, "Throws for a job built without IntegrationJobFactory.New; nothing is filled in.",
             "SaveHookTracePostgreSqlTests.AJobBuiltByHand_IsRefusedBeforeAnyStepHasRun_AndTheFactorysJobIsNot"),
        new(SaveHooks.OrderBuyerTypeCheck, SaveHookFailure.Rejects, Memory, "Throws for an order whose snapshots were written without OrderSnapshots.",
             "OrderBuyerTypeLabelTests.Every_save_of_a_new_order_or_a_changed_snapshot_keeps_the_kind_by_the_rule"),
        new(SaveHooks.OrderCustomerSearchNameCheck, SaveHookFailure.Rejects, Memory, "Throws for an order whose snapshots were written without OrderSnapshots."),
        new(SaveHooks.ReaddressedOfferMarksCheck, SaveHookFailure.Throws, OneQuery, "Reads the tracker only when every writer settled; its fallback (phase F5a) is the old step's one query, and a failure fails the save."),
        new(SaveHooks.SyncCursorProgress, SaveHookFailure.Throws, Memory, "Reads the tracker only."),
        new(SaveHooks.DataChangeOutbox, SaveHookFailure.Throws, Memory, "Adds events to the tracker; a failure fails the save (no event may be missed)."),
        new(SaveHooks.ReturnCardColumnsBefore, SaveHookFailure.ThrowsInTransactionElseLogged, Several, "Two reads; outside a transaction a failure is logged and the claim stays stale until the repair pass.",
             "ReturnCardColumnsPostgreSqlTests.A_failing_hook_never_fails_a_save_outside_a_transaction"),
        new(SaveHooks.ProductModelLinkCapture, SaveHookFailure.Throws, Several, "Reads the changed cards and variants before the write; a failure fails the save."),
        new(SaveHooks.CatalogListGenerationBump, SaveHookFailure.Throws, Memory, "In-process counter of the tenants whose cards the save writes."),
        new(SaveHooks.InvoiceProblemCapture, SaveHookFailure.SwallowedAndLogged, Memory, "A failure is logged and the save goes on without notices.", "InvoiceProblemNoticeFailureLogTests.ANoticeStepThatFailsIsLoggedAndTheCallStillReturns"),
        new(SaveHooks.ProductModelLock, SaveHookFailure.Throws, Several, "Locks the model rows the save gives a field to; a failure fails the save."),
        new(SaveHooks.ProductModelGiveNewCards, SaveHookFailure.Throws, Several, "Gives a new card its model before its insert; a failure fails the save."),
        new(SaveHooks.EntityFrameworkWrite, SaveHookFailure.Throws, Write, "The rows' own write; a failure fails the save."),
        new(SaveHooks.CatalogListGenerationBumpAfter, SaveHookFailure.Throws, Memory, "In-process counter again after the write."),
        new(SaveHooks.ReturnCardColumnsAfter, SaveHookFailure.ThrowsInTransactionElseLogged, Several, "Conditional update of the other claims' columns; outside a transaction a failure is logged.",
             "ReturnCardColumnsPostgreSqlTests.A_failing_hook_never_fails_a_save_outside_a_transaction"),
        new(SaveHooks.ProductModelLinkAfterSave, SaveHookFailure.ThrowsInTransactionElseRecordedAsIssue, Write, "Links cards to their model and writes the model's values; inside a transaction a failure fails the save.",
             "PostgreSqlProductModelValuesTests.ARefreshThatThrowsInTheSave_FailsTheSave_AndNothingStands"),
        new(SaveHooks.ProductModelSettleFresh, SaveHookFailure.Throws, OneQuery, "Settles the own models given to new cards once their rows stand."),
        new(SaveHooks.DeferredModelValuesRefresh, SaveHookFailure.RecordedAsIssue, Several, "Refreshes the derived values of the models deferred inside a transaction; a failure is recorded as an issue."),
        new(SaveHooks.InvoiceProblemRecord, SaveHookFailure.SwallowedAndLogged, Several, "Writes the bell's notices; every failure is swallowed and logged.", "InvoiceProblemNoticeFailureLogTests.ANoticeStepThatFailsIsLoggedAndTheCallStillReturns"),
        new(SaveHooks.GivenModelFieldsForget, SaveHookFailure.Bookkeeping, Memory, "Drops the model fields given for this save."),
        new(SaveHooks.ProductModelFreshForget, SaveHookFailure.Bookkeeping, Memory, "Takes back the own models given to new cards (failure phase)."),
        new(SaveHooks.ModelMirrorReportForget, SaveHookFailure.Bookkeeping, Memory, "Drops what the failed save reported as written to models (failure phase)."),
        new(SaveHooks.CommitDeferredModelValuesRefresh, SaveHookFailure.RecordedAsIssue, Several, "The same refresh, right after a transaction's commit."),
        new(SaveHooks.CommitInvoiceProblemFlush, SaveHookFailure.SwallowedAndLogged, Several, "Writes the notices of the saves made inside the transaction after its commit."),
        new(SaveHooks.InvoiceProblemSavepoints, SaveHookFailure.Bookkeeping, Memory, "Counts pending notices at a savepoint and cuts back to it."),
        new(SaveHooks.InvoiceProblemDrop, SaveHookFailure.Bookkeeping, Memory, "Drops the pending notices of a transaction that ends without its commit."),
    ];

    public static SaveHookPolicy Of(string step) => ByStep.TryGetValue(step, out var policy) ? policy : Default;

    private static readonly Dictionary<string, SaveHookPolicy> ByStep = All.ToDictionary(x => x.Step, StringComparer.Ordinal);

    // A step that is not in the table (the architecture test fails for one) is still measured.
    private static readonly SaveHookPolicy Default = new("?", SaveHookFailure.Throws, Several, "Not in the table.");
}

// A step that ran longer than its budget: one warning a minute for each step (the first at once, the next reporting how many slower runs
// it did not log), and a count in marketplacehub.persistence.save_hook.over_budget for every one. The warning names the step and the
// times only: no row, tenant or value.
internal static class SaveHookBudget
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, RateLimitedLog> Limits = new(StringComparer.Ordinal);
    internal static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);

    // The first save of a process pays its cold start (JIT, Entity Framework's first service and model set-up): 25 of the API's 27
    // AppendOnlyGuard warnings of 10-17 Dec 2026 came 6-10 s after a start, on its first save. Its steps are measured and counted, not warned of.
    private static int firstSaveTaken;

    internal static bool TakeFirstSave() => Interlocked.Exchange(ref firstSaveTaken, 1) == 0;

    public static void Exceeded(string step, TimeSpan elapsed, int budgetMs, AppDbContext? db)
    {
        MarketplaceHubTelemetry.SaveHookOverBudget.Add(1, new KeyValuePair<string, object?>("hook", step));
        if (db is { ColdSave: true }) return;
        var logger = (db?.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance).CreateLogger(typeof(SaveHookBudget));
        Warn(step, elapsed, budgetMs, Environment.TickCount64, logger);
    }

    // nowMs: a monotonic clock in milliseconds (a test passes its own).
    internal static bool Warn(string step, TimeSpan elapsed, int budgetMs, long nowMs, ILogger logger)
    {
        var limit = Limits.GetOrAdd(step, _ => new RateLimitedLog(WarningInterval));
        if (!limit.TryEnter(nowMs, out var unlogged)) return false;
        logger.LogWarning("SaveChanges step {Step} took {ElapsedMs} ms, over its budget of {BudgetMs} ms ({Unlogged} slower runs since the last warning were not logged)",
            step, (long)elapsed.TotalMilliseconds, budgetMs, unlogged);
        return true;
    }

    internal static void Forget() => Limits.Clear();

    // How many times the measurement or the warning itself failed and was swallowed (SaveHookTiming.Dispose): read by tests and by a
    // debugger; the process has no safe place to report it from inside a step's end.
    private static long swallowed;
    public static long Swallowed => Interlocked.Read(ref swallowed);
    internal static void NoteSwallowed() => Interlocked.Increment(ref swallowed);
}
