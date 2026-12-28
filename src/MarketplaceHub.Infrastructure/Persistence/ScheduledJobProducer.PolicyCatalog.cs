using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The scheduler's policy catalogue: which sync policies each marketplace has, their application defaults and the historical
// defaults an upgrade may replace, their priority and stable jitter, and the retired stock and reconcile rows. Also the
// policies' upkeep MaintainPoliciesAsync runs (default rows, the automation and write switches) and the due-time rules
// (moved from ScheduledJobProducer.cs on 21 Dec 2026, unchanged).
public sealed partial class ScheduledJobProducer
{
    internal static IReadOnlyList<PolicyDefaults> DefaultPolicies(IConfiguration configuration) =>
    [
        new("ORDERS", configuration.GetValue("MarketplaceSync:Orders:IntervalSeconds", 180), configuration.GetValue("MarketplaceSync:Orders:SafetyWindowSeconds", 600), configuration.GetValue("MarketplaceSync:Orders:JitterSeconds", 5)),
        new("ORDER_RECOVERY", configuration.GetValue("MarketplaceSync:OrderRecovery:IntervalSeconds", 900),
            configuration.GetValue("MarketplaceSync:OrderRecovery:SafetyWindowSeconds", 600),
            configuration.GetValue("MarketplaceSync:OrderRecovery:JitterSeconds", 30)),
        new("ORDER_LIFECYCLE", configuration.GetValue("MarketplaceSync:OrderLifecycle:IntervalSeconds", 180), 0, configuration.GetValue("MarketplaceSync:OrderLifecycle:JitterSeconds", 10)),
        new("ORDER_CARGO_INFO", configuration.GetValue("MarketplaceSync:TrendyolCargoInfo:IntervalSeconds", 300), 0, configuration.GetValue("MarketplaceSync:TrendyolCargoInfo:JitterSeconds", 15)),
        new("ORDER_RECONCILE_SHORT", configuration.GetValue("MarketplaceSync:OrderReconciliation:ShortIntervalSeconds", 900), 0, configuration.GetValue("MarketplaceSync:OrderReconciliation:ShortJitterSeconds", 30)),
        // The medium order and return reconciliation rows are retired (3 Dec 2026): no default (IsRetiredMediumReconcilePolicy).
        new("ORDER_RECONCILE_DAILY", configuration.GetValue("MarketplaceSync:OrderReconciliation:DailyIntervalSeconds", 86_400), 0, configuration.GetValue("MarketplaceSync:OrderReconciliation:DailyJitterSeconds", 900)),
        new("ORDER_INVOICE_RECONCILIATION", configuration.GetValue("MarketplaceSync:OrderInvoiceReconciliation:IntervalSeconds", 900), 0, configuration.GetValue("MarketplaceSync:OrderInvoiceReconciliation:JitterSeconds", 30)),
        new("RETURNS", configuration.GetValue("MarketplaceSync:Returns:IntervalSeconds", 180), configuration.GetValue("MarketplaceSync:Returns:SafetyWindowSeconds", 900), configuration.GetValue("MarketplaceSync:Returns:JitterSeconds", 10)),
        new("RETURN_LIFECYCLE", configuration.GetValue("MarketplaceSync:ReturnLifecycle:IntervalSeconds", 180), 0, configuration.GetValue("MarketplaceSync:ReturnLifecycle:JitterSeconds", 10)),
        new("RETURN_RECONCILE_SHORT", configuration.GetValue("MarketplaceSync:ReturnReconciliation:ShortIntervalSeconds", 900), 0, configuration.GetValue("MarketplaceSync:ReturnReconciliation:ShortJitterSeconds", 30)),
        new("RETURN_RECONCILE_DAILY", configuration.GetValue("MarketplaceSync:ReturnReconciliation:DailyIntervalSeconds", 86_400), 0, configuration.GetValue("MarketplaceSync:ReturnReconciliation:DailyJitterSeconds", 900)),
        new("REFERENCE_DATA", configuration.GetValue("MarketplaceSync:ReferenceData:IntervalSeconds", 86_400), 0, configuration.GetValue("MarketplaceSync:ReferenceData:JitterSeconds", 60)),
        new("QUESTIONS", configuration.GetValue("MarketplaceSync:Questions:IntervalSeconds", 120), 0, 0),
        // Trendyol's accounting records and Pazarama's order money movements (production stores only, see EnqueueDueAsync).
        // Every six hours since 4 Nov 2026: the payout view shows what is due, a day old was too stale.
        new("FINANCE", configuration.GetValue("MarketplaceSync:TrendyolFinance:IntervalSeconds", 21_600), 0, configuration.GetValue("MarketplaceSync:TrendyolFinance:JitterSeconds", 900)),
        // "Bekleyen Stok ve Fiyat Gönderimi" (plan of 2 Dec 2026, §9): one stock retry row. The retired medium and daily rows get no
        // default any more; rows already saved stay as they are (configuration is not data) and are not scheduled.
        new(StockRetryPolicy, configuration.GetValue("MarketplaceSync:StockReconciliation:ShortIntervalSeconds", 900), 0, configuration.GetValue("MarketplaceSync:StockReconciliation:ShortJitterSeconds", 30)),
        // The nightly link verification of every connection (03:00-06:00 Istanbul, ListingVerificationPolicy).
        new(ListingVerificationPolicy.ResourceType, ListingVerificationPolicy.DefaultIntervalSeconds, 0, configuration.GetValue("MarketplaceSync:ListingVerify:JitterSeconds", ListingVerificationPolicy.DefaultJitterSeconds)),
        new(MarketplaceExternalWritePolicies.Price, 0, 0, 0),
        new(MarketplaceExternalWritePolicies.Stock, 0, 0, 0),
        new(MarketplaceExternalWritePolicies.Shipment, 0, 0, 0),
        new(MarketplaceExternalWritePolicies.Return, 0, 0, 0),
        new(MarketplaceExternalWritePolicies.Manual, 0, 0, 0)
    ];

    // The application default of one policy of a platform (after the platform's cadence), or null when the
    // resource has no default. A user resetting a policy to its default gets these values.
    public static (int IntervalSeconds, int OverlapSeconds, int JitterSeconds)? DefaultPolicyValues(IConfiguration configuration, string platformCode, string resourceType)
    {
        var defaults = DefaultPolicies(configuration).FirstOrDefault(policy => policy.ResourceType == resourceType);
        if (defaults is null) return null;
        var cadence = ScheduledOrderPollingCadencePolicy.ForPlatform(platformCode, resourceType, defaults.IntervalSeconds, defaults.JitterSeconds);
        return (cadence.IntervalSeconds, defaults.OverlapSeconds, cadence.JitterSeconds);
    }

    // A save marks a policy as the user's own only when it changes the cadence: saving the values it already
    // had (for example only switching it on or off) keeps it following the application defaults.
    public static bool MarksUserDefined(bool alreadyUserDefined, (int IntervalSeconds, int OverlapSeconds, int JitterSeconds)? current, (int IntervalSeconds, int OverlapSeconds, int JitterSeconds) saved) =>
        alreadyUserDefined || current is null || current.Value != saved;

    internal static bool ShouldUpgradeToDefault(ConnectionSyncPolicy current, string platformCode) =>
        !current.UserDefined && IsKnownDefault(current, platformCode);

    internal static bool IsKnownDefault(ConnectionSyncPolicy current, string platformCode)
    {
        // The first generic read default; write flows never had it (theirs is "immediately", 0/0/0).
        if (current.IntervalSeconds == 300 && (current.OverlapSeconds == 60 || current.OverlapSeconds == 120) && current.JitterSeconds == 15)
            return !MarketplaceExternalWritePolicies.IsPolicy(current.ResourceType);
        return current.ResourceType switch
        {
            "ORDERS" => current.IntervalSeconds == 30 && current.OverlapSeconds == 600 && current.JitterSeconds == 2
                || current.IntervalSeconds == 60 && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 5)
                // Two minutes since 30 Oct 2026 (ScheduledOrderPollingCadencePolicy.UnnotifiedOrderIntervalSeconds); Shopify's jitter is 30.
                || current.IntervalSeconds == 120 && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 5 || current.JitterSeconds == 30)
                || current.IntervalSeconds == 180 && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 5 || current.JitterSeconds == 30)
                || current.IntervalSeconds == 480 && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 30)
                || current.IntervalSeconds == 540 && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 30)
                || current.IntervalSeconds == 900 && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 30),
            "ORDER_RECOVERY" => (current.IntervalSeconds == 900 || current.IntervalSeconds == 2700 || current.IntervalSeconds == 3600) && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 30),
            "QUESTIONS" => (current.IntervalSeconds == 60 || current.IntervalSeconds == 120) && current.OverlapSeconds == 0 && current.JitterSeconds == 0,
            "RETURNS" => current.IntervalSeconds == 60 && current.OverlapSeconds == 900 && current.JitterSeconds == 5
                || (current.IntervalSeconds == 180 || current.IntervalSeconds == 600) && current.OverlapSeconds == 900 && (current.JitterSeconds == 0 || current.JitterSeconds == 10),
            "ORDER_LIFECYCLE" => (current.IntervalSeconds == 120 || current.IntervalSeconds == 180) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 10)
                || (current.IntervalSeconds == 480 || current.IntervalSeconds == 540 || current.IntervalSeconds == 1800) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 10),
            "ORDER_CARGO_INFO" => (current.IntervalSeconds == 300 || current.IntervalSeconds == 1800) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 15),
            "RETURN_LIFECYCLE" => (current.IntervalSeconds == 180 || current.IntervalSeconds == 1800) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 10),
            "ORDER_RECONCILE_SHORT" => (current.IntervalSeconds == 900 || current.IntervalSeconds == 2700 || current.IntervalSeconds == 3600) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 30),
            "RETURN_RECONCILE_SHORT" => (current.IntervalSeconds == 900 || current.IntervalSeconds == 3600) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 30),
            "STOCK_RECONCILE_SHORT" => current.IntervalSeconds == 900 && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 30),
            "ORDER_RECONCILE_MEDIUM" => (current.IntervalSeconds == 3600 || current.IntervalSeconds == 10_800 || current.IntervalSeconds == 21_600) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 120),
            "RETURN_RECONCILE_MEDIUM" => (current.IntervalSeconds == 3600 || current.IntervalSeconds == 21_600) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 120),
            "STOCK_RECONCILE_MEDIUM" => current.IntervalSeconds == 3600 && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 120),
            "ORDER_RECONCILE_DAILY" => (current.IntervalSeconds == 86_400 || current.IntervalSeconds == 259_200) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 900),
            "RETURN_RECONCILE_DAILY" or "STOCK_RECONCILE_DAILY" => current.IntervalSeconds == 86_400 && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 900),
            "ORDER_INVOICE_RECONCILIATION" => current.OverlapSeconds == 0 && (platformCode == PlatformCodes.Hepsiburada
                ? current.IntervalSeconds == 900 && (current.JitterSeconds == 0 || current.JitterSeconds == 30)
                    || current.IntervalSeconds == 300 && (current.JitterSeconds == 0 || current.JitterSeconds == 10)
                : (current.IntervalSeconds == 900 || platformCode == PlatformCodes.Shopify && current.IntervalSeconds == ScheduledOrderPollingCadencePolicy.ShopifyInvoiceReconciliationIntervalSeconds)
                    && (current.JitterSeconds == 0 || current.JitterSeconds == 30)),
            "REFERENCE_DATA" => current.IntervalSeconds == 86_400 && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 60),
            "FINANCE" => (current.IntervalSeconds == 86_400 || current.IntervalSeconds == 21_600) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 900),
            ListingVerificationPolicy.ResourceType => current.IntervalSeconds == ListingVerificationPolicy.DefaultIntervalSeconds && current.OverlapSeconds == 0 && current.JitterSeconds == ListingVerificationPolicy.DefaultJitterSeconds,
            _ => false
        };
    }

    private static int StableJitterSeconds(Guid connectionId, string resourceType, int maximum)
    {
        if (maximum <= 0) return 0;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{connectionId:N}:{resourceType}"));
        return (int)(BitConverter.ToUInt32(digest, 0) % (uint)(maximum + 1));
    }

    private static int ScheduledPolicyPriority(string resourceType) => resourceType switch
    {
        "ORDERS" => 0,
        "ORDER_RECOVERY" => 10,
        "ORDER_LIFECYCLE" => 20,
        "ORDER_CARGO_INFO" => 34,
        "ORDER_RECONCILE_SHORT" => 30,
        "ORDER_RECONCILE_MEDIUM" => 31,
        "ORDER_RECONCILE_DAILY" => 32,
        "ORDER_INVOICE_RECONCILIATION" => 33,
        "RETURNS" => 40,
        "RETURN_LIFECYCLE" => 50,
        "RETURN_RECONCILE_SHORT" => 60,
        "RETURN_RECONCILE_MEDIUM" => 61,
        "RETURN_RECONCILE_DAILY" => 62,
        "REFERENCE_DATA" => 65,
        "STOCK_RECONCILE_SHORT" => 70,
        "STOCK_RECONCILE_MEDIUM" => 71,
        "STOCK_RECONCILE_DAILY" => 72,
        "FINANCE" => 80,
        ListingVerificationPolicy.ResourceType => 90,
        _ => 100
    };

    private static bool IsOrderBackgroundJob(string jobType) =>
        jobType is MarketplaceJobTypes.OrderRecoverySync
            or MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation
            or MarketplaceJobTypes.ShopifyOrderRecoverySync
            or MarketplaceJobTypes.HepsiburadaOrderRecoverySync or MarketplaceJobTypes.N11OrderRecoverySync or MarketplaceJobTypes.PazaramaOrderRecoverySync or MarketplaceJobTypes.PttAvmOrderRecoverySync
            or MarketplaceJobTypes.OrderReconciliation
            or MarketplaceJobTypes.ShopifyOrderReconciliation
            or MarketplaceJobTypes.OrderInvoiceReconciliation
            or MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation
            or MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation;

    // RETURNS reads the store's returns (read_returns) at the common return cadence (ReturnCadencePolicy); approving
    // or declining stays behind RETURN_WRITE. It was missing until 6 Nov 2026, so no Shopify return was ever read.
    internal static bool IsShopifyReadPolicy(string resourceType) => resourceType is
        "ORDERS"
        or "ORDER_RECOVERY"
        or "ORDER_LIFECYCLE"
        or "ORDER_RECONCILE_SHORT"
        or "ORDER_RECONCILE_MEDIUM"
        or "ORDER_RECONCILE_DAILY"
        or "ORDER_INVOICE_RECONCILIATION"
        or "RETURNS"
        or ListingVerificationPolicy.ResourceType;

    internal static bool SupportsScheduledPolicy(string platformCode, string resourceType) => platformCode switch
    {
        PlatformCodes.Shopify => SupportsShopifyPolicy(resourceType),
        PlatformCodes.Hepsiburada => SupportsHepsiburadaScheduledPolicy(resourceType),
        PlatformCodes.N11 => SupportsN11ScheduledPolicy(resourceType),
        PlatformCodes.Pazarama => SupportsPazaramaScheduledPolicy(resourceType),
        PlatformCodes.PttAvm => SupportsPttAvmScheduledPolicy(resourceType),
        _ => true
    };

    internal static bool SupportsShopifyPolicy(string resourceType) =>
        IsShopifyReadPolicy(resourceType) || IsStockReconcilePolicy(resourceType) || MarketplaceExternalWritePolicies.IsPolicy(resourceType);

    // FINANCE reads the accounting records (muhasebe, mpfinance-external) of production stores, read only.
    internal static bool SupportsHepsiburadaScheduledPolicy(string resourceType) => resourceType is "ORDERS" or "ORDER_RECOVERY" or "ORDER_LIFECYCLE"
        or "ORDER_INVOICE_RECONCILIATION" or "RETURNS" or "RETURN_LIFECYCLE" or "REFERENCE_DATA" or "QUESTIONS" or "FINANCE"
        or ListingVerificationPolicy.ResourceType
        || IsStockReconcilePolicy(resourceType)
        || MarketplaceExternalWritePolicies.IsPolicy(resourceType);

    // n11 flows join as their integration phases go live. Stock reconciliation carries
    // sales from other channels and panel edits to n11; it only writes while the
    // connection's external writes and its STOCK_WRITE policy are enabled.
    // FINANCE reads the settlements (hakediş) through the SOAP SettlementService, read only (production stores).
    // RETURNS reads claims through the SOAP ReturnService; RETURN_WRITE sends approvals only.
    internal static bool SupportsN11ScheduledPolicy(string resourceType) => resourceType is "ORDERS" or "ORDER_RECOVERY" or "REFERENCE_DATA"
            or "ORDER_RECONCILE_SHORT" or "ORDER_RECONCILE_MEDIUM" or "ORDER_RECONCILE_DAILY" or "RETURNS" or "QUESTIONS" or "FINANCE"
            or "STOCK_RECONCILE_SHORT" or "STOCK_RECONCILE_MEDIUM" or "STOCK_RECONCILE_DAILY" or ListingVerificationPolicy.ResourceType
        || resourceType is MarketplaceExternalWritePolicies.Price or MarketplaceExternalWritePolicies.Stock or MarketplaceExternalWritePolicies.Shipment or MarketplaceExternalWritePolicies.Return;

    // Pazarama runs the order reads: new orders (ORDERS), the history scan (ORDER_RECOVERY) and the
    // open-order status scan (ORDER_LIFECYCLE), because the order list has no change filter, plus the
    // category/attribute/brand references and the daily money movements of the recent orders (FINANCE, production
    // stores only). The write flows are listed so the policies exist (and stay off) for the later phases.
    internal static bool SupportsPazaramaScheduledPolicy(string resourceType) => resourceType is "ORDERS" or "ORDER_RECOVERY" or "ORDER_LIFECYCLE" or "REFERENCE_DATA" or "RETURNS" or "QUESTIONS" or "FINANCE" or ListingVerificationPolicy.ResourceType
        || IsStockReconcilePolicy(resourceType)
        || MarketplaceExternalWritePolicies.IsPolicy(resourceType);

    // PTT AVM runs the order reads: new orders (ORDERS), the history scan (ORDER_RECOVERY) and the open-order
    // status scan (ORDER_LIFECYCLE), because the order list has no change filter, plus the daily category tree
    // (REFERENCE_DATA) and the returned order lines (RETURNS, read only). The write flows are listed so the
    // policies exist (and stay off) for the later phases.
    internal static bool SupportsPttAvmScheduledPolicy(string resourceType) => resourceType is "ORDERS" or "ORDER_RECOVERY" or "ORDER_LIFECYCLE" or "REFERENCE_DATA" or "RETURNS" or ListingVerificationPolicy.ResourceType
        || IsStockReconcilePolicy(resourceType)
        || MarketplaceExternalWritePolicies.IsPermissionPolicy(resourceType);

    // The reference lists the REFERENCE_DATA policy keeps fresh. Trendyol and Pazarama products name a brand from
    // the marketplace's own list (808k and 104k brands); the other marketplaces take the brand by its name.
    internal static string[] ScheduledReferenceResources(string platformCode) =>
        ConnectionReferencePlan.SupportsBrands(platformCode) ? ["CATEGORIES", "BRANDS"] : ["CATEGORIES"];

    // The lists to read again: those never fetched and those fetched too long ago. The category tree keeps its rule
    // (fresh for the interval and jitter). A brand list counts as fresh for its own interval (a week at least,
    // ReferenceReadSchedulePolicy.BrandListInterval) less the daily window, so a read that ends a little later every time
    // cannot slide out of the window and skip a turn.
    internal static IReadOnlyList<string> StaleReferenceResources(IReadOnlyList<string> resources, IReadOnlyDictionary<string, DateTimeOffset> fetchedAt, int intervalSeconds, int jitterSeconds, DateTimeOffset now)
    {
        var interval = TimeSpan.FromSeconds(intervalSeconds);
        var brandInterval = TimeSpan.FromSeconds(ReferenceReadSchedulePolicy.ListIntervalSeconds("BRANDS", intervalSeconds));
        var brandFreshFor = DailyScheduleWindowPolicy.Applies(intervalSeconds) ? brandInterval - (DailyScheduleWindowPolicy.WindowEnd - DailyScheduleWindowPolicy.WindowStart) : brandInterval;
        return resources.Where(resource => !fetchedAt.TryGetValue(resource, out var at)
            || at <= now - (resource == "CATEGORIES" ? interval + TimeSpan.FromSeconds(jitterSeconds) : brandFreshFor)).ToArray();
    }

    // PTT AVM's manual switch starts on: before it existed, its manual sends were gated by the master switch alone.
    // The automatic price and stock writes start off on every marketplace (owner decision A): someone switches them on.
    internal static bool DefaultPolicyEnabled(string platformCode, string resourceType) =>
        resourceType == MarketplaceExternalWritePolicies.Manual
            ? platformCode == PlatformCodes.PttAvm
            : resourceType == "ORDER_CARGO_INFO"
            ? platformCode == PlatformCodes.Trendyol
            : resourceType is MarketplaceExternalWritePolicies.Price or MarketplaceExternalWritePolicies.Stock
            ? false
            : !((platformCode is PlatformCodes.Hepsiburada or PlatformCodes.Shopify or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm) && MarketplaceExternalWritePolicies.IsPolicy(resourceType));

    // F: the stock reconcile schedule runs for every marketplace; it is queued only while the connection's automatic
    // price/stock writes are open, so a closed connection gets no reconcile job at all.
    internal static bool IsStockReconcilePolicy(string resourceType) => resourceType is "STOCK_RECONCILE_SHORT" or "STOCK_RECONCILE_MEDIUM" or "STOCK_RECONCILE_DAILY";

    // "Bekleyen Stok ve Fiyat Gönderimi" (plan of 2 Dec 2026, §9.3): the short row is the one stock retry flow. The medium and
    // daily rows ran the very same pass less often; they are retired: they queue nothing and cannot be started, but their
    // saved rows are neither removed nor changed, so a revert brings the three flows back as they were.
    internal const string StockRetryPolicy = "STOCK_RECONCILE_SHORT";

    internal static bool IsRetiredStockPolicy(string resourceType) => resourceType is "STOCK_RECONCILE_MEDIUM" or "STOCK_RECONCILE_DAILY";

    // Whether the stock retry flow runs (§9.5): the short row as it is or, for a connection that kept only a retired row on,
    // that row, so its retry is not lost (short || medium || daily). Once someone saves the retry row it is the user's own
    // (every save of this row marks it UserDefined) and only its own value counts.
    internal static bool StockRetryEnabled(bool retryEnabled, bool retryUserDefined, bool retiredRowOn) =>
        retryEnabled || !retryUserDefined && retiredRowOn;

    // The medium order and return reconciliation (3 days, every 6 hours) is retired (owner decision, 3 Dec 2026): the short
    // (1 day, hourly) and daily (90 days) rows cover its window. Its saved rows are neither removed nor changed
    // (configuration is not data) and get no default; they queue nothing, except on a connection that left only the medium
    // row on (short and daily of the same flow off), so no connection is left without a reconciliation.
    internal static bool IsRetiredMediumReconcilePolicy(string resourceType) => resourceType is "ORDER_RECONCILE_MEDIUM" or "RETURN_RECONCILE_MEDIUM";

    internal static bool RetiredMediumReconcileRuns(bool shortOn, bool dailyOn) => !shortOn && !dailyOn;

    internal sealed record PolicyDefaults(string ResourceType, int IntervalSeconds, int OverlapSeconds, int JitterSeconds);

    // Whether a queued job keeps a scheduled job of its lock group out of the queue. A product approval check that only
    // waits for its next try (they poll for up to eight days) does not: otherwise the nightly link verification, which
    // shares the "products" lane, is never queued while any approval is pending. The lease still runs one job of a lane
    // per connection at a time (JobLeaseService), so the two never run together.
    internal static bool HoldsQueueLane(string jobType, JobStatus status) =>
        !(status == JobStatus.RetryScheduled && jobType == MarketplaceJobTypes.ProductApprovalReconcile);

    // The cheap part of the due check, made before any lookup: the policy's own LastScheduledAt against the
    // shortest interval it can have this pass (question and webhook cadences only stretch it). A hot order
    // read is never skipped here because a connection without orders reads at once.
    internal static bool MayBeDue(DateTimeOffset? lastScheduledAt, int minimumIntervalSeconds, int jitterSeconds, DateTimeOffset now, bool isHotOrder) =>
        isHotOrder || IsDue(lastScheduledAt, minimumIntervalSeconds, jitterSeconds, now);

    // A daily (or longer) policy runs inside its Istanbul afternoon window (DailyScheduleWindowPolicy); every
    // other policy once its interval and jitter have passed since its last job.
    internal static bool IsDue(DateTimeOffset? latest, int intervalSeconds, int jitterSeconds, DateTimeOffset now) =>
        DailyScheduleWindowPolicy.Applies(intervalSeconds)
            ? DailyScheduleWindowPolicy.IsDue(now, latest, intervalSeconds, jitterSeconds)
            : latest is not { } last || last.AddSeconds(intervalSeconds + jitterSeconds) <= now;

    // When a scheduled job becomes runnable: now, except a background read queued by the worker's startup pass, which is
    // spread over the next minutes (StartupSpreadPolicy).
    internal static DateTimeOffset StartAt(DateTimeOffset now, bool atStartup, SchedulerTimingSettings timing, Guid? connectionId, string jobType) =>
        atStartup && timing.StartupSpread
            && StartupSpreadPolicy.Spreads(jobType, Priority(jobType), timing.HotPriorityCeiling, JobTypeRegistry.IsOrderReadSync(jobType), JobTypeRegistry.WritingJobTypes.Contains(jobType))
            ? now + StartupSpreadPolicy.Delay(connectionId, jobType, timing.StartupSpreadSeconds)
            : now;

    // A flow that writes to the marketplace (or the stock reconcile that prepares the writes): never held by the scheduler.
    private static bool IsWriteFlow(string jobType, string resourceType) =>
        JobTypeRegistry.WritingJobTypes.Contains(jobType) || IsStockReconcilePolicy(resourceType) || MarketplaceExternalWritePolicies.IsPolicy(resourceType);

    // The order status scans that only follow open packages (Pazarama, PTT AVM, Shopify: MarketplaceJobProcessor.SyncOpenOrders
    // reads nothing else for them). Trendyol's scan also closes "0" placeholders by order number and Hepsiburada's reads
    // unpackaged orders and its cancellation lists, so those two are always queued.
    internal static bool LifecycleFollowsOpenPackagesOnly(string jobType) =>
        jobType is MarketplaceJobTypes.PazaramaOrderStatusSync or MarketplaceJobTypes.PttAvmOrderStatusSync or MarketplaceJobTypes.ShopifyOrderStatusSync;

    internal static Task<bool> OpenPackagesExistAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        OrderReadService.OpenPackages(db.ShipmentPackages.AsNoTracking(), tenantId, connectionId).AnyAsync(cancellationToken);

    // Missed orders are kept as {"missed":[...]}. The earlier bare list also counted orders the poll merely read
    // before their notification arrived, so it is not trusted and reads as no misses.
    internal static IReadOnlyList<DateTimeOffset> WebhookGaps(string? opaqueCursor)
    {
        if (string.IsNullOrWhiteSpace(opaqueCursor)) return [];
        try
        {
            using var document = JsonDocument.Parse(opaqueCursor);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("missed", out var missed)
                ? missed.Deserialize<DateTimeOffset[]>() ?? []
                : [];
        }
        catch (JsonException) { return []; }
    }

    internal static string WebhookGapsCursor(IEnumerable<DateTimeOffset> missed) => JsonSerializer.Serialize(new { missed });

    private async Task DisableProductAutomationAsync(CancellationToken cancellationToken)
    {
        var productPolicies = await (from policy in db.ConnectionSyncPolicies.AcrossTenants("ConnectionSyncPolicy@ScheduledJobProducer.DisableProductAutomationAsync")
                                     join connection in db.PlatformConnections
                                         on new { policy.TenantId, Id = policy.ConnectionId } equals new { connection.TenantId, connection.Id }
                                     where policy.ResourceType == "PRODUCTS" && policy.Enabled
                                         && (connection.PlatformCode == PlatformCodes.Trendyol || connection.PlatformCode == PlatformCodes.Shopify)
                                     select policy)
            .ToListAsync(cancellationToken);
        foreach (var policy in productPolicies)
        {
            policy.Enabled = false;
            policy.BumpVersion();
        }

        var scheduledProductJobs = await db.IntegrationJobs.AcrossTenants("IntegrationJob@ScheduledJobProducer.DisableProductAutomationAsync")
            .Where(x => (x.JobType == MarketplaceJobTypes.ProductSync || x.JobType == MarketplaceJobTypes.ShopifyProductSync)
                && (x.JobDedupKey.StartsWith("scheduled:products:")
                    || x.JobDedupKey.StartsWith(MarketplaceJobTypes.ActivationBootstrapPrefix) && x.JobDedupKey.EndsWith(":products"))
                && x.ConnectionId != null
                && db.PlatformConnections.Any(connection => connection.TenantId == x.TenantId && connection.Id == x.ConnectionId
                    && (connection.PlatformCode == PlatformCodes.Trendyol || connection.PlatformCode == PlatformCodes.Shopify))
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled))
            .ToListAsync(cancellationToken);
        foreach (var job in scheduledProductJobs)
            JobStateMachine.Cancel(db, job, timeProvider.GetUtcNow(), code: null, summary: null, JobEvent.Publish);

        if (productPolicies.Count > 0 || scheduledProductJobs.Count > 0)
            await db.SaveChangesAsync(cancellationToken);
    }

    private async Task DisableExternalWriteAutomationAsync(CancellationToken cancellationToken)
    {
        var connections = await db.PlatformConnections.AcrossTenants("PlatformConnection@ScheduledJobProducer.DisableExternalWriteAutomationAsync")
            .Where(x => x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11
                || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm || x.PlatformCode == PlatformCodes.Shopify)
            .ToListAsync(cancellationToken);
        var blockedConnectionIds = connections
            .Where(x => !WritesEnabled(x.SettingsJson))
            .Select(x => new { x.TenantId, ConnectionId = x.Id })
            .ToList();
        if (blockedConnectionIds.Count == 0) return;

        var connectionSettingsChanged = false;
        foreach (var connection in connections.Where(x => !WritesEnabled(x.SettingsJson) && StoredWritesEnabled(x.SettingsJson)))
        {
            connection.SettingsJson = DisableStoredWrites(connection.SettingsJson);
            connection.BumpVersion();
            connectionSettingsChanged = true;
        }

        var connectionIds = blockedConnectionIds.Select(x => x.ConnectionId).ToArray();
        // A STAGE (SIT) Hepsiburada connection is no exception (owner decision, 10 Dec 2026): with its write switches
        // off, its product create/update jobs and its price/stock uploads are cancelled like a PRODUCTION connection's.
        var blockedHepsiburadaIds = connections
            .Where(x => x.PlatformCode == PlatformCodes.Hepsiburada && !WritesEnabled(x.SettingsJson))
            .Select(x => x.Id)
            .ToArray();
        var policies = await db.ConnectionSyncPolicies.AcrossTenants("ConnectionSyncPolicy@ScheduledJobProducer.DisableExternalWriteAutomationAsync")
            .Where(x => connectionIds.Contains(x.ConnectionId) && x.Enabled)
            .ToListAsync(cancellationToken);
        // The stock reconcile schedule is left on: it is queued only while the automatic writes are open (decision A).
        var disabledPolicies = policies.Where(x => MarketplaceExternalWritePolicies.IsPolicy(x.ResourceType)).ToList();
        foreach (var policy in disabledPolicies)
        {
            policy.Enabled = false;
            policy.BumpVersion();
        }

        var jobs = (await db.IntegrationJobs.AcrossTenants("IntegrationJob@ScheduledJobProducer.DisableExternalWriteAutomationAsync")
            .Where(x => connectionIds.Contains(x.ConnectionId!.Value)
                && (x.JobType == MarketplaceJobTypes.StockReconciliation
                    || x.JobType == MarketplaceJobTypes.PriceInventorySync
                    || x.JobType == MarketplaceJobTypes.StockProjectionDispatch
                    || blockedHepsiburadaIds.Contains(x.ConnectionId!.Value) && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate))
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled))
            .ToListAsync(cancellationToken)).Where(job => !SentPriceStockJobs.AwaitsAnswer(job)).ToList();
        var now = timeProvider.GetUtcNow();
        foreach (var job in jobs)
            JobStateMachine.Cancel(db, job, now, code: null, summary: null, JobEvent.Publish);

        if (connectionSettingsChanged || disabledPolicies.Count > 0 || jobs.Count > 0)
            await db.SaveChangesAsync(cancellationToken);
    }

    private async Task EnsureDefaultPoliciesAsync(CancellationToken cancellationToken)
    {
        var operationalConnections = await db.PlatformConnections.AcrossTenants("PlatformConnection@ScheduledJobProducer.EnsureDefaultPoliciesAsync").AsNoTracking()
            .Where(x => (x.Status == "ACTIVE" || x.Status == "VERIFIED")
                && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == PlatformCodes.Shopify || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11
                    || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm))
            .Select(x => new { x.TenantId, ConnectionId = x.Id, x.PlatformCode })
            .ToListAsync(cancellationToken);
        if (operationalConnections.Count == 0) return;

        var connectionIds = operationalConnections.Select(x => x.ConnectionId).ToArray();
        var existing = await db.ConnectionSyncPolicies.AcrossTenants("ConnectionSyncPolicy@ScheduledJobProducer.EnsureDefaultPoliciesAsync")
            .Where(x => connectionIds.Contains(x.ConnectionId)
                && (x.ResourceType == "ORDERS" || x.ResourceType == "ORDER_RECOVERY" || x.ResourceType == "ORDER_LIFECYCLE"
                    || x.ResourceType == "ORDER_CARGO_INFO" || x.ResourceType == "ORDER_RECONCILE_SHORT"
                    || x.ResourceType == "ORDER_RECONCILE_MEDIUM" || x.ResourceType == "ORDER_RECONCILE_DAILY"
                    || x.ResourceType == "ORDER_INVOICE_RECONCILIATION" || x.ResourceType == "RETURNS" || x.ResourceType == "RETURN_LIFECYCLE"
                    || x.ResourceType == "RETURN_RECONCILE_SHORT" || x.ResourceType == "RETURN_RECONCILE_MEDIUM"
                    || x.ResourceType == "RETURN_RECONCILE_DAILY" || x.ResourceType == "REFERENCE_DATA" || x.ResourceType == "QUESTIONS"
                    || x.ResourceType == "FINANCE" || x.ResourceType == "STOCK_RECONCILE_SHORT" || x.ResourceType == "STOCK_RECONCILE_MEDIUM"
                    || x.ResourceType == "STOCK_RECONCILE_DAILY" || x.ResourceType == MarketplaceExternalWritePolicies.Price
                    || x.ResourceType == MarketplaceExternalWritePolicies.Stock || x.ResourceType == MarketplaceExternalWritePolicies.Shipment
                    || x.ResourceType == MarketplaceExternalWritePolicies.Return || x.ResourceType == MarketplaceExternalWritePolicies.Manual
                    || x.ResourceType == ListingVerificationPolicy.ResourceType))
            .ToListAsync(cancellationToken);
        var obsoleteProductPolicies = await (from policy in db.ConnectionSyncPolicies.AcrossTenants("ConnectionSyncPolicy@ScheduledJobProducer.EnsureDefaultPoliciesAsync")
                                             join connection in db.PlatformConnections
                                                 on new { policy.TenantId, Id = policy.ConnectionId } equals new { connection.TenantId, connection.Id }
                                             where connectionIds.Contains(policy.ConnectionId)
                                                 && (connection.PlatformCode == PlatformCodes.Trendyol || connection.PlatformCode == PlatformCodes.Shopify)
                                                 && policy.ResourceType == "PRODUCTS" && policy.Enabled
                                             select policy)
            .ToListAsync(cancellationToken);
        foreach (var policy in obsoleteProductPolicies)
        {
            policy.Enabled = false;
            policy.BumpVersion();
        }
        var host = await HostWorkspace.FindAsync(db, cancellationToken);
        foreach (var connection in operationalConnections)
        {
            var defaultsForConnection = DefaultPolicies(configuration)
                // MANUAL_WRITE is PTT AVM's "Manuel Dış Yazmalar" switch; the others use SHIPMENT_WRITE/RETURN_WRITE.
                .Where(defaults => defaults.ResourceType != MarketplaceExternalWritePolicies.Manual || connection.PlatformCode == PlatformCodes.PttAvm)
                .Where(defaults => SupportsScheduledPolicy(connection.PlatformCode, defaults.ResourceType))
                .Select(defaults =>
                {
                    var cadence = ScheduledOrderPollingCadencePolicy.ForPlatform(
                        connection.PlatformCode,
                        defaults.ResourceType,
                        defaults.IntervalSeconds,
                        defaults.JitterSeconds);
                    return defaults with { IntervalSeconds = cadence.IntervalSeconds, JitterSeconds = cadence.JitterSeconds };
                });
            foreach (var defaults in defaultsForConnection)
            {
                var current = existing.SingleOrDefault(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.ConnectionId && x.ResourceType == defaults.ResourceType);
                if (current is not null)
                {
                    // Upgrade only exact application defaults. A policy a user saved is never touched, even
                    // when its values equal a historical default. Another workspace's pace is its package's (below).
                    if ((host is null || connection.TenantId == host) && ShouldUpgradeToDefault(current, connection.PlatformCode)
                        && (current.IntervalSeconds != defaults.IntervalSeconds
                            || current.OverlapSeconds != defaults.OverlapSeconds
                            || current.JitterSeconds != defaults.JitterSeconds))
                    {
                        current.IntervalSeconds = defaults.IntervalSeconds;
                        current.OverlapSeconds = defaults.OverlapSeconds;
                        current.JitterSeconds = defaults.JitterSeconds;
                        current.BumpVersion();
                    }
                    continue;
                }
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = connection.TenantId,
                    ConnectionId = connection.ConnectionId,
                    ResourceType = defaults.ResourceType,
                    IntervalSeconds = defaults.IntervalSeconds,
                    OverlapSeconds = defaults.OverlapSeconds,
                    JitterSeconds = defaults.JitterSeconds,
                    Enabled = DefaultPolicyEnabled(connection.PlatformCode, defaults.ResourceType),
                    EnabledAt = DefaultPolicyEnabled(connection.PlatformCode, defaults.ResourceType) ? timeProvider.GetUtcNow() : null,
                    Version = 1
                });
            }
        }
        if (db.ChangeTracker.Entries<ConnectionSyncPolicy>().Any(x => x.State is EntityState.Added or EntityState.Modified))
            await db.SaveChangesAsync(cancellationToken);
        // The rows just made start at the application's defaults; a workspace that is not the installation's own runs at its package's pace.
        // One workspace's failure never stops the pass, which queues every workspace's reads; the next hour tries again.
        if (host is null) return;
        foreach (var tenantId in operationalConnections.Select(connection => connection.TenantId).Distinct().Where(tenantId => tenantId != host))
        {
            using var part = db.ServeTenant(tenantId);
            try { await WorkspaceReadPaces.ApplyAsync(db, tenantId, configuration, timeProvider.GetUtcNow(), cancellationToken); }
            catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception)) { LogMaintenanceFailure(exception); db.ChangeTracker.Clear(); }
        }
    }

    private bool WritesEnabled(string settingsJson)
    {
        if (!configuration.GetValue<bool>("FeatureFlags:ExternalWrites")) return false;
        return StoredWritesEnabled(settingsJson);
    }

    private static bool StoredWritesEnabled(string settingsJson) => ConnectionSettings.ExternalWritesEnabled(settingsJson);

    // Only the write switch is turned off: the connection's other settings (the invoice switch, the Trendyol
    // User-Agent, n11's shipment template) stay as the seller set them. Dropping InvoiceCreationEnabled would read
    // back as "on" for every platform.
    internal static string DisableStoredWrites(string settingsJson)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(settingsJson) is not System.Text.Json.Nodes.JsonObject settings) return settingsJson;
            settings["ExternalWritesEnabled"] = false;
            return settings.ToJsonString();
        }
        catch (JsonException) { return settingsJson; }
    }
}
