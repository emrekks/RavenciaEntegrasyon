using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

public static class ActiveIntegrationScope
{
    public static bool Contains(string? platformCode) => platformCode is "TRENDYOL" or "TRENDYOL_EFATURAM" or "SHOPIFY" or "HEPSIBURADA" or "N11" or "PAZARAMA" or "PTTAVM";

    public static bool IsMarketplace(string? platformCode) => platformCode is "TRENDYOL" or "SHOPIFY" or "HEPSIBURADA" or "N11" or "PAZARAMA" or "PTTAVM";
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
        ReturnSync, HepsiburadaReturnSync, ReturnStatusSync, ReturnReconciliation, ReturnAction,
        StockReconciliation,
        WebhookIngest, ShopifyWebhookIngest, HepsiburadaWebhookIngest,
        QuestionSync, CatalogStructureImport, TrendyolFinanceSync, PazaramaFinanceSync, N11SettlementSync, HepsiburadaFinanceSync,
        ListingVerify, ListingLookup, MarketplaceComparison, ConnectionFullReset
    ];

    public static bool IsMarketplaceProcessorJob(string? jobType) => jobType is not null && ProcessorJobTypes.Contains(jobType);

    public static string ForPlatform(string? platformCode, string jobType) => platformCode?.Trim().ToUpperInvariant() switch
    {
        "SHOPIFY" => jobType switch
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
        "HEPSIBURADA" => jobType switch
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
        "N11" => jobType switch
        {
            ConnectionTest => N11ConnectionTest,
            ReferenceSync => N11ReferenceSync,
            OrderSync => N11OrderSync,
            OrderRecoverySync => N11OrderRecoverySync,
            _ => jobType
        },
        // Pazarama gets its own read job types phase by phase (docs/PAZARAMA-ENTEGRASYON-PLANI.md);
        // phase 1 is the connection test.
        "PAZARAMA" => jobType switch
        {
            ConnectionTest => PazaramaConnectionTest,
            ReferenceSync => PazaramaReferenceSync,
            OrderSync => PazaramaOrderSync,
            OrderRecoverySync => PazaramaOrderRecoverySync,
            OrderStatusSync => PazaramaOrderStatusSync,
            _ => jobType
        },
        // PTT AVM takes the same path (docs/PTTAVM-ENTEGRASYON-PLANI.md); phase 1 is the connection test, phase 2 the order reads, phase 3 the category tree.
        "PTTAVM" => jobType switch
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

    public static bool Applies(string? platformCode) => string.Equals(platformCode?.Trim(), "PTTAVM", StringComparison.OrdinalIgnoreCase);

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

public enum AdapterErrorClass
{
    TransientNetwork,
    RateLimit,
    Remote5xx,
    Authentication,
    Validation,
    BusinessConflict,
    NotFound,
    NotSupported,
    ContractViolation,
    InternalBug
}

public sealed record AdapterContext(
    Guid TenantId,
    Guid ConnectionId,
    string CorrelationId,
    string IdempotencyKey,
    DateTimeOffset DeadlineUtc,
    bool IsStageCapabilityProbe = false,
    IntegrationOperation Operation = IntegrationOperation.Manual,
    bool IsOneTimeInvoiceDeliveryAuthorized = false,
    string? OneTimeInvoiceDeliveryOrderNumber = null,
    bool IsAutomaticInvoiceMarketplaceDelivery = false,
    bool IsExplicitManualInvoiceDelivery = false,
    // Owner decision (6 Nov 2026, ExchangeInvoiceResendPolicy): the same, already delivered invoice link is sent again after a
    // Hepsiburada exchange, so the package is expected to hold an invoice already.
    bool IsExchangeInvoiceResend = false);
public sealed record AdapterError(AdapterErrorClass Class, string Code, string SafeMessage, int? HttpStatus, TimeSpan? RetryAfter, string? RemoteRequestId);
public sealed record RateLimitMetadata(int? Remaining, DateTimeOffset? ResetAt, TimeSpan? RetryAfter, int? Limit = null);
public sealed record AdapterResult<T>(bool IsSuccess, T? Value, AdapterError? Error, RateLimitMetadata? RateLimit)
{
    public static AdapterResult<T> Success(T value, RateLimitMetadata? rateLimit = null) => new(true, value, null, rateLimit);
    public static AdapterResult<T> Failure(AdapterError error, RateLimitMetadata? rateLimit = null) => new(false, default, error, rateLimit);
}

public sealed record AdapterPageRequest(string? Cursor, int Limit);
// RereadOrderId: the order number of a record the mapper refused while its number was still readable (no order date, an
// unknown currency, a malformed package…). The order joins the re-read list (RejectedOrderRereadPolicy) on every
// marketplace, and a read by that number answers with the same refusal as a contract error, not "not found".
public sealed record AdapterPageIssue(string Code, string Identity, string Message, string? RereadOrderId = null);
// LastModifiedSeen: the latest change time among the page's parent records (Shopify: every order a return page walked,
// with or without a return), so a read sorted by that time can restart its query from there before the 25,000-result cap.
public sealed record AdapterPageResult<T>(IReadOnlyList<T> Items, string? NextCursor, bool HasMore, int? TotalCount = null, IReadOnlyList<AdapterPageIssue>? Issues = null, DateTimeOffset? LastModifiedSeen = null);
public sealed record ConnectionIdentity(string PlatformCode, string Environment, string ExternalStoreId, string ApiVersion, string ScopeFingerprint);
public sealed record CapabilityEvidence(string Code, string SupportLevel, string ApiVersion, string Environment, string StoreScope, string SourceUrl, string SourceVersion, string? RequiredScope, string? ConstraintsJson, string EvidenceNote, string? FixtureChecksum, DateTimeOffset VerifiedAt);
public sealed record RemoteReferenceItem(string ResourceType, string ExternalId, string? ParentExternalId, string Name, string Path, int Depth, bool IsLeaf, bool IsActive, string RawJson, bool? IsRequired = null, bool? AllowsCustomValue = null, bool? AllowsMultipleValues = null);
public sealed record ReferenceResource(string ResourceType, string? ParentExternalId);
public sealed record RemoteOperationRef(string ExternalOperationId, string Kind, DateTimeOffset SubmittedAt);
// Reasons: every failure reason the marketplace gave for the line, verbatim (ErrorCode keeps the first).
// ApprovedFields: the fields the marketplace says it approved on this line, field by field (Hepsiburada's product update
// status: updateResults[].fieldName with fieldResult APPROVED; NAME, DESCRIPTION, DESI …). Null when the answer names
// none. It is narrower than Succeeded (which also counts a line still in review as accepted for the job) and only the
// known-values store reads it. Left out of JSON when null, so a serialised line (Pazarama's operation id) is unchanged.
public sealed record RemoteOperationLine(string ExternalKey, bool Succeeded, string? ExternalId, string? ErrorCode, bool Retryable, string? Status = null, IReadOnlyList<string>? Reasons = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ApprovedFields = null);
// UnlistedLinesUnconfirmed: the answer lists refused lines alone (Hepsiburada) but failed as a whole, so a line it
// leaves out was not shown to be applied. IssueCode/IssueSummary: the lines went through, but something the job must
// show did not (Shopify: pictures that did not arrive). ReportedItemCount: how many items the marketplace says the
// batch holds (Trendyol itemCount), when it says so; more than the lines listed means the answer is not complete yet.
// UnconfirmedPart: a split Hepsiburada request (priced lines in the listing upload, the others in the stock upload) whose
// one half failed: the lines of that half it leaves out are unconfirmed, those of the other half read as usual.
public sealed record RemoteOperationStatus(string ExternalOperationId, string Status, IReadOnlyList<RemoteOperationLine> Lines, bool UnlistedLinesUnconfirmed = false, string? IssueCode = null, string? IssueSummary = null, int? ReportedItemCount = null, string? UnconfirmedPart = null);

public static class RemoteOperationParts
{
    public const string Priced = "PRICED";
    public const string StockOnly = "STOCK_ONLY";
}
public sealed record ProductPublication(Guid ProductId, string PayloadHash, string PayloadJson);
public sealed record ProductPublicationJobPayload(Guid JobId, Guid ProductId, Guid ProfileId, string Phase, string PayloadHash, string PayloadJson, string? ExternalOperationId, DateTimeOffset? SubmittedAt);
// NotSentVariantIds: the card's variants the update behind this check left out (ProductUpdateJobPayload); the check does
// not expect them in the marketplace's answer and leaves them as they are.
public sealed record ProductApprovalReconciliationJobPayload(Guid JobId, Guid ProductId, Guid ProfileId, string PayloadHash, DateTimeOffset StartedAt, DateTimeOffset DeadlineAt, string? ExternalOperationId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? NotSentVariantIds = null);
public sealed record ProductUpdatePublication(Guid ProductId, string Mode, string PayloadHash, string UnapprovedPayloadJson, string ApprovedContentPayloadJson, string ApprovedVariantPayloadJson, string ApprovedDeliveryPayloadJson);
// The product information "Platformlarda Güncelle" sends, as the requests a marketplace takes it in. Trendyol updates an
// approved product in three separate calls: content (title, description, images, attributes), variant (desi, VAT rate)
// and delivery (the product card's Teslimat Süresi); each goes only when one of its fields was picked. The content
// request carries only the picked content fields (ContentParts): content-bulk-update takes a partial update (only
// contentId is required) except for the attributes, which go as the whole list when any of them goes (Trendyol doc,
// updateContentBulk). The variant request carries the barcode and only the picked variant fields (VariantParts):
// Trendyol's guide (Ürün Güncelleme Onaylı Ürün v2, Varyant Güncelleme, checked 6.11.2026) takes a partial update there
// and deletes a field sent as null. A product Trendyol has not approved yet, and every Hepsiburada product, takes one
// full update carrying all of it.
// Hepsiburada: whether a field its single update carries was picked (it alone takes the warranty); its delivery time
// goes apart, as Delivery, in a listing shipping-info upload.
// ContentParts / VariantParts: the picked content / variant fields; null is all of them (a send with no field list).
public sealed record ProductUpdateSections(bool Content, bool Variants, bool Delivery, bool Hepsiburada = true, ProductContentParts? ContentParts = null, ProductVariantParts? VariantParts = null)
{
    public static readonly ProductUpdateSections All = new(true, true, true);
    // Whether a Trendyol request has a picked field: a pick Trendyol does not carry (the warranty alone) sends nothing
    // there, not the whole card.
    public bool Trendyol => Content || Variants || Delivery;
    public bool Any => Trendyol || Hepsiburada;
    // The fields the approved Trendyol content request carries: none when no content field was picked.
    public ProductContentParts ContentFields => Content ? ContentParts ?? ProductContentParts.All : ProductContentParts.None;
    // The fields the approved Trendyol variant request carries beside the barcode: none when no variant field was picked.
    public ProductVariantParts VariantFields => Variants ? VariantParts ?? ProductVariantParts.All : ProductVariantParts.None;
}

// The fields of Trendyol's approved variant request (products/variants/bulk-update) that go beside the barcode. Never the
// stock code or the origin: nothing picks them, and a field sent there is overwritten (a null one deleted).
public sealed record ProductVariantParts(bool Desi, bool VatRate)
{
    public static readonly ProductVariantParts All = new(true, true);
    public static readonly ProductVariantParts None = new(false, false);
    public bool Any => Desi || VatRate;
}

// The fields of Trendyol's approved content request (content-bulk-update) that go. Attributes is the whole attribute
// list (colour, size and Menşei included), never a part of it.
public sealed record ProductContentParts(bool Title, bool Description, bool Images, bool Attributes)
{
    public static readonly ProductContentParts All = new(true, true, true, true);
    public static readonly ProductContentParts None = new(false, false, false, false);
    public bool Any => Title || Description || Images || Attributes;
}

public static class ProductUpdateFields
{
    public const string Title = "TITLE";
    public const string Description = "DESCRIPTION";
    public const string Images = "IMAGES";
    public const string Attributes = "ATTRIBUTES";
    public const string Desi = "DESI";
    public const string VatRate = "VAT_RATE";
    public const string Delivery = "DELIVERY";
    public const string Warranty = "WARRANTY";
    // Menşei is no field of its own: it is a category attribute (it goes with ATTRIBUTES); Trendyol's variant request
    // never carries the listing's origin. A page opened before that still sends "ORIGIN"; it is dropped instead of
    // refusing the whole update.
    private const string RetiredOrigin = "ORIGIN";

    private static readonly string[] ContentFields = [Title, Description, Images, Attributes];
    private static readonly string[] VariantFields = [Desi, VatRate];
    private static readonly string[] HepsiburadaFields = [Title, Description, Images, Attributes, Warranty, Desi, VatRate];
    public static readonly IReadOnlySet<string> Known = new HashSet<string>([.. ContentFields, .. VariantFields, Delivery, Warranty], StringComparer.Ordinal);

    // The fields each marketplace's product update can take (the same table the editor's "Platformlarda Güncelle" shows;
    // platform-update-fields.ts). Trendyol: content (only the picked content fields), variant and delivery requests (no
    // warranty). Hepsiburada: one
    // product update with the warranty, and the dispatch time (DispatchTime) in a listing shipping-info upload of its own.
    // Shopify: the whole card in one productSet (price and stock ride along, so the picked fields do not narrow it).
    // Pazarama: the VAT rate alone (product/vatRate/bulk); it has no content update API. n11: one product-update task
    // (N11ProductUpdateComposer). Every other marketplace has no product update in the panel yet.
    public static IReadOnlySet<string> SupportedBy(string? platformCode) => platformCode?.Trim().ToUpperInvariant() switch
    {
        "TRENDYOL" => TrendyolSupported,
        "HEPSIBURADA" => HepsiburadaSupported,
        "SHOPIFY" => ShopifySupported,
        "PAZARAMA" => PazaramaSupported,
        "N11" => N11Supported,
        "PTTAVM" => PttAvmProductUpdateFields.Supported,
        _ => NoneSupported
    };
    private static readonly IReadOnlySet<string> TrendyolSupported = new HashSet<string>([.. ContentFields, .. VariantFields, Delivery], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> HepsiburadaSupported = new HashSet<string>([.. HepsiburadaFields, Delivery], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> PazaramaSupported = new HashSet<string>([VatRate], StringComparer.Ordinal);
    // n11: one product-update task with the description, attributes, VAT rate and preparing day (with the shipment
    // template); name, images, brand, category and desi cannot change through the n11 API.
    private static readonly IReadOnlySet<string> N11Supported = new HashSet<string>([Description, Attributes, VatRate, Delivery], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> ShopifySupported = new HashSet<string>([Title, Description, Images], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> NoneSupported = new HashSet<string>(StringComparer.Ordinal);

    // No list (an older client) is every section, as before; an unknown code is refused rather than ignored.
    public static ServiceResult<ProductUpdateSections> Sections(IReadOnlyCollection<string>? fields)
    {
        if (fields is null) return ServiceResult<ProductUpdateSections>.Ok(ProductUpdateSections.All);
        var codes = fields.Select(field => field?.Trim().ToUpperInvariant() ?? "").Where(code => code != RetiredOrigin).ToHashSet(StringComparer.Ordinal);
        var unknown = codes.Where(code => !Known.Contains(code)).ToList();
        if (unknown.Count > 0) return ServiceResult<ProductUpdateSections>.Fail("PRODUCT_UPDATE_FIELD_UNKNOWN", $"Tanınmayan ürün bilgisi alanı: {string.Join(", ", unknown.Take(5))}.", 422);
        var parts = new ProductContentParts(codes.Contains(Title), codes.Contains(Description), codes.Contains(Images), codes.Contains(Attributes));
        var variantParts = new ProductVariantParts(codes.Contains(Desi), codes.Contains(VatRate));
        var sections = new ProductUpdateSections(parts.Any, variantParts.Any, codes.Contains(Delivery), HepsiburadaFields.Any(codes.Contains), parts.Any ? parts : null, variantParts.Any ? variantParts : null);
        return sections.Any ? ServiceResult<ProductUpdateSections>.Ok(sections) : ServiceResult<ProductUpdateSections>.Fail("PRODUCT_UPDATE_FIELDS_REQUIRED", "Gönderilecek en az bir ürün bilgisi alanı seçin.", 422);
    }
}

// ProductOperationId: the id of the product update request once it was answered (Hepsiburada's ticket-api trackingId),
// kept while later phases (the dispatch time upload) run, so the approval check reads the product update's result.
// The grouped Trendyol send (TrendyolUpdateGroups): SendGroupId names the cards one "Platformlarda Güncelle" sent to
// one connection together; GroupReadySince is when this card was ready at its current SUBMIT phase; GroupLeaderJobId is
// the card whose job sent the shared request and polls it (set while the card waits at POLL_*); SharedRequests lists
// the shared requests the card went in (the job drawer shows them); GroupOutcome is the result the polling card stored
// for this card (phase GROUP_STOPPED). NotSentVariantIds: the card's variants the update left out (Hepsiburada: no HB
// code link, not on Hepsiburada yet); the job neither sends nor settles them and keeps them as they are.
public sealed record ProductUpdateJobPayload(Guid JobId, Guid ProductId, Guid ProfileId, string Phase, string Mode, string PayloadHash, string UnapprovedPayloadJson, string ApprovedContentPayloadJson, string ApprovedVariantPayloadJson, string ApprovedDeliveryPayloadJson, string? ExternalOperationId, DateTimeOffset? SubmittedAt, string? ProductOperationId = null, IReadOnlyList<string>? ContentNotFoundBarcodes = null,
    Guid? SendGroupId = null, DateTimeOffset? GroupReadySince = null, Guid? GroupLeaderJobId = null, IReadOnlyList<ProductUpdateSharedRequest>? SharedRequests = null, ProductUpdateGroupOutcome? GroupOutcome = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? NotSentVariantIds = null);
// One request several cards went in: the part (CONTENT, VARIANTS, DELIVERY, UNAPPROVED), the marketplace's batch id,
// how many cards and items it carried, and the job that sent it.
public sealed record ProductUpdateSharedRequest(string Part, string ExternalOperationId, int Cards, int Items, Guid LeaderJobId);
// Kind: BLOCKED, DEAD or MANUAL_REVIEW; ProfileStatus and RejectionCode: what the card's listing profile is set to;
// Code and Message: the job's result.
public sealed record ProductUpdateGroupOutcome(string Kind, string ProfileStatus, string? RejectionCode, string Code, string Message, string? RemoteRequestId);
// Pazarama sale open/close by barcode; it travels in a PRODUCT_ARCHIVE job and is told apart by SaleStatusBarcodes.
public sealed record PazaramaSaleStatusJobPayload(Guid JobId, IReadOnlyList<string> SaleStatusBarcodes, bool Close, DateTimeOffset StartedAt);
public sealed record ProductArchiveJobPayload(Guid JobId, Guid ProductId, Guid ProfileId, bool Archived, string Phase, string PayloadHash, string PayloadJson, string? ExternalOperationId, DateTimeOffset StartedAt, DateTimeOffset DeadlineAt);
public sealed record RemoteProduct(string ExternalProductId, string? ExternalVariantId, string? Barcode, string? Sku, string RawJson);
public sealed record RemoteCatalogProduct(
    string ExternalProductId,
    string? ProductMainId,
    string Title,
    string Description,
    string? BrandExternalId,
    string? BrandName,
    string? CategoryExternalId,
    string? CategoryName,
    IReadOnlyList<string> ImageUrls,
    IReadOnlyList<RemoteCatalogVariant> Variants,
    string RawJson,
    bool IsDraft = false,
    bool IsPendingApproval = false,
    // A product not yet approved (IsPendingApproval): the approval state its marketplace gave, PENDING_APPROVAL or
    // REJECTED, null when it named none or one we do not know; and, when rejected, the reasons it named (null if none).
    string? ApprovalStatus = null,
    string? RejectionReason = null);
public sealed record RemoteInventoryLevel(string ExternalLocationId, string? LocationName, decimal Quantity, string RawJson);
public sealed record RemoteCatalogVariant(
    string ExternalVariantId,
    string Sku,
    string? Barcode,
    string? ModelCode,
    IReadOnlyDictionary<string, string> Options,
    bool Archived,
    decimal? SalePrice,
    decimal? ListPrice,
    decimal? VatRate,
    decimal? StockQuantity,
    string? Currency,
    string RawJson,
    IReadOnlyList<string>? ImageUrls = null,
    IReadOnlyList<RemoteInventoryLevel>? InventoryLevels = null,
    // The marketplace's desi (volumetric weight) when it carries one; ImportedDesi drops 0 and nonsense.
    decimal? Desi = null,
    // The marketplace keeps and ships this variant's stock (n11depom, isFulfilledByHB): the stock is not the seller's to
    // send. Null when the marketplace answer does not say.
    bool? FulfilledByMarketplace = null,
    // Whether the marketplace sells the variant now (ListingSaleState.OnSale / OffSale) and, when closed, why
    // (ListingSaleState reasons). Null when the answer does not say: unknown, never inferred.
    string? SaleState = null,
    string? SaleStateReason = null,
    // A read that asked for the stock per location (ProductReadFilter.InventoryLevels) and could not give the one the send
    // writes to: why (InventoryLevels then holds the active locations it did read). Null: nothing to say.
    string? StockReadNote = null);

// A desi read from a marketplace or an import file counts only when it is a real measurement: Trendyol
// answers 0 for a product whose desi was never entered. Above the panel limit (ProductDesi) it is not one either.
public static class ImportedDesi
{
    public const decimal Maximum = ProductDesi.Maximum;

    public static decimal? From(decimal? value) => value is > 0 and <= Maximum ? decimal.Round(value.Value, 2, MidpointRounding.AwayFromZero) : null;

    // A desi sent as text: "2,5", "2.5", "2,5 desi" or "3 kg". A single comma is the decimal separator
    // (Turkish), so "2,5" is 2.5 and not 25; with both marks the last one separates the decimals.
    public static decimal? FromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = text.Trim();
        foreach (var unit in new[] { "desi", "kg" })
        {
            if (!value.EndsWith(unit, StringComparison.OrdinalIgnoreCase)) continue;
            value = value[..^unit.Length].TrimEnd();
            break;
        }
        var commas = value.Count(character => character == ',');
        if (commas > 1) return null;
        if (commas == 1)
            value = value.Contains('.', StringComparison.Ordinal) && value.LastIndexOf('.') > value.LastIndexOf(',')
                ? value.Replace(",", "", StringComparison.Ordinal)
                : value.Replace(".", "", StringComparison.Ordinal).Replace(',', '.');
        return decimal.TryParse(value, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? From(parsed) : null;
    }

    // A desi field of a marketplace answer: a JSON number, or text read by FromText.
    public static decimal? FromJson(System.Text.Json.JsonElement value) => value.ValueKind switch
    {
        System.Text.Json.JsonValueKind.Number => value.TryGetDecimal(out var number) ? From(number) : null,
        System.Text.Json.JsonValueKind.String => FromText(value.GetString()),
        _ => null
    };
}
public sealed record RemotePublicationStatus(string Barcode, string Status, string? ExternalProductId, string? ExternalVariantId, string? RejectionCode, string RawJson);
public sealed record ProductReadFilter(DateTimeOffset? ModifiedAfter, string? Barcode = null, string? ProductMainId = null, string? ContentId = null, string? ProductUrl = null, bool IncludePendingApproval = false, bool CatalogStructure = false,
    // Shopify only (Pazaryeri Karşılaştırması): each variant's inventory levels are read beside the page, so the stock of
    // the location the send writes to is known (RemoteCatalogVariant.InventoryLevels, StockReadNote).
    bool InventoryLevels = false);
public sealed record PriceInventoryPushLine(Guid VariantId, Guid OfferId, string Barcode, decimal Quantity, decimal ListPrice, decimal SalePrice, string Currency, long ProjectionVersion, long PriceVersion, string PriceHash, string? MerchantSku = null, string? HepsiburadaSku = null, string? ExternalVariantId = null,
    // Fields left out of the request: the value equals the one the marketplace confirmed last (Trendyol), or the
    // marketplace keeps the stock itself (n11depom, Hepsiburada fulfilment). Both false is a full line.
    bool QuantityOmitted = false, bool PriceOmitted = false,
    // The offer's safety stock the quantity was computed with; null on lines queued before it was carried.
    decimal? SafetyStock = null,
    // Left out because the user did not pick it ("Platformlarda Güncelle" with only the price or only the stock): the
    // value may still differ from the marketplace's, so its mark stays and a later send still carries it.
    bool PriceHeld = false, bool StockHeld = false,
    // Why a stock line carries no price (owner rule of 18 Nov 2026: the price goes with every stock send): the price in
    // force is empty, 0 or a list price below the sale price, so the stock went alone. Recorded in the send log.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PriceNote = null,
    // The offer write model's desired-value versions the line carries (OfferWriteState): null on every line until the model
    // decides (phase F1) and on lines queued before it; such a line is judged the old way.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] long? StockDesiredVersion = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] long? PriceDesiredVersion = null);
// Automatic: the job was built by the system on its own (a stock or price change, the reconcile scan); its values are
// rebuilt the same way before the send (PriceInventoryComposer automatic mode). Trigger: why it was queued
// (PriceStockSendTriggers), recorded in the send log; null on jobs queued before it was carried.
// ResendVariantIds: "Stoğu Pazaryerlerine Yeniden Gönder" (StockResendPolicy): the variants whose stock the owner sends
// again; the worker rebuilds the request for them alone, whatever their stock marks say. Null on every other job.
public sealed record PriceInventoryJobPayload(Guid JobId, Guid ConnectionId, string Phase, string PayloadHash, string PayloadJson, IReadOnlyList<PriceInventoryPushLine> Lines, string? ExternalOperationId, DateTimeOffset? SubmittedAt, Guid? VariantId = null, Guid? ProductId = null, bool Manual = false, bool Automatic = false, string? Trigger = null, bool HoldPrice = false, bool HoldStock = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? ResendVariantIds = null,
    // The owner confirmed that a PTT AVM product of the resend may carry cards he did not select (never a draft).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ResendRideAlong = false,
    // A full reconciliation batch (2 Dec 2026): the resent stock carries the price as a due stock send would. A batch queued
    // before has none and stays stock only.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ResendPrice = false,
    // Of such a batch, the variants whose price is held (their stock-only line): a first-ever price in a scheduled run.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? PriceHeldVariantIds = null,
    // A scheduled full reconciliation batch: its prices are checked again against the confirmed ones when it is sent.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool GuardPrices = false,
    // PTT AVM (2 Dec 2026): the products the request carries with only their changed variants, and the checks of them
    // (what PTT AVM held before the send), PttAvmPartialVariantPolicy. Null on every other send.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PttAvmPartialProduct>? PttAvmPartial = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PttAvmPartialCheck>? PttAvmChecks = null,
    // PTT AVM: the only products this request may carry partially; empty: every product whole (the catch-up scan, a request
    // that fell back). Null: the composer decides by the connection's state.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? PttAvmPartialAllowed = null,
    // PTT AVM: reads after the send that failed so far (they are tried again before the check's result is unknown).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int PttAvmVerifyReads = 0,
    // The variants that check held at the send (FS-4): the run counts them held, never missing, skipped or excluded. PTT AVM
    // leaves their products out of the request; elsewhere they go with their stock alone.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? GuardHeldVariantIds = null,
    // A batch of "Bekleyen Stok ve Fiyat Gönderimi" (plan of 2 Dec 2026, §9.4): every rebuild of it holds first-ever prices as the
    // pass did, so the request it checks at SUBMIT is the same one. A payload queued before has none (false).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool HoldFirstPrices = false,
    // PTT AVM (3 Dec 2026): the products the read before the send sent whole, and why (shown only; the send is unchanged).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PttAvmReadFallback>? PttAvmReadFallbacks = null,
    // A batch of a nightly DIFF run (owner decision K-1, 2 Dec 2026): a listing whose stock Hepsiburada keeps goes with its
    // price alone, never its stock (a plain resend leaves such a listing out). False on every other job.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ResendFulfilledPrice = false);
public sealed record BatchResult<T>(IReadOnlyList<T> Lines, string? ExternalOperationId, bool IsPartial);
public sealed record OrderPollWindow(DateTimeOffset? ModifiedAfter, DateTimeOffset? ModifiedBefore, string? StoreFrontCode = null);
// CancelledAt: when the marketplace says the line's cancelled quantity was cancelled; null when it does not say.
public sealed record RemoteOrderLine(string ExternalLineId, string Sku, string? Barcode, string Title, decimal Quantity, decimal UnitPrice, decimal? VatRate, string RawStatus, string SourceSnapshotJson = "{}", decimal CancelledQuantity = 0, DateTimeOffset? CancelledAt = null, decimal? PlatformDiscount = null);
public sealed record RemotePackageAllocation(string ExternalLineId, decimal AllocatedQuantity, decimal CancelledQuantity, decimal ShippedQuantity, decimal DeliveredQuantity, decimal ReturnedQuantity);
public sealed record RemotePackageInvoiceObservation(
    string? RawStatus,
    string? InvoiceNumber,
    string? InvoiceUrl,
    DateTimeOffset? SourceUpdatedAt,
    bool ReferencesAreAuthoritative = false);

// How often the order invoice check (Hepsiburada, Shopify) reads a package again. A package not invoiced, unknown or not
// read yet on the marketplace, or one whose local sale invoice still waits for its confirmation, is read on every run of
// the check (its schedule). A package the marketplace shows invoiced, with no local invoice still waiting, is read once a
// day whatever the order's age (scan 4 Dec 2026, B7: hourly re-reads of settled orders found nothing). The check only
// reads; unknown stays in the frequent group.
public static class MarketplaceInvoiceReconciliationCadencePolicy
{
    public static readonly TimeSpan UnresolvedInterval = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan ConfirmedInterval = TimeSpan.FromHours(24);

    public static TimeSpan IntervalFor(MarketplaceInvoiceStatus platformStatus, bool hasUnresolvedLocalInvoice) =>
        platformStatus != MarketplaceInvoiceStatus.Invoiced || hasUnresolvedLocalInvoice ? UnresolvedInterval : ConfirmedInterval;

    public static bool IsDue(
        MarketplaceInvoiceStatus platformStatus,
        bool hasUnresolvedLocalInvoice,
        DateTimeOffset? lastSuccessfulCheckAt,
        DateTimeOffset now) =>
        lastSuccessfulCheckAt is null
        || now - lastSuccessfulCheckAt.Value >= IntervalFor(platformStatus, hasUnresolvedLocalInvoice);
}
// Trendyol invoice reconciliation reads only what can still change: packages whose local
// invoice is not confirmed yet (every run) and the shipped or delivered packages of the last
// 90 days the platform still shows as uninvoiced (one sweep every six hours). New, picking
// and payment-pending packages receive their invoice state from the order stream.
public static class TrendyolInvoiceReconciliationPolicy
{
    public const string SweepCursorResource = "ORDER_INVOICE_SWEEP";
    public static readonly TimeSpan SweepInterval = TimeSpan.FromHours(6);
    public static readonly TimeSpan SweepOrderWindow = TimeSpan.FromDays(90);
    public static readonly ShipmentPackageStatus[] SweepStatuses =
    [
        ShipmentPackageStatus.ReadyToShip, ShipmentPackageStatus.Shipped, ShipmentPackageStatus.Delivered,
        ShipmentPackageStatus.Undelivered, ShipmentPackageStatus.ReturnInTransit, ShipmentPackageStatus.Returned,
        ShipmentPackageStatus.PartiallyCancelled
    ];

    // The local sale invoice states a marketplace read can still settle (MergeMarketplaceInvoiceState moves only these,
    // and Completed); Completed is read only while its delivery to the package is not confirmed.
    public static readonly InvoiceStatus[] AwaitingConfirmationStatuses =
    [
        InvoiceStatus.Submitted, InvoiceStatus.Accepted, InvoiceStatus.MarketplacePending, InvoiceStatus.MarketplaceFailed
    ];

    // While a sweep is due, the orders waiting for confirmation leave this many places of the batch to it (half of a
    // batch of 20 or less), so a long waiting list cannot keep the sweep from ever running (scan 25 Nov 2026, A-3).
    public const int SweepReservedSlots = 10;

    public static int WaitingLimit(int batchSize, bool sweepDue) =>
        sweepDue ? batchSize - Math.Min(SweepReservedSlots, batchSize / 2) : batchSize;

    // A sweep in progress (a saved position) always continues; otherwise one starts six hours after the last finished.
    public static bool SweepDue(string? sweepPosition, DateTimeOffset? lastSweepCompletedAt, DateTimeOffset now) =>
        !string.IsNullOrWhiteSpace(sweepPosition)
        || lastSweepCompletedAt is null
        || now - lastSweepCompletedAt.Value >= SweepInterval;
}
// StatusTimeUnknown: the marketplace gives no time for the status, so OccurredAt only names and orders the event; the
// package keeps the time the status was first seen instead (PTT AVM). CancelledAt: when the marketplace says the
// package's cancelled quantities were cancelled; null when it does not say (a last-modified time is one only where
// nothing else can change the package after it, as on a Trendyol package that ends cancelled).
// UnreadableLineCount: product lines the marketplace listed in the package that could not be read (no id, quantity,
// price, SKU or name), so the package is kept without them; 0 when every line was read; null when this read does not
// judge the package's lines (a status observation, a claim, a marketplace that refuses such a package instead).
public sealed record RemotePackage(string ExternalPackageId, string? OriginExternalPackageId, string RawStatus, DateTimeOffset OccurredAt, string? CargoProviderExternalId, string? CargoTrackingNumber, IReadOnlyList<RemotePackageAllocation> Allocations, decimal GrossAmount = 0, decimal DiscountAmount = 0, decimal NetAmount = 0, RemotePackageInvoiceObservation? Invoice = null, string? CreatedBy = null, bool IsStatusObservation = false, bool StatusTimeUnknown = false, DateTimeOffset? CancelledAt = null, int? UnreadableLineCount = null, string? CargoBarcode = null);
public sealed record RemoteOrderRefund(string ExternalRefundId, DateTimeOffset OccurredAt, decimal Amount, string Currency, string RawJson);
// PaymentStatus, CancellationStatus and RefundStatus are what the marketplace said; a mapper that did not read one leaves
// it "UNKNOWN" (a missing field is not "paid", "not cancelled" or "not refunded"; ADAPTOR-TY-HB-6). Only Shopify's
// financial observations read them today, and its mapper sets all three.
public sealed record RemoteOrder(string ExternalOrderId, string OrderNumber, DateTimeOffset OrderedAt, DateTimeOffset LastModifiedAt, string Currency, decimal GrossAmount, decimal DiscountAmount, decimal NetAmount, string CustomerSnapshotJson, string ShipmentAddressSnapshotJson, string InvoiceAddressSnapshotJson, IReadOnlyList<RemoteOrderLine> Lines, IReadOnlyList<RemotePackage> Packages, string RawJson, DateTimeOffset? ShipmentDueAt = null, string PaymentStatus = "UNKNOWN", string CancellationStatus = "UNKNOWN", string RefundStatus = "UNKNOWN", decimal RefundedAmount = 0, IReadOnlyList<RemoteOrderRefund>? Refunds = null, string? LifecycleStatus = null, string? StoreFrontCode = null);
// The order as the panel last saw it: when it was placed, last changed and which storefront it belongs to.
public sealed record OrderLookupHint(DateTimeOffset? OrderedAt, DateTimeOffset? LastModifiedAt, string? StoreFrontCode);
// InvoiceOnly: the caller needs the package record itself, not its cargo fields, so the first match is final.
public sealed record PackageLookup(DateTimeOffset? StatusOccurredAt, OrderLookupHint? Order = null, bool InvoiceOnly = false);
// IncludeStatusLists: Hepsiburada's shipped, delivered and undelivered lists change rarely, so the minute-by-minute
// read can leave them out and take them every few minutes (HepsiburadaPackagePolicy).
public sealed record PackagePollWindow(DateTimeOffset? ModifiedAfter, DateTimeOffset? ModifiedBefore, bool IncludeStatusLists = true);
public sealed record RemoteOrderPackage(string ExternalOrderId, RemotePackage Package, RemoteOrder? OrderSnapshot = null);
public sealed record PackageTrackingStatusSnapshot(string PackageNumber, string? Status, string? CargoCompany, string? TrackingInfoCode, string? OrderNumber = null, string? Barcode = null);

public sealed record ShopifyOrderCsvImportResult(
    int FileRows,
    int FileOrders,
    int MatchedOrders,
    int UpdatedOrders,
    int UpdatedLines,
    int UnmatchedOrders,
    int AmbiguousOrders,
    int UnmatchedLines,
    IReadOnlyList<string> UnmatchedOrderNumbers,
    IReadOnlyList<string> Issues);

public interface IShopifyOrderCsvImportService
{
    Task<ServiceResult<ShopifyOrderCsvImportResult>> ImportAsync(
        Guid tenantId,
        Guid actorUserId,
        Guid? connectionId,
        Stream csv,
        string correlationId,
        CancellationToken cancellationToken);
}
// StoreFrontCode: the stored storefront of the package's order (Trendyol sends it as the storeFrontCode header; null = TR).
public sealed record PackageActionCommand(string ExternalPackageId, string Action, string PayloadJson, string? StoreFrontCode = null);
public sealed record ShipmentActionJobPayload(Guid JobId, Guid PackageId, string Action, string PayloadJson);
public sealed record PackageActionResult(string ExternalPackageId, string Status, string? ExternalOperationId);
public sealed record RemoteCargoCompany(string ShortName, string Name);
public sealed record RemotePackageableLine(string LineItemId, int Quantity);
public sealed record PackageCreateLineRequest(Guid OrderLineId, int Quantity);
public sealed record RemotePackageCreateLineRequest(string LineItemId, int Quantity);
// Hepsiburada's package request: the lines, desi and parcel count; barcode, cargo company, carrier, reason and warehouse
// are optional and left out of the request when empty.
public sealed record OrderPackageCreateRequest(string? Barcode, string? CargoCompany, string? Carrier, string? CreationReason, int Deci, int ParcelQuantity, string? ShippingAddressLabel, string? ShippingModel, IReadOnlyList<PackageCreateLineRequest> LineItems);
public sealed record CreateOrderPackageCommand(string? Barcode, string? CargoCompany, string? Carrier, string? CreationReason, int Deci, int ParcelQuantity, string? ShippingAddressLabel, string? ShippingModel, IReadOnlyList<RemotePackageCreateLineRequest> LineItems);
public sealed record CreateOrderPackageResult(string PackageNumber);
public sealed record CommonLabelRequest(string CargoTrackingNumber, int BoxQuantity, decimal VolumetricHeight);
public sealed record CommonLabelDocument(string CargoTrackingNumber, string Format, byte[] Content);
public sealed record CommonLabelJobPayload(Guid JobId, Guid PackageId, string Phase, int BoxQuantity, decimal VolumetricHeight, DateTimeOffset StartedAt, DateTimeOffset DeadlineAt, string Format = "ZPL");
public sealed record CapabilityProbeJobPayload(Guid JobId, Guid PackageId, Guid ActorUserId, string CapabilityCode, int BoxQuantity, decimal VolumetricHeight, DateTimeOffset StartedAt, DateTimeOffset DeadlineAt);
// HepsiburadaSku is set only on a STAGE Hepsiburada connection without a LIVE listing: the SIT order is
// then created directly from an imported hbSku link instead of a listing barcode.
public sealed record StageTestOrderJobPayload(Guid JobId, Guid ActorUserId, string Barcode, DateTimeOffset StartedAt, string? HepsiburadaSku = null);
public sealed record StageTestOrderResult(string OrderNumber);
public sealed record ReturnPollWindow(
    DateTimeOffset? ModifiedAfter,
    DateTimeOffset? ModifiedBefore,
    string? StoreFrontCode = null,
    string? Status = null,
    DateTimeOffset? StatusModifiedAfter = null,
    DateTimeOffset? StatusModifiedBefore = null);
// AcceptDetail, Note, Resolved and AcceptedBySeller: how Trendyol settled the line (getClaims claimItems); null when the
// marketplace does not say (unknown stays unknown).
// Quantity 0 means the marketplace did not say how many units came back: the line is not stored and an issue
// ("adet bilinmiyor") is recorded instead of guessing. ProductCode/StockCode: the product the marketplace names on a claim
// that does not name the order line (n11 productId, Pazarama productCode/productStockCode), used to find that line.
public sealed record RemoteReturnLine(string ExternalLineId, string ExternalOrderLineId, decimal Quantity, IReadOnlyList<string>? AlternateExternalOrderLineIds = null, string? RawStatus = null, string? AcceptDetail = null, string? Note = null, bool? Resolved = null, bool? AcceptedBySeller = null, string? ProductCode = null, string? StockCode = null);
// One status change of a return line as the marketplace keeps it (Trendyol getClaimItemAudits).
public sealed record RemoteReturnLineAudit(string? PreviousStatus, string NewStatus, string? ExecutorApp, string? ExecutorUser, DateTimeOffset At);
// ActionDueAtEstimated: the marketplace sent no deadline and ActionDueAt follows its usual rule.
// CustomerRequest: what the customer asked for (ReturnCustomerRequestPolicy: REFUND or CHANGE); only Hepsiburada says it, null = unknown.
// ResolvedWith: how an approved claim was closed (REFUND or CHANGE, Hepsiburada finalizedWith); null = unknown.
public sealed record RemoteReturnClaim(string ExternalClaimId, string ExternalOrderId, string RawStatus, string? ReasonCode, string? ReasonText, DateTimeOffset? ActionDueAt, DateTimeOffset? LastModifiedAt, IReadOnlyList<RemoteReturnLine> Lines, string RawJson, string? CargoProviderName = null, string? CargoTrackingNumber = null, string? CargoTrackingLink = null, DateTimeOffset? OrderCreatedAt = null, bool ActionDueAtEstimated = false, string? RejectedPackageState = null, DateTimeOffset? DecidedAt = null, string? CustomerRequest = null, string? ResolvedWith = null, DateTimeOffset? RequestedAt = null,
    RemoteReplacementPackage? ReplacementPackage = null, bool? ReplacementInfoPresent = null, decimal? RefundAmount = null);
// The package a marketplace sends for an exchange (Trendyol getClaims replacementOutboundpackageinfo); null when it names none.
// ReplacementInfoPresent: whether the claim carried the field at all (Trendyol only; null elsewhere), for the read log.
public sealed record RemoteReplacementPackage(string PackageId, string? CargoProviderName, string? CargoTrackingNumber, string? CargoTrackingLink);
public sealed record ReturnEvidenceFile(string FileName, string MimeType, byte[] Content);
// ReturnShipment: the seller's shipment of the product back to the buyer that a denial names (n11 ClaimReturnDeny CUSTOM).
public sealed record ReturnActionCommand(string ExternalClaimId, IReadOnlyList<string> ExternalLineItemIds, string Action, string? ReasonCode, string? Explanation, IReadOnlyList<ReturnEvidenceFile> EvidenceFiles, string? FinalizedWith = null, ReturnShipmentCommand? ReturnShipment = null);
public sealed record ReturnShipmentCommand(string? ShipmentCompanyId, string? TrackingNumber, string? DeliveryReceiptNumber = null);
public sealed record ReturnShipmentCompany(string Id, string Name);
public sealed record ReturnActionResult(string ExternalClaimId, string Status, string? ExternalOperationId);
public sealed record ReturnIssueReason(string Id, string Name, bool EvidenceRequired);
public sealed record VerifiedWebhookEnvelope(string ExternalMessageId, string PayloadHash, string ResourceType, string RawJson);

public interface IConnectionPort
{
    Task<AdapterResult<ConnectionIdentity>> TestAsync(AdapterContext context, CancellationToken cancellationToken);
    Task<AdapterResult<IReadOnlyList<CapabilityEvidence>>> DiscoverCapabilitiesAsync(AdapterContext context, CancellationToken cancellationToken);
}

// Order finance (commission, allowance, transfer date): read-only, asked for one order at a time. A movement always has
// its code, amount, allowance and date (one without them is in Skipped instead); Commission is null when not sent.
// MovementId: Pazarama's trxId when it sent one beside trxCode; it only tells apart movements that share a code
// (PazaramaFinanceSyncJobHandler.Keys), so it is left out of the stored and the API's JSON.
public sealed record RemoteFinanceTransaction(string TransactionCode, string Status, decimal Amount, decimal? Commission, decimal Allowance, decimal CouponDiscount, decimal IntegrationAmount, decimal CargoDebt, decimal Stoppage, int Installments, DateTimeOffset TransactionDate, DateTimeOffset? TransferredDate,
    [property: System.Text.Json.Serialization.JsonIgnore] string? MovementId = null);
public sealed record RemoteCommissionInvoice(string OrderNumber, string? InvoiceNumber, DateTimeOffset? InvoiceDate, decimal VatAmount, string? OperationStatus);
public sealed record RemoteOrderFinance(IReadOnlyList<RemoteFinanceTransaction> Transactions, IReadOnlyList<RemoteCommissionInvoice> CommissionInvoices, IReadOnlyList<RemoteSkippedFinanceRecord>? Skipped = null)
{
    public IReadOnlyList<RemoteSkippedFinanceRecord> Skipped { get; init; } = Skipped ?? [];
}

public interface IOrderFinancePort
{
    Task<AdapterResult<RemoteOrderFinance>> GetOrderFinanceAsync(AdapterContext context, string orderNumber, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken);
}

public interface IReferenceDataPort
{
    Task<AdapterResult<AdapterPageResult<RemoteReferenceItem>>> ReadAsync(AdapterContext context, ReferenceResource resource, AdapterPageRequest page, CancellationToken cancellationToken);
}

public interface IProductPort
{
    Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken);
    Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken);
    Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken);
}

public interface IProductVisualLookupPort
{
    Task<AdapterResult<RemoteProduct?>> FindByBarcodeAsync(AdapterContext context, string barcode, CancellationToken cancellationToken);
}

// A marketplace that answers whether it holds one code (PTT AVM's BarkodKontrol), for the link verification. True or
// false only from a well-formed answer; null when the answer could not tell. A refused request is a failure, never false.
public interface IListingCodeCheckPort
{
    Task<AdapterResult<bool?>> HoldsCodeAsync(AdapterContext context, string code, CancellationToken cancellationToken);
}

// A marketplace that keeps a model family as one product under the parent barcode (PTT AVM) answers its variants'
// publication status through that product: one status per barcode asked, under the barcode as asked.
public interface IProductFamilyStatusPort
{
    Task<AdapterResult<IReadOnlyList<RemotePublicationStatus>>> GetFamilyPublicationStatusAsync(AdapterContext context, string parentBarcode, IReadOnlyList<FamilyVariantQuery> variants, CancellationToken cancellationToken);
}

// A marketplace whose own product lists carry the approval state (Pazarama's approved and unapproved lists) answers
// many products' publication status from one walk of those lists instead of one lookup per barcode. The walk stops
// after maxRequests list requests; Complete says it reached the end of both lists. A barcode it did not list is not
// in the snapshot (unknown, never "missing"): the caller asks for it on its own.
public interface IProductApprovalSnapshotPort
{
    Task<AdapterResult<ProductApprovalSnapshot>> ReadApprovalSnapshotAsync(AdapterContext context, int maxRequests, CancellationToken cancellationToken);
}

public sealed record ProductApprovalSnapshot(IReadOnlyDictionary<string, RemotePublicationStatus> ByBarcode, bool Complete, int Requests);

// A family variant asked about: its barcode and the colour and size it was sent with (null when not known), and whether
// the send's tracking result accepted it (a succeeded product job of the publication carried it; the card did not refuse it).
public sealed record FamilyVariantQuery(string Barcode, string? Color, string? Size, bool SendAccepted = false);

public interface IInventoryPricePort
{
    Task<AdapterResult<RemoteOperationRef>> PushPriceAndInventoryAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken);
}

public interface IOrderPort
{
    Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteOrderPackage>> GetShipmentPackageAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) =>
        Task.FromResult(AdapterResult<RemoteOrderPackage>.Failure(new(AdapterErrorClass.NotSupported, "ORDER_PACKAGE_READ_UNSUPPORTED", "Bu pazaryerinde paket ayrıntısı okuması desteklenmiyor.", null, null, null)));
    Task<AdapterResult<RemoteOrderPackage>> GetShipmentPackageAsync(AdapterContext context, string externalPackageId, DateTimeOffset? packageStatusOccurredAt, CancellationToken cancellationToken) =>
        GetShipmentPackageAsync(context, externalPackageId, cancellationToken);
    // What the panel already knows about an order lets an adapter ask the right place first
    // (its storefront, a date window around it) instead of searching every source.
    Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, OrderLookupHint? hint, CancellationToken cancellationToken) =>
        GetAsync(context, externalOrderId, cancellationToken);
    Task<AdapterResult<RemoteOrderPackage>> GetShipmentPackageAsync(AdapterContext context, string externalPackageId, PackageLookup lookup, CancellationToken cancellationToken) =>
        GetShipmentPackageAsync(context, externalPackageId, lookup.StatusOccurredAt, cancellationToken);
    // Packages of known orders that share a storefront and date window, read in one request
    // where the marketplace allows it. A package the marketplace did not return is left out.
    Task<AdapterResult<IReadOnlyList<RemoteOrder>>> GetShipmentPackagesAsync(AdapterContext context, IReadOnlyList<string> externalPackageIds, OrderLookupHint? hint, CancellationToken cancellationToken) =>
        Task.FromResult(AdapterResult<IReadOnlyList<RemoteOrder>>.Failure(new(AdapterErrorClass.NotSupported, "ORDER_PACKAGE_BATCH_READ_UNSUPPORTED", "Bu pazaryerinde toplu paket okuması desteklenmiyor.", null, null, null)));
    Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken);
    Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken);
    Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken);
    Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken);
    Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken);
    Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL");
    Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken);
}

// A read-only diagnostic (Trendyol, 11 Nov 2026): the order-number queries of getShipmentPackages and a stream window,
// answered as their bodies with the buyer's personal fields removed and only the order's own packages kept. Nothing is
// projected from it; it shows how Trendyol lists a resend ("Yeniden Gönderim") package.
public sealed record RawOrderRead(string Query, int? HttpStatus, string? ErrorCode, string? Body);

public interface IOrderRawReadPort
{
    Task<AdapterResult<IReadOnlyList<RawOrderRead>>> ReadOrderRawAsync(AdapterContext context, string orderNumber, IReadOnlyList<string> packageIds, DateTimeOffset orderedAt, DateTimeOffset streamStart, DateTimeOffset streamEnd, CancellationToken cancellationToken);
}

public interface IOrderPackageReadPort
{
    Task<AdapterResult<AdapterPageResult<RemoteOrderPackage>>> PollPackagesAsync(AdapterContext context, PackagePollWindow window, AdapterPageRequest page, CancellationToken cancellationToken);
    Task<AdapterResult<PackageTrackingStatusSnapshot>> GetPackageTrackingInfoAsync(AdapterContext context, string packageNumber, CancellationToken cancellationToken);
}

// Reads a return line's status history from the marketplace (Trendyol only); nothing is written.
public interface IReturnAuditPort
{
    Task<AdapterResult<IReadOnlyList<RemoteReturnLineAudit>>> ReturnLineAuditsAsync(AdapterContext context, string externalLineId, CancellationToken cancellationToken);
}

// Reads several return claims by their ids in one request (Trendyol getClaims claimIds, "tekil veya çoğul"); nothing is
// written. Claims the marketplace does not return are simply missing from the list.
public interface IReturnBatchReadPort
{
    Task<AdapterResult<IReadOnlyList<RemoteReturnClaim>>> GetManyAsync(AdapterContext context, IReadOnlyList<string> externalReturnIds, CancellationToken cancellationToken);
}

public interface IReturnPort
{
    Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteReturnClaim>> GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken);
    Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken);
    Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken);
    // The carriers a denial can name for the shipment back to the buyer; only n11 asks for one (ClaimReturnDeny).
    Task<AdapterResult<IReadOnlyList<ReturnShipmentCompany>>> ReturnShipmentCompaniesAsync(AdapterContext context, CancellationToken cancellationToken) =>
        Task.FromResult(AdapterResult<IReadOnlyList<ReturnShipmentCompany>>.Success([]));
}

public sealed record QuestionPollRequest(string Kind, string? Status, DateTimeOffset? StartDate, DateTimeOffset? EndDate, int Page, int Size);
public sealed record RemoteQuestionConversation(string Author, string Text, DateTimeOffset? CreatedAt, string? RejectionReason = null);
public sealed record RemoteMarketplaceQuestion(
    string Id, string Kind, string Status, string Text, string? ProductName, string? ProductImageUrl,
    string? ProductSku, string? ProductBarcode, string? ProductModelCode, string? CustomerName,
    string? OrderNumber, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt,
    DateTimeOffset? LastModifiedAt, IReadOnlyList<RemoteQuestionConversation> Conversations, string? ProductUrl = null, string? CustomerKey = null, string? ProductExternalId = null, string? Subject = null);
public sealed record MarketplaceQuestionPage(IReadOnlyList<RemoteMarketplaceQuestion> Items, int Page, int TotalPages, long TotalElements);
public sealed record RemoteQuestionAnswerResult(bool Accepted, bool IsVerified, string? AnswerId);

// Reporting a customer question to the marketplace instead of answering it (advertising, insults, no question).
// Each marketplace says whether it takes a report over its API, which reasons the panel offers, in which states
// and what the question becomes afterwards.
public sealed record QuestionReportReason(string Code, string Label, bool NoteRequired = false);
public sealed record QuestionReportCapability(
    string PlatformCode, bool Supported, string? UnsupportedReason, IReadOnlyList<QuestionReportReason> Reasons,
    IReadOnlyList<string> AllowedStatuses, string? ResultStatus, int NoteMinLength, int NoteMaxLength, string? DocumentationUrl)
{
    public static QuestionReportCapability Unsupported(string platformCode, string reason, string? documentationUrl) =>
        new(platformCode, false, reason, [], [], null, 0, 0, documentationUrl);
}
public sealed record RemoteQuestionReport(string ReasonCode, string ReasonText, string? Note);
public sealed record RemoteQuestionReportResult(bool Accepted);
public sealed record ReportQuestionCommand(long Version, string? ReasonCode, string? Note);

public interface IQuestionPort
{
    Task<AdapterResult<MarketplaceQuestionPage>> ListQuestionsAsync(AdapterContext context, QuestionPollRequest request, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteMarketplaceQuestion>> GetQuestionAsync(AdapterContext context, string questionId, string kind, CancellationToken cancellationToken);
    Task<AdapterResult<RemoteQuestionAnswerResult>> AnswerQuestionAsync(AdapterContext context, string questionId, string kind, string answer, CancellationToken cancellationToken);
    QuestionReportCapability ReportCapability(string platformCode);
    Task<AdapterResult<RemoteQuestionReportResult>> ReportQuestionAsync(AdapterContext context, string questionId, string kind, RemoteQuestionReport report, CancellationToken cancellationToken);
}

public sealed record MarketplaceQuestionView(Guid Id, Guid ConnectionId, string PlatformCode, string StoreName, string ExternalQuestionId, string Kind, string Status, string QuestionText, string? ProductName, string? ProductImageUrl, string? ProductSku, string? ProductBarcode, string? ProductModelCode, string? CustomerName, string? ExternalOrderNumber, IReadOnlyList<RemoteQuestionConversation> Conversations, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? LastRemoteModifiedAt, DateTimeOffset LastSyncedAt, long Version, string? ProductUrl = null, string? AnswerSubmissionStatus = null, string? PendingAnswerText = null, string? Subject = null);
public sealed record MarketplaceQuestionTemplateView(Guid Id, string Title, string Text, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, long Version);
public sealed record SaveQuestionTemplateCommand(string Title, string Text);
public sealed record AnswerQuestionCommand(string Text, long Version);
public sealed record QuestionSyncView(int Added, int Updated, DateTimeOffset SyncedAt, string? Error = null, AdapterError? Failure = null);
public sealed record MarketplaceQuestionSyncStateView(Guid ConnectionId, string PlatformCode, string StoreName, bool HistoryImported, DateTimeOffset? HistoryStartedAt, string ProgressStatus, int ImportedCount, DateTimeOffset? LastRunStartedAt, DateTimeOffset? LastSuccessAt, string? LastError, int ProductQuestionCount = 0, int OrderQuestionCount = 0);
public sealed record QuestionListQuery(string Kind, string? Status, string? PlatformCode, Guid? ConnectionId, DateTimeOffset? DateFrom, DateTimeOffset? DateTo, string? Search, int Page = 1, int Limit = 50, string Sort = "NEWEST");
public sealed record MarketplaceQuestionListPage(IReadOnlyList<MarketplaceQuestionView> Items, int Page, int Limit, int TotalCount)
{
    /// <summary>Unified paging (API-GUVENLIK-8): the cursor of the next page, null on the last page or where the order is not total.</summary>
    public string? NextCursor { get; init; }

    /// <summary>Unified paging: whether a page follows this one.</summary>
    public bool HasMore { get; init; }

    /// <summary>NumberedPage: the page size (the same as <see cref="Limit"/>, its older name).</summary>
    public int PageSize { get; init; }
}

public interface IMarketplaceQuestionService
{
    Task<MarketplaceQuestionListPage> ListAsync(Guid tenantId, QuestionListQuery query, CancellationToken cancellationToken);
    Task<MarketplaceQuestionView?> GetAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<IReadOnlyList<MarketplaceQuestionView>?> CustomerHistoryAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<QuestionSyncView> SyncConnectionAsync(Guid tenantId, Guid connectionId, string? kind, CancellationToken cancellationToken, JobReadRecorder? reads = null);
    Task<IReadOnlyList<MarketplaceQuestionSyncStateView>> SyncStatesAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceQuestionView>> AnswerAsync(Guid tenantId, Guid userId, Guid id, long expectedVersion, string answer, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    QuestionReportCapability ReportCapability(string platformCode);
    Task<ServiceResult<MarketplaceQuestionView>> ReportAsync(Guid tenantId, Guid userId, Guid id, ReportQuestionCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<IReadOnlyList<MarketplaceQuestionTemplateView>> TemplatesAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceQuestionTemplateView>> SaveTemplateAsync(Guid tenantId, Guid? id, long? expectedVersion, SaveQuestionTemplateCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<bool>> DeleteTemplateAsync(Guid tenantId, Guid id, long expectedVersion, CancellationToken cancellationToken);
}

public interface IWebhookVerifier
{
    ValueTask<AdapterResult<VerifiedWebhookEnvelope>> VerifyAsync(ReadOnlyMemory<byte> rawBody, IReadOnlyDictionary<string, string> headers, Guid connectionId, Guid subscriptionId, CancellationToken cancellationToken);
}

// LastErrorCode is the last refused test or sync read (cleared by the next successful test); LastErrorAt is when the
// last job attempt failed with that code (null when no such attempt is found). DisabledAt is when it was last disabled.
public sealed record ConnectionView(Guid Id, Guid PublicId, string PlatformCode, string Environment, string DisplayName, string ExternalStoreId, string Status, string ApiVersion, DateTimeOffset? LastTestedAt, DateTimeOffset? LastSuccessAt, string? LastErrorCode, bool HasCredential, bool ExternalWritesEnabled, long Version, bool InvoiceCreationEnabled = true, string? N11ShipmentTemplate = null, int? N11PreparingDay = null, DateTimeOffset? DisabledAt = null, DateTimeOffset? LastErrorAt = null, string? WebhookNotice = null);
public sealed record CapabilityView(string Code, string SupportLevel, string ApiVersion, string Environment, string StoreScope, string? SourceUrl, DateTimeOffset? VerifiedAt, string? ConstraintsJson, string? EvidenceNote, long Version, bool VerifiedForConnection = false);
public sealed record CreateConnectionCommand(string DisplayName, string Environment, string ExternalStoreId, string ApiVersion, string? UserAgentIdentity, string? PlatformCode = null, string? ShopifyAccessToken = null, string? HepsiburadaServiceKey = null, string? HepsiburadaIntegratorUsername = null, string? N11AppKey = null, string? N11AppSecret = null, string? PazaramaClientId = null, string? PazaramaClientSecret = null, string? PttAvmUsername = null, string? PttAvmPassword = null);
// N11ShipmentTemplate and N11PreparingDay are the n11 product create settings; null keeps the
// saved value and an empty template clears it.
public sealed record UpdateConnectionCommand(string DisplayName, string? UserAgentIdentity, string? Environment = null, string? ExternalStoreId = null, bool? ExternalWritesEnabled = null, bool? InvoiceCreationEnabled = null, string? N11ShipmentTemplate = null, int? N11PreparingDay = null);
public sealed record CredentialCommand(
    string? ApiKey,
    string? ApiSecret,
    string? Email = null,
    string? Password = null,
    string? ShopifyAccessToken = null,
    string? HepsiburadaServiceKey = null,
    string? HepsiburadaIntegratorUsername = null,
    string? PttAvmUsername = null,
    string? PttAvmPassword = null);
public sealed record SyncPolicyView(
    Guid Id,
    string ResourceType,
    int IntervalSeconds,
    int OverlapSeconds,
    int JitterSeconds,
    bool Enabled,
    long Version,
    DateTimeOffset? LastSuccessAt = null,
    DateTimeOffset? LastModifiedWatermark = null,
    string HealthStatus = "OFFLINE",
    DateTimeOffset? LastAttemptAt = null,
    int ConsecutiveFailureCount = 0,
    int LastRequestCount = 0,
    int LastReceivedCount = 0,
    int LastChangedCount = 0,
    int LastInsertedCount = 0,
    int LastUpdatedCount = 0,
    int LastSkippedCount = 0,
    int LastFailedCount = 0,
    int LastRetryCount = 0,
    int LastRateLimitCount = 0,
    string RecoveryGapStatus = "UNKNOWN",
    double? RecoveryGapDays = null,
    bool RequiresExternalWrites = false,
    long? LastDurationMs = null,
    int ConnectionBacklogCount = 0,
    DateTimeOffset? ConnectionOldestBacklogAt = null,
    int ConnectionManualReviewCount = 0,
    int ConnectionDeadJobCount24h = 0,
    DateTimeOffset? LastCursorAdvancedAt = null,
    DateTimeOffset? CursorStagnantSince = null,
    string CursorProgressStatus = "UNKNOWN",
    SyncCadenceView? Cadence = null);
// The cadence the scheduler keeps for a policy (SyncCadencePolicy): the interval of this pass, the bounds a user may
// choose within and why, and the idle rule. Null on policies without a user-chosen cadence.
public sealed record SyncCadenceView(
    int EffectiveIntervalSeconds,
    int DefaultIntervalSeconds,
    int MinimumIntervalSeconds,
    int MaximumIntervalSeconds,
    string Basis,
    string? IdleKind,
    bool IdleBackoffEnabled,
    int? IdleIntervalSeconds,
    int? DefaultIdleIntervalSeconds,
    bool IdleActive,
    bool StageFloor,
    // Why the scheduler does not queue the flow right now (no open return, price/stock writes off); null when it runs.
    string? HeldReason = null);
// ResetToDefault puts the application default cadence back (the given cadence is ignored) and lets later
// default changes reach the policy again. Null idle fields keep what the policy has; an idle interval of 0 puts the
// application's back.
public sealed record UpdateSyncPolicyCommand(int IntervalSeconds, int OverlapSeconds, int JitterSeconds, bool Enabled, bool ResetToDefault = false, bool? IdleBackoffEnabled = null, int? IdleIntervalSeconds = null);
// The external write switches of one connection changed together (the automatic price/stock pair): each policy with
// the version the panel holds; all change or none does.
public sealed record UpdateExternalWriteGroupCommand(bool Enabled, IReadOnlyList<ExternalWriteGroupPolicy> Policies);
public sealed record ExternalWriteGroupPolicy(string ResourceType, long Version);
public sealed record WebhookSubscriptionView(Guid Id, string AuthenticationType, string Status, string? ExternalSubscriptionId, DateTimeOffset? VerifiedAt, DateTimeOffset? LastReceivedAt, long Version);
public sealed record CreateWebhookSubscriptionCommand(string AuthenticationType, string? Username, string? Password, string? ApiKey);

// A webhook as the marketplace lists it. Status: ACTIVE or PASSIVE (Trendyol passivates a
// webhook whose deliveries keep failing).
// Topic is the event a Shopify subscription delivers (Trendyol lists one webhook for all events).
public sealed record RemoteWebhook(string Id, string? Url, string Status, string? Username, string? Topic = null);

// Registers the panel's order-notification endpoint at a marketplace. Called only when a user
// turns notifications on or off, and by the worker to reactivate a webhook the marketplace passivated.
public interface IWebhookRegistrationPort
{
    Task<AdapterResult<IReadOnlyList<RemoteWebhook>>> ListWebhooksAsync(AdapterContext context, CancellationToken cancellationToken);
    Task<AdapterResult<string>> CreateWebhookAsync(AdapterContext context, string url, string username, string password, CancellationToken cancellationToken);
    Task<AdapterResult<bool>> DeleteWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken);
    Task<AdapterResult<bool>> ActivateWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken);
    // Sets a webhook passive at the marketplace, keeping its id and address (Trendyol's deactivate service). A marketplace
    // without a passive state answers NotSupported; the caller then removes the registration instead.
    Task<AdapterResult<bool>> DeactivateWebhookAsync(AdapterContext context, string externalId, CancellationToken cancellationToken) =>
        Task.FromResult(AdapterResult<bool>.Failure(new(AdapterErrorClass.NotSupported, "WEBHOOK_DEACTIVATE_UNSUPPORTED", "Bu pazaryerinde webhook pasife alınamaz.", null, null, null)));

    // Recreates the parts of a registration the marketplace removed (Shopify drops a subscription
    // after repeated failed deliveries). Returns the new external id, or null when nothing changed.
    Task<AdapterResult<string?>> RestoreMissingWebhooksAsync(AdapterContext context, string externalId, CancellationToken cancellationToken) =>
        Task.FromResult(AdapterResult<string?>.Success(null));
}

// State: UNSUPPORTED, OFF, ACTIVE, PASSIVE (the marketplace stopped delivering), MISSING (the
// marketplace no longer has it), or UNKNOWN (the marketplace could not be asked).
// PreviousPreparedAt: a closed Hepsiburada definition that can be made the active one again (when it was
// prepared), shown while the current one has received nothing. AdoptableFrom: an active Hepsiburada definition of an
// inactive Hepsiburada connection (a test store) that can be moved here with its address and password, shown likewise.
public sealed record InstantNotificationView(
    string State,
    string? Endpoint,
    DateTimeOffset? RegisteredAt,
    DateTimeOffset? LastReceivedAt,
    int ReceivedLast24Hours,
    string? Message,
    WebhookSetupInstructions? Setup = null,
    DateTimeOffset? LastRejectedAt = null,
    string? LastRejectedReason = null,
    DateTimeOffset? PreviousPreparedAt = null,
    WebhookAdoptableDefinition? AdoptableFrom = null,
    // A Shopify webhook opened without the app's secret key: its deliveries are admitted by the secret address and the
    // store name alone (no signature). The panel asks the seller to reopen it with the key.
    bool RouteOnly = false,
    // When the definition PreviousPreparedAt names last received a notification (null: it never did), so the panel
    // says which definition comes back.
    DateTimeOffset? PreviousLastReceivedAt = null,
    // The last call Hepsiburada made to that definition's address while it was closed (it still uses it), and when the
    // user closed it by hand (Webhook'u Kapat), so the panel warns before bringing back one closed on purpose.
    DateTimeOffset? PreviousLastRefusedAt = null,
    DateTimeOffset? PreviousClosedByHandAt = null);

public sealed record WebhookAdoptableDefinition(string ConnectionName, string Environment, DateTimeOffset PreparedAt);

// What the seller sends a marketplace that registers webhooks by hand (Hepsiburada): the base
// address with its secret route, the Basic Auth user and password, and the paths it calls.
// Shown once, when prepared; the panel keeps only hashes and protected copies.
public sealed record WebhookSetupInstructions(string Environment, string BaseUrl, string Username, string Password, IReadOnlyList<string> Paths);

public interface IInstantNotificationService
{
    Task<ServiceResult<InstantNotificationView>> StatusAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    // clientSecret: the Shopify app's client secret, with which Shopify signs its notifications.
    Task<ServiceResult<InstantNotificationView>> EnableAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken, string? clientSecret = null);
    Task<ServiceResult<InstantNotificationView>> DisableAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    // Hepsiburada: makes the last closed definition (the address and password Hepsiburada was given) the active one
    // again, closing a newer one that has received nothing.
    // expectedPreparedAt: the PreviousPreparedAt the panel showed; another definition chosen by now answers 409.
    Task<ServiceResult<InstantNotificationView>> RestorePreviousAsync(Guid tenantId, Guid connectionId, DateTimeOffset? expectedPreparedAt, string correlationId, CancellationToken cancellationToken);
    // Hepsiburada: moves the active definition of an inactive Hepsiburada connection here, keeping the address, user and
    // password Hepsiburada was given; the current definition is closed and can be restored.
    Task<ServiceResult<InstantNotificationView>> AdoptFromInactiveAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    // Reactivates registered webhooks the marketplace passivated (for example after the server was off).
    Task<int> ReactivatePassiveAsync(CancellationToken cancellationToken);
    // Pasife Al: closes the connection's webhook at the marketplace (Trendyol, Shopify) and keeps it to open again. Returns
    // a note for the user when it could not be closed (or is Hepsiburada's, which is registered by hand), else null.
    Task<string?> PauseForInactiveConnectionAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    // Activation: opens the webhook Pasife Al closed again. Returns a warning when it could not, else null.
    Task<string?> ResumeAfterActivationAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    // The hourly retry of a failed close or opening; returns how many went through.
    Task<int> RetryConnectionWebhooksAsync(CancellationToken cancellationToken);
}
public sealed record CreatedWebhookSubscription(WebhookSubscriptionView Subscription, Guid ConnectionPublicId, string RouteToken);
public sealed record DeleteConnectionCommand(string Confirmation, string? Password = null, string? Code = null, string? RecoveryCode = null);
public sealed record OperationalDataResetView(
    int Products,
    int Orders,
    int Returns,
    int Invoices,
    int Categories = 0,
    int Brands = 0,
    int Options = 0,
    int CategoryAttributes = 0,
    bool ConnectionDeleted = false,
    // A connection reset keeps the issued invoices (fiscal records; deleting them would let the orders be invoiced
    // again) and the orders and returns they belong to, and says how many it kept.
    int KeptIssuedInvoices = 0,
    int CommissionTariffs = 0,
    int PromotionOffers = 0,
    // Bağlantıyı Sil: set when the order notification registered at the marketplace could not be removed from here
    // (a failed call, or Hepsiburada's hand registration), saying what the seller still has to do there.
    string? WebhookNotice = null);

// What a reset would remove, scope by scope, shown before it runs.
public sealed record DataResetCountView(string Scope, int Count);

// A connection's full reset: what it removes (issued invoices included), the linked products it keeps (used by another
// connection or created on the panel; only their link to this connection goes) and the reset job when one is queued or
// running.
public sealed record FullResetConnectionCommand(string? Confirmation, string? Password = null, string? Code = null, string? RecoveryCode = null);
public sealed record ConnectionFullResetJobView(Guid JobId, string Status, string? ProgressLabel, int? ProgressPercent, DateTimeOffset CreatedAt);
public sealed record ConnectionFullResetView(IReadOnlyList<DataResetCountView> Items, int KeptProducts, ConnectionFullResetJobView? Job);

public interface IOperationalDataMaintenanceService
{
    Task<ServiceResult<ConnectionFullResetView>> FullResetAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
    Task<ServiceResult<ConnectionFullResetView>> RequestFullResetAsync(Guid tenantId, Guid actorUserId, Guid connectionId, long expectedVersion, FullResetConnectionCommand command, string correlationId, CancellationToken cancellationToken);
    // The reset job's work (ConnectionFullResetJobHandler); jobId is the running job, which stays.
    Task<JobOutcome> RunFullResetAsync(Guid tenantId, Guid connectionId, Guid? jobId, CancellationToken cancellationToken);
    Task<ServiceResult<OperationalDataResetView>> DeleteConnectionAsync(Guid tenantId, Guid actorUserId, Guid connectionId, long expectedVersion, DeleteConnectionCommand command, string correlationId, CancellationToken cancellationToken);
}

// G: the automatic price/stock pipeline of each marketplace connection, as the monitor panel shows it.
// AcknowledgedAt: the job's "Görüldü" in the failed-pushes list (null when unseen, and always in the monitor's LatestFailure).
public sealed record PriceStockPushFailureView(Guid JobId, string? ErrorCode, string? ErrorSummary, string Status, DateTimeOffset? At, DateTimeOffset? AcknowledgedAt = null);
public sealed record PriceStockOfferIssueView(string Code, string Summary, DateTimeOffset LastSeenAt);
public sealed record PriceStockConnectionMonitorView(
    Guid ConnectionId,
    string PlatformCode,
    string DisplayName,
    string Status,
    bool MasterSwitchOn,
    bool PriceWriteEnabled,
    bool StockWriteEnabled,
    bool AutomaticWritesOpen,
    DateTimeOffset? LastSuccessfulPushAt,
    int QueuedJobs,
    int WaitingForOrderRead,
    int FailedPushes7d,
    int ManualReviewPushes,
    int InvalidOffers,
    int NotFoundLinks,
    int RejectedLinks,
    PriceStockPushFailureView? LatestFailure,
    IReadOnlyList<PriceStockOfferIssueView> InvalidOfferSamples,
    // Where new orders come from (WebhookPollingPolicy.OrderSource*), the last notification received and the cadence
    // the scheduled order read actually runs at (null when the connection's order read is off).
    string OrderSource,
    DateTimeOffset? LastNotificationAt,
    int? OrderReadIntervalSeconds,
    // The panel products behind NotFoundLinks and RejectedLinks, so the seller can see which listings the marketplace
    // no longer holds (most first, at most PriceStockMonitorService.LostListingProductLimit).
    IReadOnlyList<PriceStockLostListingView> LostListings,
    // Problems still open that the owner marked "Görüldü" (owner, 3 Dec 2026): they are in none of the counts above and
    // never colour the row; the Sorun cell shows them calmly ("3 görüldü") and its window lists them under Görülenler.
    int SeenFailedPushes = 0,
    int SeenLinks = 0,
    int SeenManualReviewPushes = 0,
    // Links the owner removed ("Eşleştirmeyi Kaldır", UNLINKED): no problem, never counted; listed for "Eşleştirmeyi Geri Al".
    int UnlinkedLinks = 0);
// One panel product whose linked variant codes the marketplace no longer holds (NOT_FOUND) or refused (REJECTED):
// its title, how many of its variants, their stock codes in order and when the first of them broke.
public sealed record PriceStockLostListingView(Guid ProductId, string Title, string HealthStatus, int Variants, IReadOnlyList<string> Skus, DateTimeOffset? Since);
public sealed record PriceStockMonitorView(DateTimeOffset GeneratedAt, IReadOnlyList<PriceStockConnectionMonitorView> Connections);
public sealed record PriceStockEmergencyStopView(int ConnectionsStopped, int PoliciesDisabled, int JobsCancelled);

// The reasons an automatic price/stock send leaves an offer out (PriceInventoryComposer refusals). Every one of them is
// listed in each invalid-offers answer (ReasonCodes) so the panel can put each in words; ReasonSummary is the sentence
// the composer wrote for that offer.
public static class PriceStockOfferIssueCodes
{
    public const string ChannelOfferInvalid = "CHANNEL_OFFER_INVALID";
    public const string HepsiburadaListingLinkRequired = "HEPSIBURADA_LISTING_LINK_REQUIRED";
    public const string PazaramaBarcodeInvalid = "PAZARAMA_BARCODE_INVALID";
    public static IReadOnlyList<string> All { get; } = [ChannelOfferInvalid, HepsiburadaListingLinkRequired, PazaramaBarcodeInvalid];
    public static bool IsOfferProblem(string? code) => code is not null && All.Contains(code);
}

// One offer the automatic send leaves out (an open offer issue of the connection): the panel variant, its product, the
// panel and offer prices and the composer's reason. A variant with no offer row has no offer id or offer prices.
public sealed record PriceStockInvalidOfferView(
    Guid? OfferId,
    Guid VariantId,
    Guid? ProductId,
    string? Sku,
    string? Barcode,
    string? ProductTitle,
    string? VariantLabel,
    string ReasonCode,
    string ReasonSummary,
    decimal? PanelListPrice,
    decimal? PanelSalePrice,
    decimal? OfferListPrice,
    decimal? OfferSalePrice,
    string? Currency,
    DateTimeOffset LastSeenAt);
public sealed record PriceStockReasonCountView(string Code, int Count);
// TotalCount is the monitor's InvalidOffers for the connection (every open offer issue, same rule); FilteredCount is what
// search and reason leave, which the pages cover. Reasons counts every open issue by code, before the filters.
public sealed record PriceStockInvalidOffersView(
    IReadOnlyList<PriceStockInvalidOfferView> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int FilteredCount,
    IReadOnlyList<PriceStockReasonCountView> Reasons,
    IReadOnlyList<string> ReasonCodes);
// "Sorun Yok" over offers of the invalid-offers list (owner, 24 Nov 2026): their open issues are resolved in the panel only,
// nothing is sent. Marked: the open issues it resolved; AlreadyClosed: the named offers with no open issue (resolved
// already, by an earlier mark or by the system), which a repeat of the same request finds.
public sealed record PriceStockOfferNoProblemCommand(IReadOnlyList<Guid> VariantIds);
public sealed record PriceStockOfferNoProblemView(int Marked, int AlreadyClosed);
// The monitor's FailedPushes7d (kind "failed": blocked or dead in the last 7 days) or ManualReviewPushes (kind
// "manual-review"), newest first; TotalCount is that monitor number.
// TotalCount: every open send of the kind, seen or not (seen ones last); UnseenCount: those the monitor counts.
public sealed record PriceStockFailedPushesView(IReadOnlyList<PriceStockPushFailureView> Items, int Page, int PageSize, int TotalCount, int UnseenCount = 0);
// One variant link the marketplace no longer holds (NOT_FOUND) or refused (REJECTED); product fields are null when the
// variant or its card is gone.
// AcknowledgedAt/AcknowledgedByName: the owner's "Görüldü" on the link (plan 2 Dec 2026, decision 3): the row stays listed
// (faded) but leaves the monitor's numbers; it holds until the link breaks again. ExternalId/HealthReason: the code the
// link holds and why it broke.
public sealed record PriceStockLostLinkView(Guid VariantId, Guid? ProductId, string? Sku, string? Barcode, string? ProductTitle, string? VariantLabel, string HealthStatus, DateTimeOffset? Since,
    string? ExternalId = null, string? HealthReason = null, DateTimeOffset? AcknowledgedAt = null, string? AcknowledgedByName = null);
// TotalCount: every broken link of the asked health, seen or not (the window lists them all). UnseenCount: those not
// marked "Görüldü", which is the monitor's NotFoundLinks or RejectedLinks (both when no health is asked).
public sealed record PriceStockLostLinksView(IReadOnlyList<PriceStockLostLinkView> Items, int Page, int PageSize, int TotalCount, int UnseenCount = 0);
// The lost-links window's row actions, over variants of one connection (at most PriceStockLostLinkActionLimit).
public sealed record PriceStockLostLinksCommand(IReadOnlyList<Guid> VariantIds);
// "Görüldü" / its "Geri Al": Changed rows marked or unmarked, Unchanged already so, NotBroken named variants whose link is
// healthy or gone (nothing to mark).
public sealed record PriceStockLostLinksAcknowledgeView(int Changed, int Unchanged, int NotBroken);
// "Eşleştirmeyi Kaldır" / "Eşleştirmeyi Geri Al": Removed links changed (each with an audit record), NotBroken named variants
// whose link was not in the state the action takes (healthy, gone, already removed), which are left alone. Nothing is sent.
public sealed record PriceStockLostLinksUnlinkView(int Removed, int NotBroken);

public interface IPriceStockMonitorService
{
    Task<PriceStockMonitorView> MonitorAsync(Guid tenantId, CancellationToken cancellationToken);
    // The detail lists behind the monitor's numbers for one connection, read-only, page 1-based. CONNECTION_NOT_FOUND
    // (404) for a connection the monitor does not show (another tenant's, deleted, not a marketplace).
    Task<ServiceResult<PriceStockInvalidOffersView>> InvalidOffersAsync(Guid tenantId, Guid connectionId, string? search, string? reason, int page, int pageSize, CancellationToken cancellationToken);
    // "Sorun Yok": resolves the open offer issues of the named variants on the connection, with the offer values as the
    // mark's fingerprint and one audit record each (who, when). Changes panel records only. Idempotent.
    Task<ServiceResult<PriceStockOfferNoProblemView>> MarkOffersNoProblemAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<PriceStockFailedPushesView>> FailedPushesAsync(Guid tenantId, Guid connectionId, string? kind, int page, int pageSize, CancellationToken cancellationToken);
    Task<ServiceResult<PriceStockLostLinksView>> LostLinksAsync(Guid tenantId, Guid connectionId, string? health, int page, int pageSize, CancellationToken cancellationToken);
    // "Görüldü" (clear: its "Geri Al") on broken links of the connection: the link's LISTING_MISSING issue carries the mark;
    // one audit record each. Panel records only. Idempotent.
    Task<ServiceResult<PriceStockLostLinksAcknowledgeView>> AcknowledgeLostLinksAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds, bool clear, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
    // "Eşleştirmeyi Kaldır": the named broken (NOT_FOUND / REJECTED) links of the connection become UNLINKED (kept, left out
    // of every send, never revived by a read), one audit record each, their issues closed. Never automatic; nothing is sent.
    Task<ServiceResult<PriceStockLostLinksUnlinkView>> UnlinkLostLinksAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
    // "Eşleştirmeyi Geri Al": the named UNLINKED links of the connection take back the state they had (NOT_FOUND or REJECTED),
    // with one audit record each. Never automatic; nothing is sent.
    Task<ServiceResult<PriceStockLostLinksUnlinkView>> RelinkLostLinksAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
    // "Tüm Otomatik Yazmaları Durdur": every connection's PRICE_WRITE and STOCK_WRITE off and every queued price/stock
    // job cancelled, in one save. Switching them on again takes a new baseline (decision B).
    Task<PriceStockEmergencyStopView> StopAllAutomaticWritesAsync(Guid tenantId, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
}

public interface IMarketplaceConnectionService
{
    Task<PageResult<ConnectionView>> ListAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken);
    Task<ServiceResult<ConnectionView>> CreateAsync(Guid tenantId, CreateConnectionCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<ConnectionView>> GetAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    // elevated: the caller is an owner or administrator. Only they may change whether the panel writes to the marketplace or
    // creates invoices; other edits stay open to operations (G5). Nobody moves a connection to another environment or
    // store: that is a new connection (CONNECTION_SCOPE_IMMUTABLE).
    Task<ServiceResult<ConnectionView>> UpdateAsync(Guid tenantId, Guid id, long expectedVersion, UpdateConnectionCommand command, CancellationToken cancellationToken, bool elevated = true);
    Task<ServiceResult<ConnectionView>> RotateCredentialAsync(Guid tenantId, Guid id, long expectedVersion, CredentialCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueInitialDataSyncAsync(Guid tenantId, Guid id, string idempotencyKey, long expectedVersion, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<ConnectionView>> SetActiveAsync(Guid tenantId, Guid id, long expectedVersion, bool active, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<CapabilityView>>> CapabilitiesAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<SyncPolicyView>>> SyncPoliciesAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<ServiceResult<SyncPolicyView>> UpsertSyncPolicyAsync(Guid tenantId, Guid id, string resourceType, long? expectedVersion, UpdateSyncPolicyCommand command, CancellationToken cancellationToken, bool elevated = true, Guid? actorUserId = null);
    Task<ServiceResult<IReadOnlyList<SyncPolicyView>>> UpdateExternalWriteGroupAsync(Guid tenantId, Guid id, UpdateExternalWriteGroupCommand command, CancellationToken cancellationToken, bool elevated = true, Guid? actorUserId = null);
    Task<ServiceResult<CreatedWebhookSubscription>> CreateWebhookAsync(Guid tenantId, Guid id, CreateWebhookSubscriptionCommand command, CancellationToken cancellationToken);
    Task<ServiceResult<WebhookSubscriptionView>> RevokeWebhookAsync(Guid tenantId, Guid id, Guid subscriptionId, CancellationToken cancellationToken);
}

public sealed record OrderListView(
    Guid Id,
    string OrderNumber,
    string DerivedStatus,
    string Currency,
    decimal NetAmount,
    DateTimeOffset OrderedAt,
    int LineCount,
    int PackageCount,
    long Version,
    Guid? ConnectionId = null,
    string PlatformCode = "TRENDYOL",
    string PlatformDisplayName = "Trendyol",
    string CustomerName = "—",
    string OrderType = "BIREYSEL",
    bool IsMicroExport = false,
    DateTimeOffset? ShipmentDueAt = null,
    bool IsDeadlineCritical = false,
    string InvoiceStatus = "FATURA_BEKLIYOR",
    string? CargoProviderName = null,
    string? CargoTrackingNumber = null,
    string? PrimaryImageUrl = null,
    decimal ProductQuantity = 0,
    // No e-mail here: the shipping label reads it from the order detail when it prints.
    // Masked (***1234): the full identity or tax number is only in the order detail.
    string? CustomerTaxOrIdentityNumber = null,
    // The delivery address fields a shipping label needs; the raw address
    // snapshots (phones, identity numbers) are only in the order detail.
    OrderAddressView? ShipmentAddress = null,
    decimal GrossAmount = 0,
    decimal DiscountAmount = 0,
    IReadOnlyList<OrderLineView>? Lines = null,
    IReadOnlyList<ShipmentView>? Packages = null,
    Guid? InvoiceId = null,
    // Whether the order has the marketplace's own invoice link. The link itself is a bearer secret and only GET
    // /orders/{id} carries it, so the list holds no secret and can be compressed (PRF-006).
    bool HasInvoiceDocumentLink = false,
    IReadOnlyList<OrderInfoItem>? PlatformInfo = null,
    // When the order first reached the carrier (its first "shipped" status); null when not seen.
    DateTimeOffset? ShippedAt = null,
    // When a shipping label of the order was first printed from the panel (any computer).
    DateTimeOffset? LabelPrintedAt = null,
    // The small marks beside the order number; null when the order has none.
    OrderRowMarks? Marks = null,
    // Product lines the marketplace listed in the order's live packages that the panel could not read (every
    // marketplace; the packages are kept for shipping without them and no invoice is issued). 0 when all were read.
    int UnreadableLineCount = 0,
    // True when such an order's amount is only the read lines' sum: the marketplace sends no order total (PTT AVM), so
    // the amount may be short until a read fills the line in (UnreadableOrderLines.AmountIssueCode).
    bool AmountMayBeIncomplete = false,
    // Bireysel / kurumsal by the invoice's own rule (OrderBuyerTypeView).
    OrderBuyerTypeView? BuyerType = null,
    // The exchange this order is a resend for (owner, 18 Nov 2026): its claim names Trendyol's exchange package or the owner
    // marked it made. Null when it is no such exchange.
    OrderExchangeResendView? ExchangeResend = null,
    // The re-shipment the owner added by hand for this order (owner, 23 Nov 2026: "Elle Eklendi"); null when none.
    OrderManualResendView? ManualResend = null);
// PackageId and the carrier as Trendyol named them (null: not named). Shipped once the package's tracking link is known
// (ShippedSource MARKETPLACE) or the owner marked it handed to the carrier (MANUAL, owner 23 Nov 2026); a tracking number
// alone is not "shipped". ClaimId and ClaimVersion address that mark (POST /returns/{id}/replacement-shipped, If-Match).
public sealed record OrderExchangeResendView(string? PackageId, string? CargoProviderName, string? CargoTrackingNumber, bool Shipped, string? CargoTrackingLink = null,
    Guid? ClaimId = null, long ClaimVersion = 0, string? ShippedSource = null);
// The buyer kind of an order, decided by the same rule the invoice uses (TrendyolEFaturamCanonicalPayload.ResolveBuyerType,
// report item 12): Individual, Corporate, or CorporateTaxIdMissing (a corporate buyer without a tax number: the invoice
// stops and asks the owner). Reason is a short Turkish explanation of what decided it.
public sealed record OrderBuyerTypeView(string Kind, string Reason)
{
    public const string Individual = "Individual";
    public const string Corporate = "Corporate";
    public const string CorporateTaxIdMissing = "CorporateTaxIdMissing";
}
// Facts the marketplace states about an order, shown as icons in the order row. Each is set only from a field the
// marketplace sent: a missing field leaves the mark out (unknown), it never means "no".
// MicroExport: the one micro-export rule (MicroExportRule) calls it micro export; MicroExportCountryCode: the buyer's country (ISO alpha-2) when known.
// MicroExportUnknownReason: the rule cannot tell micro export from domestic (the "Belirsiz" mark); its Turkish reason.
// DeliveryPoint: Trendyol deliveryAddressType=CollectionPoint, n11 deliveryAddressType (KTN, EASYPOINT, PUP).
// FastDeliveryType: Trendyol fastDeliveryType TodayDelivery, SameDayShipping or FastDelivery.
public sealed record OrderRowMarks(bool MicroExport, string? MicroExportCountryCode, bool DeliveryPoint, string? DeliveryPointType, string? FastDeliveryType, string? MicroExportUnknownReason = null);
public sealed record OrderAddressView(
    string? FullName,
    string? FullAddress,
    string? Address1,
    string? Address2,
    string? Neighborhood,
    string? District,
    string? City,
    string? PostalCode,
    string? CountryCode,
    bool IsDeliveryPoint = false,
    string? DeliveryPointType = null);
// A label/value fact a marketplace adds to the order detail (n11 commission, tracking link, ...).
public sealed record OrderInfoItem(string Label, string Value, string? Url = null);
public sealed record OrderListQuery(
    string? Status = null,
    string? Search = null,
    string? Platform = null,
    string? Listing = null,
    string? Cargo = null,
    string? Invoice = null,
    string? InvoiceType = null,
    string? InvoiceRegion = null,
    DateTimeOffset? DateFrom = null,
    DateTimeOffset? DateTo = null,
    string? Sort = null,
    IReadOnlyList<string>? Platforms = null,
    bool? LabelPrinted = null,
    // When a line of the order was cancelled: the marketplace's time, or when the panel saw it when that time is unknown.
    DateTimeOffset? CancelFrom = null,
    DateTimeOffset? CancelTo = null,
    // Orders with some products cancelled but not cancelled whole.
    bool? PartialCancel = null,
    // Trendyol micro-export orders: the rule of the row's flag icon (RowMarks), micro = true at the top of the package.
    bool? MicroExport = null,
    // In the Yeniden Gönderimler tab: only the orders whose resent package has not been handed to the carrier yet
    // (Created, Picking or ready to ship: New, Processing, ReadyToShip). Any other status is left out, not guessed.
    bool? ResentNotShipped = null,
    // SEC-009: false for READONLY: the search term is not matched against the buyer's name, phone, e-mail or identity number.
    bool SearchPersonalData = true);
// Orders per column filter choice for the same filters as GET /orders, status tab included; a column's
// own choice is left out of its counts. Platforms by platform code, cargos by cargo provider name.
public sealed record OrderFacetsView(IReadOnlyDictionary<string, int> Platforms, IReadOnlyDictionary<string, int> Cargos);
public sealed record OrderSummaryView(
    int All,
    int New,
    int Processing,
    int Shipped,
    int Delivered,
    int Resent,
    int OnHold,
    int Cancelled = 0,
    int Returned = 0,
    int ReturnInTransit = 0,
    int PartiallyCancelled = 0,
    int ManualReview = 0,
    int Pending = 0,
    int Unverified = 0,
    int PaymentPending = 0,
    int Undelivered = 0,
    // Pending orders past their ship-by time within the same filters (the Geciken tab).
    int Late = 0,
    // Micro-export orders within the same filters in the one tab asked for under micro=true (the card asks for PENDING),
    // and their count per country (invoice address, else the storefront); 0 and null for any other request.
    int MicroExport = 0,
    IReadOnlyDictionary<string, int>? MicroExportCountries = null,
    // The products of the New tab's orders under the same filters (each line's ordered quantity less what was cancelled
    // of it), per store id; null when the New tab was not counted (the Yeni Sipariş card's "N Paket | M Adet Ürün").
    IReadOnlyDictionary<string, decimal>? NewUnitsByConnection = null,
    // The same for the İşleme Alınanlar tab's orders (the İşleme Alınan card); null when that tab was not counted.
    IReadOnlyDictionary<string, decimal>? ProcessingUnitsByConnection = null,
    // The Geciken tab's orders per store id (null when that tab was not counted), and the Yeniden Gönderim tab's under
    // resentNotShipped=true (null otherwise).
    IReadOnlyDictionary<string, int>? LateByConnection = null,
    IReadOnlyDictionary<string, int>? ResentByConnection = null,
    // The New and İşleme Alınanlar tabs' orders by the cargo company of their current package (empty: none known yet),
    // with their products; null when that tab was not counted. An order at two companies counts under each.
    IReadOnlyList<OrderCargoCountView>? NewByCargo = null,
    IReadOnlyList<OrderCargoCountView>? ProcessingByCargo = null,
    // The New and İşleme Alınanlar tabs' orders per store id (the cards' "N paket · M adet" rows); null when not counted.
    IReadOnlyDictionary<string, int>? NewByConnection = null,
    IReadOnlyDictionary<string, int>? ProcessingByConnection = null,
    // The Bekleyen tab's orders per store id and their products (each line's ordered quantity less what was cancelled of
    // it); null when that tab was not counted. The menu badge and the overview's Bekleyen Siparişler card both read them
    // from one request, so the badge, the card and the tab always say the same number.
    IReadOnlyDictionary<string, int>? PendingByConnection = null,
    IReadOnlyDictionary<string, decimal>? PendingUnitsByConnection = null,
    // Of ResentByConnection, the exchange resends per store id (Trendyol's exchange package not known to be handed to the
    // carrier), for the Yeniden Gönderim card's hover; null when ResentByConnection is.
    IReadOnlyDictionary<string, int>? ResentExchangeByConnection = null)
{
    /// <summary>
    /// With cards=true (the Siparişler page, PRF-002): the Yeniden Gönderim and Mikro İhracat cards' figures in the same
    /// answer, each counted exactly as its own request counts it (tabs=RESENT&amp;resentNotShipped=true and
    /// tabs=PENDING&amp;micro=true, without the list's filters); null when not asked for.
    /// </summary>
    public OrderSummaryCardsView? Cards { get; init; }
}
// The Siparişler page's unfiltered cards: the resends not handed to the carrier (count, per store, the exchanges among them
// per store) and the pending micro-export orders (count, per country).
public sealed record OrderSummaryCardsView(
    int Resent,
    IReadOnlyDictionary<string, int>? ResentByConnection,
    IReadOnlyDictionary<string, int>? ResentExchangeByConnection,
    int MicroExport,
    IReadOnlyDictionary<string, int>? MicroExportCountries);
public sealed record OrderCargoCountView(string Cargo, int Orders, decimal Units);
public sealed record OrderLineView(
    Guid Id,
    string Sku,
    string? Barcode,
    string Title,
    decimal OrderedQuantity,
    decimal CancelledQuantity,
    decimal ShippedQuantity,
    decimal DeliveredQuantity,
    decimal ReturnedQuantity,
    decimal UnitPrice,
    decimal VatRate,
    string RawStatus,
    Guid? VariantId = null,
    string? ModelCode = null,
    string? OptionSignature = null,
    string? ImageUrl = null,
    decimal AllocatedQuantity = 0,
    // Return lists only: the returned quantity's amounts as the marketplace wrote them (ReturnMarketplaceAmounts).
    ReturnAmountsView? ReturnAmounts = null,
    // The catalog's photo of the line's variant when ImageUrl is the marketplace's own address; shown if that one fails to load.
    string? FallbackImageUrl = null);
public sealed record ShipmentView(
    Guid Id,
    Guid OrderId,
    string OrderNumber,
    string ExternalPackageId,
    string Status,
    string RawStatus,
    string? CargoTrackingNumber,
    DateTimeOffset StatusOccurredAt,
    long Version,
    string? CargoProviderName = null,
    bool IsResend = false,
    // Product lines of the package the marketplace listed but the panel could not read (kept without them; no
    // invoice until a later read fills them in). 0 when every line was read.
    int UnreadableLineCount = 0,
    // The invoice status the seller set by hand ("UPLOADED" / "PENDING"), so the screens can say the label was marked
    // by hand; null when no status was set by hand.
    string? ManualInvoiceStatus = null,
    // The package's cargo barcode as the marketplace gave it (Hepsiburada "barcode"), known before any tracking number;
    // the screens show it while CargoTrackingNumber is empty. Null when the marketplace gave none.
    string? CargoBarcode = null);
public sealed record OrderDetailView(
    Guid Id,
    string OrderNumber,
    string DerivedStatus,
    string Currency,
    decimal GrossAmount,
    decimal DiscountAmount,
    decimal NetAmount,
    DateTimeOffset OrderedAt,
    IReadOnlyList<OrderLineView> Lines,
    IReadOnlyList<ShipmentView> Packages,
    long Version,
    Guid? ConnectionId = null,
    string PlatformCode = "TRENDYOL",
    string PlatformDisplayName = "Trendyol",
    string CustomerName = "—",
    string? CustomerEmail = null,
    string? CustomerTaxOrIdentityNumber = null,
    string OrderType = "BIREYSEL",
    bool IsMicroExport = false,
    string ShipmentAddressJson = "{}",
    string InvoiceAddressJson = "{}",
    DateTimeOffset? ShipmentDueAt = null,
    string InvoiceStatus = "FATURA_BEKLIYOR",
    string? CustomerPhone = null,
    bool? IsEInvoiceAvailable = null,
    string? InvoiceDocumentUrl = null,
    // The delivery address in the list's shape, for the shipping label printed from the detail.
    OrderAddressView? ShipmentAddress = null,
    // As on OrderListView: product lines of the live packages the panel could not read.
    int UnreadableLineCount = 0,
    // As on OrderListView: the amount may be short (no marketplace order total with a line unread).
    bool AmountMayBeIncomplete = false,
    // As on OrderListView: bireysel / kurumsal by the invoice's rule.
    OrderBuyerTypeView? BuyerType = null);
public sealed record ShipmentDetailView(ShipmentView Package, IReadOnlyList<string> AllowedActions, IReadOnlyList<string> SupportedLabelFormats, bool IsStageConnection, IReadOnlyList<ShipmentDocumentView> Documents, string PlatformCode = "TRENDYOL");
public sealed record ShipmentDocumentView(Guid Id, string DocumentKind, string Format, string Source, int DocumentVersion, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt);
public sealed record ShipmentActionCommand(string Action, string PayloadJson);
public sealed record ShopifyOrderStatusResult(Guid Id, string Status, long Version);
public sealed record ReturnLineView(
    Guid Id,
    string ExternalLineId,
    Guid OrderLineId,
    string Sku,
    string? Barcode,
    string Title,
    decimal Quantity,
    decimal DisposedQuantity,
    decimal RemainingQuantity,
    decimal UnitPrice,
    string? ImageUrl,
    bool HasInventoryMapping,
    string? OptionSignature = null,
    string? ModelCode = null,
    string? Status = null,
    // The returned quantity's amounts as the marketplace wrote them; null when it wrote none.
    ReturnAmountsView? ReturnAmounts = null,
    // Trendyol's settlement of the line (RemoteReturnLine); null when the marketplace has not said.
    string? AcceptDetail = null,
    string? MarketplaceNote = null,
    bool? Resolved = null,
    bool? AcceptedBySeller = null,
    // A sent decision whose outcome is still open covers this line; the claim's other lines stay free.
    bool DecisionPending = false,
    // Stock can be decided on this line: the line, or the claim when the line has no status of its own, is approved.
    bool StockDispositionAvailable = false,
    // "Stoğa Ekle" was chosen with an approval whose outcome is not settled yet; the stock is added once it is.
    bool StockPending = false,
    // The catalog's photo when ImageUrl is the marketplace's own address; shown if that one fails to load.
    string? FallbackImageUrl = null);
// A return's amounts as the marketplace wrote them: sale (before discount), discount, invoiced, and the refund itself
// where the marketplace states one (Hepsiburada). A null figure is unknown, never calculated from the order.
public sealed record ReturnAmountsView(decimal? SaleAmount, decimal? DiscountAmount, decimal? InvoicedAmount, decimal? RefundAmount);
public sealed record ReturnAuditEntryView(string? PreviousStatus, string NewStatus, string? ExecutorApp, string? ExecutorUser, DateTimeOffset At);
// A return line's status history read live from the marketplace; Error when that read failed for this line.
public sealed record ReturnLineAuditView(Guid ReturnLineId, string Title, IReadOnlyList<ReturnAuditEntryView> Entries, string? Error);

public interface IReturnAuditReader
{
    Task<ServiceResult<IReadOnlyList<ReturnLineAuditView>>> ReturnAuditsAsync(Guid tenantId, Guid returnId, string correlationId, CancellationToken cancellationToken);
}
public sealed record ReturnListView(
    Guid Id,
    string ExternalClaimId,
    string OrderNumber,
    string Status,
    string RawStatus,
    string? ReasonText,
    DateTimeOffset? ActionDueAt,
    long Version,
    string CustomerName = "—",
    DateTimeOffset? OrderedAt = null,
    decimal OrderAmount = 0,
    string Currency = "TRY",
    string? CargoProviderName = null,
    string? CargoTrackingNumber = null,
    string? PrimaryImageUrl = null,
    int ProductCount = 0,
    string? PrimaryBarcode = null,
    IReadOnlyList<OrderLineView>? Lines = null,
    string? PackageNumber = null,
    string InvoiceStatus = "FATURA_BEKLIYOR",
    decimal GrossAmount = 0,
    decimal DiscountAmount = 0,
    bool IsMicroExport = false,
    Guid? ConnectionId = null,
    string PlatformCode = "TRENDYOL",
    string PlatformDisplayName = "Trendyol",
    string? OrderCargoProviderName = null,
    string? OrderCargoTrackingNumber = null,
    string? ReasonCode = null,
    DateTimeOffset? ApprovedAt = null,
    string? CargoTrackingLink = null,
    IReadOnlyDictionary<Guid, string>? LineStatuses = null,
    bool ActionDueAtEstimated = false,
    // The return's amounts as the marketplace wrote them for its lines, in Currency; a figure a line lacks stays null.
    ReturnAmountsView? ReturnAmounts = null,
    // Set when a claim is shown as more than one card (its accepted lines apart from the waiting ones).
    string? RowKey = null,
    // What the customer asked for (REFUND or CHANGE, ReturnCustomerRequestPolicy); null when unknown. Hepsiburada only.
    string? CustomerRequest = null,
    // PARTIALLY_APPROVED when the order's claims together were decided both ways (OrderReturnPartialApprovalPolicy).
    string? OrderReturnStatus = null,
    // When the customer asked for the return (ReturnClaim.RequestedAt); null while the marketplace has not dated it.
    DateTimeOffset? RequestedAt = null,
    // A Trendyol exchange the marketplace made (ReturnCustomerRequestPolicy.IsTrendyolExchangeMade): "Değişim Onaylandı", though Trendyol says Rejected.
    bool ExchangeApproved = false,
    // The owner may set the "Değişim Onaylandı" mark (ReturnCustomerRequestPolicy.ManualExchangeMarkAllowed) or remove his own.
    bool ExchangeMarkAvailable = false,
    bool ExchangeMarkedByOwner = false);
public sealed record ReturnListQuery(
    string? Status = null,
    string? Customer = null,
    string? OrderNumber = null,
    string? ClaimCode = null,
    string? Barcode = null,
    string? Reason = null,
    DateTimeOffset? DateFrom = null,
    DateTimeOffset? DateTo = null,
    string? Search = null,
    // The Returns page's own filters, applied to the cards the way the page applied them before:
    // platform codes, the trimmed cargo provider name, the reason key (code, else text) and the
    // invoice label. Sort orders the list: REQUESTED_DESC (default)/ASC, ORDERED_DESC/ASC, APPROVED_DESC/ASC. DateFrom and
    // DateTo bound the claim's request date (ReturnClaim.RequestedAt); an undated claim is left out while either is set.
    IReadOnlyList<string>? Platforms = null,
    string? Cargo = null,
    string? ReasonKey = null,
    string? InvoiceStatus = null,
    string? Sort = null,
    // SEC-009: false for READONLY: neither the search nor the Customer filter matches the buyer's name or snapshot.
    bool SearchPersonalData = true);
// Tab counts (every filter but the tab applied) and the filter choices of the current tab (search
// and dates applied, the platform/cargo/reason/invoice filters not), as the Returns page showed them.
public sealed record ReturnSummaryView(
    IReadOnlyDictionary<string, int> TabCounts,
    IReadOnlyList<ReturnPlatformOption> Platforms,
    IReadOnlyList<string> CargoProviders,
    IReadOnlyList<ReturnReasonOption> Reasons,
    IReadOnlyList<string> InvoiceStatuses,
    // Cards of the current tab before the platform/cargo/reason/invoice filters.
    int UnfilteredCount,
    // Cards of the current tab per filter choice under the other filters (a filter's own choice left
    // out): platform code, cargo provider name, reason key and invoice label.
    IReadOnlyDictionary<string, int>? PlatformCounts = null,
    IReadOnlyDictionary<string, int>? CargoCounts = null,
    IReadOnlyDictionary<string, int>? ReasonCounts = null,
    IReadOnlyDictionary<string, int>? InvoiceStatusCounts = null,
    ReturnMetricCounts? Metrics = null,
    // The Aksiyon Bekleyen tab's count per platform code (platforms with none are left out): the same cards the tab
    // count counts, so the platforms add up to TabCounts["ACTION_REQUIRED"].
    IReadOnlyDictionary<string, int>? ActionRequiredPlatforms = null);
// The metric cards. RejectedAwaitingCargo: rejected returns whose package back to the customer exists but has not been
// handed to cargo (Trendyol rejectedPackageInfo without a tracking link); RejectedCargoUnknown: rejected returns whose
// package state is not known (other marketplaces, or not read yet). TodayApproved/TodayRejected: returns approved or
// rejected since 00:00 Istanbul, dated by the marketplace (ReturnClaim.DecidedAt) or by a panel decision confirmed
// today (an exchange the owner marked made: the day of his mark); a return without either date is left out.
public sealed record ReturnMetricCounts(int RejectedAwaitingCargo, int RejectedCargoUnknown, int TodayApproved, int TodayRejected);
public sealed record ReturnPlatformOption(string PlatformCode, string DisplayName);
// Value is the filter key (reason code, else text); the page labels it from code and text.
public sealed record ReturnReasonOption(string Value, string? ReasonCode, string? ReasonText);
public sealed record ReturnDetailView(
    Guid Id,
    string ExternalClaimId,
    string OrderNumber,
    string Status,
    string RawStatus,
    string? ReasonCode,
    string? ReasonText,
    DateTimeOffset? ActionDueAt,
    IReadOnlyList<string> AllowedActions,
    long Version,
    string CustomerName = "—",
    DateTimeOffset? OrderedAt = null,
    decimal OrderAmount = 0,
    string Currency = "TRY",
    string? CargoProviderName = null,
    string? CargoTrackingNumber = null,
    IReadOnlyList<ReturnLineView>? Lines = null,
    bool StockDispositionAvailable = false,
    DateTimeOffset? ApprovedAt = null,
    bool ExternalWritesEnabled = false,
    bool DecisionPending = false,
    string? PlatformCode = null,
    string? CargoTrackingLink = null,
    bool ActionDueAtEstimated = false,
    // The return's amounts as the marketplace wrote them for its lines, in Currency; a figure a line lacks stays null.
    ReturnAmountsView? ReturnAmounts = null,
    // What the customer asked for (REFUND or CHANGE, ReturnCustomerRequestPolicy); null when unknown. Hepsiburada only.
    string? CustomerRequest = null,
    // The marketplace decides the whole claim at once (ReturnDecisionScope): the screens lock the line choice.
    bool WholeClaimDecision = false,
    // A denial must name the shipment of the product back to the buyer (n11 ClaimReturnDeny, N11ReturnDenyRule).
    bool RejectNeedsReturnShipment = false,
    // SIPARIS-STOK-5: the decision answer only: the marketplace took the approval, but its stock choice could not be
    // written now (the rows kept changing); the decision stays SUBMITTED and the next read of the claim adds the stock.
    bool StockPendingNextSync = false,
    // A Trendyol exchange the marketplace made (ReturnCustomerRequestPolicy.IsTrendyolExchangeMade): "Değişim Onaylandı".
    bool ExchangeApproved = false,
    // The owner may set the "Değişim Onaylandı" mark (ReturnCustomerRequestPolicy.ManualExchangeMarkAllowed) or remove his own.
    bool ExchangeMarkAvailable = false,
    bool ExchangeMarkedByOwner = false);
public sealed record ReturnDecisionCommand(string Action, string? ReasonCode, string? Explanation, IReadOnlyList<Guid>? EvidenceAssetIds, IReadOnlyList<Guid>? ReturnLineIds = null, string? FinalizedWith = null, bool AddToStock = false, IReadOnlyList<Guid>? StockLineIds = null, IReadOnlyList<ReturnStockLineCommand>? StockLines = null, ReturnShipmentCommand? ReturnShipment = null);
public sealed record ReturnStockLineCommand(Guid ReturnLineId, decimal Quantity);
public sealed record ReturnDispositionCommand(Guid ReturnLineId, string Disposition, decimal Quantity, string Reason);
// Marked: true sets the owner's "Değişim Onaylandı" mark, false removes it (POST /returns/{id}/exchange-approved).
// Also the owner's "Kargoya Verildi" mark of an exchange package (POST /returns/{id}/replacement-shipped).
public sealed record ReturnExchangeMarkCommand(bool Marked);

public interface IMarketplaceSalesService
{
    Task<PageResult<OrderListView>> OrdersAsync(Guid tenantId, int limit, int page, string? after, OrderListQuery query, CancellationToken cancellationToken);
    // Ok(false): no such order. Fails with LabelInvoiceGatePolicy.Code (409) while the invoice must come first.
    Task<ServiceResult<bool>> MarkLabelPrintedAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken);
    // A bulk print's record: one gate read for all the orders; the held ones are refused, the rest marked.
    Task<ServiceResult<LabelsPrintedResult>> MarkLabelsPrintedAsync(Guid tenantId, LabelsPrintedCommand command, CancellationToken cancellationToken);
    // tabs: only these counters are computed (the others answer 0); null computes every tab. allowCached lets a
    // polling caller share a recent identical answer instead of running the count again.
    Task<OrderSummaryView> OrderSummaryAsync(Guid tenantId, OrderListQuery query, CancellationToken cancellationToken, IReadOnlyCollection<string>? tabs = null, bool allowCached = false);
    // The list's summary (allowCached) with the Siparişler page's cards (OrderSummaryView.Cards): each card is the summary
    // of its own query (resentCard: RESENT tab under ResentNotShipped; microCard: PENDING tab under MicroExport), so its
    // figures are those its own request gives; the change stamp is read once for the three.
    Task<OrderSummaryView> OrderSummaryWithCardsAsync(Guid tenantId, OrderListQuery query, IReadOnlyCollection<string>? tabs, OrderListQuery resentCard, OrderListQuery microCard, CancellationToken cancellationToken);
    Task<OrderFacetsView> OrderFacetsAsync(Guid tenantId, OrderListQuery query, CancellationToken cancellationToken);
    Task<ServiceResult<string>> ProductImageAsync(Guid tenantId, string? barcode, string correlationId, CancellationToken cancellationToken, Guid? connectionId = null, string? productName = null);
    Task<ServiceResult<OrderDetailView>> OrderAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<PageResult<ShipmentView>> ShipmentsAsync(Guid tenantId, int limit, string? after, string? status, CancellationToken cancellationToken);
    Task<ServiceResult<ShipmentDetailView>> ShipmentAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<ServiceResult<ShopifyOrderStatusResult>> SetShopifyOrderStatusAsync(Guid tenantId, Guid userId, Guid orderId, long expectedVersion, string? status, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<RemoteCargoCompany>>> ChangeableCargoCompaniesAsync(Guid tenantId, Guid packageId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<CreateOrderPackageResult>> CreateOrderPackageInstantAsync(Guid tenantId, Guid orderId, long expectedVersion, OrderPackageCreateRequest command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueOrderSyncAsync(Guid tenantId, Guid connectionId, string? externalOrderId, bool full, string correlationId, CancellationToken cancellationToken, string? packageNumber = null);
    Task<ServiceResult<Guid>> EnqueueReferenceSyncAsync(Guid tenantId, Guid connectionId, string resourceType, string? parentExternalId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<CatalogStructureRunView>> EnqueueCatalogStructureAsync(Guid tenantId, Guid connectionId, string mode, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<CatalogStructureRunView>> CatalogStructureRunAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken);
    Task<IReadOnlyList<CatalogStructureRunView>> CatalogStructureRunsAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueProductSyncAsync(Guid tenantId, Guid connectionId, bool full, bool newOnly, bool existingOnly, bool mappingOnly, bool optionsOnly, bool includeArchived, bool includeDrafts, bool includePendingApproval, bool updateExistingProducts, bool updatePrices, bool updateStock, string? productLookup, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueShipmentActionAsync(Guid tenantId, Guid packageId, long expectedVersion, ShipmentActionCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<ShipmentView>> ProcessShipmentInstantAsync(Guid tenantId, Guid packageId, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<ShipmentView>> ChangeCargoProviderInstantAsync(Guid tenantId, Guid packageId, long expectedVersion, ShipmentActionCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueCommonLabelAsync(Guid tenantId, Guid packageId, long expectedVersion, int boxQuantity, decimal volumetricHeight, string idempotencyKey, string correlationId, CancellationToken cancellationToken, string format = "ZPL");
    Task<ServiceResult<Guid>> EnqueueLabelCapabilityProbeAsync(Guid tenantId, Guid actorUserId, Guid packageId, long expectedVersion, string capabilityCode, int boxQuantity, decimal volumetricHeight, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueStageTestOrderAsync(Guid tenantId, Guid actorUserId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<PageResult<ReturnListView>> ReturnsAsync(Guid tenantId, int limit, string? after, ReturnListQuery query, bool latest, CancellationToken cancellationToken, int page = 1);
    Task<ReturnSummaryView> ReturnSummaryAsync(Guid tenantId, ReturnListQuery query, CancellationToken cancellationToken);
    Task<ServiceResult<ReturnDetailView>> ReturnAsync(Guid tenantId, Guid id, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<ReturnIssueReason>>> ReturnIssueReasonsAsync(Guid tenantId, Guid id, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<ReturnShipmentCompany>>> ReturnShipmentCompaniesAsync(Guid tenantId, Guid id, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueReturnSyncAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueQuestionSyncAsync(Guid tenantId, Guid connectionId, string? kind, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<ReturnDetailView>> MarkReturnReceivedAsync(Guid tenantId, Guid userId, Guid claimId, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    // Owner, 18 Nov 2026: marks (or unmarks) a Trendyol exchange request Trendyol answered Rejected as an exchange made; panel only.
    Task<ServiceResult<ReturnDetailView>> MarkExchangeApprovedAsync(Guid tenantId, Guid userId, Guid claimId, long expectedVersion, bool marked, string correlationId, CancellationToken cancellationToken);
    // Owner, 23 Nov 2026: marks (or unmarks) an exchange resend's package as handed to the carrier; panel only.
    Task<ServiceResult<ReturnDetailView>> MarkReplacementShippedAsync(Guid tenantId, Guid userId, Guid claimId, long expectedVersion, bool marked, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<ReturnDetailView>> ProcessReturnActionInstantAsync(Guid tenantId, Guid userId, Guid claimId, long expectedVersion, ReturnDecisionCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<ReturnDetailView>> ApplyDispositionAsync(Guid tenantId, Guid userId, Guid claimId, ReturnDispositionCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
}

public interface IMarketplaceWebhookService
{
    Task<ServiceResult<bool>> ReceiveAsync(Guid connectionPublicId, string routeToken, ReadOnlyMemory<byte> rawBody, IReadOnlyDictionary<string, string> headers, string correlationId, CancellationToken cancellationToken);
    // A delivery the route gate turned away: kept on the connection when the address is known (a closed definition's, or
    // an old or wrong route token of a known connection). Returns what it was (CallsRejectedCode or the token mismatch
    // code), or null for an address that names nothing, which leaves no trace.
    Task<string?> NoteRouteRefusedAsync(Guid connectionPublicId, string routeToken, CancellationToken cancellationToken);
}

public interface IMarketplaceJobProcessor
{
    Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken, Guid? jobId = null);
}

public sealed record ReconciliationDifferenceView(string EntityType, string EntityKey, string FieldName, string? LocalValueHash, string? RemoteValueHash, string Resolution);
