using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The order's facts the delivery reads.
internal sealed record DeliveryOrder(string OrderNumber, string ExternalOrderId, string CustomerSnapshotJson, DateTimeOffset OrderedAt, DateTimeOffset LastRemoteModifiedAt, string? StoreFrontCode);

// The latest document of an invoice with a permanent link: the link and its file's type.
internal sealed record PermanentInvoiceDocument(string? PermanentUrl, string? MimeType);

// One delivery as it moves through the steps: what the job names and what each step leaves for the next.
internal sealed class PackageDelivery
{
    public required Guid TenantId { get; init; }
    public required Guid JobConnectionId { get; init; }
    public required Guid TargetPackageId { get; init; }
    public required string PayloadJson { get; init; }
    public required string CorrelationId { get; init; }
    public OneTimeInvoiceDeliveryAuthorization? OneTimeAuthorization { get; set; }
    public Invoice Invoice { get; set; } = null!;
    public bool ManualDeliveryRetry { get; set; }
    public bool OwnerRetryAfterIdentityChange { get; set; }
    public ShipmentPackage Package { get; set; } = null!;
    public DeliveryOrder? Order { get; set; }
    public string? PlatformCode { get; set; }
    public PermanentInvoiceDocument? PermanentDocument { get; set; }
    public MarketplaceDeliveryState? State { get; set; }
    public string? PermanentUrl { get; set; }
    public bool ProviderLinkChosen { get; set; }
    public Uri Link { get; set; } = null!;
    public string Payload { get; set; } = null!;
    public string RequestHash { get; set; } = null!;
    public bool StateIsNew { get; set; }
    public string StatusBefore { get; set; } = null!;
    public string? ErrorBefore { get; set; }
}
