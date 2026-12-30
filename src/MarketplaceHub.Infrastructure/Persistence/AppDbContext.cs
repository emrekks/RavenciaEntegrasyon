using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options)
{
    // The cursor-progress and outbox times follow the same clock as the rest
    // of the application (and tests); TimeProvider.System when none is given.
    private readonly TimeProvider _timeProvider = TimeProvider.System;

    public AppDbContext(DbContextOptions<AppDbContext> options, TimeProvider timeProvider) : this(options) => _timeProvider = timeProvider;

    // ARC-011 F2: the DI scope's tenant filter scope (TenantQueryFilter). Only the container and Beside use this constructor; a context
    // made with `new` has none, so its model carries no tenant filter whatever the switch says (the lease writes, the migrator, the design-time factory).
    private readonly TenantQueryScope? _tenantQueryScope;

    public AppDbContext(DbContextOptions<AppDbContext> options, TimeProvider timeProvider, TenantQueryScope tenantQueryScope) : this(options, timeProvider) =>
        _tenantQueryScope = tenantQueryScope;

    // A second context for reads that run side by side with this one's: it sees what this one sees, the tenant filter included, and its
    // queries end where this one's do (PanelRequestShare).
    internal AppDbContext Beside(DbContextOptions<AppDbContext> options, TimeProvider timeProvider)
    {
        AppDbContext beside = _tenantQueryScope is { } scope ? new(options, timeProvider, scope) : new(options, timeProvider);
        if (Database.IsRelational()) beside.Database.SetCommandTimeout(Database.GetCommandTimeout());
        return beside;
    }

    // Writes to a marketplace or the invoice provider that began before a closing of their tenant (TenantGate.BeginWriteAsync).
    internal int WritesUnderWay { get; set; }

    // Whether this context's model carries the tenant filter (Database:TenantFilter:Enforce); part of EF's model cache key.
    internal bool TenantFilterEnforced => _tenantQueryScope?.Enforced == true;

    // The tenant the filter admits, read by EF each time a filtered query runs; null lets every row through.
    // Only EF asks here; F5's scope requirement sees each filtered query by it (TenantIsolationChecks). Our own code asks TenantScopeId.
    internal Guid? TenantFilterTenantId => _tenantQueryScope is not { } scope ? null : scope.Checks is { } checks ? checks.OnFilteredQuery(scope.TenantId) : scope.TenantId;

    internal TenantQueryScope? TenantScope => _tenantQueryScope;

    internal Guid? TenantScopeId => _tenantQueryScope?.TenantId;

    internal TenantIsolationChecks? TenantChecks => _tenantQueryScope?.Checks;

    internal TenantQuotas? Quotas => _tenantQueryScope?.Quotas;

    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<TenantSetting> TenantSettings => Set<TenantSetting>();
    public DbSet<TenantMembership> TenantMemberships => Set<TenantMembership>();
    public DbSet<TenantInvitation> TenantInvitations => Set<TenantInvitation>();
    public DbSet<UserSecurity> UserSecurities => Set<UserSecurity>();
    public DbSet<StoreClaim> StoreClaims => Set<StoreClaim>();
    public DbSet<StoreCostFigures> StoreCostFigures => Set<StoreCostFigures>();
    public DbSet<PlatformAdministrator> PlatformAdministrators => Set<PlatformAdministrator>();
    public DbSet<WorkspacePackage> WorkspacePackages => Set<WorkspacePackage>();
    public DbSet<WorkspacePackageCadence> WorkspacePackageCadences => Set<WorkspacePackageCadence>();
    public DbSet<TenantQuota> TenantQuotas => Set<TenantQuota>();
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
    public DbSet<PushDevice> PushDevices => Set<PushDevice>();
    public DbSet<PushKindPreference> PushKindPreferences => Set<PushKindPreference>();
    public DbSet<PushClaim> PushClaims => Set<PushClaim>();
    public DbSet<PushDelivery> PushDeliveries => Set<PushDelivery>();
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
    // ARC-010 D4: a connection's reference entries as the readers see them (ReferenceEntries.cs), one tenant's, untracked. The write
    // paths keep ReferenceItems.
    public IQueryable<ReferenceItem> ReferenceEntriesOf(Guid tenantId) => Set<ReferenceListEntry>().Where(x => x.TenantId == tenantId).Select(ReferenceEntries.AsItem);
    // The same entries with their snapshot's scope, currency and read time, for a reader that filters the snapshot (untracked: keyless).
    public IQueryable<ReferenceListEntry> ReferenceListEntriesOf(Guid tenantId) => Set<ReferenceListEntry>().Where(x => x.TenantId == tenantId);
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
    public DbSet<ChannelListingProfile> ChannelListingProfiles => Set<ChannelListingProfile>();
    public DbSet<ChannelListingVariant> ChannelListingVariants => Set<ChannelListingVariant>();
    public DbSet<ConnectionInventoryPolicy> ConnectionInventoryPolicies => Set<ConnectionInventoryPolicy>();
    public DbSet<InventoryLocation> InventoryLocations => Set<InventoryLocation>();
    public DbSet<InventoryItem> InventoryItems => Set<InventoryItem>();
    public DbSet<StockLedgerEntry> StockLedgerEntries => Set<StockLedgerEntry>();
    public DbSet<StockReservation> StockReservations => Set<StockReservation>();
    public DbSet<ChannelOffer> ChannelOffers => Set<ChannelOffer>();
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
    public DbSet<ProductImportSession> ProductImportSessions => Set<ProductImportSession>();
    public DbSet<ProductImportStagingRecord> ProductImportStagingRecords => Set<ProductImportStagingRecord>();
    public DbSet<CatalogStructureRun> CatalogStructureRuns => Set<CatalogStructureRun>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Conventions.Replace<ForeignKeyIndexConvention>(services => new TenantLinkIndexConvention(services.GetRequiredService<ProviderConventionSetBuilderDependencies>()));

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        // Trigram indexes (the brand name search on integration.shared_reference_items).
        builder.HasPostgresExtension("pg_trgm");
        // The Turkish case folding of list searches (TurkishSearchText.Folded): a function mapping, no schema change.
        TurkishSearchText.MapFolded(builder);
        builder.ConfigureIdentityModels();
        builder.ConfigureIntegrationModels();
        builder.ConfigureOperationsModels();
        builder.ConfigurePushModels();
        builder.ConfigureDashboardModels();
        builder.ConfigureCatalogModels();
        // ARC-010 D4: the readers' reference entries (the shared list where it holds the connection's list), read only.
        builder.ConfigureReferenceEntries();
        builder.ConfigureMarketplaceModels();
        builder.ConfigureInvoicingModels();
        builder.ConfigureQuestionModels();
        builder.ConfigureCommissionTariffModels();
        builder.ConfigureMarketplaceFinanceModels();
        builder.ConfigureManualResendModels();
        // ARC-011 F2: the global tenant filter, last so it sees every entity; switched off (the default) the model is the one of before.
        if (TenantFilterEnforced) TenantQueryFilter.Apply(builder, this);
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
        // The changes are detected once, in a step of their own (they were paid inside the first guard, nine times over until 17 Dec 2026):
        // the five checks read that one result with automatic detection off (none changes the tracker but the K-3 fallback, whose offers are
        // detected after), and it is
        // switched back before the steps that change the tracker. A context the caller set to detect nothing is left as it is.
        var detectsChanges = ChangeTracker.AutoDetectChangesEnabled;
        using (SaveHooks.Time(SaveHooks.ChangeDetection, this)) { if (detectsChanges) ChangeTracker.DetectChanges(); }
        ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            // The guards throw before any step below has added or changed anything (the outbox events, the order columns, the sent marks).
            using (SaveHooks.Time(SaveHooks.AppendOnlyGuard, this)) AppendOnlyRows.Check(ChangeTracker);
            using (SaveHooks.Time(SaveHooks.TenantWriteGuard, this)) TenantIsolationChecks.CheckWrites(this);
            using (SaveHooks.Time(SaveHooks.IntegrationJobMetadataCheck, this)) JobEnqueuer.CheckBuiltByFactory(ChangeTracker);
            using (SaveHooks.Time(SaveHooks.OrderBuyerTypeCheck, this)) OrderBuyerTypes.Check(ChangeTracker);
            using (SaveHooks.Time(SaveHooks.OrderCustomerSearchNameCheck, this)) OrderCustomerSearchNames.Check(ChangeTracker);
            // K-3: the writer unsent the offers of the links it re-addressed (ChannelOfferSendMarks.SettleAsync); this checks it did, on the
            // one detection result. Its transitional fallback (phase F5a) changes offers after the guards; detection picks them up once on.
            using (SaveHooks.Time(SaveHooks.ReaddressedOfferMarksCheck, this)) await ChannelOfferSendMarks.CheckSettledAsync(this, cancellationToken);
        }
        finally { ChangeTracker.AutoDetectChangesEnabled = detectsChanges; }
        using (SaveHooks.Time(SaveHooks.SyncCursorProgress, this)) SyncCursorProgressTracker.Settle(ChangeTracker, _timeProvider.GetUtcNow());
        using (SaveHooks.Time(SaveHooks.DataChangeOutbox, this)) AppendDataChangeOutboxEvents();
        // SIPARIS-STOK-9: the Returns page's card columns of the return claims this save touches (the rule and its guard: ReturnCardColumns).
        IReadOnlyCollection<(Guid TenantId, Guid ClaimId)> returnClaims;
        using (SaveHooks.Time(SaveHooks.ReturnCardColumnsBefore, this)) returnClaims = await ReturnCardColumns.SettleBeforeSaveAsync(this, cancellationToken);
        ProductModelLinkCapture.Pending? models;
        using (SaveHooks.Time(SaveHooks.ProductModelLinkCapture, this)) models = ProductModelLinkCapture.Capture(this);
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
                using (SaveHooks.Time(SaveHooks.ProductModelLock, this)) await ProductModelLinkCapture.LockPendingModelsAsync(this, models, cancellationToken);
            // KATALOG-14 D5 step B1: a new card is inserted with its model (ProductModelLinkCapture.GiveNewCardsModels).
            if (models is not null)
                using (SaveHooks.Time(SaveHooks.ProductModelGiveNewCards, this)) ProductModelLinkCapture.GiveNewCardsModels(this, models, _timeProvider.GetUtcNow());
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
            using (SaveHooks.Time(SaveHooks.ReturnCardColumnsAfter, this)) await ReturnCardColumns.SettleAfterSaveAsync(this, returnClaims, cancellationToken);
            if (models is not null)
                using (SaveHooks.Time(SaveHooks.ProductModelLinkAfterSave, this)) await LinkProductModelsAsync(models);
            if (owned is not null)
            {
                OwnsModelLinkTransaction = false;
                await owned.CommitAsync(cancellationToken);
                if (acceptAllChangesOnSuccess) ChangeTracker.AcceptAllChanges();
            }
            if (models is not null)
                using (SaveHooks.Time(SaveHooks.ProductModelSettleFresh, this)) await ProductModelLinkCapture.SettleFreshModelsAsync(this, models, cancellationToken);
            using (SaveHooks.Time(SaveHooks.DeferredModelValuesRefresh, this)) await RefreshDeferredModelValuesAsync();
            if (invoiceProblems is not null)
                using (SaveHooks.Time(SaveHooks.InvoiceProblemRecord, this)) await AfterInvoiceSaveAsync(invoiceProblems);
            using (SaveHooks.Time(SaveHooks.GivenModelFieldsForget, this)) ForgetGivenModelFields();
            return saved;
        }
        catch
        {
            if (models is not null)
                using (SaveHooks.Time(SaveHooks.ProductModelFreshForget, this)) ProductModelLinkCapture.ForgetFreshModels(this, models);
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
    // in its transaction, the model rows locked first (ProductModelLinkCapture.Capture, LockPendingModelsAsync, ModelMirror.ApplyAsync:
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

    // ARC-002 phase F5a (K-3): the variant links a writer settled right before its save, with the address each carried then
    // (ChannelOfferSendMarks.SettleAsync); the save's ReaddressedOfferMarksCheck compares. Weak keys: a link that leaves the tracker
    // leaves nothing here, and a later change of the same link carries another address, so an old note never covers it.
    internal System.Runtime.CompilerServices.ConditionalWeakTable<MarketplaceVariantLink, ChannelOfferSendMarks.SettledAddress> SettledReaddressedLinks { get; } = new();

    // How many saves of this context found a re-addressed link no writer had settled and settled it themselves (tests read it).
    internal int ReaddressedOfferMarksFallbacks { get; set; }

    // Whether the save running now (or last run) is the first of the process: set when its first step, ChangeDetection, starts
    // (SaveHooks.Time); its steps over budget log no warning (SaveHookBudget.Exceeded).
    internal bool ColdSave { get; set; }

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

    // How long a save waits for the model rows another save holds (ProductModelLinkCapture.ModelLockTimeout; a test shortens it).
    internal string ModelLockTimeout { get; set; } = ProductModelLinkCapture.ModelLockTimeout;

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
                using var part = this.ServeTenantIfNone(tenantId);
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

    // The model cache key also says whether the tenant filter is on (TenantQueryFilter.ModelCacheKeyFactory).
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.ReplaceService<IRelationalTransactionFactory, CommitHookTransactionFactory>()
            .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, TenantQueryFilter.ModelCacheKeyFactory>();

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
    private async Task LinkProductModelsAsync(ProductModelLinkCapture.Pending models)
    {
        var now = _timeProvider.GetUtcNow();
        try { await ProductModelLinks.AfterSaveAsync(this, models, now, CancellationToken.None); }
        catch (Exception exception) when (Database.CurrentTransaction is null && exception is not OperationCanceledException)
        {
            foreach (var tenantId in models.Tenants.ToList())
            {
                using var part = this.ServeTenantIfNone(tenantId);
                await ProductModelLinks.RecordLinkFailureAsync(this, tenantId, exception, now);
            }
        }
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
        // The figures a shop typed for the store: every kept report of the workspace is dropped, as after a change of the connection (ReportCache).
        StoreCostFigures value => (value.TenantId, "connections", "PlatformConnection", value.ConnectionId, null),
        MarketplaceQuestion value => (value.TenantId, "questions", "MarketplaceQuestion", value.Id, value.Version),
        _ => null
    };
}
