namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-002 closing work (phase A, 10 Dec 2026): the record behind HookedTableBulkWriteArchitectureTests.Allowed. That test counts the
// ExecuteUpdate/ExecuteDelete calls and raw SQL writes that skip AppDbContext's SaveChanges steps and stops the count from growing; this
// says, for each FILE that has them, WHICH symbols hold them, WHAT they skip (the test derives the skipped steps from the pipeline's
// triggers, so only the reason is written here), WHY skipping is safe and WHAT puts right whatever the skipped step would have done.
// HookBypassInventoryArchitectureTests fails when a file of the baseline has no entry, when an entry names a symbol the file no longer
// has, or when an entry has no reason or no repair. A new bypass is added to the baseline AND here, with its reason, or goes through the
// tracker.
internal static class HookBypassInventory
{
    internal sealed record Entry(string File, string[] Symbols, string Why, string Repair);

    private const string P = "src/MarketplaceHub.Infrastructure/Persistence/";

    private const string ResetRepair = "None needed: the rows are gone. A reset writes its own change event or invalidation so open screens and the report cache refresh; no derived column survives it.";
    private const string RetentionRepair = "None needed: an old row is dropped, nothing derives from it. The delete is the whole effect; no screen shows a row past its retention.";
    private const string LinkBookkeepingRepair = "None needed for the hooks' work: a link's health and seen times are read by no SaveChanges step. The next verification scan rewrites them; a send reads them live.";

    public static readonly IReadOnlyList<Entry> All =
    [
        new(P + "CancelledReturnClaimCleanup.cs", ["RemoveAsync"],
            "Removes a return the marketplace cancelled (claim, lines, decisions) in one place with bulk deletes.",
            "The method writes the order's change event itself (outbox), so reports and screens refresh; the claim and its card columns are gone with it."),
        new(P + "CatalogService.ProductDelete.cs", ["DeleteProductsAsync"],
            "The owner's card delete removes the card's rows table by table in one transaction (a card, its variants, stock rows, links, media).",
            "The delete announces each deleted card with its own change event in the same transaction (the report cache drops what depended on it) and removes the models its cards leave empty (ProductModelLinks.DeleteCardlessModelsAsync)."),
        new(P + "CatalogService.UpdateProduct.cs", ["DeleteVariantRows"],
            "A card edit that removes variants deletes their rows (and stock, links, media) in bulk inside the edit's transaction.",
            "The edit's own tracked save in the same transaction runs the steps for the card and the model; the deleted variants' model values are re-derived by the same save."),
        new(P + "ConnectionLeftovers.cs", ["RemoveRevokedCredentialsAsync", "PurgeAsync"],
            "Removes what a deleted connection left behind (links, change entries, cursors, the connection row).", ResetRepair),
        new(P + "InvoicingJobProcessor.DeliveryRecovery.cs", ["FillMissingIssueDeadlines"],
            "Fills the issuing deadline of a draft invoice without moving its version (the operator's If-Match stays valid); the column is derived.",
            "None needed: only DueAt changes. The bell's invoice notices do not read it; the invoice scan that runs hourly reads the stored value."),
        new(P + "JobProcessing/InvoiceReconciliationService.cs", ["UpdateOrderInvoiceReconciliationProgressAsync", "WriteGuardedPackageInvoiceAsync", "WriteOrderInvoiceCheckpointAsync"],
            "The Trendyol invoice check writes a package's invoice observation and an order's snapshots past the tracker, without bumping versions, so an order read running beside it does not collide.",
            "The writer does the skipped steps' work itself: the buyer type, the customer search name and its stamp, the row-mark expiry and the order's change event"
            + " (OrderSnapshotWritersTests pins the search name; the checkpoint tests pin the rest)."),
        new(P + "JobProcessing/ListingVerificationService.cs", ["FinishListingVerification", "RunListingLookups"],
            "Records a link's health, its seen time and sale state from a verification scan or lookup.", LinkBookkeepingRepair),
        new(P + "JobProcessing/MarketplaceJobProcessor.Telemetry.cs", ["RecordConnectionAuthenticationFailureAsync", "RecordReadProgressAsync"],
            "Records a connection's last authentication failure in place (no version bump: a user saving the settings must not get a 412) and a job's read progress.",
            "None needed: columns no step reads. The next successful connection test clears the code; progress is rewritten by the next record."),
        new(P + "JobProcessing/PriceStockService.PttAvmPartialVariants.cs", ["MarkUnsafeAsync"],
            "Marks the PTT AVM partial-send state row unsafe (a time and a reason in the cursor row).",
            "None needed: set once and never cleared by the worker; only a full reset that deletes the row forgets it."),
        new(P + "JobProcessing/PriceStockService.cs", ["RecordPushedVariantLinkHealth"],
            "A price/stock answer for one line breaks or heals a link's health.", LinkBookkeepingRepair),
        new(P + "JobProcessing/ReactivationCatchUpNotice.cs", ["EvaluateAsync"],
            "The reactivation note's pause row keeps its slice time in a cursor row.",
            "None needed: a time the SyncCursorProgress step does not read; the next evaluation rewrites it."),
        new(P + "JobProcessing/VariantLinkBookkeeping.cs", ["MarkVariantLinksSeen", "RecordVariantSaleStates", "MarkMissingVariantLinks"],
            "Marks which links a catalog read saw and which it missed.", LinkBookkeepingRepair),
        new(P + "JobRetentionService.cs", ["PurgeAsync", "PurgeAuditLogsAsync", "PurgeProductChangeEntriesAsync", "PurgeOrderStatusHistoryAsync"],
            "The retention passes delete old rows of append-only tables (audit log, change entries, order status history) in batches; AppendOnlyGuard guards application writes, not retention.",
            RetentionRepair),
        new(P + "ModelMirror.cs", ["ApplyAsync", "MirrorAsync", "MarkLinksEditedAsync", "RecordAsync", "ResolveAsync"],
            "The model component (ProductModelLinks and its mirror) writes models and their cards' columns itself, in the save's transaction, after the steps have captured their inputs.",
            "The nightly model scan recomputes the derived values (it never writes the eight model fields); the next save of the model does too."),
        new(P + "OperationalDataMaintenanceService.cs", ["DeleteReturnsAsync", "DeleteInvoicesAsync", "DeleteOrdersAsync", "DeleteProductsAsync", "DeleteConnectionArtifactsAsync"],
            "The owner's data-clearing passes (Veri Temizliği) delete a connection's or the tenant's rows table by table.", ResetRepair),
        new(P + "OperationalDataMaintenanceService.FullReset.cs", ["RunFullResetAsync", "DeleteFullResetRecordsAsync"],
            "The connection's Tam Sıfırlama deletes the connection's records.", ResetRepair),
        new(P + "OrderBuyerTypes.cs", ["BackfillAsync"],
            "The step's own backfill fills the buyer type of orders saved before the column, by the same rule, only where it is still empty.",
            "It is the repair: the hourly maintenance pass runs it and a rule change clears the column so it recomputes every order."),
        new(P + "OrderCustomerSearchNames.cs", ["BackfillAsync"],
            "The step's own backfill fills the search name of orders whose snapshots were written outside the tracker, only where the snapshots are still the ones read.",
            "It is the repair: the hourly maintenance pass runs it; the database trigger empties a name whose snapshot changed without a new stamp."),
        new(P + "OrderLineStockCarry.cs", ["CarryAsync"],
            "Re-keys an order line's stock reservations and ledger rows to its reset-carry key before a reset deletes the line (the units it took stay taken).",
            "None needed: no quantity, stock item or order changes; the line the next sync imports under the same marketplace ids adopts the rows (OrderIngestionService.AdoptResetOrderLineStock)."),
        new(P + "PanelFactoryResetInventory.cs", ["PanelFactoryResetInventory"],
            "The factory reset's SQL statements delete the panel's data table by table.", ResetRepair),
        new(P + "PanelFactoryResetService.cs", ["RunAsync", "CleanUpConnectionsAsync", "CleanUpLegacyConnectionsAsync", "DropUnusedFilesAsync"],
            "The factory reset removes connections, their leftovers and unused files.", ResetRepair),
        new(P + "ProductMediaWriteService.Reconcile.cs", ["ReconcileAsync"],
            "Reconciles a card's media rows (sort order, removed rows) in bulk.",
            "The reconcile's tracked part saves through SaveChanges; the card's model media family is synced by ProductModelLinks.SyncMediaFamiliesAsync."),
        new(P + "ProductModelLinks.cs", ["PropagateCodeChangesAsync", "ReconcileCoreAsync", "DeleteCardlessModelsAsync", "ResolveWarningsOfMissingModelsAsync",
            "LinkOwnModelsAsync", "SyncOwnModelBrandsAsync", "SyncMediaFamiliesAsync", "ReplaceModelAttributesAsync", "DeleteModelsWithoutCardsAsync", "WriteFieldsAsync", "RecordLinkFailureAsync", "ResolveAmbiguityAsync"],
            "The model component's own writes (links, models, their values, warnings): it is the step, not something it skips.",
            "The model scan (nightly, and when a model's warning is open) recomputes links and values; every save of a card goes through the model steps."),
        new(P + "ReturnCardColumns.cs", ["RefreshAsync"],
            "The step's own conditional update of a claim's card columns (after the save, and the repair pass).",
            "It is the repair: Worker.RunReturnCardColumnsRepairAsync reads every claim and writes the ones that differ from the rule (the log line 'Return card columns: N claims read, M written')."),
        new(P + "ShipmentService.ShipmentActions.cs", ["MarkLabelPrintedAsync", "MarkLabelsPrintedAsync"],
            "Sets an order's label-printed time in place when the owner prints a label.",
            "None needed: a time no SaveChanges step reads; the order's screens read the column directly."),
        new(P + "SyncCursorWrites.cs", ["TrySetCursorAtVersionAsync", "MarkSuccessAsync"],
            "The two compare-and-set writes of cursor rows (the PTT AVM partial-send state and the reactivation note's close).",
            "None needed for the progress step: it tracks a position moving between reads, and these rows are a state store and a close time."),
        new(P.Replace("Persistence/", "SizeCharts/") + "SizeChartService.cs", ["ChartRowAsync"],
            "Opens a card's size chart row with INSERT ... ON CONFLICT DO NOTHING, so two tabs pressing Oluştur do not collide.",
            "None needed: an empty chart row carries no derived value; the chart's own save goes through SaveChanges afterwards."),
    ];
}
