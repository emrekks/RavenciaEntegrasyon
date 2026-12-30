using System.Diagnostics;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Telemetry;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-002 (audit 6 Dec 2026, big job 7 phase F0): the one inventory of what AppDbContext.SaveChangesAsync does besides
// writing the saved rows. Every step has a name, the entity types whose tracker entries trigger it, and the side effect
// it has. SaveChangesAsync calls each step as `using (SaveHooks.Time(SaveHooks.<Name>, this))` in exactly the order of
// Pipeline (SaveHooksArchitectureTests reads the method and fails when a step is added, removed or moved without this
// list changing, and when a hook starts reading a type this list does not name). The timing feeds the histogram
// marketplacehub.persistence.save_hook.duration (one tag, the step name; its count is the number of calls) and is compared with the
// step's budget (SaveHookPolicies: a rate-limited warning and the counter save_hook.over_budget); it costs two clock reads per step.
// Steps have been moved out of SaveChanges one by one (big job 7, F2 to F4: the job metadata, the buyer type, the customer search
// name now follow where they are written and a check remains here; F5a: the writer that re-addresses a variant link clears its offers'
// sent marks before its save and the save checks it, still settling a link no writer did); the table in docs/ISLEYIS-KILAVUZU.md
// follows this list, and SaveHookPolicies has each step's failure policy and time budget.
internal enum SaveHookPhase
{
    // Before the save, outside its transaction: reads or changes the tracked entries (the order below is the order they run in).
    BeforeSave,
    // Around the save's own transaction: the model rows are locked and given to new cards before the rows are written.
    BeforeWrite,
    // The Entity Framework write itself (a marker, not a hook: its time next to the hooks' shows what they cost).
    Write,
    // After the write: still in the save's transaction (when it opened one) or after it.
    AfterWrite,
    // After the write and the commit of the transaction the save opened: nothing here is inside a transaction of this save.
    AfterCommit,
    // The save failed: the entries it touched are put back.
    OnFailure,
    // After any commit of a transaction of this context (CommitHookTransaction), not only a save's.
    OnCommit,
}

internal sealed record SaveHookStep(string Name, SaveHookPhase Phase, string Source, Type[] Triggers, string Condition, string SideEffect, bool Timed = true);

// A step with a side effect that stays in the save: why, and the test that pins it (SaveHooks.KeptInSave).
internal sealed record SaveHookRationale(string Step, string KeptBecause, string PinnedBy);

internal static class SaveHooks
{
    public const string ChangeDetection = nameof(ChangeDetection);
    public const string ReaddressedOfferMarksCheck = nameof(ReaddressedOfferMarksCheck);
    public const string SyncCursorProgress = nameof(SyncCursorProgress);
    public const string IntegrationJobMetadataCheck = nameof(IntegrationJobMetadataCheck);
    public const string OrderBuyerTypeCheck = nameof(OrderBuyerTypeCheck);
    public const string OrderCustomerSearchNameCheck = nameof(OrderCustomerSearchNameCheck);
    public const string DataChangeOutbox = nameof(DataChangeOutbox);
    public const string AppendOnlyGuard = nameof(AppendOnlyGuard);
    public const string TenantWriteGuard = nameof(TenantWriteGuard);
    public const string ReturnCardColumnsBefore = nameof(ReturnCardColumnsBefore);
    public const string ProductModelLinkCapture = nameof(ProductModelLinkCapture);
    public const string CatalogListGenerationBump = nameof(CatalogListGenerationBump);
    public const string InvoiceProblemCapture = nameof(InvoiceProblemCapture);
    public const string ProductModelLock = nameof(ProductModelLock);
    public const string ProductModelGiveNewCards = nameof(ProductModelGiveNewCards);
    public const string EntityFrameworkWrite = nameof(EntityFrameworkWrite);
    public const string CatalogListGenerationBumpAfter = nameof(CatalogListGenerationBumpAfter);
    public const string ReturnCardColumnsAfter = nameof(ReturnCardColumnsAfter);
    public const string ProductModelLinkAfterSave = nameof(ProductModelLinkAfterSave);
    public const string ProductModelSettleFresh = nameof(ProductModelSettleFresh);
    public const string DeferredModelValuesRefresh = nameof(DeferredModelValuesRefresh);
    public const string InvoiceProblemRecord = nameof(InvoiceProblemRecord);
    public const string GivenModelFieldsForget = nameof(GivenModelFieldsForget);
    public const string ProductModelFreshForget = nameof(ProductModelFreshForget);
    public const string ModelMirrorReportForget = nameof(ModelMirrorReportForget);
    public const string CommitDeferredModelValuesRefresh = nameof(CommitDeferredModelValuesRefresh);
    public const string CommitInvoiceProblemFlush = nameof(CommitInvoiceProblemFlush);
    public const string InvoiceProblemSavepoints = nameof(InvoiceProblemSavepoints);
    public const string InvoiceProblemDrop = nameof(InvoiceProblemDrop);

    private const string Always = "Every save (the step looks at the tracker and does nothing when no triggering entry changed)";
    private const string WhenModelLinks = "Only a save that adds or changes a card or variant, a model code or a card's brand, or gives a model field (ProductModelLinkCapture.Capture returns a value)";

    // Execution order. SaveChangesAsync lists the steps of the phases BeforeSave to OnFailure in this order (the failure steps
    // last, as the catch block stands); the OnCommit steps run in CommitHookTransaction. Why the order is what it is:
    //   - DataChangeOutbox runs before ReturnCardColumnsBefore: the card columns a save writes onto a return claim must raise
    //     no outbox event of their own (a claim changed only by them would look changed to the reports otherwise).
    //   - ChangeDetection runs first: the tracker compares its rows with their snapshots once, and the five checks after it read that
    //     result with automatic detection off (each Entries<T>() of theirs scanned every tracked row again until 17 Dec 2026).
    //   - AppendOnlyGuard, TenantWriteGuard, IntegrationJobMetadataCheck, OrderBuyerTypeCheck and OrderCustomerSearchNameCheck run first, before any step that adds or changes something: a guard that throws
    //     leaves no outbox event, order column or sent mark the save cleared behind in the tracker (the append-only guard ran after DataChangeOutbox
    //     until phase F2 of big job 7; the job metadata, a hook until then, is filled where the job is built and only checked here). The sent
    //     marks a writer cleared before the save (ChannelOfferSendMarks.SettleAsync) stay in its tracker like any other change it made.
    //   - ReaddressedOfferMarksCheck runs last in the detection-off block, after the guards (phase F5b prep): its transitional fallback
    //     changes offers after them, and detection, switched back on for SyncCursorProgress, picks them up: a fallback ends as before.
    //   - ProductModelLinkCapture and InvoiceProblemCapture read original values: they must run before the write.
    //   - ProductModelLock runs before ProductModelGiveNewCards and both before the write: the model rows are locked before a card
    //     row is written.
    //   - CatalogListGenerationBump runs twice (before and after the write): a rule check that read rows before the commit is
    //     never kept under the new counter.
    //   - ProductModelSettleFresh, DeferredModelValuesRefresh and InvoiceProblemRecord run after the commit of the transaction the
    //     save opened; a notice is never written into a caller's transaction (InvoiceProblemRecord defers to its commit).
    public static readonly IReadOnlyList<SaveHookStep> Pipeline =
    [
        new(ChangeDetection, SaveHookPhase.BeforeSave, "ChangeTracker.DetectChanges", [], "Every save whose context detects changes by itself (AutoDetectChangesEnabled, the default)",
            "The tracker compares every tracked row with its snapshot once; AppendOnlyGuard and the four checks then run with automatic detection off " +
            "(switched back after them, also when one throws), so they read this result instead of scanning the rows again; nothing is changed"),
        new(AppendOnlyGuard, SaveHookPhase.BeforeSave, "AppendOnlyRows.Check",
            [typeof(AuditLog), typeof(OrderStatusHistory), typeof(ProductChangeEntry), typeof(InvoiceLine), typeof(InvoicePartySnapshot), typeof(InvoiceDocument),
                typeof(InvoiceSubmissionAttempt), typeof(MarketplaceDelivery), typeof(MarketplaceInvoiceReferenceHistory)], Always,
            "Throws InvalidOperationException when one of these append-only or immutable rows is changed or deleted (no row is written, and no step below has run: " +
            "no outbox event or order column is left in the tracker)"),
        // A guard like the one above, and counting only until its switch is on (TenantIsolationChecks).
        new(TenantWriteGuard, SaveHookPhase.BeforeSave, "TenantIsolationChecks.CheckWrites", [], Always,
            "Counts the rows that belong to another tenant than the context's scope and the stored rows whose TenantId changes; with "
            + "Database:TenantWriteGuard=enforce it throws TenantWriteRefusedException for them instead (nothing was written)"),
        // Not a hook: a check. It changes nothing; the job's three fields are filled where the job is built (IntegrationJobFactory.New).
        // The check lives beside the door that adds a job (JobEnqueuer); the save only calls it.
        new(IntegrationJobMetadataCheck, SaveHookPhase.BeforeSave, "JobEnqueuer.CheckBuiltByFactory, IntegrationJobMetadataPolicy", [typeof(IntegrationJob)], Always,
            "Throws InvalidOperationException when a new job row still has the entity's unset ResourceType \"jobs\" and its job type, trigger or operation type say it needs " +
            "its resource type, operation type or trigger type from IntegrationJobMetadataPolicy (a job built by hand, not by IntegrationJobFactory.New); nothing is filled in"),
        // Not a hook: a check. The kind is set where the snapshots are written (OrderSnapshots); an order saved without it is refused.
        new(OrderBuyerTypeCheck, SaveHookPhase.BeforeSave, "OrderBuyerTypes.Check", [typeof(Order)], Always,
            "Throws InvalidOperationException when a new order, or one whose customer or invoice address snapshot changed, does not carry the BuyerType its snapshots " +
            "give (its snapshots were written without OrderSnapshots); nothing is filled in"),
        // Not a hook: a check. The name and its stamp are set where the snapshots are written (OrderSnapshots); an order saved without them is refused.
        new(OrderCustomerSearchNameCheck, SaveHookPhase.BeforeSave, "OrderCustomerSearchNames.Check", [typeof(Order)], Always,
            "Throws InvalidOperationException when a new order, or one whose snapshots changed, does not carry the CustomerSearchName its snapshots give and a stamp " +
            "(a changed order: a new one); nothing is filled in"),
        // A check since phase F5a of big job 7: the writer that re-addresses a link clears its offers' sent marks itself, right before its save
        // (ChannelOfferSendMarks.SettleAsync). Until phase F5b a link no writer settled is settled here as before, with a warning.
        new(ReaddressedOfferMarksCheck, SaveHookPhase.BeforeSave, "ChannelOfferSendMarks.CheckSettledAsync, SettleAsync", [typeof(MarketplaceVariantLink)], Always,
            "Nothing when every variant link the save re-addresses (another marketplace id, barcode or stock code, another variant, or deleted) carries the address " +
            "its writer settled it with (ChannelOfferSendMarks.SettleAsync, right before the save, cleared the sent marks of its offers). Transitional (phase F5a): a " +
            "link no writer settled is settled here as the step did before (the offers of that connection and variant loaded in one query, LastPriceHash, " +
            "LastStockProjectionVersion and LastSentCode cleared), counted and logged with the caller"),
        // The rule lives with the cursor's one write door (SyncCursorWrites, SyncCursorProgressTracker); the save only gives it the final values.
        new(SyncCursorProgress, SaveHookPhase.BeforeSave, "SyncCursorProgressTracker.Settle", [typeof(SyncCursor)], Always,
            "SyncCursor.LastCursorAdvancedAt is set when the cursor or watermark moved (new row: when it starts with one)"),
        new(DataChangeOutbox, SaveHookPhase.BeforeSave, "AppDbContext.AppendDataChangeOutboxEvents, OutboxChange",
            [typeof(Order), typeof(OrderLine), typeof(ShipmentPackage), typeof(PackageLineAllocation), typeof(Product), typeof(ProductVariant), typeof(ProductMedia),
                typeof(InventoryItem), typeof(StockLedgerEntry), typeof(StockReservation), typeof(ReturnClaim), typeof(ReturnLine), typeof(Invoice), typeof(InvoiceLine),
                typeof(InvoiceDocument), typeof(ManualOrderInvoiceDocument), typeof(ManualOrderInvoiceDeliveryState), typeof(MarketplaceInvoiceReferenceHistory),
                typeof(MarketplaceDelivery), typeof(MarketplaceDeliveryState), typeof(PlatformConnection), typeof(StoreCostFigures), typeof(MarketplaceQuestion),
                // Not a trigger: the events the caller already added are read, so none is announced twice.
                typeof(IntegrationOutboxEvent)], Always,
            "One IntegrationOutboxEvent per resource type, aggregate and save for every added, changed or deleted row of these types (except a row whose " +
            "only change is a check time); the reports, the panel refresh and the report cache follow them"),
        new(ReturnCardColumnsBefore, SaveHookPhase.BeforeSave, "ReturnCardColumns.SettleBeforeSaveAsync, BeforeSaveAsync", [typeof(ReturnClaim), typeof(ReturnLine), typeof(ReturnDecision)], Always,
            "ReturnClaim.TabGroup, CardSplit and ApprovedAt of the claims the save adds or changes (two reads, no tracking); the other claims whose lines " +
            "or decisions it saves are kept for ReturnCardColumnsAfter; a failure outside a transaction is only logged"),
        new(ProductModelLinkCapture, SaveHookPhase.BeforeSave, "ProductModelLinkCapture.Capture",
            [typeof(Product), typeof(ProductVariant), typeof(ProductAttributeAssignment), typeof(ProductSizeChart), typeof(ProductMedia)], Always,
            "Reads, before the write, the cards, variants, model codes and brands the save changes and the model fields it gives (GiveModel*); returns nothing to do when none"),
        new(CatalogListGenerationBump, SaveHookPhase.BeforeSave, "CatalogListGenerations.Bump", [typeof(Product), typeof(ProductVariant)], Always,
            "The in-process counter of every tenant whose card or variant the save adds, changes or deletes moves (the product list's cached rule check is keyed by it)"),
        new(InvoiceProblemCapture, SaveHookPhase.BeforeSave, "AppDbContext.CaptureInvoiceProblems, InvoiceProblemNotices.Capture", [typeof(Invoice), typeof(ShipmentPackage), typeof(Order)], Always,
            "Reads, before the write, the sale invoices whose problem state moves and the packages or orders that end a no-invoice-due stop; a failure is logged and the save goes on without notices"),
        new(ProductModelLock, SaveHookPhase.BeforeWrite, "ProductModelLinkCapture.LockPendingModelsAsync", [], WhenModelLinks,
            "The model rows the save gives a field to are locked (in the save's own transaction, else one the save opens)"),
        new(ProductModelGiveNewCards, SaveHookPhase.BeforeWrite, "ProductModelLinkCapture.GiveNewCardsModels", [], WhenModelLinks,
            "A new card is given its own model (\"#<card id>\") and the model's values before its insert"),
        new(EntityFrameworkWrite, SaveHookPhase.Write, "DbContext.SaveChangesAsync", [], "Every save",
            "The rows are written (a marker, not a hook)"),
        new(CatalogListGenerationBumpAfter, SaveHookPhase.AfterWrite, "CatalogListGenerations.Bump", [], "Every save (a no-op when CatalogListGenerationBump found no tenant)",
            "The counters of the tenants found before the write move again"),
        new(ReturnCardColumnsAfter, SaveHookPhase.AfterWrite, "ReturnCardColumns.SettleAfterSaveAsync, AfterSaveAsync", [], "Every save (a no-op when ReturnCardColumnsBefore left no other claim)",
            "The card columns of the other claims whose lines or decisions the save wrote, from the database as it now stands (conditional update, no tracker)"),
        new(ProductModelLinkAfterSave, SaveHookPhase.AfterWrite, "AppDbContext.LinkProductModelsAsync, ProductModelLinks.AfterSaveAsync", [], WhenModelLinks,
            "Cards are linked to their model (products.FamilyId, raw update), models are opened, re-keyed or deleted and their values written (ModelMirror, " +
            "ProductModelValues, EffectiveCatalog); a failure outside a transaction is recorded as PRODUCT_MODEL_LINK_FAILED"),
        new(ProductModelSettleFresh, SaveHookPhase.AfterCommit, "ProductModelLinkCapture.SettleFreshModelsAsync", [], WhenModelLinks,
            "The own models given to new cards are settled once the card rows stand"),
        new(DeferredModelValuesRefresh, SaveHookPhase.AfterCommit, "AppDbContext.RefreshDeferredModelValuesAsync", [], "Every save (a no-op when no model was deferred or a transaction is open)",
            "The models whose derived values were deferred by saves inside a caller's transaction are refreshed (ProductModelValues)"),
        new(InvoiceProblemRecord, SaveHookPhase.AfterCommit, "AppDbContext.AfterInvoiceSaveAsync, InvoiceProblemNotices.RecordAsync", [], "Only when InvoiceProblemCapture found a change",
            "The bell's invoice problem notices are written (inside a caller's transaction they wait for its commit: CommitInvoiceProblemFlush)"),
        new(GivenModelFieldsForget, SaveHookPhase.AfterCommit, "AppDbContext.ForgetGivenModelFields", [], "Every successful save",
            "The model fields given to cards and variants for this save are dropped (a failed save keeps them for a retry)"),
        new(ProductModelFreshForget, SaveHookPhase.OnFailure, "ProductModelLinkCapture.ForgetFreshModels", [], "Only a failed save that had model links",
            "The own models given to new cards are taken back"),
        new(ModelMirrorReportForget, SaveHookPhase.OnFailure, "AppDbContext.ForgetModelMirrorReport", [], "Every failed save",
            "What the failed save reported as written to models is dropped from ModelMirrorReport"),
        new(CommitDeferredModelValuesRefresh, SaveHookPhase.OnCommit, "CommitHookTransaction.Commit, AppDbContext.RefreshDeferredModelValuesAsync", [], "Every commit of a transaction of this context",
            "The deferred model values are refreshed right after the commit"),
        new(CommitInvoiceProblemFlush, SaveHookPhase.OnCommit, "CommitHookTransaction.Commit, AppDbContext.FlushInvoiceProblemsAsync", [], "Every commit of a transaction of this context",
            "The invoice problem notices of the saves made inside the transaction are written once it has committed"),
        new(InvoiceProblemSavepoints, SaveHookPhase.OnCommit, "CommitHookTransaction.CreateSavepoint, RollbackToSavepoint", [], "Every savepoint of a transaction of this context",
            "The pending notices are counted at a savepoint and cut back to it on a rollback to it (not timed: bookkeeping)", Timed: false),
        new(InvoiceProblemDrop, SaveHookPhase.OnCommit, "CommitHookTransaction.Rollback, Dispose", [], "A transaction that ends without its commit",
            "The pending invoice problem notices of the transaction are dropped (not timed: bookkeeping)", Timed: false),
    ];

    // The steps SaveChangesAsync itself runs, in its order (what SaveHooksArchitectureTests compares the method with).
    public static IEnumerable<SaveHookStep> SaveSteps => Pipeline.Where(x => x.Phase != SaveHookPhase.OnCommit);

    // ARC-002 closing (19 Dec 2026): every step above with a side effect, why it stays in the save, and the test that pins what it does
    // (Type.Method of the test project). The audit's point was a hidden rule; each one here is named, ordered, timed, given a failure policy
    // (SaveHookPolicies) and pinned by a test. SaveHookRationaleArchitectureTests keeps this list, the pipeline and the guide (6.11) in step.
    // Not listed: ChangeDetection and EntityFrameworkWrite (markers) and the guard and checks that only refuse.
    public static readonly IReadOnlyList<SaveHookRationale> KeptInSave =
    [
        new(ReaddressedOfferMarksCheck, "Transitional: the writers clear the marks (F5a); the save settles only a link a writer missed, until F5b refuses it",
            "ReaddressedOfferMarksCharacterizationPostgreSqlTests.TheWritersCallRightBeforeTheSave_EndsExactlyAsTheOldSaveStep"),
        new(SyncCursorProgress, "Its stamp is the save's own instant and reads counts written after the position; a writer-side call would stamp otherwise",
            "SyncCursorProgressRowsPostgreSqlTests.The_saved_cursor_rows_are_exactly_the_progress_rules_answer"),
        new(DataChangeOutbox, "Every save of 22 types announces itself; a writer-side call before each save would be checked by recomputing every event",
            "DataChangeDeletedEventsPostgreSqlTests.ADeletedRow_RaisesOneEventForItsAggregate"),
        new(ReturnCardColumnsBefore, "The columns follow the claim, its lines and decisions as saved (54 writers); two reads keyed to the save",
            "ReturnCardColumnsPostgreSqlTests.SaveHookTrace_TheCardColumnsStepsWriteTheClaim_BeforeAndAfterTheWrite"),
        new(ProductModelLinkCapture, "The model link needs the original values of the cards the save changes; they are gone after the write",
            "PostgreSqlProductModelLinksTests.AnImportFromEmpty_OpensOneModelPerBrandAndCode_LinksNewColours_AndGivesEachBrandItsOwnModelOfACode"),
        new(CatalogListGenerationBump, "An in-process cache key of the product list; it must move with every card or variant the save writes",
            "CatalogListGenerationSavePostgreSqlTests.The_saves_of_cards_and_variants_move_their_tenants_generation_as_recorded"),
        new(InvoiceProblemCapture, "A notice never fails the invoice flow, so no check can refuse a writer that forgot; the save stays the one source",
            "InvoiceProblemNoticePostgreSqlTests.ARefusedDeliveryIsAnnouncedOnceAndClosedWhenDelivered"),
        new(ProductModelLock, "The model rows are locked in the save's own transaction before a card row is written (no deadlock between sibling saves)",
            "PostgreSqlProductModelValuesTests.TwoSavesOfSiblingColoursAtOnce_TakeTurns_InsteadOfDeadlocking"),
        new(ProductModelGiveNewCards, "A new card's row needs its model before its insert (the database refuses a card without one)",
            "ProductFamilyRequiredPostgreSqlTests.ADraftWithoutBrandOrModelCode_IsSavedWithAModelOfItsOwn"),
        new(CatalogListGenerationBumpAfter, "The same counter once more after the write, so a check that read the rows before the commit is not kept",
            "CatalogListGenerationSavePostgreSqlTests.The_saves_of_cards_and_variants_move_their_tenants_generation_as_recorded"),
        new(ReturnCardColumnsAfter, "The other claims' columns are read from the database as the write left it, so it runs after the write",
            "ReturnCardColumnsPostgreSqlTests.SaveHookTrace_TheCardColumnsStepsWriteTheClaim_BeforeAndAfterTheWrite"),
        new(ProductModelLinkAfterSave, "Cards and their model are written in one transaction, so no reader sees a card without its model",
            "PostgreSqlProductModelLinksTests.RecodingEveryCardOfAModel_KeepsTheModelItsLinksAndAttributes"),
        new(ProductModelSettleFresh, "The own models given to new cards are settled once the card rows stand, after the commit",
            "ProductFamilyRequiredPostgreSqlTests.NewCards_AreWrittenWithTheirModel_CodedOnesJoinTheirCodesModel_AndNoInsertModelIsLeftBehind"),
        new(DeferredModelValuesRefresh, "A serializable caller's derived model values wait for no transaction of this context; refreshed when none is open",
            "PostgreSqlProductModelValuesTests.TheDerivedModelValues_OfASerializableSave_FollowItsCommit_AndARollbackWritesNone"),
        new(InvoiceProblemRecord, "A notice is written only for a save that stood, and never into a caller's transaction",
            "InvoiceProblemNoticePostgreSqlTests.SaveHookTrace_ANoticeIsRecordedAtOnce_OrDeferredToTheCallersCommit"),
        new(GivenModelFieldsForget, "A model field given to a card belongs to one save: the save that stood forgets it, a failed one keeps it for its retry",
            "PostgreSqlProductModelValuesTests.AGivenModelField_IsForgottenByTheSaveThatStood"),
        new(ProductModelFreshForget, "The own models given to new cards are taken back when the save fails, so a retry leaves no model behind",
            "ProductFamilyRequiredPostgreSqlTests.ASaveThatFails_IsRetried_WithoutALeftoverModel"),
        new(ModelMirrorReportForget, "What a failed save reported as written to models is dropped, so the writer's count holds only what stands",
            "PostgreSqlProductModelValuesTests.AFailedModelSave_IsNotCountedInTheColoursApplied"),
        new(CommitDeferredModelValuesRefresh, "The deferred derived values are refreshed right after the caller's commit, whoever commits",
            "PostgreSqlProductModelValuesTests.TheDerivedModelValues_OfASerializableSave_FollowItsCommit_AndARollbackWritesNone"),
        new(CommitInvoiceProblemFlush, "The notices of saves made inside a transaction are written once it commits, whoever commits",
            "InvoiceProblemNoticePostgreSqlTests.OnlyACommittedSaveIsAnnounced"),
        new(InvoiceProblemSavepoints, "A rollback to a savepoint takes its saves' notices with it",
            "InvoiceProblemNoticePostgreSqlTests.ASaveRolledBackToASavepointIsNotAnnounced"),
        new(InvoiceProblemDrop, "A transaction that ends without its commit announces nothing",
            "InvoiceProblemNoticePostgreSqlTests.OnlyACommittedSaveIsAnnounced"),
    ];

    // `using (SaveHooks.Time(SaveHooks.<Step>, this)) …;` around a step: records the call in the context's trace (tests), its duration
    // in the histogram when a metrics listener is attached, and a warning when it ran over its budget. No allocation.
    // Every save starts with ChangeDetection: whether it is the first save of the process is decided there (SaveHookBudget.TakeFirstSave).
    public static SaveHookTiming Time(string step, AppDbContext db)
    {
        if (string.Equals(step, ChangeDetection, StringComparison.Ordinal)) db.ColdSave = SaveHookBudget.TakeFirstSave();
        return new(step, db.SaveHookTrace, db);
    }
}

internal readonly struct SaveHookTiming : IDisposable
{
    private readonly string _step;
    private readonly long _started;
    private readonly AppDbContext? _db;
    private readonly int? _budgetMs;

    // budgetMs: a test's own budget; production takes the step's from SaveHookPolicies.
    public SaveHookTiming(string step, List<string>? trace, AppDbContext? db = null, int? budgetMs = null)
    {
        _step = step;
        _db = db;
        _budgetMs = budgetMs;
        trace?.Add(step);
        _started = Stopwatch.GetTimestamp();
    }

    // Runs when the step ends, also while an exception of the step is on its way: the measurement and the warning must never replace that
    // exception or fail a save that stood, so nothing in them may escape (a logger factory, a metrics listener or a log sink that throws).
    public void Dispose()
    {
        try
        {
            var elapsed = Stopwatch.GetElapsedTime(_started);
            if (MarketplaceHubTelemetry.SaveHookDuration.Enabled)
                MarketplaceHubTelemetry.SaveHookDuration.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("hook", _step));
            var budgetMs = _budgetMs ?? SaveHookPolicies.Of(_step).BudgetMs;
            if (elapsed.TotalMilliseconds > budgetMs) SaveHookBudget.Exceeded(_step, elapsed, budgetMs, _db);
        }
        catch (Exception)
        {
            // Silent by design (there is nowhere safe to report it from here); the count shows that it happened.
            SaveHookBudget.NoteSwallowed();
        }
    }
}
