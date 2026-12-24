using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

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
public sealed record RemoteOrder(string ExternalOrderId, string OrderNumber, DateTimeOffset OrderedAt, DateTimeOffset LastModifiedAt, string Currency, decimal GrossAmount, decimal DiscountAmount, decimal NetAmount, string CustomerSnapshotJson, string ShipmentAddressSnapshotJson, string InvoiceAddressSnapshotJson, IReadOnlyList<RemoteOrderLine> Lines, IReadOnlyList<RemotePackage> Packages, string RawJson, DateTimeOffset? ShipmentDueAt = null, string PaymentStatus = "UNKNOWN", string CancellationStatus = "UNKNOWN", string RefundStatus = "UNKNOWN", decimal RefundedAmount = 0, IReadOnlyList<RemoteOrderRefund>? Refunds = null, string? LifecycleStatus = null, string? StoreFrontCode = null, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RemoteUnreadableLine>? UnreadableLines = null);
// A product line of an order read that could not be read (no id, SKU, quantity or price), with the id and the package number it
// still names. RemoteOrder.UnreadableLines: null when the read does not judge the order's lines itself (its packages count them).
// Cancelled: the read says the line was cancelled, so the order is not short of it.
public sealed record RemoteUnreadableLine(string? ExternalLineId, string? PackageNumber, bool Cancelled = false);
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
    IReadOnlyList<string> Issues,
    int RefusedOrders);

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
