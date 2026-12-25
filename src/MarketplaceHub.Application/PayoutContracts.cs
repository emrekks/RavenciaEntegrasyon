namespace MarketplaceHub.Application;

// Hakediş: what the marketplaces will pay and have paid, from their own accounting records (Trendyol's current account
// statement and payouts, Pazarama's order payment agreements). Amounts are TRY. Nothing here is a marketplace balance:
// "expected" is the sum of the records not paid yet as they stand, an estimate until it matches the marketplace's screen.
public sealed record PayoutQuery(IReadOnlyList<string>? PlatformCodes, IReadOnlyList<Guid>? ConnectionIds, bool IncludeTest);

// The records of one group (a store's due day in a region, or one payout), or every record matching a search.
// Kind: the group's kind (PAYOUT_DAY, DUE_DAY, OVERDUE, PAID_DAY) when a day is asked; null takes the open ones.
public sealed record PayoutLinesQuery(Guid? ConnectionId, string? PayoutId, DateOnly? Day, string? Region, string? Search, int Page, string? Kind = null, int PageSize = 100);

// Expected: the balance, every record not paid yet (Trendyol's "Toplam Güncel Bakiye" is the same sum). Unknown: its
// part whose due day has passed with no payout seen yet (not "unpaid": Avrupa is paid about monthly, and a payout is
// read a day after it is made). EarlyPaymentsTaken: the early payments (Trendyol CashAdvance) of the last DaysBack days.
// PendingDelivery: the orders accepted or shipped but not delivered yet (what the customer paid, discounts off, as the
// marketplace reports it): not in the balance yet, they join a later payout once delivered. Trendyol's "Onaylanan/
// Kargolanan Sipariş Tutarı" is its Türkiye-Körfez region's figure (39,466.84 TL on 4 Nov 2026, to the kuruş).
public sealed record PayoutView(
    DateOnly Today,
    int DaysBack,
    decimal Expected,
    int ExpectedRecords,
    PayoutGroupView? Next,
    PayoutGroupView? LastPaid,
    decimal Unknown,
    int UnknownRecords,
    decimal EarlyPaymentsTaken,
    int EarlyPayments,
    IReadOnlyList<PayoutRegionView> Regions,
    IReadOnlyList<PayoutPlatformView> Platforms,
    IReadOnlyList<PayoutGroupView> Upcoming,
    IReadOnlyList<PayoutGroupView> Past,
    IReadOnlyList<PayoutCoverageView> Coverage,
    decimal PendingDelivery = 0,
    int PendingDeliveryOrders = 0,
    // Trendyol sales and returns a payout already paid whose records are not read yet (a payout is read a day after it is
    // made): out of Expected and the days to come, counted here so the page can say so.
    decimal PaidUnread = 0,
    int PaidUnreadRecords = 0,
    // The records not paid yet in another currency than the lira (a Hepsiburada USD record): never added to the lira
    // figures above, each currency's total shown apart.
    IReadOnlyList<PayoutCurrencyView>? OtherCurrencies = null);

// One currency's records not paid yet, apart from the lira balance.
public sealed record PayoutCurrencyView(string Currency, decimal Expected, int Records);

// Region: TR_GULF (Türkiye and the Gulf storefronts), EUROPE, AZ, UNKNOWN (a country no rule names).
public sealed record PayoutRegionView(string Region, decimal Expected, int Records, DateOnly? NextDay, decimal? NextAmount, decimal Unknown,
    decimal PendingDelivery = 0, int PendingDeliveryOrders = 0);

// One marketplace's balance (its records not paid yet), next payout and overdue part, as PayoutRegionView; the
// marketplaces' balances add up to PayoutView.Expected. Only the marketplaces whose payouts are read and that have a store.
public sealed record PayoutPlatformView(string PlatformCode, decimal Expected, int Records, DateOnly? NextDay, decimal? NextAmount, decimal Unknown,
    decimal PendingDelivery = 0, int PendingDeliveryOrders = 0);

// Kind PAYOUT_DAY: a store's open records expected on an estimated payout day in a region (Trendyol Türkiye-Körfez);
// DUE_DAY: on their due day (the other regions and marketplaces; Status EXPECTED, an estimate; for paid agreements and
// records of the other marketplaces: PAID_DAY, Status PAID); OVERDUE: past their due day with no payout day known (left out of the
// next payout). Region NONE: a marketplace that pays without regions. Kind PAYOUT: a payout the marketplace made (Status
// PAID); Amount is the marketplace's own figure, LinesAmount what the records it paid add up to (null when none was read
// yet). RegionName: as the marketplace named the payout's region.
// Estimates: on a Trendyol payout day to come, the deductions Trendyol takes off that payout but bills only the evening
// before it (cargo, platform service fee, international service fee, withholding tax), estimated from its records as
// Trendyol's own "Ödeme Özeti" estimates them; Amount is then the records less these, LinesAmount the records alone.
// Carried (PayoutView.Next only): what the store's earlier days to come that netted to nothing or less take off this
// payout (negative; null when none); Amount already holds it.
public sealed record PayoutGroupView(string Key, string Kind, Guid ConnectionId, string PlatformCode, string StoreName, string Region, string? RegionName,
    DateOnly Day, decimal Amount, decimal? LinesAmount, int Records, string Status, IReadOnlyList<PayoutEstimateView>? Estimates = null, decimal? Carried = null);

// One estimated deduction of a payout day to come. Kind CARGO (shipments), RETURN_CARGO, PLATFORM_FEE,
// INTERNATIONAL_FEE, STOPPAGE. Count: the packages (or records) it is for; Amount: what it takes off (positive);
// Rate: the tariff per package (null when the store's cargo tariff is not known: the cargo is then not taken off);
// Missing: the records left out of it for want of a figure (a sale without its VAT rate read).
public sealed record PayoutEstimateView(string Kind, int Count, decimal Amount, decimal? Rate, int Missing = 0);

// State READ: the store's records are read (LastSyncedAt: the last finished read); NOT_READ: not yet; NOT_SUPPORTED:
// the marketplace gives no payout records to read (or they are not read yet in this version).
public sealed record PayoutCoverageView(Guid ConnectionId, string PlatformCode, string StoreName, string State, DateTimeOffset? LastSyncedAt);

// One record. Net: what it adds to (or takes from) the payout. Status PAID, EXPECTED or UNKNOWN as in PayoutView.
// Barcode: the product the record is for; an order of two products has a sale (and a discount) for each.
public sealed record PayoutLineView(string ExternalId, Guid ConnectionId, string PlatformCode, string? TransactionType, string Category, DateTimeOffset TransactionDate,
    DateOnly? DueDay, string? OrderNumber, string? InvoiceNumber, string? Country, string Region, decimal Gross, decimal? Commission, decimal Net, string Status, string? PaymentOrderId, string? Barcode = null, string Currency = "TRY");

// Net: the lira records' sum; a record in another currency is listed with its currency but never added to it.
// Collected: on a paid day, the refunds Pazarama says it has collected (negative), listed among the items and counted in
// TotalCount but left out of Net, as which payout they came off is not known; null when the day has none.
public sealed record PayoutLinesPage(IReadOnlyList<PayoutLineView> Items, int TotalCount, int Page, int PageSize, decimal Net, decimal? Collected = null)
{
    /// <summary>Unified paging (API-GUVENLIK-8): the cursor of the next page, null on the last page.</summary>
    public string? NextCursor { get; init; }

    /// <summary>Unified paging: whether a page follows this one.</summary>
    public bool HasMore { get; init; }
}

public interface IPayoutsService
{
    Task<ServiceResult<PayoutView>> SummaryAsync(Guid tenantId, PayoutQuery query, CancellationToken cancellationToken);
    Task<ServiceResult<PayoutLinesPage>> LinesAsync(Guid tenantId, PayoutQuery scope, PayoutLinesQuery query, CancellationToken cancellationToken);
}
