using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options)
{
    // The cursor-progress and outbox times follow the same clock as the rest
    // of the application (and tests); TimeProvider.System when none is given.
    private readonly TimeProvider _timeProvider = TimeProvider.System;

    public AppDbContext(DbContextOptions<AppDbContext> options, TimeProvider timeProvider) : this(options) => _timeProvider = timeProvider;

    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<TenantSetting> TenantSettings => Set<TenantSetting>();
    public DbSet<TenantMembership> TenantMemberships => Set<TenantMembership>();
    public DbSet<TenantInvitation> TenantInvitations => Set<TenantInvitation>();
    public DbSet<UserSecurity> UserSecurities => Set<UserSecurity>();
    public DbSet<RecoveryCode> RecoveryCodes => Set<RecoveryCode>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<BootstrapState> BootstrapStates => Set<BootstrapState>();
    public DbSet<IntegrationJob> IntegrationJobs => Set<IntegrationJob>();
    public DbSet<IntegrationOutboxEvent> IntegrationOutboxEvents => Set<IntegrationOutboxEvent>();
    public DbSet<JobAttempt> JobAttempts => Set<JobAttempt>();
    public DbSet<JobVariantResult> JobVariantResults => Set<JobVariantResult>();
    public DbSet<JobReadSummary> JobReadSummaries => Set<JobReadSummary>();
    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();
    public DbSet<ExternalEffectRecord> ExternalEffectRecords => Set<ExternalEffectRecord>();
    public DbSet<PriceStockSendLog> PriceStockSendLogs => Set<PriceStockSendLog>();
    public DbSet<OfferWriteState> OfferWriteStates => Set<OfferWriteState>();
    public DbSet<OfferWriteShadowDiff> OfferWriteShadowDiffs => Set<OfferWriteShadowDiff>();
    public DbSet<IntegrationFailureAcknowledgement> IntegrationFailureAcknowledgements => Set<IntegrationFailureAcknowledgement>();
    public DbSet<IntegrationJobAcknowledgement> IntegrationJobAcknowledgements => Set<IntegrationJobAcknowledgement>();
    public DbSet<FullStockReconcileRun> FullStockReconcileRuns => Set<FullStockReconcileRun>();
    public DbSet<FullStockReconcileSchedule> FullStockReconcileSchedules => Set<FullStockReconcileSchedule>();
    public DbSet<FullStockReconcileLine> FullStockReconcileLines => Set<FullStockReconcileLine>();
    public DbSet<ProductChangeEntry> ProductChangeEntries => Set<ProductChangeEntry>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<OperationalIssue> OperationalIssues => Set<OperationalIssue>();
    public DbSet<OrderQuarantineEntry> OrderQuarantine => Set<OrderQuarantineEntry>();
    public DbSet<ReturnQuarantineEntry> ReturnQuarantine => Set<ReturnQuarantineEntry>();
    public DbSet<PanelNotification> PanelNotifications => Set<PanelNotification>();
    public DbSet<PanelNotificationUserState> PanelNotificationUserStates => Set<PanelNotificationUserState>();
    // ARC-016 (audit 6 Dec 2026): FeatureFlags is read and written by nothing (UnusedTablesTests). Its table still holds one
    // stale row, so a later release drops it; reconciliation_runs and reconciliation_differences went with DropUnusedReconciliationTables.
    public DbSet<FeatureFlag> FeatureFlags => Set<FeatureFlag>();
    public DbSet<FileAsset> FileAssets => Set<FileAsset>();
    public DbSet<FileAssetArchive> FileAssetArchives => Set<FileAssetArchive>();
    public DbSet<ApiIdempotencyRecord> ApiIdempotencyRecords => Set<ApiIdempotencyRecord>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<ProductModel> ProductModels => Set<ProductModel>();
    public DbSet<ProductModelAttribute> ProductModelAttributes => Set<ProductModelAttribute>();
    public DbSet<ProductModelSizeChart> ProductModelSizeCharts => Set<ProductModelSizeChart>();
    public DbSet<MarketplaceModelLink> MarketplaceModelLinks => Set<MarketplaceModelLink>();
    public DbSet<MarketplaceKnownListingValue> MarketplaceKnownListingValues => Set<MarketplaceKnownListingValue>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Brand> Brands => Set<Brand>();
    public DbSet<AttributeDefinition> AttributeDefinitions => Set<AttributeDefinition>();
    public DbSet<AttributeValue> AttributeValues => Set<AttributeValue>();
    public DbSet<CategoryAttributeRequirement> CategoryAttributeRequirements => Set<CategoryAttributeRequirement>();
    public DbSet<ProductAttributeAssignment> ProductAttributeAssignments => Set<ProductAttributeAssignment>();
    public DbSet<ProductVariant> ProductVariants => Set<ProductVariant>();
    public DbSet<ProductOption> ProductOptions => Set<ProductOption>();
    public DbSet<ProductOptionValue> ProductOptionValues => Set<ProductOptionValue>();
    public DbSet<VariantOptionValue> VariantOptionValues => Set<VariantOptionValue>();
    public DbSet<ProductMedia> ProductMedia => Set<ProductMedia>();
    public DbSet<ProductSizeChart> ProductSizeCharts => Set<ProductSizeChart>();
    public DbSet<AiUsageLog> AiUsageLogs => Set<AiUsageLog>();
    public DbSet<PlatformConnection> PlatformConnections => Set<PlatformConnection>();
    public DbSet<ReferenceSnapshot> ReferenceSnapshots => Set<ReferenceSnapshot>();
    public DbSet<ReferenceItem> ReferenceItems => Set<ReferenceItem>();
    public DbSet<CategoryMapping> CategoryMappings => Set<CategoryMapping>();
    public DbSet<BrandMapping> BrandMappings => Set<BrandMapping>();
    public DbSet<AttributeMapping> AttributeMappings => Set<AttributeMapping>();
    public DbSet<AttributeValueMapping> AttributeValueMappings => Set<AttributeValueMapping>();
    public DbSet<AttributeMappingTemplate> AttributeMappingTemplates => Set<AttributeMappingTemplate>();
    public DbSet<AttributeValueMappingTemplate> AttributeValueMappingTemplates => Set<AttributeValueMappingTemplate>();
    public DbSet<MappingTemplateDismissal> MappingTemplateDismissals => Set<MappingTemplateDismissal>();
    public DbSet<ConnectionAttributeDefault> ConnectionAttributeDefaults => Set<ConnectionAttributeDefault>();
    public DbSet<MarketplaceProductLink> MarketplaceProductLinks => Set<MarketplaceProductLink>();
    public DbSet<MarketplaceVariantLink> MarketplaceVariantLinks => Set<MarketplaceVariantLink>();
    public DbSet<CommissionTariff> CommissionTariffs => Set<CommissionTariff>();
    public DbSet<CommissionTariffRow> CommissionTariffRows => Set<CommissionTariffRow>();
    public DbSet<CommissionTariffSourceFile> CommissionTariffSourceFiles => Set<CommissionTariffSourceFile>();
    public DbSet<CommissionTariffSelection> CommissionTariffSelections => Set<CommissionTariffSelection>();
    public DbSet<CommissionTariffPick> CommissionTariffPicks => Set<CommissionTariffPick>();
    public DbSet<PromotionOfferFile> PromotionOfferFiles => Set<PromotionOfferFile>();
    public DbSet<AdReportFile> AdReportFiles => Set<AdReportFile>();
    public DbSet<MarketplaceFinanceTransaction> MarketplaceFinanceTransactions => Set<MarketplaceFinanceTransaction>();
    public DbSet<MarketplacePayoutOrder> MarketplacePayoutOrders => Set<MarketplacePayoutOrder>();
    public DbSet<MarketplaceCargoInvoiceItem> MarketplaceCargoInvoiceItems => Set<MarketplaceCargoInvoiceItem>();
    public DbSet<MarketplaceFinanceSyncState> MarketplaceFinanceSyncStates => Set<MarketplaceFinanceSyncState>();
    public DbSet<MarketplaceListingState> MarketplaceListingStates => Set<MarketplaceListingState>();
    public DbSet<ExternalIdentifierAlias> ExternalIdentifierAliases => Set<ExternalIdentifierAlias>();
    public DbSet<ChannelListingProfile> ChannelListingProfiles => Set<ChannelListingProfile>();
    public DbSet<ChannelListingVariant> ChannelListingVariants => Set<ChannelListingVariant>();
    public DbSet<ChannelListingAttribute> ChannelListingAttributes => Set<ChannelListingAttribute>();
    public DbSet<ChannelMediaOrder> ChannelMediaOrders => Set<ChannelMediaOrder>();
    public DbSet<ImportSession> ImportSessions => Set<ImportSession>();
    public DbSet<ImportColumnProfile> ImportColumnProfiles => Set<ImportColumnProfile>();
    public DbSet<ImportColumnMapping> ImportColumnMappings => Set<ImportColumnMapping>();
    public DbSet<ImportStagingRecord> ImportStagingRecords => Set<ImportStagingRecord>();
    public DbSet<ImportMatchCandidate> ImportMatchCandidates => Set<ImportMatchCandidate>();
    public DbSet<ImportDecision> ImportDecisions => Set<ImportDecision>();
    public DbSet<FieldProvenance> FieldProvenance => Set<FieldProvenance>();
    public DbSet<ConnectionInventoryPolicy> ConnectionInventoryPolicies => Set<ConnectionInventoryPolicy>();
    public DbSet<InventoryLocation> InventoryLocations => Set<InventoryLocation>();
    public DbSet<ConnectionLocationMapping> ConnectionLocationMappings => Set<ConnectionLocationMapping>();
    public DbSet<InventoryItem> InventoryItems => Set<InventoryItem>();
    public DbSet<StockLedgerEntry> StockLedgerEntries => Set<StockLedgerEntry>();
    public DbSet<StockReservation> StockReservations => Set<StockReservation>();
    public DbSet<ChannelOffer> ChannelOffers => Set<ChannelOffer>();
    public DbSet<ChannelInventoryObservation> ChannelInventoryObservations => Set<ChannelInventoryObservation>();
    public DbSet<MarketplaceComparisonRun> MarketplaceComparisonRuns => Set<MarketplaceComparisonRun>();
    public DbSet<MarketplaceComparisonRow> MarketplaceComparisonRows => Set<MarketplaceComparisonRow>();
    public DbSet<MarketplaceComparisonSamePage> MarketplaceComparisonSamePages => Set<MarketplaceComparisonSamePage>();
    public DbSet<ChannelPriceHistory> ChannelPriceHistory => Set<ChannelPriceHistory>();
    public DbSet<PlatformCredential> PlatformCredentials => Set<PlatformCredential>();
    public DbSet<PlatformCapability> PlatformCapabilities => Set<PlatformCapability>();
    public DbSet<WebhookSubscription> WebhookSubscriptions => Set<WebhookSubscription>();
    public DbSet<SyncCursor> SyncCursors => Set<SyncCursor>();
    public DbSet<ReconciliationCatch> ReconciliationCatches => Set<ReconciliationCatch>();
    public DbSet<ConnectionSyncPolicy> ConnectionSyncPolicies => Set<ConnectionSyncPolicy>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderLine> OrderLines => Set<OrderLine>();
    public DbSet<OrderFinancialAllocation> OrderFinancialAllocations => Set<OrderFinancialAllocation>();
    public DbSet<ShipmentPackage> ShipmentPackages => Set<ShipmentPackage>();
    public DbSet<MarketplaceInvoiceReferenceHistory> MarketplaceInvoiceReferenceHistories => Set<MarketplaceInvoiceReferenceHistory>();
    public DbSet<PackageLineAllocation> PackageLineAllocations => Set<PackageLineAllocation>();
    public DbSet<OrderStatusHistory> OrderStatusHistory => Set<OrderStatusHistory>();
    public DbSet<ShipmentDocument> ShipmentDocuments => Set<ShipmentDocument>();
    public DbSet<ShipmentDocumentAttempt> ShipmentDocumentAttempts => Set<ShipmentDocumentAttempt>();
    public DbSet<CargoProviderMapping> CargoProviderMappings => Set<CargoProviderMapping>();
    public DbSet<ReturnClaim> ReturnClaims => Set<ReturnClaim>();
    public DbSet<ManualResend> ManualResends => Set<ManualResend>();
    public DbSet<ReturnLine> ReturnLines => Set<ReturnLine>();
    public DbSet<ReturnDecision> ReturnDecisions => Set<ReturnDecision>();
    public DbSet<ReturnEvidence> ReturnEvidence => Set<ReturnEvidence>();
    public DbSet<ReturnStockDisposition> ReturnStockDispositions => Set<ReturnStockDisposition>();
    public DbSet<MarketplaceQuestion> MarketplaceQuestions => Set<MarketplaceQuestion>();
    public DbSet<MarketplaceQuestionTemplate> MarketplaceQuestionTemplates => Set<MarketplaceQuestionTemplate>();
    public DbSet<MarketplaceQuestionSyncState> MarketplaceQuestionSyncStates => Set<MarketplaceQuestionSyncState>();
    public DbSet<LegalEntityProfile> LegalEntityProfiles => Set<LegalEntityProfile>();
    public DbSet<InvoicePolicy> InvoicePolicies => Set<InvoicePolicy>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<InvoiceLine> InvoiceLines => Set<InvoiceLine>();
    public DbSet<InvoicePartySnapshot> InvoicePartySnapshots => Set<InvoicePartySnapshot>();
    public DbSet<InvoiceDocument> InvoiceDocuments => Set<InvoiceDocument>();
    public DbSet<ManualOrderInvoiceDocument> ManualOrderInvoiceDocuments => Set<ManualOrderInvoiceDocument>();
    public DbSet<ManualOrderInvoiceDeliveryState> ManualOrderInvoiceDeliveryStates => Set<ManualOrderInvoiceDeliveryState>();
    public DbSet<InvoiceReviewMark> InvoiceReviewMarks => Set<InvoiceReviewMark>();
    public DbSet<InvoiceReturnMove> InvoiceReturnMoves => Set<InvoiceReturnMove>();
    public DbSet<InvoiceSubmissionAttempt> InvoiceSubmissionAttempts => Set<InvoiceSubmissionAttempt>();
    public DbSet<MarketplaceDelivery> MarketplaceDeliveries => Set<MarketplaceDelivery>();
    public DbSet<MarketplaceDeliveryState> MarketplaceDeliveryStates => Set<MarketplaceDeliveryState>();
    public DbSet<DashboardSnapshot> DashboardSnapshots => Set<DashboardSnapshot>();
    public DbSet<DashboardRevenueDaily> DashboardRevenueDaily => Set<DashboardRevenueDaily>();
    public DbSet<DashboardLowStockProjection> DashboardLowStockProjections => Set<DashboardLowStockProjection>();
    public DbSet<DashboardSyncStatusProjection> DashboardSyncStatusProjections => Set<DashboardSyncStatusProjection>();
    public DbSet<ProductImportSession> ProductImportSessions => Set<ProductImportSession>();
    public DbSet<ProductImportStagingRecord> ProductImportStagingRecords => Set<ProductImportStagingRecord>();
    public DbSet<CatalogStructureRun> CatalogStructureRuns => Set<CatalogStructureRun>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Trigram indexes (the brand name search on integration.reference_items).
        builder.HasPostgresExtension("pg_trgm");
        // The Turkish case folding of list searches (TurkishSearchText.Folded): a function mapping, no schema change.
        TurkishSearchText.MapFolded(builder);
        ConfigureIdentity(builder);
        ConfigureIntegration(builder);
        ConfigureOperations(builder);
        ConfigureDashboard(builder);
        builder.ConfigureCatalogModels();
        builder.ConfigureMarketplaceModels();
        builder.ConfigureInvoicingModels();
        builder.ConfigureQuestionModels();
        builder.ConfigureCommissionTariffModels();
        builder.ConfigureMarketplaceFinanceModels();
        builder.ConfigureManualResendModels();
    }

    // ARC-002 / COD-001 (audit 6 Dec 2026): the synchronous save runs the one save path below instead of a hand-kept copy
    // of it (the application calls it nowhere). Nothing here runs under a synchronization context (ASP.NET Core, the
    // worker, tests), so blocking on it cannot deadlock.
    public override int SaveChanges(bool acceptAllChangesOnSuccess) =>
        SaveChangesAsync(acceptAllChangesOnSuccess, CancellationToken.None).GetAwaiter().GetResult();

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        // ARC-002: every step below is named and ordered in SaveHooks.Pipeline (what it reads, what it does, why in this order);
        // SaveHooksArchitectureTests fails when this method and that list disagree.
        // The two guards throw before any step below has added or changed anything (the outbox events, the order columns, the sent marks).
        using (SaveHooks.Time(SaveHooks.AppendOnlyGuard, this)) GuardAppendOnlyAudit();
        using (SaveHooks.Time(SaveHooks.IntegrationJobMetadataCheck, this)) GuardIntegrationJobMetadata();
        using (SaveHooks.Time(SaveHooks.OrderBuyerTypeCheck, this)) OrderBuyerTypes.Check(ChangeTracker);
        using (SaveHooks.Time(SaveHooks.OrderCustomerSearchNameCheck, this)) OrderCustomerSearchNames.Check(ChangeTracker);
        using (SaveHooks.Time(SaveHooks.ResetReaddressedOfferMarks, this)) await ResetReaddressedOfferMarksAsync(cancellationToken);
        using (SaveHooks.Time(SaveHooks.SyncCursorProgress, this)) TrackSyncCursorProgress();
        using (SaveHooks.Time(SaveHooks.DataChangeOutbox, this)) AppendDataChangeOutboxEvents();
        // SIPARIS-STOK-9: the Returns page's card columns of every return claim this save touches: the claims it changes in
        // the save itself (after the outbox events, so the columns raise none), the others right after it, outside the
        // tracker (ReturnCardColumns).
        IReadOnlyCollection<(Guid TenantId, Guid ClaimId)> returnClaims;
        using (SaveHooks.Time(SaveHooks.ReturnCardColumnsBefore, this))
            returnClaims = await ReturnCardColumns.GuardAsync(this, () => ReturnCardColumns.BeforeSaveAsync(this, cancellationToken), []);
        ProductModelLinks.Pending? models;
        using (SaveHooks.Time(SaveHooks.ProductModelLinkCapture, this)) models = ProductModelLinks.Capture(this);
        // KATALOG-10: the product list's cached rule check of the tenants whose cards or variants this save writes.
        IReadOnlyList<Guid> catalogTenants;
        using (SaveHooks.Time(SaveHooks.CatalogListGenerationBump, this)) catalogTenants = CatalogListGenerations.Bump(ChangeTracker);
        // The bell's invoice problem notices of the sale invoices this save moves (InvoiceProblemNotices).
        List<InvoiceProblemNotices.Change>? invoiceProblems;
        using (SaveHooks.Time(SaveHooks.InvoiceProblemCapture, this)) invoiceProblems = CaptureInvoiceProblems();
        // KATALOG-14 phase D5a: a save that adds or changes a card links it to its model and writes the model's values in
        // the same transaction (the caller's, else one opened here), so no reader ever sees a card without its model or a
        // model behind its cards.
        var reported = ModelMirrorReport.Count;
        await using var owned = models is not null && Database.CurrentTransaction is null ? await Database.BeginTransactionAsync(cancellationToken) : null;
        if (owned is not null) OwnsModelLinkTransaction = true;
        try
        {
            int saved;
            // KATALOG-14 phase D5b review 3: the models the save gives a field to are locked before any card row is written.
            if (models is not null)
                using (SaveHooks.Time(SaveHooks.ProductModelLock, this)) await ProductModelLinks.LockPendingModelsAsync(this, models, cancellationToken);
            // KATALOG-14 D5 step B1: a new card is inserted with its model (ProductModelLinks.GiveNewCardsModels).
            if (models is not null)
                using (SaveHooks.Time(SaveHooks.ProductModelGiveNewCards, this)) ProductModelLinks.GiveNewCardsModels(this, models, _timeProvider.GetUtcNow());
            _saving = true;
            // In its own transaction the changes are accepted only after the commit: a link or model write that fails rolls
            // the save back and leaves the tracked entities as they were (the model fields the save gives are
            // kept for the caller's next save: GivenModelFields is cleared only by a save that succeeds), so a retry applies them.
            using (SaveHooks.Time(SaveHooks.EntityFrameworkWrite, this))
            {
                try { saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess && owned is null, cancellationToken); }
                finally { _saving = false; }
            }
            using (SaveHooks.Time(SaveHooks.CatalogListGenerationBumpAfter, this)) CatalogListGenerations.Bump(catalogTenants);
            using (SaveHooks.Time(SaveHooks.ReturnCardColumnsAfter, this))
                await ReturnCardColumns.GuardAsync(this, async () => { await ReturnCardColumns.AfterSaveAsync(this, returnClaims, cancellationToken); return 0; }, 0);
            if (models is not null)
                using (SaveHooks.Time(SaveHooks.ProductModelLinkAfterSave, this)) await LinkProductModelsAsync(models);
            if (owned is not null)
            {
                OwnsModelLinkTransaction = false;
                await owned.CommitAsync(cancellationToken);
                if (acceptAllChangesOnSuccess) ChangeTracker.AcceptAllChanges();
            }
            if (models is not null)
                using (SaveHooks.Time(SaveHooks.ProductModelSettleFresh, this)) await ProductModelLinks.SettleFreshModelsAsync(this, models, cancellationToken);
            using (SaveHooks.Time(SaveHooks.DeferredModelValuesRefresh, this)) await RefreshDeferredModelValuesAsync();
            if (invoiceProblems is not null)
                using (SaveHooks.Time(SaveHooks.InvoiceProblemRecord, this)) await AfterInvoiceSaveAsync(invoiceProblems);
            using (SaveHooks.Time(SaveHooks.GivenModelFieldsForget, this)) ForgetGivenModelFields();
            return saved;
        }
        catch
        {
            if (models is not null)
                using (SaveHooks.Time(SaveHooks.ProductModelFreshForget, this)) ProductModelLinks.ForgetFreshModels(this, models);
            using (SaveHooks.Time(SaveHooks.ModelMirrorReportForget, this)) ForgetModelMirrorReport(reported);
            throw;
        }
        finally
        {
            OwnsModelLinkTransaction = false;
        }
    }

    // The invoice problem notices of saves made inside a transaction, written once it commits (CommitHookTransaction) and
    // dropped when it rolls back: a notice is never written into a caller's transaction (a serializable invoice
    // transaction must not meet the notification rows), and a save that did not stand announces nothing.
    private List<InvoiceProblemNotices.Change>? _pendingInvoiceProblems;

    private List<InvoiceProblemNotices.Change>? CaptureInvoiceProblems()
    {
        try { return InvoiceProblemNotices.Capture(ChangeTracker); }
        catch (Exception exception)
        {
            // The save goes on without its notices, as before; the failure is logged (ARC-002 / COD-001).
            InvoiceProblemNotices.LogFailure(this, InvoiceProblemNotices.CaptureStep, exception);
            return null;
        }
    }

    private async Task AfterInvoiceSaveAsync(List<InvoiceProblemNotices.Change> changes)
    {
        if (Database.CurrentTransaction is not null) { (_pendingInvoiceProblems ??= []).AddRange(changes); return; }
        await InvoiceProblemNotices.RecordAsync(this, changes);
    }

    internal async Task FlushInvoiceProblemsAsync()
    {
        if (Database.CurrentTransaction is not null) return;
        _invoiceProblemSavepoints.Clear();
        if (_pendingInvoiceProblems is not { Count: > 0 } pending) return;
        _pendingInvoiceProblems = null;
        await InvoiceProblemNotices.RecordAsync(this, pending);
    }

    internal void DropPendingInvoiceProblems() { _pendingInvoiceProblems = null; _invoiceProblemSavepoints.Clear(); }

    // A rollback to a savepoint takes back the saves made after it: their notices go with them.
    private readonly Dictionary<string, int> _invoiceProblemSavepoints = new(StringComparer.Ordinal);

    internal void MarkInvoiceProblemSavepoint(string name) => _invoiceProblemSavepoints[name] = _pendingInvoiceProblems?.Count ?? 0;

    internal void RollbackInvoiceProblemsTo(string name)
    {
        if (!_invoiceProblemSavepoints.TryGetValue(name, out var count) || _pendingInvoiceProblems is null) return;
        if (_pendingInvoiceProblems.Count > count) _pendingInvoiceProblems.RemoveRange(count, _pendingInvoiceProblems.Count - count);
    }

    // KATALOG-14 D5 step C (owner, 29 Nov 2026): the model fields the next save gives to existing cards (description, VAT,
    // category, warranty, delivery days) and variants (desi). No card or variant column carries them: a writer names the
    // card (the colour that brings the value, as a written card column did) and the save gives the value to the card's model
    // in its transaction, the model rows locked first (ProductModelLinks.Capture, LockPendingModelsAsync, ModelMirror.ApplyAsync:
    // the model takes it, or keeps its own and reports the colours that brought another, and every other colour's
    // marketplace links are marked). Ürün Hareketleri records the change per colour (ProductFieldChangeRecorder).
    // Bound to the tracker like a changed column (review, 30 Nov 2026): a value is given to a card or variant this context
    // tracks, belongs to that tracked object, and counts only while the object is still tracked; ChangeTracker.Clear, a
    // detach or a new object of the same row tracked later drops it, so it never reaches another unit of work's save. A save
    // that fails keeps it (the same unit of work retried in the same context applies it); one that succeeds clears it.
    private readonly Dictionary<Guid, (Product Card, ModelMirror.FieldChange Change)> _givenFields = [];
    private readonly Dictionary<Guid, (ProductVariant Variant, decimal? Desi)> _givenDesis = [];
    private bool _givenHooked;

    // ARC-002: the steps a save runs, in order, when a test sets it (SaveHooks.Time adds each step as it starts); null in production.
    internal List<string>? SaveHookTrace { get; set; }

    private void HookGiven()
    {
        if (_givenHooked) return;
        _givenHooked = true;
        // A row tracked again (a reload after Clear, a re-attach) is a new unit of work: an older gift of it goes.
        ChangeTracker.Tracked += (_, e) =>
        {
            if (e.Entry.Entity is Product card && _givenFields.TryGetValue(card.Id, out var gift) && !ReferenceEquals(gift.Card, card)) _givenFields.Remove(card.Id);
            if (e.Entry.Entity is ProductVariant variant && _givenDesis.TryGetValue(variant.Id, out var desi) && !ReferenceEquals(desi.Variant, variant)) _givenDesis.Remove(variant.Id);
        };
        ChangeTracker.StateChanged += (_, e) =>
        {
            if (e.NewState != EntityState.Detached) return;
            if (e.Entry.Entity is Product card && _givenFields.TryGetValue(card.Id, out var gift) && ReferenceEquals(gift.Card, card)) _givenFields.Remove(card.Id);
            if (e.Entry.Entity is ProductVariant variant && _givenDesis.TryGetValue(variant.Id, out var desi) && ReferenceEquals(desi.Variant, variant)) _givenDesis.Remove(variant.Id);
        };
    }

    private bool Tracked(object entity) => Entry(entity).State != EntityState.Detached;

    // The values given to cards and variants still tracked (a gift whose object left the tracker is dropped here).
    internal Dictionary<Guid, (Guid TenantId, ModelMirror.FieldChange Change)> GivenModelFields
    {
        get
        {
            foreach (var id in _givenFields.Where(x => !Tracked(x.Value.Card)).Select(x => x.Key).ToList()) _givenFields.Remove(id);
            return _givenFields.ToDictionary(x => x.Key, x => (x.Value.Card.TenantId, x.Value.Change));
        }
    }

    internal Dictionary<Guid, (Guid TenantId, Guid ProductId, decimal? Desi)> GivenModelDesis
    {
        get
        {
            foreach (var id in _givenDesis.Where(x => !Tracked(x.Value.Variant)).Select(x => x.Key).ToList()) _givenDesis.Remove(id);
            return _givenDesis.ToDictionary(x => x.Key, x => (x.Value.Variant.TenantId, x.Value.Variant.ProductId, x.Value.Desi));
        }
    }

    private void Give(Product card, Func<ModelMirror.FieldChange, ModelMirror.FieldChange> give)
    {
        if (!Tracked(card)) throw new InvalidOperationException($"A model field is given to a card this context does not track ({card.Id}).");
        HookGiven();
        var current = _givenFields.TryGetValue(card.Id, out var gift) && ReferenceEquals(gift.Card, card) ? gift.Change : ModelMirror.FieldChange.None;
        _givenFields[card.Id] = (card, give(current));
    }

    public void GiveModelVat(Product card, decimal? rate, string? inclusion) => Give(card, x => x with { Vat = true, VatRate = rate, VatInclusion = inclusion });
    public void GiveModelCategory(Product card, Guid? categoryId) => Give(card, x => x with { Category = true, CategoryId = categoryId });
    public void GiveModelWarranty(Product card, int? months) => Give(card, x => x with { Warranty = true, WarrantyMonths = months });
    public void GiveModelDeliveryDays(Product card, int? days) => Give(card, x => x with { Delivery = true, DeliveryDays = days });
    public void GiveModelDescription(Product card, string description) => Give(card, x => x with { Description = true, DescriptionText = description });

    public void GiveModelDesi(ProductVariant variant, decimal? desi)
    {
        if (!Tracked(variant)) throw new InvalidOperationException($"A desi is given to a variant this context does not track ({variant.Id}).");
        HookGiven();
        _givenDesis[variant.Id] = (variant, desi);
    }

    // A writer that starts a new unit of work in the same context (an import's next model) or drops its changes.
    public void ForgetGivenModelFields()
    {
        _givenFields.Clear();
        _givenDesis.Clear();
    }

    // What the next save gives the card's model (null: nothing), for a writer's "did it change" and Ürün Hareketleri.
    internal ModelMirror.FieldChange? GivenTo(Guid productId) => GivenModelFields.TryGetValue(productId, out var gift) ? gift.Change : null;

    // True while SaveChanges runs its own transaction around a save and its model links (KATALOG-14 phase D5a): the
    // reconcile then takes its advisory locks inside it (ProductModelLinks.ReconcileAsync).
    internal bool OwnsModelLinkTransaction { get; private set; }

    // KATALOG-14 phase D5b: set while a marketplace product import saves (CatalogImportService.SyncProducts). A colour
    // whose VAT, category, warranty or delivery days come in apart from its model's then does not move the model: the
    // model keeps its value, the colour's copy takes it back and PRODUCT_MODEL_VALUES_DIFFER names the difference
    // (ModelMirror). Every other save moves the model and all its colours.
    internal bool MarketplaceCatalogImport { get; set; }

    // KATALOG-14 phase D5b: what the saves since the last read wrote to models and their colours (ModelMirror), for the
    // result messages of the writers ("Model İçindeki 3 Renge Uygulandı"). Read and cleared by the writer.
    internal List<ModelMirror.Applied> ModelMirrorReport { get; } = [];

    // KATALOG-14 phase D5b (owner, 17 Nov 2026): the order a marketplace import brought its new cards in (page and row), per
    // card: the first one gives a new model its values (ProductModelLinks.FirstBroughtIn). Set by the import, cleared after
    // each model group.
    internal Dictionary<Guid, int> ModelOrderHint { get; } = [];

    // How long a save waits for the model rows another save holds (ProductModelLinks.ModelLockTimeout; a test shortens it).
    internal string ModelLockTimeout { get; set; } = ProductModelLinks.ModelLockTimeout;

    // KATALOG-14 phase D5b review: what a save that failed or was rolled back reported (its models were not written): it is
    // dropped, so "Model İçindeki N Renge Uygulandı" counts only what stands.
    internal void ForgetModelMirrorReport(int from)
    {
        if (from < ModelMirrorReport.Count) ModelMirrorReport.RemoveRange(from, ModelMirrorReport.Count - from);
    }

    // KATALOG-14 phase B: the models whose shared values a save inside a caller's transaction changed. The values are not
    // written there: the model row update made a serializable editor save fail with a conflict whenever anything else
    // (the backfill, the scan, a worker's save) wrote the same model meanwhile. They are refreshed right after the
    // transaction commits (CommitHookTransactionFactory), in the refresh's own short transactions; a transaction rolled
    // back leaves them for the next commit, where the refresh simply finds the cards as they are.
    private readonly Dictionary<Guid, HashSet<Guid>> _deferredModelValues = [];
    private bool _refreshingDeferredModelValues;
    // SaveChanges commits its own transaction while EF still holds the context: the deferred models wait for its end.
    private bool _saving;

    internal void DeferModelValues(Guid tenantId, IEnumerable<Guid> modelIds)
    {
        if (!_deferredModelValues.TryGetValue(tenantId, out var set)) _deferredModelValues[tenantId] = set = [];
        set.UnionWith(modelIds);
    }

    // The models deferred by serializable saves, refreshed once no transaction is open: only their derived values
    // (ProductModelValues: category attributes, size chart, a desi the model does not hold yet). The eight model fields are
    // never deferred: a save writes them in its own transaction (ProductModelLinks.AfterSaveAsync, B2a review M1). A failure
    // here is recorded as a PRODUCT_MODEL_LINK_FAILED issue (the commit itself already stands); the nightly model scan
    // recomputes these derived values (it never writes the eight fields), and so does the next save of the model.
    public async Task RefreshDeferredModelValuesAsync()
    {
        if (_refreshingDeferredModelValues || _saving || _deferredModelValues.Count == 0 || Database.CurrentTransaction is not null) return;
        var deferred = _deferredModelValues.ToList();
        _deferredModelValues.Clear();
        _refreshingDeferredModelValues = true;
        try
        {
            foreach (var (tenantId, modelIds) in deferred)
            {
                var now = _timeProvider.GetUtcNow();
                if (modelIds.Count == 0) continue;
                try { await ProductModelValues.RefreshAsync(this, tenantId, modelIds, now, CancellationToken.None); }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    await ProductModelLinks.RecordLinkFailureAsync(this, tenantId, exception, now);
                }
            }
        }
        finally
        {
            _refreshingDeferredModelValues = false;
        }
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.ReplaceService<IRelationalTransactionFactory, CommitHookTransactionFactory>();

    // Runs RefreshDeferredModelValuesAsync after every commit of this context's transactions (each caller's own
    // BeginTransaction(Async) … Commit(Async)), so no transactional caller has to remember it.
    internal sealed class CommitHookTransactionFactory(RelationalTransactionFactoryDependencies dependencies) : RelationalTransactionFactory(dependencies)
    {
        public override RelationalTransaction Create(IRelationalConnection connection, System.Data.Common.DbTransaction transaction, Guid transactionId, IDiagnosticsLogger<DbLoggerCategory.Database.Transaction> logger, bool transactionOwned) =>
            new CommitHookTransaction(connection, transaction, transactionId, logger, transactionOwned, Dependencies.SqlGenerationHelper);
    }

    private sealed class CommitHookTransaction(IRelationalConnection connection, System.Data.Common.DbTransaction transaction, Guid transactionId,
        IDiagnosticsLogger<DbLoggerCategory.Database.Transaction> logger, bool transactionOwned, ISqlGenerationHelper sqlGenerationHelper)
        : RelationalTransaction(connection, transaction, transactionId, logger, transactionOwned, sqlGenerationHelper)
    {
        private bool committed;

        public override void Commit()
        {
            base.Commit();
            committed = true;
            if (Connection.Context is AppDbContext db)
            {
                using (SaveHooks.Time(SaveHooks.CommitDeferredModelValuesRefresh, db)) db.RefreshDeferredModelValuesAsync().GetAwaiter().GetResult();
                using (SaveHooks.Time(SaveHooks.CommitInvoiceProblemFlush, db)) db.FlushInvoiceProblemsAsync().GetAwaiter().GetResult();
            }
        }

        public override async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            await base.CommitAsync(cancellationToken);
            committed = true;
            if (Connection.Context is AppDbContext db)
            {
                using (SaveHooks.Time(SaveHooks.CommitDeferredModelValuesRefresh, db)) await db.RefreshDeferredModelValuesAsync();
                using (SaveHooks.Time(SaveHooks.CommitInvoiceProblemFlush, db)) await db.FlushInvoiceProblemsAsync();
            }
        }

        public override void CreateSavepoint(string name)
        {
            base.CreateSavepoint(name);
            if (Connection.Context is AppDbContext db) db.MarkInvoiceProblemSavepoint(name);
        }

        public override async Task CreateSavepointAsync(string name, CancellationToken cancellationToken = default)
        {
            await base.CreateSavepointAsync(name, cancellationToken);
            if (Connection.Context is AppDbContext db) db.MarkInvoiceProblemSavepoint(name);
        }

        public override void RollbackToSavepoint(string name)
        {
            base.RollbackToSavepoint(name);
            if (Connection.Context is AppDbContext db) db.RollbackInvoiceProblemsTo(name);
        }

        public override async Task RollbackToSavepointAsync(string name, CancellationToken cancellationToken = default)
        {
            await base.RollbackToSavepointAsync(name, cancellationToken);
            if (Connection.Context is AppDbContext db) db.RollbackInvoiceProblemsTo(name);
        }

        // A transaction that ends without its commit took its saves with it: their invoice notices are not written.
        public override void Rollback()
        {
            if (Connection.Context is AppDbContext db) db.DropPendingInvoiceProblems();
            base.Rollback();
        }

        public override Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            if (Connection.Context is AppDbContext db) db.DropPendingInvoiceProblems();
            return base.RollbackAsync(cancellationToken);
        }

        public override void Dispose()
        {
            if (!committed && Connection.Context is AppDbContext db) db.DropPendingInvoiceProblems();
            base.Dispose();
        }

        public override ValueTask DisposeAsync()
        {
            if (!committed && Connection.Context is AppDbContext db) db.DropPendingInvoiceProblems();
            return base.DisposeAsync();
        }
    }

    // Model Kaydı Faz 1: the cards and variants this save added, deleted, re-coded or re-branded are linked to their model
    // (ProductModelLinks), right after the save and in its transaction when there is one. The link only follows the
    // model-code rule, so outside a transaction a failure here leaves a card unlinked (today's rule) and the save stands;
    // inside one the error is the transaction's (PostgreSQL has already aborted it). Outside one any failure (the model
    // refresh included) is recorded as the PRODUCT_MODEL_LINK_FAILED issue: a save that stands never becomes an error.
    private async Task LinkProductModelsAsync(ProductModelLinks.Pending models)
    {
        var now = _timeProvider.GetUtcNow();
        try { await ProductModelLinks.AfterSaveAsync(this, models, now, CancellationToken.None); }
        catch (Exception exception) when (Database.CurrentTransaction is null && exception is not OperationCanceledException)
        {
            foreach (var tenantId in models.Tenants.ToList()) await ProductModelLinks.RecordLinkFailureAsync(this, tenantId, exception, now);
        }
    }

    // K-3: offers of a variant link that now points elsewhere are unsent again (ChannelOfferSendMarks).
    private async Task ResetReaddressedOfferMarksAsync(CancellationToken cancellationToken)
    {
        var targets = ChannelOfferSendMarks.ReaddressedTargets(ChangeTracker);
        if (targets.Count == 0) return;
        ChannelOfferSendMarks.ResetLoaded(this, await ChannelOfferSendMarks.Candidates(this, targets).ToListAsync(cancellationToken), targets);
    }

    private void TrackSyncCursorProgress()
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var entry in ChangeTracker.Entries<SyncCursor>().Where(x => x.State is EntityState.Added or EntityState.Modified))
        {
            if (entry.State == EntityState.Added)
            {
                SyncCursorProgressTracker.TrackAddition(entry.Entity, now);
                continue;
            }

            SyncCursorProgressTracker.TrackModification(
                entry.Entity,
                entry.Property(x => x.OpaqueCursor).OriginalValue,
                entry.Property(x => x.LastModifiedWatermark).OriginalValue,
                entry.Property(x => x.LastSuccessAt).OriginalValue,
                now);
        }
    }

    // A new job row says what it works on and how it started (ResourceType, OperationType, TriggerType); IntegrationJobFactory.New
    // fills them from the job type where the job is built. A job added without them was built by hand: it is refused here, so a
    // creation site nobody saw fails in a test instead of storing the unset values.
    private void GuardIntegrationJobMetadata()
    {
        foreach (var entry in ChangeTracker.Entries<IntegrationJob>().Where(x => x.State == EntityState.Added))
            if (IntegrationJobMetadataPolicy.NeedsStamp(entry.Entity))
                throw new InvalidOperationException(
                    $"Job {entry.Entity.Id} ({entry.Entity.JobType}) was added without its resource, operation and trigger type: build it with IntegrationJobFactory.New (JobEnqueuer.Add).");
    }

    private void AppendDataChangeOutboxEvents()
    {
        var existing = ChangeTracker.Entries<IntegrationOutboxEvent>()
            .Where(x => x.State == EntityState.Added)
            .Select(x => (x.Entity.ResourceType, x.Entity.AggregateType, x.Entity.AggregateId))
            .ToHashSet();
        // Adding an outbox event updates ChangeTracker. Materialize the source
        // entries first so the enumeration is not invalidated by that append.
        // FATURA-FINANS-3: a deleted row is announced too (a return line, an allocation...): the reports read from it as from
        // a changed one. One event per aggregate and save, as for the others; deletes outside the tracker
        // (ExecuteDelete, raw SQL) still announce themselves.
        foreach (var entry in ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList())
        {
            // A row whose only change is a "last checked" time is still saved, but the screens have nothing new to show.
            if (SyncNoOpWrites.IsCheckOnly(entry)) continue;
            // A deleted return claim is announced as a change of its order (as CancelledReturnClaimCleanup does): the report
            // cache can no longer find the claim to place it in a period, but it finds the order (ReportCache).
            var change = entry.State == EntityState.Deleted && entry.Entity is ReturnClaim deletedClaim
                ? (deletedClaim.TenantId, "returns", "Order", deletedClaim.OrderId, (long?)null)
                : OutboxChange(entry.Entity);
            if (change is null || !existing.Add((change.Value.ResourceType, change.Value.AggregateType, change.Value.AggregateId))) continue;
            var now = _timeProvider.GetUtcNow();
            IntegrationOutboxEvents.Add(new IntegrationOutboxEvent
            {
                Id = Guid.CreateVersion7(),
                TenantId = change.Value.TenantId,
                ResourceType = change.Value.ResourceType,
                OperationType = entry.State switch { EntityState.Added => "created", EntityState.Deleted => "deleted", _ => "updated" },
                AggregateType = change.Value.AggregateType,
                AggregateId = change.Value.AggregateId,
                AggregateVersion = change.Value.Version,
                PayloadJson = JsonSerializer.Serialize(new { aggregateType = change.Value.AggregateType, aggregateId = change.Value.AggregateId, version = change.Value.Version }),
                CreatedAt = now,
                NextAttemptAt = now
            });
        }
    }

    private static (Guid TenantId, string ResourceType, string AggregateType, Guid AggregateId, long? Version)? OutboxChange(object entity) => entity switch
    {
        Order value => (value.TenantId, "orders", "Order", value.Id, value.Version),
        OrderLine value => (value.TenantId, "orders", "Order", value.OrderId, value.Version),
        ShipmentPackage value => (value.TenantId, "orders", "ShipmentPackage", value.Id, value.Version),
        PackageLineAllocation value => (value.TenantId, "orders", "ShipmentPackage", value.PackageId, null),
        Product value => (value.TenantId, "products", "Product", value.Id, value.Version),
        ProductVariant value => (value.TenantId, "products", "Product", value.ProductId, value.Version),
        ProductMedia value => (value.TenantId, "products", "Product", value.ProductId, null),
        InventoryItem value => (value.TenantId, "inventory", "InventoryItem", value.Id, value.Version),
        StockLedgerEntry value => (value.TenantId, "inventory", "InventoryItem", value.InventoryItemId, null),
        StockReservation value => (value.TenantId, "inventory", "InventoryItem", value.InventoryItemId, value.Version),
        ReturnClaim value => (value.TenantId, "returns", "ReturnClaim", value.Id, value.Version),
        ReturnLine value => (value.TenantId, "returns", "ReturnClaim", value.ClaimId, null),
        Invoice value => (value.TenantId, "invoices", "Invoice", value.Id, value.Version),
        InvoiceLine value => (value.TenantId, "invoices", "Invoice", value.InvoiceId, null),
        InvoiceDocument value => (value.TenantId, "invoices", "Invoice", value.InvoiceId, null),
        ManualOrderInvoiceDocument value => (value.TenantId, "invoices", "ManualOrderInvoiceDocument", value.Id, value.Version),
        ManualOrderInvoiceDeliveryState value => (value.TenantId, "invoices", "ManualOrderInvoiceDocument", value.DocumentId, value.Version),
        MarketplaceInvoiceReferenceHistory value => (value.TenantId, "invoices", "MarketplaceInvoiceReferenceHistory", value.Id, null),
        MarketplaceDelivery value => (value.TenantId, "invoices", "Invoice", value.InvoiceId, null),
        MarketplaceDeliveryState value => (value.TenantId, "invoices", "Invoice", value.InvoiceId, value.Version),
        PlatformConnection value => (value.TenantId, "connections", "PlatformConnection", value.Id, value.Version),
        MarketplaceQuestion value => (value.TenantId, "questions", "MarketplaceQuestion", value.Id, value.Version),
        _ => null
    };

    private void GuardAppendOnlyAudit()
    {
        if (ChangeTracker.Entries<AuditLog>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Audit log is append-only.");
        if (ChangeTracker.Entries<OrderStatusHistory>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Order status history is append-only.");
        if (ChangeTracker.Entries<ProductChangeEntry>().Any(x => x.State == EntityState.Modified))
            throw new InvalidOperationException("Product change entries are append-only.");
        // ReturnDecision is the mutable lifecycle snapshot for a queued external
        // action. Its evidence and audit records remain immutable; the decision
        // itself must transition through its processing states.
        if (ChangeTracker.Entries<InvoiceLine>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Invoice lines are immutable snapshots.");
        if (ChangeTracker.Entries<InvoicePartySnapshot>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Invoice party snapshots are immutable.");
        if (ChangeTracker.Entries<InvoiceDocument>().Any(x => x.State == EntityState.Deleted || x.State == EntityState.Modified && !IsMissingLinkFill(x)))
            throw new InvalidOperationException("Invoice documents are immutable.");
        // An attempt is written as STARTED before the provider call and completed exactly once with its outcome; after that it is immutable.
        if (ChangeTracker.Entries<InvoiceSubmissionAttempt>().Any(x => x.State == EntityState.Deleted
            || (x.State == EntityState.Modified && !string.Equals(x.OriginalValues.GetValue<string>(nameof(InvoiceSubmissionAttempt.Outcome)), "STARTED", StringComparison.Ordinal))))
            throw new InvalidOperationException("Invoice submission attempts are append-only.");
        if (ChangeTracker.Entries<MarketplaceDelivery>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Marketplace delivery attempts are append-only.");
        if (ChangeTracker.Entries<MarketplaceInvoiceReferenceHistory>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Marketplace invoice reference history is append-only.");
    }

    // ID-1 (audit 6 Dec 2026): the one change an invoice document takes. A PDF stored without its provider's permanent link
    // (rows from before the link was kept) gets that link once, when the document fetch reads the same bytes again
    // (InvoicingJobProcessor.FetchDocument). Only that column moves, only from empty to a value: the bytes, hash, file,
    // provider id and time stay as stored, and a link once set is never replaced or cleared.
    internal static bool IsMissingLinkFill(EntityEntry<InvoiceDocument> entry) =>
        entry.State == EntityState.Modified
        && entry.Entity.DocumentType == "PDF"
        && entry.Properties.Where(property => property.IsModified).Select(property => property.Metadata.Name)
            .SequenceEqual([nameof(InvoiceDocument.PermanentUrl)])
        && entry.OriginalValues.GetValue<string?>(nameof(InvoiceDocument.PermanentUrl)) is null
        && !string.IsNullOrWhiteSpace(entry.Entity.PermanentUrl);

    private static void ConfigureIdentity(ModelBuilder builder)
    {
        builder.Entity<ApplicationUser>().ToTable("users", "iam");
        builder.Entity<ApplicationUser>(entity => { entity.Property(x => x.DisplayName).HasMaxLength(160); entity.Property(x => x.Status).HasMaxLength(24); });
        builder.Entity<IdentityRole<Guid>>().ToTable("roles", "iam");
        builder.Entity<IdentityUserRole<Guid>>().ToTable("user_roles", "iam");
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims", "iam");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins", "iam");
        builder.Entity<IdentityRoleClaim<Guid>>().ToTable("role_claims", "iam");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens", "iam");

        builder.Entity<Tenant>(entity =>
        {
            entity.ToTable("tenants", "iam"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Code).HasMaxLength(64); entity.HasIndex(x => x.Code).IsUnique();
            entity.Property(x => x.DisplayName).HasMaxLength(160); entity.Property(x => x.Timezone).HasMaxLength(64);
            entity.Property(x => x.Status).HasConversion(RecordStatusConverter).HasMaxLength(24); entity.Property(x => x.Version).IsConcurrencyToken();
        });
        builder.Entity<TenantSetting>(entity =>
        {
            entity.ToTable("tenant_settings", "iam"); entity.HasKey(x => new { x.TenantId, x.Key });
            entity.Property(x => x.Key).HasMaxLength(128);
            entity.Property(x => x.ValueJson).HasColumnType("jsonb");
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<TenantMembership>(entity =>
        {
            entity.ToTable("tenant_memberships", "iam"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.UserId }).IsUnique();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            entity.Property(x => x.Role).HasConversion(MembershipRoleConverter).HasMaxLength(24); entity.Property(x => x.Status).HasConversion(RecordStatusConverter).HasMaxLength(24);
            entity.Property(x => x.Version).IsConcurrencyToken();
        });
        builder.Entity<TenantInvitation>(entity =>
        {
            entity.ToTable("tenant_invitations", "iam"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.UserId }).IsUnique();
            entity.HasIndex(x => x.UserId);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.Role).HasConversion(MembershipRoleConverter).HasMaxLength(24);
            entity.Property(x => x.Email).HasMaxLength(256); entity.Property(x => x.DisplayName).HasMaxLength(160);
        });
        builder.Entity<UserSecurity>(entity =>
        {
            entity.ToTable("user_security", "iam"); entity.HasKey(x => x.UserId);
            entity.Property(x => x.TotpState).HasConversion(TotpStateConverter).HasMaxLength(24); entity.Property(x => x.ProtectedTotpSecret).HasMaxLength(2048); entity.Property(x => x.PendingProtectedTotpSecret).HasMaxLength(2048);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<ApplicationUser>().WithOne().HasForeignKey<UserSecurity>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<RecoveryCode>(entity =>
        {
            entity.ToTable("recovery_codes", "iam"); entity.HasKey(x => x.Id);
            entity.Property(x => x.CodeDigest).HasMaxLength(128); entity.HasIndex(x => new { x.UserId, x.CodeDigest }).IsUnique();
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<UserSession>(entity =>
        {
            entity.ToTable("user_sessions", "iam"); entity.HasKey(x => x.Id);
            entity.Property(x => x.State).HasConversion(SessionStateConverter).HasMaxLength(40); entity.Property(x => x.TokenHash).HasMaxLength(128);
            entity.HasIndex(x => x.TokenHash).IsUnique(); entity.HasIndex(x => new { x.UserId, x.State });
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<BootstrapState>(entity =>
        {
            entity.ToTable("bootstrap_state", "iam"); entity.HasKey(x => x.Key); entity.Property(x => x.Key).HasMaxLength(64);
            entity.Property(x => x.ConfigurationFingerprint).HasMaxLength(128); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureIntegration(ModelBuilder builder)
    {
        builder.Entity<IntegrationJob>(entity =>
        {
            // ck_jobs_status (VERITABANI-DAGITIM-15): a mistyped status (raw SQL, a hand fix) would leave a job no screen or
            // sweep sees. The list is JobStatusConverter's output; StatusCheckConstraintModelTests keeps them equal.
            entity.ToTable("jobs", "integration", table =>
            {
                table.HasCheckConstraint("ck_job_attempt_bounds", "\"AttemptCount\" >= 0 AND \"MaxAttempts\" > 0 AND \"AttemptCount\" <= \"MaxAttempts\"");
                table.HasCheckConstraint("ck_jobs_status", "\"Status\" IN ('PENDING', 'LEASED', 'RETRY_SCHEDULED', 'BLOCKED', 'MANUAL_REVIEW', 'SUCCEEDED', 'DEAD', 'CANCELLED')");
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.JobType).HasMaxLength(96); entity.Property(x => x.ResourceType).HasMaxLength(48).HasDefaultValue("jobs");
            entity.Property(x => x.OperationType).HasMaxLength(64).HasDefaultValue("execute");
            entity.Property(x => x.TriggerType).HasMaxLength(32).HasDefaultValue("system"); entity.Property(x => x.JobDedupKey).HasMaxLength(256);
            entity.Property(x => x.EffectIdempotencyKey).HasMaxLength(256); entity.Property(x => x.PayloadHash).HasMaxLength(128);
            entity.Property(x => x.Status).HasConversion(JobStatusConverter).HasMaxLength(24);
            entity.Property(x => x.CreatedAt).HasDefaultValueSql("now()").ValueGeneratedOnAdd();
            entity.Property(x => x.MaxAttempts).HasDefaultValue(JobRetryPolicy.DefaultMaxAttempts);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.ProgressLabel).HasMaxLength(256); entity.Property(x => x.LockGroup).HasMaxLength(48);
            entity.HasIndex(x => new { x.TenantId, x.JobType, x.JobDedupKey }).IsUnique();
            entity.HasIndex(x => new { x.Status, x.Priority, x.AvailableAt, x.CreatedAt });
            // The job list pages a tenant's jobs newest first (CreatedAt DESC, Id DESC). Created CONCURRENTLY by
            // migration AddJobListAndAttemptIndexes.
            entity.HasIndex(x => new { x.TenantId, x.CreatedAt, x.Id }).IsDescending(false, true, true);
            // A connection's later success of a job type (OpenJobFailures' flow recovery, the matrix, the issue sync).
            // Created CONCURRENTLY by migration OperationalIssueLifecycleIndexes.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.JobType, x.CompletedAt }).HasFilter("\"Status\" = 'SUCCEEDED'").HasDatabaseName("IX_jobs_succeeded_flow");
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<JobAttempt>(entity =>
        {
            entity.ToTable("job_attempts", "integration"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.JobId, x.AttemptNumber }).IsUnique();
            // A tenant's recent attempts (connection error history) read by time and joined to their job. It also
            // serves the tenant foreign key, so the former single-column TenantId index is gone.
            entity.HasIndex(x => new { x.TenantId, x.StartedAt }).IncludeProperties(x => x.JobId);
            entity.Property(x => x.Lane).HasMaxLength(40);
            entity.HasOne<IntegrationJob>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<JobVariantResult>(entity =>
        {
            entity.ToTable("job_variant_results", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Barcode).HasMaxLength(256); entity.Property(x => x.StockCode).HasMaxLength(256);
            entity.Property(x => x.Status).HasMaxLength(24); entity.Property(x => x.Reason).HasMaxLength(2000);
            entity.HasIndex(x => new { x.JobId, x.Barcode }).IsUnique();
            entity.HasIndex(x => x.TenantId);
            entity.HasOne<IntegrationJob>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ReconciliationCatch>(entity =>
        {
            entity.ToTable("reconciliation_catches", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(16);
            entity.Property(x => x.ExternalId).HasMaxLength(128);
            entity.Property(x => x.JobType).HasMaxLength(80);
            entity.Property(x => x.Source).HasMaxLength(64);
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.InsertedAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformConnection>().WithMany().HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<JobReadSummary>(entity =>
        {
            entity.ToTable("job_read_summaries", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(32);
            entity.HasIndex(x => x.JobId).IsUnique();
            entity.HasIndex(x => x.TenantId);
            entity.HasOne<IntegrationJob>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<InboxMessage>(entity =>
        {
            entity.ToTable("inbox_messages", "integration"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.Source, x.ExternalMessageId }).IsUnique();
            // The hourly retention deletes processed rows older than a month.
            entity.HasIndex(x => x.ProcessedAt).HasFilter("\"ProcessedAt\" IS NOT NULL");
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ExternalEffectRecord>(entity =>
        {
            entity.ToTable("external_effect_records", "integration"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.EffectType, x.IdempotencyKey }).IsUnique();
            entity.Property(x => x.Action).HasMaxLength(64); entity.Property(x => x.ExpectedValue).HasMaxLength(256); entity.Property(x => x.Outcome).HasMaxLength(32);
            entity.HasIndex(x => x.CreatedAt).HasFilter("\"CompletedAt\" IS NULL");
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<IntegrationOutboxEvent>(entity =>
        {
            entity.ToTable("outbox_events", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.ResourceType).HasMaxLength(48);
            entity.Property(x => x.OperationType).HasMaxLength(64);
            entity.Property(x => x.AggregateType).HasMaxLength(96);
            entity.Property(x => x.PayloadJson).HasColumnType("jsonb");
            entity.Property(x => x.LastDispatchError).HasMaxLength(512);
            entity.Property(x => x.CreatedAt).HasDefaultValueSql("now()").ValueGeneratedOnAdd();
            entity.HasIndex(x => new { x.PublishedAt, x.NextAttemptAt, x.CreatedAt });
            entity.HasIndex(x => new { x.TenantId, x.CreatedAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<IntegrationFailureAcknowledgement>(entity =>
        {
            entity.ToTable("failure_acknowledgements", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Flow).HasMaxLength(16); entity.Property(x => x.AcknowledgedByName).HasMaxLength(160);
            // One mark per connection and flow; a later mark moves it forward.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.Flow }).IsUnique();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<IntegrationJobAcknowledgement>(entity =>
        {
            entity.ToTable("job_acknowledgements", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.AcknowledgedByName).HasMaxLength(160);
            // One mark per job; it goes with its job (the retention, a reset or a connection's deletion removing it).
            entity.HasIndex(x => x.JobId).IsUnique();
            entity.HasIndex(x => x.TenantId);
            entity.HasOne<IntegrationJob>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<FullStockReconcileRun>(entity =>
        {
            entity.ToTable("full_stock_reconcile_runs", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasMaxLength(16); entity.Property(x => x.Trigger).HasMaxLength(16);
            entity.Property(x => x.RequestKey).HasMaxLength(100); entity.Property(x => x.PauseReason).HasMaxLength(500);
            entity.Property(x => x.PriceMode).HasMaxLength(16).HasDefaultValue("STOCK"); entity.Property(x => x.PriceHeldReason).HasMaxLength(16);
            // The nightly diff columns (plan of 2 Dec 2026, §5.1): nullable or with a default, so adding them rewrites nothing.
            entity.Property(x => x.Mode).HasMaxLength(8).HasDefaultValue(MarketplaceHub.Application.FullStockReconcileModes.Full);
            entity.Property(x => x.Phase).HasMaxLength(16); entity.Property(x => x.FallbackReason).HasMaxLength(500);
            entity.Property(x => x.VerifyAttempts).HasDefaultValue(0);
            entity.Property(x => x.OutcomeJson).HasColumnType("text");
            entity.Property(x => x.Cycle).HasMaxLength(8); entity.Property(x => x.Breaker).HasMaxLength(32);
            entity.Property(x => x.Version).IsConcurrencyToken();
            // One running or paused run per connection; the same request key names one start.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId }).IsUnique().HasFilter("\"Status\" IN ('RUNNING', 'PAUSED')").HasDatabaseName("ux_full_stock_reconcile_runs_open");
            entity.HasIndex(x => new { x.TenantId, x.RequestKey });
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.CreatedAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<FullStockReconcileSchedule>(entity =>
        {
            entity.ToTable("full_stock_reconcile_schedules", "integration", table =>
            {
                table.HasCheckConstraint("ck_full_stock_reconcile_schedule",
                    "\"Hour\" BETWEEN 0 AND 23 AND \"Minute\" BETWEEN 0 AND 59 AND \"DayOfWeek\" BETWEEN 0 AND 6 AND \"Frequency\" IN ('OFF', 'DAILY', 'WEEKLY', 'HOURLY', 'EVERY_2_HOURS', 'EVERY_4_HOURS')");
                table.HasCheckConstraint("ck_full_stock_reconcile_schedule_mode", "\"Mode\" IN ('FULL', 'SHADOW', 'DIFF')");
                table.HasCheckConstraint("ck_full_stock_reconcile_schedule_cycle_mode", "\"CycleMode\" IS NULL OR \"CycleMode\" IN ('SHADOW', 'DIFF')");
            });
            entity.Property(x => x.CycleMode).HasMaxLength(8);
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Frequency).HasMaxLength(16);
            entity.Property(x => x.Mode).HasMaxLength(8).HasDefaultValue(MarketplaceHub.Application.FullStockReconcileModes.Full);
            entity.Property(x => x.LastSkipReason).HasMaxLength(300);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId }).IsUnique();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<FullStockReconcileLine>(entity =>
        {
            entity.ToTable("full_stock_reconcile_lines", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Unit).HasMaxLength(256); entity.Property(x => x.DiffFields).HasMaxLength(128); entity.Property(x => x.ReadOutcome).HasMaxLength(32);
            entity.Property(x => x.PanelStockAtRead).HasPrecision(19, 4); entity.Property(x => x.MarketStockAtRead).HasPrecision(19, 4);
            entity.Property(x => x.PanelSaleAtRead).HasPrecision(19, 4); entity.Property(x => x.MarketSaleAtRead).HasPrecision(19, 4);
            entity.Property(x => x.PanelListAtRead).HasPrecision(19, 4); entity.Property(x => x.MarketListAtRead).HasPrecision(19, 4);
            entity.Property(x => x.SendResult).HasMaxLength(32); entity.Property(x => x.SendErrorCode).HasMaxLength(128);
            entity.Property(x => x.SentQuantity).HasPrecision(19, 4); entity.Property(x => x.SentSalePrice).HasPrecision(19, 4); entity.Property(x => x.SentListPrice).HasPrecision(19, 4);
            entity.Property(x => x.PriceHeldReason).HasMaxLength(32);
            entity.Property(x => x.VerifyStock).HasPrecision(19, 4); entity.Property(x => x.VerifySale).HasPrecision(19, 4); entity.Property(x => x.VerifyList).HasPrecision(19, 4);
            entity.Property(x => x.Outcome).HasMaxLength(40); entity.Property(x => x.OutcomeNote).HasMaxLength(500);
            // A run's lines by outcome (the morning summary), and one variant's nights, newest first.
            entity.HasIndex(x => new { x.RunId, x.Outcome });
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.VariantId, x.CreatedAt }).IsDescending(false, false, false, true);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<PriceStockSendLog>(entity =>
        {
            entity.ToTable("price_stock_send_log", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.PlatformCode).HasMaxLength(32); entity.Property(x => x.Barcode).HasMaxLength(256); entity.Property(x => x.StockCode).HasMaxLength(256);
            entity.Property(x => x.PreviousQuantity).HasPrecision(19, 4); entity.Property(x => x.NewQuantity).HasPrecision(19, 4);
            entity.Property(x => x.PreviousSalePrice).HasPrecision(19, 4); entity.Property(x => x.NewSalePrice).HasPrecision(19, 4);
            entity.Property(x => x.PreviousListPrice).HasPrecision(19, 4); entity.Property(x => x.NewListPrice).HasPrecision(19, 4);
            entity.Property(x => x.Currency).HasMaxLength(3); entity.Property(x => x.Trigger).HasMaxLength(32); entity.Property(x => x.Result).HasMaxLength(24);
            entity.Property(x => x.ExternalRequestId).HasMaxLength(256); entity.Property(x => x.ErrorCode).HasMaxLength(100); entity.Property(x => x.ErrorMessage).HasMaxLength(500); entity.Property(x => x.ShadowResult).HasMaxLength(24);
            // The log page reads a tenant's rows newest first (also the retention's per-tenant walk); a product's history
            // and a store's rows the same way; the poll finds its job's rows.
            entity.HasIndex(x => new { x.TenantId, x.CreatedAt, x.Id }).IsDescending(false, true, true);
            entity.HasIndex(x => new { x.TenantId, x.VariantId, x.CreatedAt, x.Id }).IsDescending(false, false, true, true);
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.CreatedAt, x.Id }).IsDescending(false, false, true, true);
            entity.HasIndex(x => x.JobId);
            // A submit reads each line's previous values from the offer's own applied rows, newest first (PriceStockSendLogRecorder.AddAsync):
            // before this index it read the connection's whole log (about 19,000 rows) for every request. Created CONCURRENTLY by
            // migration AddPriceStockSendLogOfferIndex.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.OfferId, x.CreatedAt }).IsDescending(false, false, false, true);
            // The hourly repair pass looks for rows still SUBMITTED across every tenant (PriceStockSendLogRepair); almost
            // none are, so this nearly empty partial index keeps that look off the whole table (PRF-004).
            entity.HasIndex(x => new { x.CreatedAt, x.Id }).HasFilter("\"Result\" = 'SUBMITTED'").HasDatabaseName("IX_price_stock_send_log_Submitted_CreatedAt_Id");
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        // Offer write model, phase F0 (plan of 5 Dec 2026): one row per offer, gone with it (ON DELETE CASCADE, so the raw
        // offer deletes of a product or connection purge need no statement of their own). Written only by its shadow
        // (OfferWriteShadow) with raw SQL; the migration sets fillfactor 80 so its frequent updates stay on the page.
        builder.Entity<OfferWriteState>(entity =>
        {
            entity.ToTable("offer_write_states", "inventory"); entity.HasKey(x => x.OfferId);
            entity.Property(x => x.Code).HasMaxLength(256); entity.Property(x => x.PlatformCode).HasMaxLength(32);
            entity.Property(x => x.StockMode).HasMaxLength(32).HasDefaultValue("SEND");
            entity.Property(x => x.StockDesired).HasPrecision(19, 4); entity.Property(x => x.StockInFlightValue).HasPrecision(19, 4); entity.Property(x => x.StockConfirmed).HasPrecision(19, 4);
            entity.Property(x => x.StockSourceStamp).HasMaxLength(200); entity.Property(x => x.StockInFlightPhase).HasMaxLength(16);
            entity.Property(x => x.StockConfirmedState).HasMaxLength(16).HasDefaultValue("NONE"); entity.Property(x => x.StockConfirmedCode).HasMaxLength(256);
            entity.Property(x => x.StockRefusedHash).HasMaxLength(128); entity.Property(x => x.StockLastResult).HasMaxLength(24); entity.Property(x => x.StockLastErrorCode).HasMaxLength(100);
            entity.Property(x => x.PriceDesiredSale).HasPrecision(19, 4); entity.Property(x => x.PriceDesiredList).HasPrecision(19, 4);
            entity.Property(x => x.PriceInFlightSale).HasPrecision(19, 4); entity.Property(x => x.PriceInFlightList).HasPrecision(19, 4);
            entity.Property(x => x.PriceConfirmedSale).HasPrecision(19, 4); entity.Property(x => x.PriceConfirmedList).HasPrecision(19, 4);
            entity.Property(x => x.PriceDesiredHash).HasMaxLength(128); entity.Property(x => x.PriceSourceStamp).HasMaxLength(300); entity.Property(x => x.PriceHoldReason).HasMaxLength(24);
            entity.Property(x => x.PriceInFlightPhase).HasMaxLength(16);
            entity.Property(x => x.PriceConfirmedState).HasMaxLength(16).HasDefaultValue("NONE"); entity.Property(x => x.PriceConfirmedCode).HasMaxLength(256);
            entity.Property(x => x.PriceRefusedHash).HasMaxLength(128); entity.Property(x => x.PriceLastResult).HasMaxLength(24); entity.Property(x => x.PriceLastErrorCode).HasMaxLength(100);
            entity.Property(x => x.ObservedStock).HasPrecision(19, 4); entity.Property(x => x.ObservedSale).HasPrecision(19, 4); entity.Property(x => x.ObservedList).HasPrecision(19, 4);
            entity.Property(x => x.Version).HasDefaultValue(1L);
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.VariantId }).IsUnique();
            // The 15-minute pass and the dispatch (F1) read the due rows; the timeout scan the rows with a send in flight.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.VariantId }, "IX_offer_write_states_needs_send").HasFilter("\"NeedsSend\"");
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId }, "IX_offer_write_states_in_flight").HasFilter("\"StockInFlightJobId\" IS NOT NULL OR \"PriceInFlightJobId\" IS NOT NULL");
            entity.HasOne<ChannelOffer>().WithMany().HasForeignKey(x => new { x.TenantId, x.OfferId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<OfferWriteShadowDiff>(entity =>
        {
            entity.ToTable("offer_write_shadow_diffs", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(40); entity.Property(x => x.Fingerprint).HasMaxLength(200);
            entity.Property(x => x.Detail).HasColumnType("jsonb");
            entity.HasIndex(x => new { x.TenantId, x.CreatedAt });
            entity.HasIndex(x => new { x.TenantId, x.OfferId, x.Kind, x.Fingerprint }).IsUnique();
            // No foreign key: a measurement row must never stop a tenant's or connection's removal; the retention, the resets and
            // the connection purge remove it by its columns.
        });
        builder.Entity<ProductChangeEntry>(entity =>
        {
            entity.ToTable("product_change_entries", "catalog"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(24); entity.Property(x => x.Source).HasMaxLength(32);
            entity.Property(x => x.PreviousStatus).HasMaxLength(16); entity.Property(x => x.NewStatus).HasMaxLength(16);
            entity.Property(x => x.PreviousSalePrice).HasPrecision(19, 4); entity.Property(x => x.NewSalePrice).HasPrecision(19, 4);
            entity.Property(x => x.PreviousListPrice).HasPrecision(19, 4); entity.Property(x => x.NewListPrice).HasPrecision(19, 4);
            entity.Property(x => x.Note).HasMaxLength(200); entity.Property(x => x.CorrelationId).HasMaxLength(128);
            entity.Property(x => x.Field).HasMaxLength(24); entity.Property(x => x.PreviousValue).HasMaxLength(400); entity.Property(x => x.NewValue).HasMaxLength(400);
            // Ürün Hareketleri reads a tenant's rows newest first; a product's purge goes by product. No foreign keys: a
            // history row never blocks deleting what it names.
            entity.HasIndex(x => new { x.TenantId, x.OccurredAt, x.Id }).IsDescending(false, true, true);
            entity.HasIndex(x => new { x.TenantId, x.ProductId });
        });
    }

    private static void ConfigureOperations(ModelBuilder builder)
    {
        builder.Entity<AuditLog>(entity =>
        {
            entity.ToTable("audit_logs", "ops"); entity.HasKey(x => x.Id); entity.Property(x => x.Id).UseIdentityAlwaysColumn();
            entity.Property(x => x.Action).HasMaxLength(96); entity.Property(x => x.Reason).HasMaxLength(512);
        });
        builder.Entity<PanelNotification>(entity =>
        {
            entity.ToTable("panel_notifications", "ops"); entity.HasKey(x => x.Id);
            entity.Property(x => x.ClientKey).HasMaxLength(120); entity.Property(x => x.Severity).HasMaxLength(16); entity.Property(x => x.Category).HasMaxLength(24);
            entity.Property(x => x.Title).HasMaxLength(200); entity.Property(x => x.Message).HasMaxLength(2000); entity.Property(x => x.Href).HasMaxLength(500);
            entity.Property(x => x.ActionLabel).HasMaxLength(80); entity.Property(x => x.PlatformCode).HasMaxLength(32); entity.Property(x => x.StoreName).HasMaxLength(160);
            // The bell's id of the notification: a repeat send updates the same row. The center reads a tenant's rows
            // newest first; the retention removes rows by age.
            entity.HasIndex(x => new { x.TenantId, x.ClientKey }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.CreatedAt, x.Id }).IsDescending(false, true, true);
            entity.HasIndex(x => x.CreatedAt);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<PanelNotificationUserState>(entity =>
        {
            // One row per shared notice and person; it goes with its notice (retention, resets).
            entity.ToTable("panel_notification_user_states", "ops"); entity.HasKey(x => new { x.NotificationId, x.UserId });
            entity.HasIndex(x => new { x.TenantId, x.UserId });
            entity.HasOne<PanelNotification>().WithMany().HasForeignKey(x => x.NotificationId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<OrderQuarantineEntry>(entity =>
        {
            entity.ToTable("order_quarantine", "sales"); entity.HasKey(x => x.Id);
            entity.Property(x => x.PlatformCode).HasMaxLength(32); entity.Property(x => x.ExternalOrderId).HasMaxLength(256);
            entity.Property(x => x.ReasonCode).HasMaxLength(96); entity.Property(x => x.Status).HasMaxLength(24);
            // One row per marketplace order (OrderQuarantine.NoteAsync upserts on it); the list reads a tenant's rows by state.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ExternalOrderId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.Status, x.LastSeenAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ReturnQuarantineEntry>(entity =>
        {
            entity.ToTable("return_quarantine", "sales"); entity.HasKey(x => x.Id);
            entity.Property(x => x.PlatformCode).HasMaxLength(32); entity.Property(x => x.ExternalClaimId).HasMaxLength(256);
            entity.Property(x => x.ReasonCode).HasMaxLength(96); entity.Property(x => x.Status).HasMaxLength(24);
            // One row per marketplace claim (ReturnQuarantine.NoteAsync upserts on it); the list reads a tenant's rows by state.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ExternalClaimId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.Status, x.LastSeenAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<OperationalIssue>(entity =>
        {
            entity.ToTable("operational_issues", "ops"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(24); entity.HasIndex(x => new { x.TenantId, x.DedupeKey }).IsUnique();
            entity.Property(x => x.Kind).HasMaxLength(32); entity.Property(x => x.Subject).HasMaxLength(256); entity.Property(x => x.ResolutionKind).HasMaxLength(16);
            entity.Property(x => x.AcknowledgedByName).HasMaxLength(256); entity.Property(x => x.AcknowledgedStateCode).HasMaxLength(128);
            // PostgreSQL's xmin as the concurrency token (no column of its own): the issue sync never overwrites an owner's
            // "Görüldü" or close saved after it read the record (OperationalIssueSync), nor the owner one the sync saved.
            entity.Property<uint>("xmin").IsRowVersion();
            // A connection's problems by kind (the issue sync and the connection's issue list). Created CONCURRENTLY by migration OperationalIssueLifecycleIndexes.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.Kind, x.Status });
        });
        builder.Entity<FeatureFlag>(entity =>
        {
            entity.ToTable("feature_flags", "ops"); entity.HasKey(x => x.Key); entity.Property(x => x.Key).HasMaxLength(128);
            entity.Property(x => x.Version).IsConcurrencyToken();
        });
        builder.Entity<FileAsset>(entity =>
        {
            entity.ToTable("file_assets", "ops"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Classification).HasMaxLength(48); entity.Property(x => x.RelativePath).HasMaxLength(512);
            entity.Property(x => x.OriginalNameSafe).HasMaxLength(256); entity.Property(x => x.MimeType).HasMaxLength(128);
            entity.Property(x => x.Status).HasMaxLength(24);
            entity.HasIndex(x => new { x.TenantId, x.RelativePath }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.Sha256, x.Classification });
            // The picture archive's per-tenant reads (the scheduler's "has linked pictures", the due and summary queries).
            entity.HasIndex(x => new { x.TenantId, x.Classification, x.Status });
            // K11: one active upload per image content, so a parallel upload of the same picture fails on save and reuses
            // the first one (CatalogEndpoints) instead of storing a second asset. Live had no duplicates when it was added.
            entity.HasIndex(x => new { x.TenantId, x.Sha256 }, "UX_file_assets_active_product_media_sha256").IsUnique().HasFilter("\"Classification\" = 'PRODUCT_MEDIA' AND \"ArchivedAt\" IS NULL");
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<FileAssetArchive>(entity =>
        {
            entity.ToTable("file_asset_archives", "ops", table => table.HasCheckConstraint("ck_file_asset_archives_status", "\"Status\" IN ('ARCHIVED','FAILED','SOURCE_GONE','DAMAGED')"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasMaxLength(16); entity.Property(x => x.SourceUrl).HasMaxLength(512); entity.Property(x => x.ArchivePath).HasMaxLength(256);
            entity.Property(x => x.Sha256).HasMaxLength(64); entity.Property(x => x.MimeType).HasMaxLength(32); entity.Property(x => x.SourceETag).HasMaxLength(256);
            entity.Property(x => x.FailureReason).HasMaxLength(48);
            // One record per asset and version; the archive and verification passes read an asset's version 1 by it.
            entity.HasIndex(x => new { x.TenantId, x.AssetRef, x.Version }).IsUnique();
            // The passes' queues: due retries, the oldest verified files, the oldest checked sources.
            entity.HasIndex(x => new { x.TenantId, x.Status, x.NextAttemptAt });
            entity.HasIndex(x => new { x.TenantId, x.LastVerifiedAt });
            entity.HasIndex(x => new { x.TenantId, x.LastSourceCheckAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ApiIdempotencyRecord>(entity =>
        {
            entity.ToTable("api_idempotency_records", "ops"); entity.HasKey(x => x.Id);
            entity.Property(x => x.RouteTemplate).HasMaxLength(256); entity.Property(x => x.IdempotencyKey).HasMaxLength(256);
            entity.Property(x => x.RequestHash).HasMaxLength(128); entity.Property(x => x.State).HasMaxLength(24); entity.Property(x => x.ResponseBody).HasColumnType("text");
            entity.HasIndex(x => new { x.TenantId, x.RouteTemplate, x.IdempotencyKey }).IsUnique(); entity.HasIndex(x => x.ExpiresAt);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureDashboard(ModelBuilder builder)
    {
        builder.Entity<DashboardSnapshot>(entity =>
        {
            entity.ToTable("snapshot", "dashboard"); entity.HasKey(x => x.TenantId);
            entity.Property(x => x.PendingByPlatformJson).HasColumnType("jsonb");
            entity.Property(x => x.RecentJobCount).HasDefaultValue(0);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<DashboardRevenueDaily>(entity =>
        {
            entity.ToTable("revenue_daily", "dashboard"); entity.HasKey(x => new { x.TenantId, x.Day, x.PlatformName, x.Currency });
            entity.Property(x => x.Day).HasColumnType("date"); entity.Property(x => x.PlatformName).HasMaxLength(160); entity.Property(x => x.Currency).HasMaxLength(3);
            entity.HasIndex(x => new { x.TenantId, x.Day });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<DashboardLowStockProjection>(entity =>
        {
            entity.ToTable("low_stock", "dashboard"); entity.HasKey(x => new { x.TenantId, x.ProductId });
            entity.Property(x => x.Title).HasMaxLength(512); entity.Property(x => x.PrimaryImageUrl).HasMaxLength(1024);
            entity.HasIndex(x => new { x.TenantId, x.TotalStock });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<DashboardSyncStatusProjection>(entity =>
        {
            entity.ToTable("sync_status", "dashboard"); entity.HasKey(x => new { x.TenantId, x.ResourceType });
            entity.Property(x => x.ResourceType).HasMaxLength(48); entity.Property(x => x.DisplayName).HasMaxLength(96);
            entity.Property(x => x.Kind).HasMaxLength(32); entity.Property(x => x.Status).HasMaxLength(32);
            entity.Property(x => x.LastErrorCode).HasMaxLength(128); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static readonly ValueConverter<JobStatus, string> JobStatusConverter = new(
        value => value == JobStatus.RetryScheduled ? "RETRY_SCHEDULED" : value == JobStatus.ManualReview ? "MANUAL_REVIEW" : value.ToString().ToUpperInvariant(),
        value => value == "RETRY_SCHEDULED" ? JobStatus.RetryScheduled : value == "MANUAL_REVIEW" ? JobStatus.ManualReview : Enum.Parse<JobStatus>(value, true));
    private static readonly ValueConverter<MembershipRole, string> MembershipRoleConverter = new(
        value => value == MembershipRole.Owner ? "OWNER" : value == MembershipRole.Administrator ? "ADMINISTRATOR" : value == MembershipRole.Operations ? "OPERATIONS" : value == MembershipRole.Accounting ? "ACCOUNTING" : "READ_ONLY",
        value => value == "ADMINISTRATOR" ? MembershipRole.Administrator : value == "OPERATIONS" ? MembershipRole.Operations : value == "ACCOUNTING" ? MembershipRole.Accounting : value == "READ_ONLY" ? MembershipRole.ReadOnly : MembershipRole.Owner);
    private static readonly ValueConverter<RecordStatus, string> RecordStatusConverter = new(
        value => value == RecordStatus.Active ? "ACTIVE" : "DISABLED",
        value => value == "ACTIVE" ? RecordStatus.Active : RecordStatus.Disabled);
    private static readonly ValueConverter<TotpState, string> TotpStateConverter = new(
        value => value == TotpState.Disabled ? "DISABLED" : value == TotpState.Pending ? "PENDING" : "ENABLED",
        value => value == "PENDING" ? TotpState.Pending : value == "ENABLED" ? TotpState.Enabled : TotpState.Disabled);
    private static readonly ValueConverter<SessionState, string> SessionStateConverter = new(
        value => value == SessionState.PasswordChangeRequired ? "PASSWORD_CHANGE_REQUIRED" : value == SessionState.MfaChallenge ? "MFA_CHALLENGE" : value == SessionState.Active ? "ACTIVE" : "REVOKED",
        value => value == "PASSWORD_CHANGE_REQUIRED" ? SessionState.PasswordChangeRequired : value == "MFA_CHALLENGE" ? SessionState.MfaChallenge : value == "ACTIVE" ? SessionState.Active : SessionState.Revoked);
}
