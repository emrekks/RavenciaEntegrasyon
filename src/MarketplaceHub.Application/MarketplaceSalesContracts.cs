namespace MarketplaceHub.Application;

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
    string PlatformCode = PlatformCodes.Trendyol,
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
// report item 12): Individual, Corporate, CorporateTaxIdMissing (a corporate buyer without a tax number) or
// CorporateTaxIdUnclear (a tax number was sent but cannot be used: Hepsiburada's unclear tax details, or check digits that
// fail); in the last two the invoice stops and asks the owner. Reason is a short Turkish explanation of what decided it.
public sealed record OrderBuyerTypeView(string Kind, string Reason)
{
    public const string Individual = "Individual";
    public const string Corporate = "Corporate";
    public const string CorporateTaxIdMissing = "CorporateTaxIdMissing";
    public const string CorporateTaxIdUnclear = "CorporateTaxIdUnclear";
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
    bool SearchPersonalData = true,
    // Cargo is a company (CargoCompanies): these are the provider names the tenant's packages hold for it ("PTT Kargo":
    // "ptt", "PTT Kargo", "PTT Kargo Marketplace", "PTT Posta"), read by the order queries before they filter. Never
    // from a request.
    IReadOnlyList<string>? CargoNames = null);
// Orders per column filter choice for the same filters as GET /orders, status tab included; a column's
// own choice is left out of its counts. Platforms by platform code, cargos by cargo company (CargoCompanies).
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
    string PlatformCode = PlatformCodes.Trendyol,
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
public sealed record ShipmentDetailView(ShipmentView Package, IReadOnlyList<string> AllowedActions, IReadOnlyList<string> SupportedLabelFormats, bool IsStageConnection, IReadOnlyList<ShipmentDocumentView> Documents,
    string PlatformCode = PlatformCodes.Trendyol);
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
    string PlatformCode = PlatformCodes.Trendyol,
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
    bool ExchangeMarkedByOwner = false,
    // The decision last sent for lines that still wait, when its outcome could never be confirmed; null otherwise.
    ReturnUnresolvedDecisionView? UnresolvedDecision = null);
public sealed record ReturnUnresolvedDecisionView(string Action, DateTimeOffset SentAt);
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
    // updateExistingProducts: true only when the owner ticked "Mevcut Ürün Bilgilerini Güncelle"; null when the caller did not say (the
    // publish card's Durumu Yenile), which updates a listing that changed and leaves a panel edit alone while it did not.
    // mappingPreview: a mappingOnly job that writes nothing and says what it would link (PlatformProfile.PreviewsMapping).
    Task<ServiceResult<Guid>> EnqueueProductSyncAsync(Guid tenantId, Guid connectionId, bool full, bool newOnly, bool existingOnly, bool mappingOnly, bool optionsOnly, bool includeArchived, bool includeDrafts, bool includePendingApproval, bool? updateExistingProducts, bool updatePrices, bool updateStock, string? productLookup, string correlationId, CancellationToken cancellationToken, bool mappingPreview = false);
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
