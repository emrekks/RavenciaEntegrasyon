using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed record WorkspacePackageProjection(
    Guid Id, string ExternalPackageId, Guid OrderId, Guid ConnectionId, string? CargoProviderExternalId, string? CargoTrackingNumber,
    ShipmentPackageStatus Status, string RawStatus, DateTimeOffset StatusOccurredAt,
    MarketplaceInvoiceStatus MarketplaceInvoiceStatus, string? MarketplaceInvoiceNumber, string? MarketplaceInvoiceUrl,
    DateTimeOffset? MarketplaceInvoiceObservedAt, string? ManualInvoiceStatus);

internal sealed record WorkspaceOrderProjection(
    Guid Id, string OrderNumber, string? DerivedStatus, DateTimeOffset OrderedAt,
    string CustomerSnapshotJson, string ShipmentAddressSnapshotJson, string InvoiceAddressSnapshotJson);

internal sealed record WorkspaceConnectionProjection(Guid Id, string PlatformCode, string DisplayName, bool InvoiceCreationEnabled, string Environment, bool InvoiceTracked = true);

internal sealed record WorkspaceInvoiceProjection(
    Guid Id, Guid OrderId, Guid? PackageId, InvoiceStatus Status, string? InvoiceNumber, string? LastErrorCode, string? ExternalReference,
    DateTimeOffset CreatedAt, string? CurrentDeliveryStateStatus, bool HasConfirmedHistoricalAttempt, int DeliveryRetryAttempts = 0,
    DateTimeOffset? DeliveryRetryNextAt = null, string? InvoiceType = null, bool AttemptMayHaveIssued = false)
{
    public bool HasConfirmedMarketplaceDelivery => MarketplaceInvoiceDeliveryEvidencePolicy.HasConfirmedDelivery(CurrentDeliveryStateStatus, HasConfirmedHistoricalAttempt);
}

internal sealed record WorkspaceCandidateSource(WorkspacePackageProjection Package, WorkspaceOrderProjection Order);

internal sealed record WorkspaceScanCursor(DateTimeOffset StatusOccurredAt, Guid PackageId);

internal sealed record WorkspaceCandidate(
    WorkspacePackageProjection Package, WorkspaceOrderProjection Order, WorkspaceConnectionProjection Connection,
    WorkspaceInvoiceProjection? Invoice, string InvoiceStatus, bool CanCreateInvoice, bool IsDueSoon, DateTimeOffset? DeliveredAt,
    DateTimeOffset? InvoiceDueAt, decimal Amount, string CustomerName, bool InvoiceCreationEnabled, InvoiceSaleReturnState? ReturnState = null,
    InvoiceReviewMark? Mark = null, ReturnDocumentNote? ReturnDocument = null,
    WorkspaceOrderClass? Class = null, bool CancelledRow = false, bool ReplacedInvoiceFound = false)
{
    public string? InvoiceNumber => InvoiceWorkspaceLabels.ResolveInvoiceNumber(Invoice?.InvoiceNumber, Package.MarketplaceInvoiceNumber);
    public WorkspaceOrderClass OrderClass => Class ?? WorkspaceOrderClass.None;
    public NoInvoiceDueKind NoInvoiceDue => OrderClass.NoInvoiceDue;
    // Every unit cancelled or returned and nothing issued (InvoiceNoInvoiceDuePolicy): never in İncelenecekler.
    public bool NeedsNoInvoice => NoInvoiceDue != NoInvoiceDueKind.None;
    // A cancelled package or order the İptaller scan read: kept (for İptaller only) when its whole order is cancelled.
    public bool OutsideLists => CancelledRow && !OrderClass.OrderCancelled;
}

// A row's place among the Faturalar classes (InvoiceNoInvoiceDuePolicy, owner 1 Dec 2026): read once per row and used by
// every tab, count, chip, the İncelenecekler exclusion and the invoice warning.
// OrderCancelled: every line cancelled. NothingIssued: no invoice issued or on its way. HasInvoice: one issued or held by
// the marketplace (neither is true while an outcome is unknown). NoInvoiceDue: cancelled or fully returned with nothing
// issued (left out of İncelenecekler; the warning before invoicing).
internal sealed record WorkspaceOrderClass(bool OrderCancelled, InvoiceSaleReturnScope ReturnScope, bool HasInvoice, bool NothingIssued, bool MovedToReturns)
{
    public static readonly WorkspaceOrderClass None = new(false, InvoiceSaleReturnScope.None, false, true, false);

    public NoInvoiceDueKind NoInvoiceDue => !NothingIssued ? NoInvoiceDueKind.None
        : OrderCancelled ? NoInvoiceDueKind.Cancelled
        : ReturnScope == InvoiceSaleReturnScope.Full ? NoInvoiceDueKind.Returned : NoInvoiceDueKind.None;

    public bool InReturns => InvoiceNoInvoiceDuePolicy.InReturns(ReturnScope, HasInvoice, MovedToReturns);

    public string? ReturnChip => OrderCancelled ? null : InvoiceNoInvoiceDuePolicy.ReturnChip(ReturnScope, HasInvoice, NothingIssued);
}

internal sealed record ReturnDocumentNote(string Summary, bool Open);
