namespace MarketplaceHub.Infrastructure.Jobs;

// KUYRUK-8 (16 Nov 2026): every place that creates a job row, with what it decides today. The factory and the enqueuer
// (IntegrationJobFactory, JobEnqueuer) build the rows; whether priority and lock group could be filled from
// JobPriorityPolicy and the job type registry automatically depends on each site matching them. This table is where
// that is read (JobEnqueueSitesTests pins it and fails when a new site appears in the code without a row here):
// - PriorityToday is what the site sets for SampleJobType (0 when it sets nothing); AutoFillIdentical says whether
//   JobPriorityPolicy.For(SampleJobType, UserInitiated) gives the same value.
// - LockGroupToday is what the site writes (null: nothing; the lease then uses the type's group for marketplace processor
//   types, but no group at all for invoicing and panel types, so filling one there would serialize them).
// - Dedup is the site's rule; for CallerChecked sites CallerRule says what the caller checks itself. Unifying those
//   rules is the owner's decision; they are listed here so it can be made from one place.
// Today's verdict: auto-fill would change priority at 27 of the 66 sites (and the lock group of invoicing types), so
// the factory keeps taking both from the request; ON CONFLICT and a job event on insert would change how every
// EF-saved site behaves on a key race and what the outbox carries, so they were not added either.
public sealed record JobEnqueueSite(
    string Location,
    string SampleJobType,
    int PriorityToday,
    bool UserInitiated,
    bool AutoFillIdentical,
    string? LockGroupToday,
    string Dedup,
    string? CallerRule = null);

public static class JobEnqueueSites
{
    public const string CallerChecked = "CallerChecked";
    public const string ReuseAnyWithKey = "ReuseAnyWithKey";
    public const string ReuseHeldElseRetire = "ReuseHeldElseRetire";
    public const string ReuseOpenElseRetire = "ReuseOpenElseRetire";
    public const string OnConflict = "OnConflictDoNothing";

    public static readonly IReadOnlyList<JobEnqueueSite> All =
    [
        new("ManualOrderInvoiceDocumentService.QueueDeliveryAsync", "MANUAL_ORDER_INVOICE_DELIVERY", -3, true, false, null, CallerChecked,
            "Reuses an open job found by key or effect key; after a finished one adds \"{key}:r{state.Version}\"; a duplicate-key save returns the concurrent open jobs."),
        new("SalesContext.VerifyLaterAsync (ExternalEffectReconcilePolicy.NewJob)", "EXTERNAL_EFFECT_RECONCILE", -3, false, false, "orders|returns", CallerChecked,
            "Any job of the tenant with the key, any type and status, means no new job."),
        new("ExternalEffectSweep.SweepAsync (ExternalEffectReconcilePolicy.NewJob)", "EXTERNAL_EFFECT_RECONCILE", -3, false, false, "orders|returns", CallerChecked,
            "The next unused verification key, chosen from the statuses of the record's existing verification jobs."),
        new("CatalogPublicationService.EnqueuePublicationAsync", "PRODUCT_CREATE", 3, true, true, null, CallerChecked,
            "Key lookup, then ReuseOrRetirePublicationJobAsync: an open (or succeeded, when asked) job is reused, else its key is retired; a duplicate-key save returns the concurrent job."),
        new("CatalogPublicationService.EnqueueProductUpdateCoreAsync", "PRODUCT_UPDATE", 3, true, true, null, CallerChecked,
            "As the publication, never reusing a succeeded job; SavePublicationJobAsync returns the concurrent job on a duplicate key."),
        new("SaleStatusService.QueueAsync", "PRODUCT_ARCHIVE", 4, true, true, null, CallerChecked,
            "Replay check on the click's effect key, then the codes of the connection's open sale-status jobs; the key carries a job id, so it is unique by construction."),
        new("SaleStatusJobService.QueueDueStockAsync", "PRICE_INVENTORY_SYNC", -3, true, false, null, ReuseHeldElseRetire),
        new("CatalogPublicationService.RequestCardPublicationStatusRefreshAsync", "PRODUCT_APPROVAL_RECONCILE", 4, true, true, null, CallerChecked,
            "A leased job by key or manual prefix is returned, a pending one requeued; otherwise a key with the profile version; concurrency and duplicate saves are caught."),
        new("CatalogPublicationService.EnqueuePttAvmProductUpdateAsync", "PRODUCT_UPDATE", 3, true, true, null, CallerChecked,
            "As the product update."),
        new("ConnectionReferencePlan.QueueForSavedCategoryMappingAsync", "TRENDYOL_REFERENCE_SYNC", 5, true, true, null, CallerChecked,
            "OpenReadExistsAsync (an open read with the same payload fragments); the key carries a millisecond timestamp."),
        new("ReferenceSyncService.QueueMappedCategoryReferencesAsync", "TRENDYOL_REFERENCE_SYNC", 5, false, true, null, CallerChecked,
            "Taken keys (any status) and OpenReadExistsAsync; inherits the triggering job's priority when there is one (then it may differ)."),
        new("ReferenceSnapshotBackfill.QueueMissingAsync", "TRENDYOL_REFERENCE_SYNC", 5, false, true, null, CallerChecked,
            "KeyTakenAsync then OpenReadExistsAsync; the key carries the day; a unique-violation catch absorbs races."),
        new("OperationalDataMaintenanceService.RequestFullResetAsync", "CONNECTION_FULL_RESET", 3, true, true, null, CallerChecked,
            "An open reset of the connection means no new one; Guid key."),
        new("HepsiburadaExchangeInvoiceResend.QueueAsync", "INVOICE_MARKETPLACE_DELIVERY", -2, false, false, null, CallerChecked,
            "The key in the change tracker or the database, any status, means no new job."),
        new("InvoiceDueScan.QueueDeliveryRetry (InvoiceDeliveryRetryReader.NewDocumentFetchJob)", "INVOICE_DOCUMENT_FETCH", -2, false, false, null, CallerChecked,
            "Only without an active job of the entry; the key carries the attempt count and unix seconds."),
        new("InvoiceJobCommands.RetryDeliveryAsync (InvoiceDeliveryRetryReader.NewDocumentFetchJob)", "INVOICE_DOCUMENT_FETCH", -3, false, false, null, CallerChecked,
            "Replay check on the fetch and delivery keys, then 409 while an active job exists."),
        new("InventoryService.EnqueuePriceInventorySyncAsync", "PRICE_INVENTORY_SYNC", -3, true, false, null, ReuseHeldElseRetire),
        new("InventoryService.EnqueueHepsiburadaStagePriceInventoryAsync", "PRICE_INVENTORY_SYNC", -3, true, false, null, ReuseAnyWithKey),
        new("InventoryService.EnqueueProductPriceInventorySyncAsync", "PRICE_INVENTORY_SYNC", -3, true, false, null, ReuseHeldElseRetire),
        new("InventoryService.EnqueuePttAvmProductPriceInventoryAsync", "PRICE_INVENTORY_SYNC", -3, true, false, null, ReuseHeldElseRetire),
        new("InventoryService.EnqueueStockResendAsync", "PRICE_INVENTORY_SYNC", -3, true, false, null, ReuseAnyWithKey),
        new("FullStockReconcileRuns.QueueRoundAsync", "STOCK_RECONCILIATION", 4, false, true, null, CallerChecked,
            "A full stock run's round: every key is new; no round is added while the run already has an open one (other than the calling round)."),
        new("FullStockReconcileNightly.QueueReadAsync", "MARKETPLACE_COMPARISON", 6, false, true, null, CallerChecked,
            "A nightly run's read or proof, or the price read before many late offers open: the key carries the new comparison id (unique by construction); no comparison is opened while the connection already has an open one, "
            + "a nightly run stores the id so a round never opens a second, and late offers wait for theirs (LateOfferPrices)."),
        new("PriceStockService.FullStockRoundAsync", "PRICE_INVENTORY_SYNC", 2, false, true, null, CallerChecked,
            "One batch per run cursor (FullStockReconcilePolicy.BatchDedupKey); the run's row says which batch is current, so a cursor is never batched twice."),
        new("InvoiceJobCommands (order invoice check)", "ORDER_INVOICE_RECONCILIATION", -3, true, false, null, ReuseAnyWithKey),
        new("InvoiceJobCommands.AddJob", "INVOICE_SUBMIT", -3, true, false, "invoice-submit", ReuseAnyWithKey),
        new("InvoiceDueScan.QueuePendingMarketplaceDeliveryRecovery", "INVOICE_MARKETPLACE_DELIVERY", -2, false, false, null, CallerChecked,
            "Recovery keys already taken (any status) and an active delivery job holding the package (InvoiceDeliveryJobHygiene.Holds)."),
        new("InvoiceDueScan.QueueMissedPackages", "INVOICE_MARKETPLACE_DELIVERY", -2, false, false, null, CallerChecked,
            "The package has no delivery row and no open, held or refused delivery job covers it (InvoiceDeliveryJobHygiene.Holds, DeliveryJobCoversPackage)."),
        new("InvoiceFollowUpJobs.EnqueueAutomaticJob", "INVOICE_RECONCILE", -3, false, false, null, CallerChecked,
            "KeyTakenAsync, then for a delivery AutomaticDeliveryHeldAsync. A submission's status read is added without them when they fail (the unique key decides)."),
        new("InvoiceRejectedReplacementWatch.QueueRejectedReplacementWatch", "INVOICE_RECONCILE", 3, false, true, null, CallerChecked,
            "KeyTakenAsync on a key carrying the invoice and the Istanbul day: one status read per replaced refused invoice and day."),
        new("ListingVerificationService.AddListingLookupJobAsync", "LISTING_LOOKUP", 6, false, true, null, ReuseAnyWithKey),
        // "Eşleştirmeyi Dene" on a product: its broken links (:panel:) or its variants without one (:match:) (owner, 25 Dec 2026).
        new("LostLinkLookupService.QueueAsync", "LISTING_LOOKUP", 6, true, true, null, ReuseOpenElseRetire),
        new("MarketplaceComparisonService.StartAsync", "MARKETPLACE_COMPARISON", 6, false, true, null, CallerChecked,
            "An open run of the connection refuses the start (409); the key carries the new run id, so it is unique by construction."),
        new("ProductJobService.EnsureApprovalReconciliationJob", "PRODUCT_APPROVAL_RECONCILE", 4, true, true, null, ReuseOpenElseRetire),
        // A card left waiting for approval without a send or a check of its own (22 Dec 2026), at most once a day per card.
        new("ApprovalCheckQueue.QueueMissingAsync", "PRODUCT_APPROVAL_RECONCILE", 4, true, true, null, ReuseOpenElseRetire),
        // The late re-read of a refused Hepsiburada product update (13 Dec 2026), keyed by the update job.
        new("ProductJobService.ScheduleHepsiburadaLateReadAsync", "PRODUCT_APPROVAL_RECONCILE", 4, true, true, null, ReuseAnyWithKey),
        new("PriceStockService.QueueAutomaticPushAsync", "PRICE_INVENTORY_SYNC", 2, true, true, null, CallerChecked,
            "AutomaticSendMayRetire: keep the existing job, or retire its key."),
        new("PriceStockService.QueueAutomaticPushAsync (a sale's decrease)", "PRICE_INVENTORY_SYNC", 0, true, false, null, CallerChecked,
            "As above; a waiting job behind it (priority 1 or 2, or an owner's -3 that carries the stock) that keeps the key is raised to 0 (StockDecreaseFirst.RaiseSameValuesAsync)."),
        new("PriceStockService.QueueAutomaticPushAsync (another decrease)", "PRICE_INVENTORY_SYNC", 1, true, false, null, CallerChecked,
            "As above; a waiting job of priority 2 or an owner's -3 carrying the stock that keeps the key is raised to 1."),
        new("PriceSendGathering.DispatchAsync", "PRICE_INVENTORY_SYNC", 2, true, true, null, CallerChecked,
            "The key names the job itself (unique by construction); values a waiting gathered send or a job of a line's own key stands for are left out, and the gathered dispatches close in the same save."),
        new("WebhookIngestService.QueueHepsiburadaOrderReadsAsync", "HEPSIBURADA_ORDER_SYNC", 0, false, true, null, ReuseAnyWithKey),
        new("ActivationBootstrap.AddBootstrapJob", "TRENDYOL_ORDER_RECOVERY_SYNC", -1, false, false, null, CallerChecked,
            "The key prefix carries the connection version just bumped, so it is unique by construction."),
        new("FirstSendService.MatchAsync", "PRODUCT_SYNC", 5, false, true, null, CallerChecked,
            "Under the connection's lock: no open product read of the firm, and none of the store's list in the last day."),
        new("SalesJobService.EnqueueStageTestOrderAsync", "TRENDYOL_STAGE_TEST_ORDER", 3, true, true, null, CallerChecked,
            "A job with the same effect key is returned."),
        new("SalesJobService.Enqueue (behind active work)", "TRENDYOL_ORDER_SYNC", -3, true, false, null, CallerChecked,
            "Same-type open-job check (prefix match for recurring reads, which get a millisecond suffix) and the execution-group conflict rule."),
        new("SalesJobService.Enqueue (EnqueueRead)", "TRENDYOL_REFERENCE_SYNC", 5, true, true, null, CallerChecked,
            "As above; identical except the six order syncs (-3 against 0)."),
        new("ShipmentService.EnqueueShipmentActionAsync", "SHIPMENT_ACTION", -3, true, false, null, CallerChecked,
            "A job with the same effect key is returned."),
        new("ShipmentService.EnqueueCommonLabelAsync", "TRENDYOL_COMMON_LABEL", -3, true, false, null, CallerChecked,
            "An existing ShipmentDocumentAttempt with the idempotency key is returned."),
        new("ShipmentService.EnqueueLabelCapabilityProbeAsync", "TRENDYOL_CAPABILITY_PROBE", 3, true, true, null, CallerChecked,
            "A job with the same effect key is returned."),
        new("MarketplaceWebhookService (WebhookInboxWriter raw insert)", "TRENDYOL_WEBHOOK_INGEST", 0, false, true, "returns|null", OnConflict),
        new("MarketplaceWebhookService.QueueListingVerifyAsync", "LISTING_VERIFY", 6, false, true, null, ReuseAnyWithKey),
        new("PanelFactoryResetService.RequestAsync", "PANEL_FACTORY_RESET", -3, true, false, null, CallerChecked,
            "Advisory transaction lock, then an open-job check; Guid key."),
        new("ScheduledJobProducer.EnqueueDueAsync (sync policies)", "TRENDYOL_ORDER_SYNC", 0, false, true, null, ReuseAnyWithKey),
        new("ScheduledJobProducer.EnqueueDueAsync (invoice due scan)", "INVOICE_DUE_SCAN", 4, false, true, null, ReuseAnyWithKey),
        new("ScheduledJobProducer.QueueProductMediaArchiveAsync (picture archive)", "PRODUCT_MEDIA_ARCHIVE", 6, false, true, null, ReuseAnyWithKey),
        new("ScheduledJobProducer.RetestTransientDraftsAsync", "TRENDYOL_CONNECTION_TEST", 3, false, true, null, CallerChecked,
            "Open-job check on the key prefix; the key carries unix seconds."),
        new("ScheduledJobProducer.RetestFailedOperationalConnectionsAsync", "TRENDYOL_CONNECTION_TEST", 3, false, true, null, CallerChecked,
            "An open test of that type means no new one; the key carries seconds."),
        new("TenantReopeningService.QueueTest", "TRENDYOL_CONNECTION_TEST", 3, true, true, null, CallerChecked,
            "Queued under the lock of the tenant's row, once per reopening and connection; the key carries the ticks."),
        new("StoreClaims.SettleAsync (an n11 store's number)", "N11_CONNECTION_TEST", 3, false, true, null, ReuseAnyWithKey),
        new("JobLeaseService.AddLeased (ConnectionTestInlineRunner.RunAsync)", "TRENDYOL_CONNECTION_TEST", 3, true, true, null, CallerChecked,
            "The panel's own test of one connection: every request adds its own job, already leased to the request (a worker never sees it queued); "
            + "the key carries a new Guid (unique by construction); a test already running is answered busy by the processor's lock and the job is cancelled."),
        new("JobLeaseService.AddLeased (InstantOrderReadRunner.RunAsync)", "TRENDYOL_ORDER_SYNC", -3, true, false, null, CallerChecked,
            "The \"İşleme Al\" refresh of one order without a package: every request adds its own job, already leased to the request (a worker never sees it queued); "
            + "the key carries a new Guid (unique by construction); a store whose orders lock is busy is answered busy by the processor and the job is cancelled."),
        new("ScheduledJobProducer.RunNowAsync", "TRENDYOL_ORDER_RECOVERY_SYNC", 6, true, true, null, CallerChecked,
            "A leased or due pending job on the scheduled or manual prefix is returned; Guid key."),
        new("StockProjectionOutbox.AddDispatchesAsync", "STOCK_PROJECTION_DISPATCH", 2, true, true, null, CallerChecked,
            "Existing keys of the tenant (any type, any status) and the change tracker."),
        new("StockProjectionOutbox.AddDispatchesAsync (a sale's decrease)", "STOCK_PROJECTION_DISPATCH", 0, true, false, null, CallerChecked,
            "As above; the movements say whether they lower the available stock and whether an order made them (JobPriorityPolicy.ForStockSend)."),
        new("StockProjectionOutbox.AddDispatchesAsync (another decrease)", "STOCK_PROJECTION_DISPATCH", 1, true, false, null, CallerChecked,
            "As above."),
        new("CatalogImportService.QueueProductImportRetryAsync", "PRODUCT_SYNC", 5, false, true, null, CallerChecked,
            "A job of the type with the try's key in any status; the key names the connection, the model and the attempt (ISLEYICI-1)."),
        new("ReturnBulkActionService.StartAsync", "RETURN_BULK_ACTION", -2, true, false, null, CallerChecked,
            "One job per new bulk item (a new Guid in the key); the item itself is inserted with ON CONFLICT on the open-subject index first.")
    ];

    // How many job-creating calls (JobEnqueuer.EnqueueAsync / JobEnqueuer.Add / IntegrationJobFactory.New, or a raw insert)
    // each file holds today. A helper used by several sites counts once in its own file.
    public static readonly IReadOnlyDictionary<string, int> CreatingCallsPerFile = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["src/MarketplaceHub.Application/ScheduleCadencePolicies.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/CatalogPublicationService.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/ConnectionReferencePlan.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobLeaseService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnBulkActionService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/HepsiburadaExchangeInvoiceResend.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InventoryService.PttAvmProductPriceInventory.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InventoryService.StockResend.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/FullStockReconcileNightly.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/FullStockReconcileRuns.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/PriceStockService.FullStockReconcile.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InventoryService.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoiceDeliveryRetryReader.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoiceJobCommands.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ManualOrderInvoiceDocumentService.Delivery.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoiceDueScan.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoiceFollowUpJobs.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoiceRejectedReplacementWatch.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ListingVerificationService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/LostLinkLookupService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ApprovalCheckQueue.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ProductJobService.HepsiburadaLateRead.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/CatalogImportService.ProductImportRetry.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/PriceSendGathering.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/PriceStockService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/WebhookIngestService.Webhooks.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceComparisonService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ActivationBootstrap.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/FirstSendService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/TenantReopeningService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/SaleStatusJobService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/SaleStatusService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/SalesJobService.Jobs.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceWebhookService.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ScheduledJobProducer.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/StockProjectionOutbox.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/StoreClaims.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/WebhookInboxWriter.cs"] = 1
    };
}
