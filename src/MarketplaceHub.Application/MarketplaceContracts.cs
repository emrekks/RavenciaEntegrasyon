using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

public static class ActiveIntegrationScope
{
    public static bool Contains(string? platformCode) => IsMarketplace(platformCode) || platformCode == PlatformCodes.TrendyolEFaturam;

    public static bool IsMarketplace(string? platformCode) => PlatformProfile.TryOf(platformCode) is not null;

    public static string ConnectionTestJob(string? platformCode) =>
        IsMarketplace(platformCode) ? MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.ConnectionTest) : InvoicingJobTypes.ConnectionTest;
}

public static class MarketplaceJobTypes
{
    public const string ActivationBootstrapPrefix = "activation-bootstrap:";
    public const string ConnectionTest = "TRENDYOL_CONNECTION_TEST";
    public const string ReferenceSync = "TRENDYOL_REFERENCE_SYNC";
    public const string HepsiburadaReferenceSync = "HEPSIBURADA_REFERENCE_SYNC";
    public const string OrderSync = "TRENDYOL_ORDER_SYNC";
    public const string OrderRecoverySync = "TRENDYOL_ORDER_RECOVERY_SYNC";
    public const string OrderStatusSync = "ORDER_STATUS_SYNC";
    public const string TrendyolOrderCargoInfoReconciliation = "TRENDYOL_ORDER_CARGO_INFO_RECONCILIATION";
    // Trendyol current account statement (settlements, deduction invoices, cargo invoice lines); read only.
    public const string TrendyolFinanceSync = "TRENDYOL_FINANCE_SYNC";
    // Pazarama's money movements of each recent order (order/paymentAgreement), for its commission in the reports.
    public const string PazaramaFinanceSync = "PAZARAMA_FINANCE_SYNC";
    public const string N11SettlementSync = "N11_SETTLEMENT_SYNC";
    public const string HepsiburadaFinanceSync = "HEPSIBURADA_FINANCE_SYNC";
    public const string OrderReconciliation = "ORDER_RECONCILIATION";
    public const string OrderInvoiceReconciliation = "ORDER_INVOICE_RECONCILIATION";
    public const string ProductSync = "PRODUCT_SYNC";
    public const string ShipmentAction = "SHIPMENT_ACTION";
    public const string ReturnSync = "RETURN_SYNC";
    public const string ReturnStatusSync = "RETURN_STATUS_SYNC";
    public const string ReturnReconciliation = "RETURN_RECONCILIATION";
    public const string ReturnAction = "RETURN_ACTION";
    // One return of a bulk decision the owner started (POST /returns/bulk-actions): ReturnBulkActionJobHandler sends it through the
    // instant decision (ProcessReturnActionInstantAsync) in the background.
    public const string ReturnBulkAction = "RETURN_BULK_ACTION";
    public const string ExternalEffectReconcile = "EXTERNAL_EFFECT_RECONCILE";
    public const string WebhookIngest = "TRENDYOL_WEBHOOK_INGEST";
    public const string ProductCreate = "PRODUCT_CREATE";
    public const string ProductApprovalReconcile = "PRODUCT_APPROVAL_RECONCILE";
    public const string ProductUpdate = "PRODUCT_UPDATE";
    public const string ProductArchive = "PRODUCT_ARCHIVE";
    public const string PriceInventorySync = "PRICE_INVENTORY_SYNC";
    public const string StockProjectionDispatch = "STOCK_PROJECTION_DISPATCH";
    public const string StockReconciliation = "STOCK_RECONCILIATION";
    public const string CommonLabel = "TRENDYOL_COMMON_LABEL";
    public const string CapabilityProbe = "TRENDYOL_CAPABILITY_PROBE";
    public const string StageTestOrder = "TRENDYOL_STAGE_TEST_ORDER";
    public const string ShopifyConnectionTest = "SHOPIFY_CONNECTION_TEST";
    public const string ShopifyProductSync = "SHOPIFY_PRODUCT_SYNC";
    public const string ShopifyOrderSync = "SHOPIFY_ORDER_SYNC";
    public const string ShopifyOrderRecoverySync = "SHOPIFY_ORDER_RECOVERY_SYNC";
    public const string ShopifyOrderStatusSync = "SHOPIFY_ORDER_STATUS_SYNC";
    public const string ShopifyOrderReconciliation = "SHOPIFY_ORDER_RECONCILIATION";
    public const string ShopifyOrderInvoiceReconciliation = "SHOPIFY_ORDER_INVOICE_RECONCILIATION";
    public const string ShopifyWebhookIngest = "SHOPIFY_WEBHOOK_INGEST";
    public const string HepsiburadaConnectionTest = "HEPSIBURADA_CONNECTION_TEST";
    public const string HepsiburadaProductSync = "HEPSIBURADA_PRODUCT_SYNC";
    public const string HepsiburadaOrderSync = "HEPSIBURADA_ORDER_SYNC";
    public const string HepsiburadaOrderRecoverySync = "HEPSIBURADA_ORDER_RECOVERY_SYNC";
    public const string HepsiburadaOrderStatusSync = "HEPSIBURADA_ORDER_STATUS_SYNC";
    public const string HepsiburadaWebhookIngest = "HEPSIBURADA_WEBHOOK_INGEST";
    public const string HepsiburadaReturnSync = "HEPSIBURADA_RETURN_SYNC";
    public const string HepsiburadaOrderInvoiceReconciliation = "HEPSIBURADA_ORDER_INVOICE_RECONCILIATION";
    public const string N11ConnectionTest = "N11_CONNECTION_TEST";
    public const string N11ReferenceSync = "N11_REFERENCE_SYNC";
    public const string N11OrderSync = "N11_ORDER_SYNC";
    public const string N11OrderRecoverySync = "N11_ORDER_RECOVERY_SYNC";
    public const string PazaramaConnectionTest = "PAZARAMA_CONNECTION_TEST";
    public const string PazaramaReferenceSync = "PAZARAMA_REFERENCE_SYNC";
    public const string PazaramaOrderSync = "PAZARAMA_ORDER_SYNC";
    public const string PazaramaOrderRecoverySync = "PAZARAMA_ORDER_RECOVERY_SYNC";
    public const string PazaramaOrderStatusSync = "PAZARAMA_ORDER_STATUS_SYNC";
    public const string PttAvmConnectionTest = "PTTAVM_CONNECTION_TEST";
    public const string PttAvmReferenceSync = "PTTAVM_REFERENCE_SYNC";
    public const string PttAvmOrderSync = "PTTAVM_ORDER_SYNC";
    public const string PttAvmOrderRecoverySync = "PTTAVM_ORDER_RECOVERY_SYNC";
    public const string PttAvmOrderStatusSync = "PTTAVM_ORDER_STATUS_SYNC";
    public const string QuestionSync = "MARKETPLACE_QUESTION_SYNC";
    public const string CatalogStructureImport = "CATALOG_STRUCTURE_IMPORT";
    // The nightly read of a connection's whole marketplace catalog that only checks which linked codes are still
    // there (link health); it never writes products, content, prices or stock.
    public const string ListingVerify = "LISTING_VERIFY";
    // Single-variant lookups at the marketplace by barcode (or the platform's own key) for codes a price/stock send
    // refused as unknown or a verification scan did not see.
    public const string ListingLookup = "LISTING_LOOKUP";
    // Pazaryeri Karşılaştırması (MarketplaceComparisonPolicy): the owner's manual comparison of one marketplace's listings
    // with the panel; read only, started by hand only, never scheduled.
    public const string MarketplaceComparison = "MARKETPLACE_COMPARISON";
    // Removes every operational record of one connection (Entegrasyonlar › Verileri Sıfırla › Tam Sıfırlama) while it
    // holds all of the connection's sync locks; the connection's settings stay.
    public const string ConnectionFullReset = "CONNECTION_FULL_RESET";

    // Every job type executed by the marketplace processor. Each of them runs under the
    // per-connection execution lock of its lock group.
    public static readonly IReadOnlyList<string> ProcessorJobTypes =
    [
        ConnectionTest, ShopifyConnectionTest, HepsiburadaConnectionTest, N11ConnectionTest, PazaramaConnectionTest, PttAvmConnectionTest,
        ReferenceSync, HepsiburadaReferenceSync, N11ReferenceSync, PazaramaReferenceSync, PttAvmReferenceSync,
        ProductSync, ShopifyProductSync, HepsiburadaProductSync,
        ProductCreate, ProductApprovalReconcile, ProductUpdate, ProductArchive,
        PriceInventorySync, StockProjectionDispatch, ExternalEffectReconcile,
        OrderSync, ShopifyOrderSync, HepsiburadaOrderSync, N11OrderSync, PazaramaOrderSync, PttAvmOrderSync,
        OrderRecoverySync, ShopifyOrderRecoverySync, HepsiburadaOrderRecoverySync, N11OrderRecoverySync, PazaramaOrderRecoverySync, PttAvmOrderRecoverySync,
        OrderStatusSync, ShopifyOrderStatusSync, HepsiburadaOrderStatusSync, PazaramaOrderStatusSync, PttAvmOrderStatusSync, TrendyolOrderCargoInfoReconciliation,
        OrderReconciliation, ShopifyOrderReconciliation,
        OrderInvoiceReconciliation, ShopifyOrderInvoiceReconciliation, HepsiburadaOrderInvoiceReconciliation,
        ShipmentAction, CommonLabel, CapabilityProbe, StageTestOrder,
        ReturnSync, HepsiburadaReturnSync, ReturnStatusSync, ReturnReconciliation, ReturnAction, ReturnBulkAction,
        StockReconciliation,
        WebhookIngest, ShopifyWebhookIngest, HepsiburadaWebhookIngest,
        QuestionSync, CatalogStructureImport, TrendyolFinanceSync, PazaramaFinanceSync, N11SettlementSync, HepsiburadaFinanceSync,
        ListingVerify, ListingLookup, MarketplaceComparison, ConnectionFullReset
    ];

    public static bool IsMarketplaceProcessorJob(string? jobType) => jobType is not null && ProcessorJobTypes.Contains(jobType);

    public static string ForPlatform(string? platformCode, string jobType) => platformCode?.Trim().ToUpperInvariant() switch
    {
        PlatformCodes.Shopify => jobType switch
        {
            ConnectionTest => ShopifyConnectionTest,
            ProductSync => ShopifyProductSync,
            OrderSync => ShopifyOrderSync,
            OrderRecoverySync => ShopifyOrderRecoverySync,
            OrderStatusSync => ShopifyOrderStatusSync,
            OrderReconciliation => ShopifyOrderReconciliation,
            OrderInvoiceReconciliation => ShopifyOrderInvoiceReconciliation,
            WebhookIngest => ShopifyWebhookIngest,
            _ => jobType
        },
        PlatformCodes.Hepsiburada => jobType switch
        {
            ConnectionTest => HepsiburadaConnectionTest,
            ReferenceSync => HepsiburadaReferenceSync,
            ProductSync => HepsiburadaProductSync,
            OrderSync => HepsiburadaOrderSync,
            OrderRecoverySync => HepsiburadaOrderRecoverySync,
            OrderStatusSync => HepsiburadaOrderStatusSync,
            WebhookIngest => HepsiburadaWebhookIngest,
            ReturnSync => HepsiburadaReturnSync,
            OrderInvoiceReconciliation => HepsiburadaOrderInvoiceReconciliation,
            _ => jobType
        },
        // N11 has its own connection test, reference and order read job types. Order and
        // stock reconciliation and the price/stock writes reuse the shared job types and
        // reach the n11 adapter through the connection's port routing
        // (docs/N11-ENTEGRASYON-PLANI.md).
        PlatformCodes.N11 => jobType switch
        {
            ConnectionTest => N11ConnectionTest,
            ReferenceSync => N11ReferenceSync,
            OrderSync => N11OrderSync,
            OrderRecoverySync => N11OrderRecoverySync,
            _ => jobType
        },
        // Pazarama gets its own read job types phase by phase (docs/PAZARAMA-ENTEGRASYON-PLANI.md);
        // phase 1 is the connection test.
        PlatformCodes.Pazarama => jobType switch
        {
            ConnectionTest => PazaramaConnectionTest,
            ReferenceSync => PazaramaReferenceSync,
            OrderSync => PazaramaOrderSync,
            OrderRecoverySync => PazaramaOrderRecoverySync,
            OrderStatusSync => PazaramaOrderStatusSync,
            _ => jobType
        },
        // PTT AVM takes the same path (docs/PTTAVM-ENTEGRASYON-PLANI.md); phase 1 is the connection test, phase 2 the order reads, phase 3 the category tree.
        PlatformCodes.PttAvm => jobType switch
        {
            ConnectionTest => PttAvmConnectionTest,
            ReferenceSync => PttAvmReferenceSync,
            OrderSync => PttAvmOrderSync,
            OrderRecoverySync => PttAvmOrderRecoverySync,
            OrderStatusSync => PttAvmOrderStatusSync,
            _ => jobType
        },
        _ => jobType
    };
}

public enum FullOrderSyncConflictResolution
{
    ReuseExisting,
    PromotePending,
    Reject
}

public static class FullOrderSyncConflictPolicy
{
    public static FullOrderSyncConflictResolution Resolve(
        string? requestedJobType,
        string? conflictingJobType,
        JobStatus conflictingStatus,
        bool requestedFullScan,
        bool conflictingJobTargetsSingleOrder,
        bool conflictingJobHasStarted)
    {
        if (!requestedFullScan || !IsRecoverySyncType(requestedJobType))
            return FullOrderSyncConflictResolution.ReuseExisting;

        if (conflictingStatus == JobStatus.Pending
            && !conflictingJobTargetsSingleOrder
            && !conflictingJobHasStarted
            && IsPromotableOrderSyncType(requestedJobType, conflictingJobType))
            return FullOrderSyncConflictResolution.PromotePending;

        return FullOrderSyncConflictResolution.Reject;
    }

    private static bool IsRecoverySyncType(string? jobType) => jobType is
        MarketplaceJobTypes.OrderRecoverySync
        or MarketplaceJobTypes.ShopifyOrderRecoverySync
        or MarketplaceJobTypes.HepsiburadaOrderRecoverySync or MarketplaceJobTypes.N11OrderRecoverySync or MarketplaceJobTypes.PazaramaOrderRecoverySync or MarketplaceJobTypes.PttAvmOrderRecoverySync;

    private static bool IsPromotableOrderSyncType(string? requestedJobType, string? conflictingJobType) => requestedJobType switch
    {
        MarketplaceJobTypes.OrderRecoverySync => conflictingJobType is MarketplaceJobTypes.OrderSync or MarketplaceJobTypes.OrderRecoverySync or MarketplaceJobTypes.OrderStatusSync,
        MarketplaceJobTypes.ShopifyOrderRecoverySync => conflictingJobType is MarketplaceJobTypes.ShopifyOrderSync or MarketplaceJobTypes.ShopifyOrderRecoverySync or MarketplaceJobTypes.ShopifyOrderStatusSync,
        MarketplaceJobTypes.HepsiburadaOrderRecoverySync => conflictingJobType is MarketplaceJobTypes.HepsiburadaOrderSync or MarketplaceJobTypes.HepsiburadaOrderRecoverySync or MarketplaceJobTypes.HepsiburadaOrderStatusSync,
        MarketplaceJobTypes.N11OrderRecoverySync => conflictingJobType is MarketplaceJobTypes.N11OrderSync or MarketplaceJobTypes.N11OrderRecoverySync,
        MarketplaceJobTypes.PazaramaOrderRecoverySync => conflictingJobType is MarketplaceJobTypes.PazaramaOrderSync or MarketplaceJobTypes.PazaramaOrderRecoverySync or MarketplaceJobTypes.PazaramaOrderStatusSync,
        MarketplaceJobTypes.PttAvmOrderRecoverySync => conflictingJobType is MarketplaceJobTypes.PttAvmOrderSync or MarketplaceJobTypes.PttAvmOrderRecoverySync or MarketplaceJobTypes.PttAvmOrderStatusSync,
        _ => false
    };
}

public enum TargetedOrderSyncConflictResolution
{
    ReuseExisting,
    PromotePending,
    QueueBehindActiveWork,
    Reject
}

public static class TargetedOrderSyncConflictPolicy
{
    public static int? PreferredConflictIndex(
        IReadOnlyList<(string JobType, string? ExternalOrderId, JobStatus Status, bool HasStarted, string? PackageNumber)> conflicts,
        string? requestedJobType,
        string? requestedExternalOrderId,
        string? requestedPackageNumber = null)
    {
        if (conflicts.Count == 0) return null;

        var resolutions = conflicts.Select(conflict => Resolve(
            requestedJobType,
            requestedExternalOrderId,
            conflict.JobType,
            conflict.ExternalOrderId,
            conflict.Status,
            conflict.HasStarted,
            requestedPackageNumber,
            conflict.PackageNumber)).ToArray();

        for (var index = 0; index < resolutions.Length; index++)
            if (resolutions[index] == TargetedOrderSyncConflictResolution.ReuseExisting)
                return index;

        for (var index = 0; index < resolutions.Length; index++)
            if (resolutions[index] == TargetedOrderSyncConflictResolution.PromotePending)
                return index;

        for (var index = 0; index < resolutions.Length; index++)
            if (resolutions[index] == TargetedOrderSyncConflictResolution.QueueBehindActiveWork)
                return index;

        return 0;
    }

    public static TargetedOrderSyncConflictResolution Resolve(
        string? requestedJobType,
        string? requestedExternalOrderId,
        string? conflictingJobType,
        string? conflictingExternalOrderId,
        JobStatus conflictingStatus,
        bool conflictingJobHasStarted,
        string? requestedPackageNumber = null,
        string? conflictingPackageNumber = null)
    {
        if (string.IsNullOrWhiteSpace(requestedExternalOrderId))
            return TargetedOrderSyncConflictResolution.Reject;

        if (!string.IsNullOrWhiteSpace(conflictingExternalOrderId)
            && string.Equals(requestedExternalOrderId.Trim(), conflictingExternalOrderId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            // An order-only read cannot satisfy an explicit package refresh.
            // Do not discard the requested package when reusing an active job.
            if (!string.IsNullOrWhiteSpace(requestedPackageNumber)
                && !string.Equals(requestedPackageNumber.Trim(), conflictingPackageNumber?.Trim(), StringComparison.Ordinal))
                return conflictingStatus == JobStatus.Pending && !conflictingJobHasStarted
                    && IsSameIncrementalOrderSyncType(requestedJobType, conflictingJobType)
                        ? TargetedOrderSyncConflictResolution.PromotePending
                        : TargetedOrderSyncConflictResolution.Reject;
            return TargetedOrderSyncConflictResolution.ReuseExisting;
        }

        if (conflictingStatus == JobStatus.Pending
            && !conflictingJobHasStarted
            && IsSameIncrementalOrderSyncType(requestedJobType, conflictingJobType)
            && string.IsNullOrWhiteSpace(conflictingExternalOrderId))
            return TargetedOrderSyncConflictResolution.PromotePending;

        if (string.IsNullOrWhiteSpace(conflictingExternalOrderId)
            && (conflictingStatus is JobStatus.Leased or JobStatus.RetryScheduled
                || conflictingStatus == JobStatus.Pending && !conflictingJobHasStarted)
            && IsOrderSyncLaneJob(requestedJobType, conflictingJobType))
            return TargetedOrderSyncConflictResolution.QueueBehindActiveWork;

        return TargetedOrderSyncConflictResolution.Reject;
    }

    private static bool IsOrderSyncLaneJob(string? requestedJobType, string? conflictingJobType) => requestedJobType switch
    {
        MarketplaceJobTypes.OrderSync => conflictingJobType is MarketplaceJobTypes.OrderSync or MarketplaceJobTypes.OrderRecoverySync or MarketplaceJobTypes.OrderStatusSync or MarketplaceJobTypes.OrderReconciliation,
        MarketplaceJobTypes.ShopifyOrderSync => conflictingJobType is MarketplaceJobTypes.ShopifyOrderSync or MarketplaceJobTypes.ShopifyOrderRecoverySync or MarketplaceJobTypes.ShopifyOrderStatusSync or MarketplaceJobTypes.ShopifyOrderReconciliation,
        MarketplaceJobTypes.HepsiburadaOrderSync => conflictingJobType is MarketplaceJobTypes.HepsiburadaOrderSync or MarketplaceJobTypes.HepsiburadaOrderRecoverySync or MarketplaceJobTypes.HepsiburadaOrderStatusSync,
        MarketplaceJobTypes.N11OrderSync => conflictingJobType is MarketplaceJobTypes.N11OrderSync or MarketplaceJobTypes.N11OrderRecoverySync,
        MarketplaceJobTypes.PazaramaOrderSync => conflictingJobType is MarketplaceJobTypes.PazaramaOrderSync or MarketplaceJobTypes.PazaramaOrderRecoverySync or MarketplaceJobTypes.PazaramaOrderStatusSync,
        MarketplaceJobTypes.PttAvmOrderSync => conflictingJobType is MarketplaceJobTypes.PttAvmOrderSync or MarketplaceJobTypes.PttAvmOrderRecoverySync or MarketplaceJobTypes.PttAvmOrderStatusSync,
        _ => false
    };

    private static bool IsSameIncrementalOrderSyncType(string? requestedJobType, string? conflictingJobType) => requestedJobType switch
    {
        MarketplaceJobTypes.OrderSync => conflictingJobType == MarketplaceJobTypes.OrderSync,
        MarketplaceJobTypes.ShopifyOrderSync => conflictingJobType == MarketplaceJobTypes.ShopifyOrderSync,
        MarketplaceJobTypes.HepsiburadaOrderSync => conflictingJobType == MarketplaceJobTypes.HepsiburadaOrderSync,
        MarketplaceJobTypes.N11OrderSync => conflictingJobType == MarketplaceJobTypes.N11OrderSync,
        MarketplaceJobTypes.PazaramaOrderSync => conflictingJobType == MarketplaceJobTypes.PazaramaOrderSync,
        MarketplaceJobTypes.PttAvmOrderSync => conflictingJobType == MarketplaceJobTypes.PttAvmOrderSync,
        _ => false
    };
}

public static class MarketplaceSyncPolicyRules
{
    public static string CursorResourceType(string resourceType) => resourceType.Trim().ToUpperInvariant() switch
    {
        "ORDERS" => "ORDERS_HOT",
        "ORDER_RECOVERY" => "ORDERS_RECOVERY",
        "ORDER_RECONCILE_SHORT" or "ORDER_RECONCILE_MEDIUM" or "ORDER_RECONCILE_DAILY" => "ORDER_RECONCILIATION",
        // The return and stock reconciliations write one cursor for their three tiers, like the order ones.
        "RETURN_RECONCILE_SHORT" or "RETURN_RECONCILE_MEDIUM" or "RETURN_RECONCILE_DAILY" => "RETURN_RECONCILIATION",
        "STOCK_RECONCILE_SHORT" or "STOCK_RECONCILE_MEDIUM" or "STOCK_RECONCILE_DAILY" => "STOCK_RECONCILIATION",
        _ => resourceType.Trim().ToUpperInvariant()
    };

    public static bool RequiresExternalWrites(string? resourceType) => resourceType?.Trim().ToUpperInvariant() is
        "STOCK_RECONCILE_SHORT" or "STOCK_RECONCILE_MEDIUM" or "STOCK_RECONCILE_DAILY"
        or MarketplaceExternalWritePolicies.Price
        or MarketplaceExternalWritePolicies.Stock
        or MarketplaceExternalWritePolicies.Shipment
        or MarketplaceExternalWritePolicies.Return
        or MarketplaceExternalWritePolicies.Manual;
}

// The order and return reconciliations run in tiers (short: the last day, hourly; daily: the last 90 days). Their jobs
// share one telemetry cursor (ORDER_RECONCILIATION / RETURN_RECONCILIATION, CursorResourceType), so each tier also keeps
// a cursor of its own, named after its policy (ORDER_RECONCILE_SHORT, ...): its own last success, failure streak and last
// error, so a daily tier that fails or never runs is not shown current by the short tier's successes (scan 4 Dec 2026,
// B1). The scheduler names the tier in the payload; a job queued before that is told by its window.
public static class ReconciliationTierPolicy
{
    public const string Short = "SHORT";
    public const string Medium = "MEDIUM";
    public const string Daily = "DAILY";

    public static string? Tier(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return null;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            if (root.TryGetProperty("tier", out var tier) && tier.ValueKind == System.Text.Json.JsonValueKind.String)
                return tier.GetString()?.Trim().ToUpperInvariant() is (Short or Medium or Daily) and var named ? named : null;
            // A job queued before the tier was named: the windows the scheduler gave each tier (1, 3 and 90 days).
            if (root.TryGetProperty("lookbackDays", out var days) && days.TryGetInt32(out var lookback))
                return lookback <= 1 ? Short : lookback >= 30 ? Daily : Medium;
            return null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    // The tier's own cursor for a reconciliation job; null for any other job or a payload that names no tier.
    public static string? TierResource(string jobType, string? payloadJson)
    {
        var flow = jobType switch
        {
            MarketplaceJobTypes.OrderReconciliation or MarketplaceJobTypes.ShopifyOrderReconciliation => "ORDER",
            MarketplaceJobTypes.ReturnReconciliation => "RETURN",
            _ => null
        };
        return flow is null ? null : TierResourceOf(flow, payloadJson);
    }

    // flow: ORDER or RETURN.
    public static string? TierResourceOf(string flow, string? payloadJson) =>
        Tier(payloadJson) is { } tier ? $"{flow}_RECONCILE_{tier}" : null;

    // A pass resumes where the tier's last complete pass ended, so the days a stopped worker missed are read: its window
    // starts at the earlier of "anchor − lookback" (the usual window) and "covered − Overlap", but never before
    // "anchor − maxLookback" (the daily tier's window). Without a complete pass yet (covered null) it is the usual window.
    public static readonly TimeSpan Overlap = TimeSpan.FromMinutes(5);

    // The window cap: the daily tier's window (maxLookbackDays, 90 days when the payload names none or an unreadable one).
    public static TimeSpan MaxLookback(string? payloadJson, TimeSpan lookback)
    {
        var days = 90;
        try
        {
            if (!string.IsNullOrWhiteSpace(payloadJson))
            {
                using var document = System.Text.Json.JsonDocument.Parse(payloadJson);
                if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                    && document.RootElement.TryGetProperty("maxLookbackDays", out var value) && value.TryGetInt32(out var named))
                    days = Math.Clamp(named, 1, 90);
            }
        }
        catch (System.Text.Json.JsonException) { }
        var max = TimeSpan.FromDays(days);
        return max > lookback ? max : lookback;
    }

    // A short tier widens its window to the last complete pass only this far back; a longer gap is the daily tier's to
    // close, so a short pass never reads more than a week at once.
    public static readonly TimeSpan ShortResumeCap = TimeSpan.FromDays(7);

    // The window start of a tier's pass: it resumes from the tier's last complete pass only while the tier has no failure
    // streak (a pass that keeps failing reads its usual window instead of an ever wider one), never further back than the
    // daily window and, for a tier with a window under a week, never more than ShortResumeCap.
    public static DateTimeOffset ResumeWindowStart(DateTimeOffset anchorEnd, TimeSpan lookback, DateTimeOffset? coveredThrough, int consecutiveFailures, string? payloadJson)
    {
        var cap = MaxLookback(payloadJson, lookback);
        if (lookback < ShortResumeCap && cap > ShortResumeCap) cap = ShortResumeCap;
        return WindowStart(anchorEnd, lookback, consecutiveFailures > 0 ? null : coveredThrough, cap);
    }

    public static DateTimeOffset WindowStart(DateTimeOffset anchorEnd, TimeSpan lookback, DateTimeOffset? coveredThrough, TimeSpan maxLookback)
    {
        var usual = anchorEnd - lookback;
        if (coveredThrough is not { } covered) return usual;
        var resume = covered - Overlap;
        var floor = anchorEnd - (maxLookback > lookback ? maxLookback : lookback);
        var start = resume < usual ? resume : usual;
        return start < floor ? floor : start;
    }

    public static bool IsTierPolicy(string? resourceType) => resourceType?.Trim().ToUpperInvariant() is
        "ORDER_RECONCILE_SHORT" or "ORDER_RECONCILE_MEDIUM" or "ORDER_RECONCILE_DAILY"
        or "RETURN_RECONCILE_SHORT" or "RETURN_RECONCILE_MEDIUM" or "RETURN_RECONCILE_DAILY";
}

// The log of what a reconciliation added (MarketplaceHub.Domain.ReconciliationCatch): which kind of record a job's adds
// count as, where they came from, and how late the panel got them.
public static class ReconciliationCatchPolicy
{
    // How long the log keeps a row (JobRetentionService.PurgeReconciliationCatchesAsync).
    public static readonly TimeSpan Retention = TimeSpan.FromDays(180);

    // ORDER for the order reconciliations, RETURN for the return one; null for any other job (it logs nothing).
    public static (string Kind, string Source)? Source(string jobType, string? payloadJson)
    {
        var kind = jobType switch
        {
            MarketplaceJobTypes.OrderReconciliation or MarketplaceJobTypes.ShopifyOrderReconciliation => ReconciliationCatchKinds.Order,
            MarketplaceJobTypes.ReturnReconciliation => ReconciliationCatchKinds.Return,
            _ => null
        };
        return kind is null ? null : (kind, ReconciliationTierPolicy.TierResource(jobType, payloadJson) ?? jobType);
    }

    // Seconds from the marketplace's creation time to the panel's; unknown when the marketplace gave no time. A creation
    // time after the insert (the two clocks) counts as no delay.
    public static long? DelaySeconds(DateTimeOffset? marketplaceCreatedAt, DateTimeOffset insertedAt) =>
        marketplaceCreatedAt is { } created && created != default ? Math.Max(0, (long)(insertedAt - created).TotalSeconds) : null;

    public static ReconciliationCatch Create(string kind, string jobType, string source, Guid? jobId, Guid tenantId, Guid connectionId, string externalId, Guid recordId, DateTimeOffset? marketplaceCreatedAt, DateTimeOffset insertedAt)
    {
        var created = marketplaceCreatedAt is { } at && at != default ? at.ToUniversalTime() : (DateTimeOffset?)null;
        return new ReconciliationCatch
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            Kind = kind,
            ExternalId = Cut(externalId, 128),
            RecordId = recordId,
            JobId = jobId,
            JobType = Cut(jobType, 80),
            Source = Cut(source, 64),
            MarketplaceCreatedAt = created,
            InsertedAt = insertedAt.ToUniversalTime(),
            DelaySeconds = DelaySeconds(created, insertedAt)
        };
    }
    private static string Cut(string? value, int length) => string.IsNullOrEmpty(value) ? "" : value.Length <= length ? value : value[..length];
}

public static class MarketplaceExternalWritePolicies
{
    public const string Price = "PRICE_WRITE";
    public const string Stock = "STOCK_WRITE";
    public const string Shipment = "SHIPMENT_WRITE";
    public const string Return = "RETURN_WRITE";
    // PTT AVM only: the sends a user starts from the panel (price-stock sends, product sends). PTT AVM has no
    // shipment or return write API, so this is its "Manuel Dış Yazmalar" switch.
    public const string Manual = "MANUAL_WRITE";

    // The automatic write flows, which the master switch turning off also switches off.
    public static bool IsPolicy(string? resourceType) => resourceType?.Trim().ToUpperInvariant() is
        Price or Stock or Shipment or Return;

    // Every write switch, the PTT AVM manual one included: a permission, not a scheduled read.
    public static bool IsPermissionPolicy(string? resourceType) =>
        IsPolicy(resourceType) || resourceType?.Trim().ToUpperInvariant() == Manual;
}

public enum PttAvmManualWriteDecision
{
    Allowed,
    MasterSwitchOff,
    PolicyOff
}

// PTT AVM manual writes need the master write switch and the connection's MANUAL_WRITE policy. A missing policy row
// is not read as permission (the row is created with the connection and by the data migration).
public static class PttAvmManualWritePolicy
{
    public const string DisabledCode = "EXTERNAL_WRITE_POLICY_DISABLED";
    public const string DisabledMessage = "PttAVM manuel dış yazmaları kapalı; Entegrasyonlar → Pazaryerine Yazma bölümünden açın.";

    public static bool Applies(string? platformCode) => string.Equals(platformCode?.Trim(), PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase);

    public static PttAvmManualWriteDecision Decide(bool masterWritesEnabled, bool? manualPolicyEnabled) =>
        !masterWritesEnabled ? PttAvmManualWriteDecision.MasterSwitchOff
        : manualPolicyEnabled == true ? PttAvmManualWriteDecision.Allowed
        : PttAvmManualWriteDecision.PolicyOff;
}

public static class MarketplaceCapabilities
{
    public const string ConnectionTest = "CONNECTION_TEST";
    public const string ShopifyAppScopes = "SHOPIFY_APP_SCOPES";
    public const string ReferenceRead = "REFERENCE_READ";
    public const string ProductRead = "PRODUCT_READ";
    public const string ProductWrite = "PRODUCT_WRITE";
    public const string PublicationRead = "PUBLICATION_READ";
    public const string PublicationWrite = "PUBLICATION_WRITE";
    public const string InventoryWrite = "INVENTORY_WRITE";
    public const string PriceWrite = "PRICE_WRITE";
    public const string OrderRead = "ORDER_READ";
    public const string OrderWebhook = "ORDER_WEBHOOK";
    public const string ShipmentWrite = "SHIPMENT_WRITE";
    public const string LabelRead = "LABEL_READ";
    public const string LabelWrite = "LABEL_WRITE";
    public const string ReturnRead = "RETURN_READ";
    public const string ReturnWrite = "RETURN_WRITE";
    public const string QuestionRead = "QUESTION_READ";
    public const string QuestionWrite = "QUESTION_WRITE";
}
