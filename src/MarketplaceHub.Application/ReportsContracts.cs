using System.Text.Json.Serialization;

namespace MarketplaceHub.Application;

// The sales report (Raporlar page). Orders are taken by their real order time in the tenant's time zone, with the same
// rules as the overview's revenue (DashboardReadService): cancelled orders are not sales, a returned order or the
// returned part of one is taken off. Quantities count every non-cancelled order, also one whose amount is unknown.
// Amounts are TRY (₺); an order in another currency is counted in units only and named in DataNotes.
// Whatever cannot be told (city, district, brand, category, cargo company, reason, commission) goes to a
// "Bilinmiyor" bucket, so every breakdown adds up to the totals.
public sealed record ReportSalesQuery(
    DateOnly? From,
    DateOnly? To,
    IReadOnlyList<string>? PlatformCodes,
    IReadOnlyList<Guid>? ConnectionIds,
    string? Granularity,
    bool IncludeTest);

public sealed record ReportSalesView(
    DateOnly From,
    DateOnly To,
    DateOnly PreviousFrom,
    DateOnly PreviousTo,
    string Granularity,
    bool IncludesTest,
    DateTimeOffset GeneratedAt,
    ReportSummaryView Summary,
    ReportSummaryView PreviousSummary,
    ReportCommissionView Commission,
    ReportCostView Cost,
    IReadOnlyList<ReportGroupView> Platforms,
    IReadOnlyList<ReportGroupView> Cities,
    IReadOnlyList<ReportTimePointView> TimeSeries,
    IReadOnlyList<ReportTimePointView> PreviousTimeSeries,
    IReadOnlyList<ReportProductView> TopProducts,
    IReadOnlyList<ReportProductView> TopReturned,
    IReadOnlyList<ReportGroupView> Brands,
    IReadOnlyList<ReportGroupView> Categories,
    IReadOnlyList<ReportReasonView> ReturnReasons,
    ReportCancellationView Cancellations,
    IReadOnlyList<ReportCargoView> Cargo,
    IReadOnlyList<IReadOnlyList<int>> Heatmap,
    ReportCustomerView Customers,
    ReportInvoiceView Invoices,
    ReportStockView Stock,
    IReadOnlyList<ReportChannelView> Channels,
    IReadOnlyList<string> DataNotes,
    ReportCostsView Costs,
    ReportGeographyView Geography,
    IReadOnlyList<ReportPlatformHeatmapView>? PlatformHeatmaps = null,
    IReadOnlyList<ReportProductView>? Rising = null,
    IReadOnlyList<ReportProductView>? Falling = null,
    ReportPreviousAccountView? PreviousAccount = null,
    ReportQuestionTimeView? QuestionTimes = null,
    // The chosen stores' first order day (tenant's local calendar): a previous period starting before it has no data
    // source for part of it, so the panel does not compare with it ("Önceki dönem için veri yok"). Null: no order yet.
    DateOnly? DataStartsOn = null);

// How fast the customers' questions asked in the period were answered, from the stored conversation (HistoryJson): the
// customer's first message to the store's first answer after it. Only Trendyol and Hepsiburada are measured: their
// answer time is the marketplace's own (Trendyol answer.creationDate, Hepsiburada conversations[].createdAt); n11 and
// Pazarama fall back to the asking time when the answer has none, so they are left out (marketplace-docs). Answered:
// the measured questions; Waiting: those asked in the period with no answer yet.
public sealed record ReportQuestionTimeView(int Answered, int Waiting, decimal? AverageHours, decimal? MedianHours, IReadOnlyList<string> Platforms);

// The previous period's commission, product cost and Trendyol statement, read the same way as the period's, so the
// overview can compare its profit, margin and profit over cost with the period before.
public sealed record ReportPreviousAccountView(ReportCommissionView Commission, ReportCostView Cost, ReportCostsView Costs);

// One platform's orders by weekday (Monday first) and hour, as Heatmap; summed over platforms they make Heatmap.
// Rising and Falling (on ReportSalesView): the products whose units sold rose or fell most against the previous period.
public sealed record ReportPlatformHeatmapView(string PlatformCode, IReadOnlyList<IReadOnlyList<int>> Heatmap);

// The sales map. Cities holds the orders delivered in Turkey only; Countries splits every order by the country it goes
// to: an order of a Trendyol cross-border storefront (SA, AZ, BG…) by its storefront, since its address is Trendyol's
// export depot in Istanbul, else by the address's country (Turkey when none is given). A Trendyol order built from a
// return claim whose storefront no read has named goes to "Bilinmiyor" (Known false): neither Turkey nor abroad. The
// previous period's cities and countries give each its change; AbroadOrders: the orders left out of Cities for going abroad.
public sealed record ReportGeographyView(
    IReadOnlyList<ReportGroupView> Countries,
    IReadOnlyList<ReportGroupView> PreviousCities,
    IReadOnlyList<ReportGroupView> PreviousCountries,
    int AbroadOrders);

// Orders: non-cancelled orders. CancelRate: cancelled / (orders + cancelled). SoldQuantity: ordered minus cancelled
// units of non-cancelled orders. ReturnedQuantity: units sent back (a returned order whole; otherwise the larger of the
// line's returned quantity and its accepted return claims). ReturnClaims: claims that were not rejected or cancelled.
// GrossSales: what the customers paid plus the marketplace's own discount, which it pays the seller (cancelled packages
// left out); NetRevenue: GrossSales less what went back (the overview's revenue). AverageOrderValue: GrossSales / orders
// with an amount. ListAmount: the same orders at their list price, before any discount; DiscountAmount = ListAmount -
// GrossSales, the seller's own discount.
public sealed record ReportSummaryView(
    int Orders,
    int CancelledOrders,
    decimal? CancelRate,
    decimal SoldQuantity,
    decimal ReturnedQuantity,
    decimal KeptQuantity,
    int ReturnClaims,
    decimal? ReturnRate,
    int OrdersWithAmount,
    decimal GrossSales,
    decimal ReturnedAmount,
    decimal NetRevenue,
    decimal? AverageOrderValue,
    int OrdersWithoutCity,
    int OrdersWithoutAmount,
    int OtherCurrencyOrders,
    decimal ListAmount,
    decimal DiscountAmount,
    // The returned units at their list price, before the marketplace's discounts, as Trendyol's sales report shows returns
    // (checked for 1-14 Oct 2026). ReturnedAmount stays what was paid: it is taken
    // off GrossSales for NetRevenue.
    decimal ReturnedListAmount = 0m,
    // The distinct products (variants; a line without a variant by its SKU) of which at least one unit was sold.
    int SoldVariants = 0,
    // NetRevenue of the TRY orders without its VAT: each line's kept amount less the VAT at the line's own rate.
    decimal VatFreeNetRevenue = 0m,
    // Exchange requests, for information: a Hepsiburada one not refunded is no return; a Trendyol one stays among the returns.
    int ExchangeClaims = 0);

// Estimated from the commission the marketplace sent on each order line (Trendyol and n11 rate, Hepsiburada amount,
// PTT AVM rate), over the kept units. CoveredRevenue: the net revenue of lines that carry one; Coverage: its share of
// NetRevenue. EstimatedPayout = CoveredRevenue - EstimatedCommission: an estimate, never the settled payment.
public sealed record ReportCommissionView(decimal CoveredRevenue, decimal? Coverage, decimal EstimatedCommission, decimal EstimatedPayout, decimal? EffectiveRate);

// Cost only over kept units with a cost price (the one the line kept at the sale, else the variant's current one). CostedRevenue
// is those units' share of the order's revenue (GrossSales); GrossProfit = CostedRevenue - CostTotal. NetProfit is over units
// that carry both a cost and a commission: their revenue - cost - estimated commission (before cargo and VAT).
// CostedSales: the sales of the lines with a cost the way GrossSales counts them, returns not taken off (not shown since
// 14 Nov 2026: Maliyeti Olan Ciro is CostedRevenue, returns taken off like Net Ciro).
public sealed record ReportCostView(
    decimal KeptQuantity,
    decimal CostedQuantity,
    decimal? Coverage,
    decimal CostTotal,
    decimal CostedRevenue,
    decimal GrossProfit,
    decimal? GrossMargin,
    decimal ProfitQuantity,
    decimal? ProfitCoverage,
    decimal ProfitRevenue,
    decimal ProfitCost,
    decimal ProfitCommission,
    decimal NetProfit,
    decimal? NetMargin,
    int CostedVariants,
    decimal CostedSales = 0m,
    // The kept units' revenue over every TRY line, with a cost or not (CostedRevenue's basis): the sales share that
    // prices the cost of the units without one (ReportProfitCost).
    decimal KeptRevenue = 0m);

// One bucket of a breakdown (platform, store, city, district, brand, category). Known is false for "Bilinmiyor".
// Children: the next level (a platform's stores, a city's districts); Split: the same bucket by platform.
public sealed record ReportGroupView(
    string Key,
    string Label,
    bool Known,
    bool IsTest,
    int Orders,
    decimal SoldQuantity,
    decimal ReturnedQuantity,
    int ReturnClaims,
    decimal? ReturnRate,
    int OrdersWithAmount,
    decimal GrossSales,
    decimal NetRevenue,
    decimal EstimatedCommission,
    decimal CommissionCoveredRevenue,
    IReadOnlyList<ReportGroupView> Children,
    IReadOnlyList<ReportGroupView> Split);

// Start: the first day of the bucket (a day, a Monday-started week or a month), in the tenant's time zone.
public sealed record ReportTimePointView(DateOnly Start, int Orders, decimal SoldQuantity, decimal ReturnedQuantity, decimal NetRevenue, int CancelledOrders);

// A variant's option as the catalogue names it, e.g. Beden: M, Renk: Siyah.
public sealed record ReportProductOptionView(string Name, string Value);

// NetAmount: SalesAmount less what went back. PreviousSoldQuantity: the units sold in the previous period (0 when none);
// Available: the variant's stock now, for the variants whose stock was read (null otherwise).
// SalesAmount: the line's share of the order's revenue (GrossSales). ModelCode, ImageUrl and Options come from the
// catalogue for a line matched to a variant (the picture: the variant's own, else the product's); null or empty otherwise.
public sealed record ReportProductView(
    Guid? VariantId,
    Guid? ProductId,
    string Title,
    string Sku,
    string Brand,
    string Category,
    decimal SoldQuantity,
    decimal ReturnedQuantity,
    decimal? ReturnRate,
    decimal SalesAmount,
    decimal EstimatedCommission,
    decimal CommissionCoveredAmount,
    string? ModelCode = null,
    string? ImageUrl = null,
    IReadOnlyList<ReportProductOptionView>? Options = null,
    decimal NetAmount = 0m,
    decimal? PreviousSoldQuantity = null,
    decimal? Available = null);

public sealed record ReportReasonView(string Reason, bool Known, int Count);

public sealed record ReportCancelGroupView(string Key, string Label, int Orders, int CancelledOrders, decimal CancelledQuantity, decimal? CancelRate);

// CancelledQuantity: units of cancelled orders plus units cancelled out of orders that went on. Reasons: one per
// cancelled order and per partly cancelled line, by the reason the marketplace gave (or "Bilinmiyor"). CancelledAmount: the
// list price of those units (TRY orders only).
public sealed record ReportCancellationView(
    int CancelledOrders,
    decimal CancelledQuantity,
    decimal? CancelRate,
    decimal WarningRate,
    IReadOnlyList<ReportCancelGroupView> Platforms,
    IReadOnlyList<ReportReasonView> Reasons,
    decimal CancelledAmount = 0m);

// Packages: current, not cancelled packages of the period's orders. The hours come from the status times the
// marketplace reported (order -> first "shipped", "shipped" -> first "delivered"); Measured* say how many packages
// had both times. A late shipment left after the order's shipping deadline.
public sealed record ReportCargoView(
    string Label,
    bool Known,
    int Packages,
    decimal? Share,
    decimal? AverageHoursToShip,
    int MeasuredShip,
    decimal? AverageHoursToDeliver,
    int MeasuredDeliver,
    int LateShipments,
    int MeasuredLate,
    decimal? LateRate);

// Customers by a one-way key built in the database (the marketplace's customer id, else e-mail, else phone); no
// personal data leaves it. A store's customer id is its own, so one person on two marketplaces counts twice.
public sealed record ReportCustomerView(int IdentifiedOrders, int UnidentifiedOrders, int UniqueCustomers, int RepeatCustomers, decimal? RepeatRate, decimal? OrdersPerCustomer);

public sealed record ReportInvoiceBucketView(string Key, string Label, int Packages, decimal Amount);

public sealed record ReportInvoicePlatformView(string PlatformCode, int Invoiced, int NotInvoiced, int Unknown, int Returned = 0, int OutsidePanel = 0);

// Packages of the period by invoice evidence: a panel invoice that was issued, a status set by hand, or the
// marketplace's own word; none of them is "Bilinmiyor". OUTSIDE_PANEL, only when there are any: uninvoiced packages of the
// stores whose "Fatura Takibi" is off.
public sealed record ReportInvoiceView(IReadOnlyList<ReportInvoiceBucketView> Buckets, IReadOnlyList<ReportInvoicePlatformView> Platforms);

// Available: the MAIN warehouse's available stock now (null: the variant has no stock record). DailyAverage: kept
// units / days of the period; DaysLeft: Available / DailyAverage.
public sealed record ReportStockRowView(Guid? VariantId, string Title, string Sku, decimal SoldQuantity, decimal? Available, decimal? DailyAverage, decimal? DaysLeft);

public sealed record ReportStockView(int PeriodDays, IReadOnlyList<ReportStockRowView> BestSellers, IReadOnlyList<ReportStockRowView> SoldOut);

public sealed record ReportChannelView(Guid Id, string PlatformCode, string DisplayName, bool IsTest);

// Real marketplace costs, read from the marketplace's own accounting (today Trendyol's current account statement of
// production stores), next to the estimates above, which keep their meaning. Source is "trendyol-finance" when the
// period has real records, else "estimate": then RealCostTotal and Commission are null and the lists are empty, never
// zeros. A record tied to an order counts in the period of the order; Trendyol's service fee and withholding tax invoices
// of a payment day are split over the orders of their payout and count with them. A record tied to no order of the
// period (advertising, penalties, a record of an order never imported, a fee invoice that names no payout) counts by its
// own date in Unlinked only; a fee invoice whose payout's lines are not read yet is in CoveredByEstimate instead (owner, 5 Nov 2026): it never enters Lines, Channels, Commission, Cargo,
// NetVat or RealCostTotal, so every profit figure carries only the costs of the period's own orders (their records, or
// the estimates when there is none). Amounts are what the seller was charged (debt - credit); a negative amount was
// paid back or credited (sales are negative).
// LastSyncedAt: the oldest last finished read among the report's Trendyol stores (null while one was never read);
// CoveredFrom/CoveredThrough: the dates every one of them has read. FinanceOrders: the period's Trendyol orders (not
// cancelled, TRY); SettledOrders: those with a settlement record (Trendyol writes them after delivery).
public sealed record ReportCostsView(
    string Source,
    DateTimeOffset? LastSyncedAt,
    DateTimeOffset? CoveredFrom,
    DateTimeOffset? CoveredThrough,
    int FinanceOrders,
    int SettledOrders,
    decimal? Coverage,
    decimal? RealCostTotal,
    ReportRealCommissionView? Commission,
    ReportCargoCostView? Cargo,
    IReadOnlyList<ReportCostLineView> Lines,
    IReadOnlyList<ReportCostChannelView> Channels,
    IReadOnlyList<ReportCostProductView> Products,
    ReportNetVatView? NetVat = null,
    IReadOnlyList<ReportUnlinkedCostView>? Unlinked = null,
    decimal UnlinkedTotal = 0m,
    // The service fee and withholding tax invoices dated in the period whose payout's lines are not read yet or that name
    // no payout: their orders carry the estimate of that fee, so they are taken off nowhere (each cost once), only listed
    // by category.
    IReadOnlyList<ReportUnlinkedCostView>? CoveredByEstimate = null);

// The records of the period's dates tied to no order of the period, by category (see ReportCostsView). IsCost: a
// deduction, added to UnlinkedTotal; a sale, return or discount of an order never imported is not.
public sealed record ReportUnlinkedCostView(string Category, string Label, bool IsCost, decimal Amount, int Records);

// The VAT the seller pays over the period's Trendyol orders, estimated: the VAT inside the domestic sales (a micro-export
// sale carries none) less the VAT inside the product cost (the entered cost taken as VAT-inclusive at the line's rate)
// and inside Trendyol's commission, cargo and platform service fee of the period's orders (20 %; the international
// service fee is VAT-free) and inside the period's advertising, entered with its VAT; the other records tied to no order
// (Unlinked) are left out. Net is what is left to pay; below zero
// it is VAT carried forward. UnknownCountryOrders: the orders whose country could not be read; their sales carry VAT as
// in Turkey (an unknown VAT is never 0), so the net VAT is an estimate while there are any.
public sealed record ReportNetVatView(decimal SalesVat, decimal ProductCostVat, decimal ExpenseVat, decimal Net, int UnknownCountryOrders = 0);

// One category (SALE, RETURN, DISCOUNT, COUPON, COMMISSION, CARGO, SERVICE_FEE, STOPPAGE, PENALTY, EARLY_PAYMENT,
// ADVERTISING, OTHER). IsCost: added to RealCostTotal (OTHER is not: an unrecognised record may go either way).
// COMMISSION is the commission of the settlement lines plus the commission corrections (Trendyol's commission invoice
// bills that same commission and is not added again); CARGO the lines of the cargo invoices. Amount = OrderLinked +
// Estimated. OrderLinked: the records tied to an order of the period (Records counts them); Estimated: what was
// estimated for the period's orders that have no record of the category (Trendyol's service fee and withholding tax,
// which its statement never ties to an order; its unbilled cargo and unsettled commission; the other platforms' fees). Trendyol: its own part of the line, given
// only when another platform's orders are in it too (Trendyol's statement table shows that part alone). TypedOrders: the orders estimated at
// the fee the shop typed for the store, given only when there are any: a typed 0 ₺ is an estimate too, though Estimated is then 0.
public sealed record ReportCostLineView(string Category, string Label, bool IsCost, decimal Amount, int Records, decimal OrderLinked, decimal Estimated = 0m,
    ReportCostShareView? Trendyol = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TypedOrders = null);
public sealed record ReportCostShareView(decimal Amount, int Records, decimal OrderLinked, decimal Estimated);

// The commission of the period's orders, real where Trendyol settled it: Real over the orders with settlement records
// (RealOrders), what the estimate said for those same orders, the estimate for every other order (all platforms), and
// Combined = Real + EstimatedForUnsettled. MissingOrders: the orders without a record whose commission is unknown (a
// line with no commission and no rate of its store in the period to estimate it at): left out of the estimate, so
// EstimatedForUnsettled and Combined are short of them (Shopify's lack of a commission is a known 0, not counted). TypedOrders: the orders
// without a record that took the rate the shop typed for the store, given only when there are any (a typed 0 % is an estimate too).
public sealed record ReportRealCommissionView(decimal Real, int RealOrders, decimal EstimatedForSettled, decimal EstimatedForUnsettled, decimal Combined, int MissingOrders = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TypedOrders = null);

// The cargo of the period's Trendyol orders. Trendyol bills cargo weeks after shipping, so a recent order
// often has no cargo invoice line yet. Real: the cargo invoice lines counted (BilledOrders of the period have one);
// UnbilledOrders: the period's Trendyol orders without one, estimated at the amount the shop typed for the store, else at
// its cargo tariff: the amount most shipping lines of its last 30 days were billed at (AveragePerOrder; SampleOrders billed
// orders behind it), else, in a store that never had a cargo invoice, at a starting amount (OwnStoreCosts). UnbilledReturns: the
// period's returned Trendyol orders without a return cargo line, whose return cargo is estimated at the same amount (as the order
// profit has it), none where the shop does not pay for returns. UnestimatedOrders: the orders of those whose cargo could not be
// estimated (their store has none of these): the estimate is short of them, so Estimated and Combined are partial while it is above 0.
// Estimated is null when no store has an amount; Combined = Real + PlatformReal + Estimated.
// PlatformOrders: the orders of the other platforms (Hepsiburada, n11, Pazarama, PTT AVM, Shopify). PlatformReal: the
// cargo the marketplace's own finance records charged PlatformBilledOrders of them (part of Combined, not of Real);
// PlatformEstimated: the rest's, from the platforms' tariffs (part of Estimated and Combined).
// DesiSources: of the orders costed from a tariff, how many had their parcel's desi from the marketplace's order (MARKETPLACE), the
// products' entered desi (MANUAL), the desi measured on billed Trendyol parcels (MEASURED) or a store-wide default
// (DEFAULT); MeasuredParcels: the billed parcels the measured desi was learned from.
// ReturnBilled / ReturnBilledOrders: the return cargo ("İade Kargo Bedeli") invoice lines of the period's Trendyol orders
// and how many orders they cover, part of Real. ReturnOperationFees / ReturnOperationRecords: Trendyol's "Yurtdışı
// Operasyon İade Bedeli" statement records dated in the period; they name no order, so they are counted by their date
// among the deductions tied to no order, never by an order's period.
// StoreCostsMissingOrders: the orders of an own store (Shopify) that entered no order costs, part of PlatformOrders: neither their
// cargo nor their payment fee is known, and every total is short of them.
public sealed record ReportCargoCostView(decimal Real, int BilledOrders, int UnbilledOrders, decimal? AveragePerOrder, int SampleOrders, decimal? Estimated, decimal Combined,
    int PlatformOrders = 0, decimal PlatformEstimated = 0m, ReportDesiSourcesView? DesiSources = null, int UnbilledReturns = 0, int UnestimatedOrders = 0,
    decimal ReturnBilled = 0m, int ReturnBilledOrders = 0, decimal ReturnOperationFees = 0m, int ReturnOperationRecords = 0,
    decimal PlatformReal = 0m, int PlatformBilledOrders = 0, int StoreCostsMissingOrders = 0)
{
    // What Trendyol's unbilled cargo was estimated with, in the words of the report's note; null when none could be. Not part of the answer.
    [JsonIgnore] public string? EstimateBasis { get; init; }
}

public sealed record ReportDesiSourcesView(int Marketplace, int Manual, int Measured, int Default, int MeasuredParcels);

// One store. RealCommission: its settled orders (a commission record tied to no order of the period is in Unlinked);
// EstimatedCommission: its other orders; Amounts: its real costs by category (commission apart); EstimatedCargo: the
// cargo of its orders not billed yet. Source: "trendyol-finance" for a store with records, else "estimate".
public sealed record ReportCostChannelView(Guid ConnectionId, string PlatformCode, string DisplayName, string Source, decimal RealCommission, decimal EstimatedCommission,
    IReadOnlyList<ReportCostAmountView> Amounts, decimal EstimatedCargo, decimal Total);

public sealed record ReportCostAmountView(string Category, decimal Amount);

// Records that carry a barcode found on a line of their order (the settlement lines). Cargo and fees belong to the
// order or the store and are not shared out to products.
public sealed record ReportCostProductView(Guid? VariantId, string Title, string Sku, string Barcode, decimal Commission, decimal Discount, decimal Coupon, int Records);

// Sipariş Kârlılık Analizi: each order of the period with what it leaves. Sort: date (default), amount, profit,
// profitOnCost or margin; Search matches the order number or a line's title, barcode or stock code.
public sealed record ReportOrderProfitQuery(DateOnly? From, DateOnly? To, IReadOnlyList<string>? PlatformCodes, string? Search, string? Sort, bool Descending, int Page, int PageSize);

// One charge of an order: Estimated when it is not the marketplace's own figure yet, Source where it comes from. Amount
// null: unknown (a Trendyol cargo with no invoice and no tariff to estimate it at), and so the order's profit.
public sealed record ReportOrderProfitCostView(string Key, string Label, decimal? Amount, bool Estimated, string? Source);

// One line: the kept units and their paid amount, the commission rate and amount the marketplace sent (null: none), the
// cost at the sale (else the variant's current one) and the VAT rate.
public sealed record ReportOrderProfitLineView(Guid? VariantId, Guid? ProductId, string Title, string? Barcode, string Sku, decimal Quantity, decimal ReturnedQuantity,
    decimal Amount, decimal? CommissionRate, decimal? Commission, decimal? CostPrice, decimal VatRate, string? ImageUrl = null, string? Options = null);

// Amount: what the customer kept paying (returned units out). Cost: the kept units' product cost (null when a line has
// none, and so Profit; Profit is null too when a charge is unknown). ProfitOnCost = Profit / Cost, Margin = Profit / Amount, in per cent. State: SOLD,
// PARTLY_RETURNED or RETURNED. MicroExport: an order of a storefront abroad.
public sealed record ReportOrderProfitView(Guid OrderId, string OrderNumber, string PlatformCode, string StoreName, string? StoreFront, bool MicroExport,
    DateTimeOffset OrderedAt, string State, decimal Amount, decimal? Cost, decimal? Profit, decimal? ProfitOnCost, decimal? Margin,
    IReadOnlyList<ReportOrderProfitCostView> Costs, IReadOnlyList<ReportOrderProfitLineView> Lines,
    // Product lines the panel could not read (UnreadableOrderLines): the order is marked, its Cost and Profit are unknown.
    int UnreadableLines = 0);

// A page of orders and the totals of every order the filter keeps. Amount: all of them. Profit, ProfitAmount (their
// amount) and Margin = Profit / ProfitAmount: only the ProfitOrders whose profit is known (Profit null when none is).
// MissingCost: orders with a line without a product cost; MissingCargo: orders whose cargo is unknown; MissingCommission:
// orders whose commission is unknown (no commission on a line and no rate of its store in the period).
public sealed record ReportOrderProfitPage(IReadOnlyList<ReportOrderProfitView> Items, int TotalCount, int Page, int PageSize, decimal Amount, decimal? Profit, int MissingCost,
    decimal ProfitAmount, int ProfitOrders, decimal? Margin, int MissingCargo, int MissingCommission = 0)
{
    /// <summary>Unified paging (API-GUVENLIK-8): the cursor of the next page, null on the last page.</summary>
    public string? NextCursor { get; init; }

    /// <summary>Unified paging: whether a page follows this one.</summary>
    public bool HasMore { get; init; }
}

// Stok raporu: the stock on hand now (one warehouse, MAIN) with its cost and its sale value, and how fast it sells. Stock is
// a point-in-time value; the period (From-To) only sets the sales used for the cover days. With platforms picked, only
// the variants with an active offer on one of their stores count. All money is VAT included, as the panel stores it.
// DeadByUnits: Ölü Stok's items chosen and ordered by their units instead of their capital (READONLY, CostProfitVisibility).
public sealed record ReportStockQuery(DateOnly? From, DateOnly? To, IReadOnlyList<string>? PlatformCodes, bool IncludeTest, bool DeadByUnits = false);

// Capital: on-hand units × cost of the variants with a cost (MissingCost* the others); Value: on-hand units × the panel
// price, as the product editor shows it (MissingPriceUnits have none); Profit and Margin over the units with both.
// LowStockProducts: stocked products a colour of which has half its sizes or more out of stock, as the product list
// counts them. SoldUnits: the period's units kept (sold less returned); CoverDays: the stock over the period's daily
// sales. Dead*: the stocked variants older than DeadDays with no unit kept in the last DeadDays days.
public sealed record ReportStockSummaryView(decimal Units, decimal AvailableUnits, int Products, int StockedProducts, int Variants, int StockedVariants, int EmptyVariants,
    int LowStockProducts, decimal Capital, decimal? CapitalExVat, int MissingCostVariants, decimal MissingCostUnits, decimal? Value, decimal PricedUnits,
    decimal MissingPriceUnits, decimal? Profit, decimal? Margin, decimal? ProfitOnCost, decimal SoldUnits, decimal? DailySales, decimal? CoverDays,
    int DeadVariants, decimal DeadUnits, decimal DeadCapital);

// One bucket of the stocked variants (a category, colour, size, price band or cover band). Value and PricedUnits at the
// panel prices; Capital over the variants with a cost.
public sealed record ReportStockGroupView(string Key, string Label, bool Known, int Products, int Variants, decimal Units, decimal Capital, decimal? Value,
    decimal PricedUnits, decimal CostedUnits, decimal SoldUnits, decimal? CoverDays);

// One store: its offers among the counted variants, the on-hand units of the variants it has an active offer for
// (ListedUnits) and of the stocked ones it has none for (UnlistedUnits), and the listed units at its own prices.
public sealed record ReportStockPlatformView(Guid ConnectionId, string PlatformCode, string StoreName, bool IsTest, int Offers, int ActiveOffers, decimal ListedUnits,
    decimal UnlistedUnits, decimal? Value, decimal PricedUnits, decimal? AveragePrice);

// A product (VariantId null) or a variant (Options "Siyah / L") with its stock, capital and value, the period's and the
// last DeadDays days' units kept and its cover days at the period's pace.
public sealed record ReportStockItemView(string Key, Guid ProductId, Guid? VariantId, string Title, string? Options, string? ModelCode, string Category, string? ImageUrl,
    decimal Units, decimal? Capital, decimal? Value, decimal SoldUnits, decimal RecentSoldUnits, decimal? CoverDays);

public sealed record ReportInventoryView(DateTimeOffset GeneratedAt, DateOnly From, DateOnly To, int PeriodDays, int DeadDays,
    ReportStockSummaryView Summary, IReadOnlyList<ReportStockPlatformView> Platforms, IReadOnlyList<ReportStockGroupView> Categories,
    IReadOnlyList<ReportStockGroupView> Colors, IReadOnlyList<ReportStockGroupView> Sizes, IReadOnlyList<ReportStockGroupView> PriceBands,
    IReadOnlyList<ReportStockGroupView> Cover, IReadOnlyList<ReportStockItemView> TopCapital, IReadOnlyList<ReportStockItemView> Dead,
    IReadOnlyList<ReportChannelView> Channels);

// Fiyat Hesapla's hints: what each store took of the owner's clothing sales over the last Days days (From-To, the
// tenant's calendar days), costed as the reports cost them (ReportOrderProfit). ClothingOnly false: clothing could not
// be told apart from the category tree, so every sale counts. MinimumOrders: fewer orders than this give no rate.
public sealed record PriceAssumptionsView(DateOnly From, DateOnly To, int Days, bool ClothingOnly, int MinimumOrders, IReadOnlyList<PriceAssumptionStoreView> Stores);

// One store. Orders and Sales: its clothing orders with something kept and a known commission, and their kept sale.
// CommissionRate: their commission ÷ their sale in %, VAT included as it is charged (null: fewer than MinimumOrders);
// CommissionRateBeforeVat: the same before the VAT a marketplace adds on top of its rate (Hepsiburada), else null;
// TakesCommission false: no marketplace commission (the own Shopify store). RealCommissionOrders: of Orders, those
// whose commission the marketplace's own record gave. Cargo: one parcel, VAT included (null: unknown), with its source
// ("invoice": the store's current tariff from its cargo invoices; "tariff": the most frequent amount the platform's
// 2026 tariff gives its clothing orders; "assumption": the own store's assumed cargo; "own": the amount the shop typed for
// the store; "start": the starting amount of a Trendyol store that has billed no cargo yet). ServiceFee (₺ per order) and
// ServiceFeeRate (% of the sale), VAT included, with their source ("tariff": the fee the reports cost; "own": typed by the
// shop; "records": the
// mean the marketplace's own records charged its billed clothing orders, ServiceFeeOrders of them);
// AzerbaijanServiceFee and InternationalServiceFeeRate: Trendyol's AZ storefront fee and its micro-export fee;
// PaymentFeeRate (%) and PaymentFeeFixed (₺): the own store's card fees.
public sealed record PriceAssumptionStoreView(Guid ConnectionId, string PlatformCode, string DisplayName, int Orders, decimal Sales,
    decimal? CommissionRate, decimal? CommissionRateBeforeVat, bool TakesCommission, int RealCommissionOrders,
    decimal? Cargo, string? CargoSource, decimal ServiceFee, decimal ServiceFeeRate, string ServiceFeeSource, int ServiceFeeOrders,
    decimal? AzerbaijanServiceFee, decimal? InternationalServiceFeeRate, decimal? PaymentFeeRate, decimal? PaymentFeeFixed);

// Stok's Tahmini Kâr: the real profit on cost (profit ÷ product cost, as the Raporlar account works it out) of each of the
// last Months whole months before the tenant's current one, oldest first; Rate null where it is unknown (no sale with an
// amount or no cost entered). The page averages the known ones.
public sealed record ReportProfitRateView(IReadOnlyList<ReportMonthProfitRateView> Months);

public sealed record ReportMonthProfitRateView(DateOnly From, DateOnly To, decimal? Rate);

public interface IReportsService
{
    Task<ServiceResult<ReportProfitRateView>> ProfitRateAsync(Guid tenantId, IReadOnlyList<string>? platformCodes, CancellationToken cancellationToken);
    Task<ServiceResult<PriceAssumptionsView>> PriceAssumptionsAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<ServiceResult<ReportSalesView>> SalesAsync(Guid tenantId, ReportSalesQuery query, CancellationToken cancellationToken);
    Task<ServiceResult<ReportOrderProfitPage>> OrderProfitabilityAsync(Guid tenantId, ReportOrderProfitQuery query, CancellationToken cancellationToken);
    Task<ServiceResult<ReportInventoryView>> StockAsync(Guid tenantId, ReportStockQuery query, CancellationToken cancellationToken);
}
