namespace MarketplaceHub.Domain;

public static class DashboardMetricPolicy
{
    public const int InvoiceReminderStartDays = 4;
    public const int InvoiceDueDays = 7;
    public const int OperationalRateLimitWindowHours = 24;

    // Dashboard metrics must use the same connection lifecycle as the rest of
    // the active panel. Hidden and deleted connection history is not live data.
    public static readonly string[] OperationalConnectionStatuses = ["ACTIVE", "VERIFIED", "CONNECTED"];

    // A shipment that has already left the warehouse, or an order on hold for
    // a marketplace claim, is not an overdue warehouse fulfillment order.
    public static readonly string[] LateOrderStatuses =
        ["NEW", "PROCESSING", "READY_TO_SHIP", "PARTIALLY_CANCELLED", "MANUAL_REVIEW"];

    // "Bekleyen" is the warehouse action queue. Shipped and undelivered
    // packages belong to transport tracking; claim holds are tracked separately.
    public static readonly string[] PendingOrderStatuses =
        ["NEW", "PROCESSING", "READY_TO_SHIP", "PARTIALLY_CANCELLED", "MANUAL_REVIEW"];

    public static readonly string[] InvoiceExcludedOrderStatuses = ["CANCELLED", "CANCELED"];

    // Requested, awaiting-shipment and in-transit claims have their own return
    // workflow queues. This metric is only the claims that need an operator
    // decision right now.
    public static readonly ReturnClaimStatus[] PendingReturnStatuses =
        [ReturnClaimStatus.ActionRequired];

    public static bool IsInvoiceEligiblePackage(ShipmentPackageStatus status) =>
        status is not ShipmentPackageStatus.Cancelled;

    public static bool IsInvoiceEligibleOrder(string? status) =>
        !InvoiceExcludedOrderStatuses.Contains(status?.Trim().ToUpperInvariant() ?? string.Empty, StringComparer.Ordinal);

    // D6: the invoice lists keep undelivered and unpaid orders visible (an invoice may already exist), but a new sale
    // invoice is not issued for them: the goods never arrived or were never paid. A returned order or package is no
    // longer a status gate (owner's rule of 6 Nov 2026): its returned units leave the invoice, and an order whose every
    // unit came back gets none (InvoiceSaleReturnPolicy).
    public const string SaleInvoiceStatusBlockedCode = "INVOICE_SALE_STATUS_NOT_ELIGIBLE";
    public static readonly string[] SaleInvoiceBlockedOrderStatuses = ["CANCELLED", "CANCELED", "UNDELIVERED", "PAYMENT_PENDING"];

    public static bool IsSaleInvoiceBlockedOrder(string? status) =>
        SaleInvoiceBlockedOrderStatuses.Contains(status?.Trim().ToUpperInvariant() ?? string.Empty, StringComparer.Ordinal);

    public static bool IsSaleInvoiceBlockedPackage(ShipmentPackageStatus status) =>
        status is ShipmentPackageStatus.Cancelled or ShipmentPackageStatus.Undelivered or ShipmentPackageStatus.PaymentPending;
}

/// <summary>
/// Small, tenant-scoped read models used by the operations dashboard. They are
/// deliberately separate from the transactional tables so a dashboard request
/// never has to scan orders, products, jobs and invoices together.
/// </summary>
public sealed class DashboardSnapshot : IConcurrencyVersioned
{
    public Guid TenantId { get; set; }
    public int PendingOrders { get; set; }
    public int LateOrders { get; set; }
    public int PendingReturns { get; set; }
    public string PendingByPlatformJson { get; set; } = "{}";
    public int DeadJobCount { get; set; }
    public int ManualReviewJobCount { get; set; }
    public int RecentJobCount { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class DashboardRevenueDaily
{
    public Guid TenantId { get; set; }
    public DateTime Day { get; set; }
    public required string PlatformName { get; set; }
    public required string Currency { get; set; }
    public decimal Amount { get; set; }
    public int OrderCount { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class DashboardLowStockProjection
{
    public Guid TenantId { get; set; }
    public Guid ProductId { get; set; }
    public required string Title { get; set; }
    public decimal TotalStock { get; set; }
    public string? PrimaryImageUrl { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class DashboardSyncStatusProjection : IConcurrencyVersioned
{
    public Guid TenantId { get; set; }
    public required string ResourceType { get; set; }
    public required string DisplayName { get; set; }
    public required string Kind { get; set; }
    public string Status { get; set; } = "UNKNOWN";
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public string? LastErrorCode { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class IntegrationOutboxEvent
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string ResourceType { get; set; }
    public required string OperationType { get; set; }
    public required string AggregateType { get; set; }
    public Guid? AggregateId { get; set; }
    public long? AggregateVersion { get; set; }
    public required string PayloadJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public int DispatchAttempts { get; set; }
    public string? LastDispatchError { get; set; }
}

public readonly record struct IntegrationJobMetadata(string ResourceType, string OperationType, string TriggerType);

/// <summary>
/// The mapping is intentionally explicit. A new job type must choose a
/// resource before it can influence a realtime invalidation or a dashboard
/// projection, instead of relying on substring matching.
/// </summary>
public static class IntegrationJobMetadataPolicy
{
    public static IntegrationJobMetadata FromJobType(string? jobType) => jobType switch
    {
        "TRENDYOL_ORDER_SYNC" or "TRENDYOL_ORDER_RECOVERY_SYNC" or "ORDER_STATUS_SYNC" or "ORDER_RECONCILIATION" or "ORDER_INVOICE_RECONCILIATION" or "TRENDYOL_WEBHOOK_INGEST" or "HEPSIBURADA_ORDER_SYNC" or "HEPSIBURADA_ORDER_RECOVERY_SYNC" => new("orders", "sync", "scheduled"),
        "SHIPMENT_ACTION" or "TRENDYOL_COMMON_LABEL" => new("orders", "shipment_action", "manual"),
        "RETURN_SYNC" or "RETURN_STATUS_SYNC" or "RETURN_RECONCILIATION" or "RETURN_ACTION" or "RETURN_BULK_ACTION" => new("returns", "sync", "scheduled"),
        "PRODUCT_SYNC" or "PRODUCT_CREATE" or "PRODUCT_APPROVAL_RECONCILE" or "PRODUCT_UPDATE" or "PRODUCT_ARCHIVE" or "HEPSIBURADA_PRODUCT_SYNC" => new("products", "sync", "scheduled"),
        "PRICE_INVENTORY_SYNC" or "STOCK_PROJECTION_DISPATCH" or "STOCK_RECONCILIATION" => new("inventory", "sync", "scheduled"),
        "INVOICE_SUBMIT" or "INVOICE_RECONCILE" or "INVOICE_DOCUMENT_FETCH" or "INVOICE_MARKETPLACE_DELIVERY" or "INVOICE_CANCELLATION" or "INVOICE_DUE_SCAN" => new("invoices", "sync", "scheduled"),
        "MANUAL_ORDER_INVOICE_DELIVERY" => new("invoices", "delivery", "manual"),
        "TRENDYOL_CONNECTION_TEST" or "SHOPIFY_CONNECTION_TEST" or "HEPSIBURADA_CONNECTION_TEST" or "EFATURAM_CONNECTION_TEST" or "TRENDYOL_CAPABILITY_PROBE" or "EFATURAM_STAGE_CAPABILITY_PROBE" or "TRENDYOL_REFERENCE_SYNC" or "HEPSIBURADA_REFERENCE_SYNC" or "N11_REFERENCE_SYNC" or "PAZARAMA_REFERENCE_SYNC" or "PTTAVM_REFERENCE_SYNC" => new("connections", "sync", "scheduled"),
        "IMPORT_PREVIEW" or "IMPORT_APPLY" => new("products", "import", "manual"),
        "LISTING_VERIFY" or "LISTING_LOOKUP" => new("products", "verify", "scheduled"),
        "CONNECTION_FULL_RESET" => new("connections", "reset", "manual"),
        // Pazaryeri Karşılaştırması: only ever started by the owner (never "user": the read keeps the quota's background share).
        "MARKETPLACE_COMPARISON" => new("products", "compare", "manual"),
        _ => new("jobs", "execute", "system")
    };

    // The resource type of a job row that has not been given its metadata (the entity's own default).
    public const string UnsetResourceType = "jobs";

    // Fills a new job's resource type, operation type and trigger type from its job type, where it was built
    // (IntegrationJobFactory.New). A job that already names its resource type is left as it is; a job built for a user or by a
    // webhook keeps saying so. This used to be a SaveChanges hook; AppDbContext now only refuses a job that still needs it (NeedsStamp).
    public static void Stamp(IntegrationJob job)
    {
        if (job.ResourceType != UnsetResourceType) return;
        var metadata = FromJobType(job.JobType);
        job.ResourceType = metadata.ResourceType;
        job.OperationType = metadata.OperationType;
        if (job.TriggerType is not ("user" or "webhook")) job.TriggerType = metadata.TriggerType;
    }

    // True when Stamp would change the job: it was built by hand, not by the factory.
    public static bool NeedsStamp(IntegrationJob job)
    {
        if (job.ResourceType != UnsetResourceType) return false;
        var metadata = FromJobType(job.JobType);
        return metadata.ResourceType != job.ResourceType || metadata.OperationType != job.OperationType
            || job.TriggerType is not ("user" or "webhook") && metadata.TriggerType != job.TriggerType;
    }

    public static IntegrationJobMetadata Apply(IntegrationJob job)
    {
        var metadata = FromJobType(job.JobType);
        if (!string.IsNullOrWhiteSpace(job.ResourceType) && job.ResourceType != "jobs")
            return new(job.ResourceType, job.OperationType, job.TriggerType);
        return metadata;
    }
}
