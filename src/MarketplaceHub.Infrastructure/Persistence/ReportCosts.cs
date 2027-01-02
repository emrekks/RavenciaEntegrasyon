using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;

namespace MarketplaceHub.Infrastructure.Persistence;

// The accounting records the report reads (ReportsService.FinanceAsync): those tied to an order of the period and
// those of the period's dates that belong to no known order, the cargo invoice lines of the same, which cargo invoices
// have lines (their lines count instead of the invoice), each store's recent cargo per billed order and how far each
// store has been read.
internal sealed class ReportFinance(
    IReadOnlyList<ReportFinanceRow> rows,
    IReadOnlyList<ReportCargoItemRow> cargoItems,
    IReadOnlySet<(Guid ConnectionId, string Serial)> itemizedInvoices,
    IReadOnlyDictionary<Guid, MarketplaceFinanceSyncState?> states,
    IReadOnlyDictionary<Guid, ReportCargoSample>? cargoSamples = null,
    IReadOnlySet<Guid>? neverBilledCargo = null)
{
    public IReadOnlyList<ReportFinanceRow> Rows { get; } = rows;
    public IReadOnlyList<ReportCargoItemRow> CargoItems { get; } = cargoItems;
    public IReadOnlySet<(Guid ConnectionId, string Serial)> ItemizedInvoices { get; } = itemizedInvoices;
    // Every Trendyol production store of the report, with its read state (null: never read).
    public IReadOnlyDictionary<Guid, MarketplaceFinanceSyncState?> States { get; } = states;
    // By store: the shipping cargo billed per order over the cargo invoices of the 30 days before the period's end (60 when none was
    // dated then).
    public IReadOnlyDictionary<Guid, ReportCargoSample> CargoSamples { get; } = cargoSamples ?? new Dictionary<Guid, ReportCargoSample>();
    // A store whose statement is read and has never held a cargo invoice: its parcels start with OwnStoreCosts.StartingTrendyolCargo. A
    // store that had one, in any period, is not here: without a recent sample its cargo is unknown.
    public bool StartsCargo(Guid connectionId) => neverBilledCargo?.Contains(connectionId) == true && Read(connectionId);
    // A store whose statement has been read: a window of it covered, or a record or cargo line of it here.
    public bool Read(Guid connectionId) => States.TryGetValue(connectionId, out var state) && state?.CoveredThrough is not null || recorded.Contains(connectionId);
    private readonly HashSet<Guid> recorded = [.. rows.Select(row => row.ConnectionId), .. cargoItems.Select(item => item.ConnectionId)];
}

// Shipping cargo (return cargo apart) billed for Orders distinct orders, Amount in total.
internal sealed record ReportCargoSample(decimal Amount, int Orders)
{
    public decimal? PerOrder => Orders > 0 ? Amount / Orders : null;

    // An order not billed yet is costed at the store's current cargo tariff: the amount most of its recent shipping
    // lines were billed at (98.34 TL in Oct 2026), not their mean, which the odd heavier parcel and an old tariff
    // still inside the window pull away from what Trendyol bills a usual parcel now. Ties go to the dearer amount.
    public static ReportCargoSample? Tariff(IReadOnlyCollection<(decimal Amount, string? OrderNumber)> shipping)
    {
        if (shipping.Count == 0) return null;
        var tariff = shipping.GroupBy(line => line.Amount).OrderByDescending(group => group.Count()).ThenByDescending(group => group.Key).First().Key;
        var orders = shipping.Select(line => line.OrderNumber).Distinct(StringComparer.Ordinal).Count();
        return new(tariff * orders, orders);
    }
}

internal sealed class ReportFinanceRow
{
    public Guid ConnectionId { get; init; }
    public string Source { get; init; } = "";
    public string ExternalId { get; init; } = "";
    public string RequestedType { get; init; } = "";
    // Trendyol's name of the record ("Platform Hizmet Bedeli", "Uluslararası Hizmet Bedeli"…).
    public string? TransactionType { get; init; }
    public string Category { get; init; } = MarketplaceFinanceCategories.Other;
    public DateTimeOffset TransactionDate { get; init; }
    public string? OrderNumber { get; init; }
    public string? ShipmentPackageId { get; init; }
    public string? Barcode { get; init; }
    public decimal Debt { get; init; }
    public decimal Credit { get; init; }
    public decimal? CommissionAmount { get; init; }
    // The payout the record was paid in or taken from (Trendyol's paymentOrderId).
    public string? PaymentOrderId { get; init; }
    // A share of a per-sale fee invoice split over the orders of its payout (ReportFeeAllocation): the invoice's id.
    public string? AllocatedFrom { get; init; }
}

internal sealed class ReportCargoItemRow
{
    public Guid ConnectionId { get; init; }
    public string InvoiceSerialNumber { get; init; } = "";
    public string? OrderNumber { get; init; }
    public string? ShipmentPackageType { get; init; }
    public decimal Amount { get; init; }

    // "İade Kargo Bedeli": the cargo of a return; "Gönderi Kargo Bedeli": of the shipment.
    public bool IsReturn => TrendyolFinanceCategorizer.Fold(ShipmentPackageType).Contains("iade", StringComparison.Ordinal);
}

internal static class ReportCosts
{
    public const string FinanceSource = "trendyol-finance";
    public const string EstimateSource = "estimate";
    private const int ProductCount = 50;
    // Trendyol charges these per order but writes them to the statement only when it settles the order, so for an order
    // without a settlement record they are estimated: the platform service fee (10.99 TL + 20 % VAT; 10.99 TL without VAT
    // on the Azerbaijan storefront, billed by Trendyol's AZ company), the international service fee of a micro-export
    // order (6 % of its sale; 24 Oct 2026: 34.22 TL on a 570.34 TL Greek order) and the e-commerce withholding tax (Law
    // 7524: 1 % of the sale without its VAT). Trendyol withholds the tax on the micro-export storefronts too: live, every
    // Avrupa and Türkiye-Körfez payout of Oct-Nov 2026 carried 0.855-0.886 % of all its sales, Bulgarian, Greek, Romanian
    // and Gulf ones included; the Azerbaijan payouts carried none.
    internal const decimal PlatformServiceFeePerOrder = 13.19m;
    // A "Bugün Kargoda" package handed to the carrier on its order day pays 4.99 TL + VAT instead. Which package pays which
    // fee is decided in one place, TrendyolPlatformFee.
    internal const decimal SameDayPlatformServiceFeePerOrder = 5.99m;
    internal const decimal AzerbaijanServiceFeePerOrder = 10.99m;
    internal const decimal InternationalServiceFeeRate = 0.06m;
    internal const decimal StoppageRate = 0.01m;
    internal const string Azerbaijan = "AZ";

    // A Trendyol order's estimated platform service fee, the part of it that carries VAT, and the base of its withholding tax: its kept
    // sale without VAT, a cross-border one's whole kept sale (it carries no VAT to take out; live, to the kuruş on seven payouts that held
    // both), none on the Azerbaijan storefront. The payout's estimate takes the same bases (PayoutBuilder.Estimate).
    // own: what the shop typed for the store, whose service fee then takes the place of the panel's.
    internal static decimal TrendyolServiceFee(ReportBuilder.OrderFact order, OwnStoreCosts own) =>
        TrendyolPlatformFee.PerOrder(order.PackageFees, order.Country == Azerbaijan, own.ServiceFee)
        + (ReportBuckets.Abroad(order.Country) ? order.Kept * InternationalServiceFeeRate : 0m);
    internal static decimal TrendyolVatFee(ReportBuilder.OrderFact order, OwnStoreCosts own) =>
        order.Country == Azerbaijan ? 0m : TrendyolPlatformFee.PerOrder(order.PackageFees, typed: own.ServiceFee);
    internal static decimal TrendyolStoppageBase(ReportBuilder.OrderFact order) => order.Country == Azerbaijan ? 0m
        : ReportBuckets.Abroad(order.Country) ? order.Lines.Sum(line => line.KeptAmount) : order.Lines.Sum(VatFree);

    // Whether Trendyol will bill the order's way back: something came back, the shop pays for returns, it did not go abroad (Trendyol bills
    // no parcel for a cross-border return, but its "Yurtdışı Operasyon Iade Bedeli", counted by its date) and it reached the customer.
    internal static bool OwesReturnCargo(ReportBuilder.OrderFact order, OwnStoreCosts own) => order.Back > 0 && own.PaysReturn && !ReportBuckets.Abroad(order.Country)
        && !NeverDelivered(order.Order.DerivedStatus, order.Lines.Where(line => line.Active > 0).Select(line => line.Row.RawStatus));

    // A parcel the carrier could not deliver and brought back (the order is RETURNED, every line UnDeliveredAndReturned): Trendyol bills its
    // way out alone. Live, Aug-Dec 2026: none of the 10 whose shipment is billed has a return cargo line, 49 to 117 days on, and all 397
    // delivered and returned orders have one within 36 days. A return cargo line that does come is counted like any other.
    internal static bool NeverDelivered(string? derivedStatus, IEnumerable<string?> keptLineStatuses)
    {
        var statuses = derivedStatus == "RETURNED" ? keptLineStatuses.ToList() : [];
        return statuses.Count > 0 && statuses.All(status => status?.Trim().ToUpperInvariant() == OrderQueryService.UndeliveredAndReturnedRawStatus);
    }

    // A service fee record that carries Turkish VAT: not the international fee, not one of Trendyol's Azerbaijan company.
    internal static bool CarriesVat(ReportFinanceRow row) =>
        !IsInternationalFee(row) && !TrendyolFinanceCategorizer.Fold(row.TransactionType).StartsWith("az-", StringComparison.Ordinal);
    // The VAT inside Trendyol's invoices (commission, cargo, service fee, advertising).
    internal const decimal ExpenseVatRate = 20m;

    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        [MarketplaceFinanceCategories.Sale] = "Satış",
        [MarketplaceFinanceCategories.Return] = "İade",
        [MarketplaceFinanceCategories.Discount] = "İndirim",
        [MarketplaceFinanceCategories.Coupon] = "Kupon",
        [MarketplaceFinanceCategories.Commission] = "Komisyon",
        [MarketplaceFinanceCategories.Cargo] = "Kargo",
        [MarketplaceFinanceCategories.ServiceFee] = "Platform hizmet bedeli",
        [MarketplaceFinanceCategories.PaymentFee] = "Ödeme komisyonu",
        [MarketplaceFinanceCategories.Stoppage] = "Stopaj",
        [MarketplaceFinanceCategories.Penalty] = "Ceza",
        [MarketplaceFinanceCategories.EarlyPayment] = "Erken ödeme",
        [MarketplaceFinanceCategories.Advertising] = "Reklam",
        [MarketplaceFinanceCategories.OtherDeduction] = "Diğer kesinti",
        [MarketplaceFinanceCategories.Other] = "Diğer"
    };

    public static ReportCostsView Build(ReportInput input, IReadOnlyList<ReportBuilder.OrderFact> orders)
    {
        var finance = input.Finance;
        // An order without an amount or a return (its price has not come yet) is not costed, as on the other platforms
        // (below) and in the order profit (ReportOrderProfit): its fees and cargo would weigh on no sale.
        var financeOrders = orders.Where(order => IsFinanceStore(input, order.Order.ConnectionId) && order.Currency == "TRY" && (order.Amount > 0 || order.Back > 0)).ToList();
        var states = finance?.States ?? new Dictionary<Guid, MarketplaceFinanceSyncState?>();
        var lastSynced = states.Count == 0 || states.Values.Any(state => state?.LastSyncedAt is null) ? null : states.Values.Min(state => state!.LastSyncedAt);
        var coveredFrom = states.Count == 0 || states.Values.Any(state => state?.CoveredFrom is null) ? null : states.Values.Max(state => state!.CoveredFrom);
        var coveredThrough = states.Count == 0 || states.Values.Any(state => state?.CoveredThrough is null) ? null : states.Values.Min(state => state!.CoveredThrough);
        // A store whose statement has been read is costed even before Trendyol wrote a record of the period (yesterday's
        // orders): everything is then estimated from its own history.
        // An order without an amount (its sale is not counted either) is not costed: its cargo would weigh on no sale.
        var platformOrders = orders.Where(order => order.Currency == "TRY" && order.Amount > 0 && ReportPlatformCosts.Covers(order.PlatformCode)).ToList();
        var read = finance is not null && (finance.Rows.Count > 0 || finance.CargoItems.Count > 0 || finance.States.Values.Any(state => state?.CoveredThrough is not null));
        if (!read && platformOrders.Count == 0)
            return new(EstimateSource, lastSynced, coveredFrom, coveredThrough, financeOrders.Count, 0, null, null, null, null, [], [], [], Unlinked: []);
        finance ??= new ReportFinance([], [], new HashSet<(Guid, string)>(), new Dictionary<Guid, MarketplaceFinanceSyncState?>());
        // A Trendyol store whose statement is not read is not costed from it (its fees stay unknown), store by store (C-10,
        // 25 Nov 2026: one flag for all stores costed an unread store as read while another one was, and left every
        // Trendyol order's sales VAT out while none was). An unread store's orders still count in the net VAT: their sales
        // and product cost VAT and their estimated commission's VAT; their cargo and service fee VAT is missing (a note).
        var unreadOrders = financeOrders.Where(order => !StoreRead(finance, order.Order.ConnectionId)).ToList();
        financeOrders = financeOrders.Where(order => StoreRead(finance, order.Order.ConnectionId)).ToList();
        // A line without a commission (none on the line) is estimated at its store's rate over the period's lines that
        // have one, as the order profit is (ReportOrderProfit), so the commission is not left short. With no rate at all
        // its commission is unknown: it adds nothing to the estimate and its order is counted (MissingOrders), never
        // taken as a commission of 0.
        var commissionRates = StoreCommissionRates(orders);
        var tally = new CostTally(input, orders, finance, financeOrders, unreadOrders, platformOrders, commissionRates);
        tally.TallyRecords();
        var (cargoView, estimatedCargo, platformVatFees) = tally.CostCargo();
        tally.EstimateTrendyolFees();
        return tally.View(cargoView, estimatedCargo, platformVatFees, read, lastSynced, coveredFrom, coveredThrough);
    }

    // The state Build fills stage by stage for one period (records by order or by date, real commission, cargo billed),
    // each stage one part of the former single method, run in the same order.
    private sealed class CostTally(ReportInput input, IReadOnlyList<ReportBuilder.OrderFact> orders, ReportFinance finance, List<ReportBuilder.OrderFact> financeOrders,
        List<ReportBuilder.OrderFact> unreadOrders, List<ReportBuilder.OrderFact> platformOrders, Dictionary<Guid, decimal?> commissionRates)
    {
        // The costs of the period's orders: their own records and, where there is none, the estimates.
        private readonly Dictionary<string, LineTotal> lines = new(StringComparer.Ordinal);
        private LineTotal Line(string category) => lines.TryGetValue(category, out var total) ? total : lines[category] = new();
        // The other platforms' part of those lines: Trendyol's statement table leaves it out.
        private readonly Dictionary<string, LineTotal> platformLines = new(StringComparer.Ordinal);
        private LineTotal PlatformLine(string category) => platformLines.TryGetValue(category, out var total) ? total : platformLines[category] = new();
        // The records of the period's dates tied to no order of the period (advertising, a penalty, a record of an order
        // never imported): kept apart from the period's orders' costs (5 Nov 2026 they turned the day's +4,922 TL order profit
        // into a 633 TL loss); the panel takes their total off the net profit in a line of its own after the product cost
        // (owner, 5 Nov 2026: every expense is off Net Kâr), and never off a single order's profit. The service fee and withholding tax invoices of a read payout are split over its orders
        // (ReportFeeAllocation) and count with those orders, in their period.
        private readonly Dictionary<string, LineTotal> unlinked = new(StringComparer.Ordinal);
        private LineTotal Unlinked(string category) => unlinked.TryGetValue(category, out var total) ? total : unlinked[category] = new();
        // A service fee or withholding tax invoice of a payout whose lines are not read yet (Trendyol gives them a day after
        // paying): it is not split, and every order it pays carries that fee's estimate in its own period until its share
        // replaces it. Taking the invoice off as well charged the fee twice for that day (5 Nov 2026: 448.01 TL of
        // withholding tax and 986.86 TL of service fee on top of their orders' estimates); every cost counts once, so it
        // is listed as covered by the estimate and taken off nowhere. So is one that names no payout at all: it can never
        // be split, so the orders it billed keep their estimate for good, and taking it off too charged them twice.
        private readonly Dictionary<string, LineTotal> covered = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, decimal> realCommission = new();
        private readonly HashSet<Guid> settled = new();
        // The orders whose return Trendyol's statement recorded (ReportCommissionRefunds).
        private readonly HashSet<Guid> returnRecorded = new();
        // The period's orders with a service fee or withholding tax record of their own (a share of their payout's
        // invoice, ReportFeeAllocation), whose fee is then not estimated, and the VAT-bearing service fee of those records.
        private readonly HashSet<(Guid Order, string Category)> linkedFees = new();
        private decimal linkedDomesticFees;
        private readonly Dictionary<(Guid ConnectionId, string Category), decimal> channelCosts = new();
        private readonly HashSet<Guid> financeStores = new();
        private readonly Dictionary<string, ProductTotal> products = new(StringComparer.Ordinal);
        private decimal Estimated(ReportBuilder.OrderFact order) => order.Lines.Sum(line => LineCommission(line, order.PlatformCode, commissionRates.GetValueOrDefault(order.Order.ConnectionId)) ?? 0m);
        private bool CommissionUnknown(ReportBuilder.OrderFact order) => order.Lines.Any(line => LineCommission(line, order.PlatformCode, commissionRates.GetValueOrDefault(order.Order.ConnectionId)) is null);

        // The period's orders whose shipping cargo, and whose return cargo, has been billed (each way apart, as the order
        // profit has it, ReportOrderProfit).
        private readonly HashSet<Guid> billed = new();
        private readonly HashSet<Guid> returnBilled = new();
        // The return cargo billed for the period's orders, and Trendyol's return operation fees dated in the period.
        private decimal returnCargo, returnOperationFees;
        private int returnOperationRecords;

        public void TallyRecords()
        {
            // The period's orders (any status) by store and order number; a record of another period's order is not here.
            var periodOrders = input.Orders.GroupBy(order => (order.ConnectionId, order.OrderNumber)).ToDictionary(group => group.Key, group => group.First().Id);
            Guid? OrderOf(Guid connectionId, string? orderNumber) =>
                orderNumber is not null && periodOrders.TryGetValue((connectionId, orderNumber), out var id) ? id : null;
            var linesByOrder = orders.ToDictionary(order => order.Order.Id, order => order.Lines);
            foreach (var row in finance.Rows)
            {
                // A cargo invoice whose lines were read counts through its lines (below), not as a whole.
                if (TrendyolFinanceCategorizer.IsCargoInvoice(row.Source, row.RequestedType, row.Category) && finance.ItemizedInvoices.Contains((row.ConnectionId, row.ExternalId)))
                    continue;
                financeStores.Add(row.ConnectionId);
                // Trendyol's commission invoice bills the commission its settlement lines already carry (over 90 days of one
                // store: 258,470 TL of invoices against 251,482 TL of settled commission); counting it would charge it twice.
                if (IsCommissionInvoice(row)) continue;
                var orderId = OrderOf(row.ConnectionId, row.OrderNumber);
                // A row stored as OTHER that is a charge (an unrecognised deduction invoice) counts as one.
                var category = TrendyolFinanceCategorizer.Charged(row.Source, row.RequestedType, row.Category, row.Debt, row.Credit);
                var amount = TrendyolFinanceCategorizer.NetCost(row.Debt, row.Credit);

                // Settlement lines carry their commission; a commission invoice of the other financials is charged as a whole.
                var commission = row.Source == TrendyolFinanceRequestContract.Settlements
                    ? TrendyolFinanceCategorizer.CommissionCost(row.RequestedType, row.CommissionAmount, row.Debt, row.Credit)
                    : category == MarketplaceFinanceCategories.Commission ? amount : 0m;
                var charged = commission != 0m || category == MarketplaceFinanceCategories.Commission;
                if (orderId is not { } order)
                {
                    // Trendyol's return operation fee of a cross-border order names no order: it is counted by its date.
                    if (IsReturnOperationFee(row)) { returnOperationFees += amount; returnOperationRecords++; }
                    if (ReportFeeAllocation.IsFeeInvoice(row))
                    {
                        (covered.TryGetValue(category, out var line) ? line : covered[category] = new()).Add(amount);
                        continue;
                    }
                    if (category != MarketplaceFinanceCategories.Commission) Unlinked(category).Add(amount);
                    if (charged) Unlinked(MarketplaceFinanceCategories.Commission).Add(commission);
                    continue;
                }

                if (row.Source == TrendyolFinanceRequestContract.Settlements) settled.Add(order);
                if (ReportCommissionRefunds.IsReturn(row)) returnRecorded.Add(order);
                if (category != MarketplaceFinanceCategories.Commission) Line(category).Add(amount);
                if (charged)
                {
                    Line(MarketplaceFinanceCategories.Commission).Add(commission);
                    realCommission[order] = realCommission.GetValueOrDefault(order) + commission;
                }
                else if (TrendyolFinanceCategorizer.IsCost(category))
                {
                    var key = (row.ConnectionId, category);
                    channelCosts[key] = channelCosts.GetValueOrDefault(key) + amount;
                    if (category is MarketplaceFinanceCategories.ServiceFee or MarketplaceFinanceCategories.Stoppage) linkedFees.Add((order, category));
                    // A cargo invoice read as a whole that names the order bills its shipment.
                    if (category == MarketplaceFinanceCategories.Cargo) billed.Add(order);
                }
                if (row.Category == MarketplaceFinanceCategories.ServiceFee && CarriesVat(row)) linkedDomesticFees += amount;

                // By product: a record whose barcode is on a line of its order.
                if (!string.IsNullOrWhiteSpace(row.Barcode) && linesByOrder.TryGetValue(order, out var orderLines)
                    && orderLines.FirstOrDefault(line => string.Equals(line.Row.Barcode?.Trim(), row.Barcode.Trim(), StringComparison.Ordinal)) is { } matched)
                {
                    var productKey = matched.Row.VariantId?.ToString("D") ?? $"barcode:{row.Barcode.Trim()}";
                    if (!products.TryGetValue(productKey, out var product)) products[productKey] = product = new(matched.Row, row.Barcode.Trim());
                    product.Records++;
                    product.Commission += commission;
                    if (category == MarketplaceFinanceCategories.Discount) product.Discount += amount;
                    if (category == MarketplaceFinanceCategories.Coupon) product.Coupon += amount;
                }
            }
            foreach (var item in finance.CargoItems)
            {
                financeStores.Add(item.ConnectionId);
                // A cargo line of no order of the period (an order never imported, an invoice read as a whole) is shown apart.
                if (OrderOf(item.ConnectionId, item.OrderNumber) is not { } cargoOrder)
                {
                    Unlinked(MarketplaceFinanceCategories.Cargo).Add(item.Amount);
                    continue;
                }
                if (item.IsReturn) { returnBilled.Add(cargoOrder); returnCargo += item.Amount; } else billed.Add(cargoOrder);
                Line(MarketplaceFinanceCategories.Cargo).Add(item.Amount);
                var key = (item.ConnectionId, MarketplaceFinanceCategories.Cargo);
                channelCosts[key] = channelCosts.GetValueOrDefault(key) + item.Amount;
            }
        }

        public (ReportCargoCostView CargoView, Dictionary<Guid, decimal> EstimatedCargo, decimal PlatformVatFees) CostCargo()
        {
            // The period's Trendyol cargo not billed yet, at the store's amount (OwnStoreCosts.TrendyolCargo: typed, else its cargo
            // tariff, else a never billed store's starting amount), each way as the order profit costs it (ReportOrderProfit): the
            // shipment of an order without a shipping cargo line, and the return of an order that went back without a return cargo
            // line, where Trendyol bills one (OwesReturnCargo). A store without any of them (no cargo billed in the 60 days
            // before the period's end) leaves its orders' cargo unknown: they are counted (UnestimatedOrders) and the estimate is
            // short of them, never costed at 0 as if complete.
            var unbilledShipments = financeOrders.Where(order => !billed.Contains(order.Order.Id)).ToList();
            var unbilledReturns = financeOrders.Where(order => !returnBilled.Contains(order.Order.Id) && OwesReturnCargo(order, input.Own(order.Order.ConnectionId))).ToList();
            var estimatedCargo = new Dictionary<Guid, decimal>();
            // Every estimate is rounded to kuruş per order before it is summed, as the order profit shows it: the two pages agree.
            foreach (var storeId in unbilledShipments.Concat(unbilledReturns).Select(order => order.Order.ConnectionId).Distinct())
                if (input.Own(storeId).TrendyolCargo(finance.CargoSamples.GetValueOrDefault(storeId)?.PerOrder, finance.StartsCargo(storeId)) is { } perOrder)
                    estimatedCargo[storeId] = unbilledShipments.Concat(unbilledReturns).Where(order => order.Order.ConnectionId == storeId)
                        .GroupBy(order => order.Order.Id).Sum(ways => MoneyRounding.Round(ways.Count() * perOrder));
            var unestimatedOrders = unbilledShipments.Concat(unbilledReturns).Where(order => !estimatedCargo.ContainsKey(order.Order.ConnectionId))
                .Select(order => order.Order.Id).Distinct().Count();
            var samples = finance.CargoSamples.Where(sample => financeOrders.Any(order => order.Order.ConnectionId == sample.Key) && sample.Value.Orders > 0).Select(sample => sample.Value).ToList();
            var sampleOrders = samples.Sum(sample => sample.Orders);
            var realCargo = MoneyRounding.Round(lines.TryGetValue(MarketplaceFinanceCategories.Cargo, out var cargoLine) ? cargoLine.Amount : 0m);
            decimal? cargoEstimate = unbilledShipments.Count + unbilledReturns.Count == 0 ? 0m : estimatedCargo.Count > 0 ? estimatedCargo.Values.Sum() : null;
            var estimatedStores = estimatedCargo.Keys.ToList();
            // The statement table's line holds the estimate too; the profit takes the cargo from the view below, never from the line.
            if (cargoEstimate is > 0m) Line(MarketplaceFinanceCategories.Cargo).Estimate(cargoEstimate.Value);

            // The other platforms' orders: what their finance records charged, else their tariffs (ReportPlatformOrderCost).
            var carriers = Carriers(input);
            decimal platformCargo = 0m, platformReal = 0m, platformVatFees = 0m;
            var (platformBilled, storeCostsMissing, typedCargo) = (0, 0, 0);
            var desiSources = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var order in platformOrders)
            {
                var costed = ReportPlatformOrderCost.Of(input, order, carriers);
                var (cost, chargedReal) = (costed.Cost, costed.Real);
                // An own store that entered no costs is not costed at 0: its orders are counted and the totals are short of them.
                if (costed.StoreCostsMissing)
                {
                    storeCostsMissing++;
                    financeStores.Add(order.Order.ConnectionId);
                    continue;
                }
                // Shopify's own fees (iyzico's BSMV, Shopify's dollar invoice) carry no VAT to deduct. The VAT base is the unrounded
                // fee, as the order profit's is.
                if (order.PlatformCode != PlatformCodes.Shopify) platformVatFees += cost.ServiceFee;
                cost = new(MoneyRounding.Round(cost.Cargo), MoneyRounding.Round(cost.ServiceFee), MoneyRounding.Round(cost.Stoppage), MoneyRounding.Round(cost.PaymentFee));
                var store = order.Order.ConnectionId;
                void Count(string category, decimal amount, bool isReal)
                {
                    foreach (var line in new[] { Line(category), PlatformLine(category) })
                        if (isReal) line.Add(amount); else line.Estimate(amount);
                }
                Count(MarketplaceFinanceCategories.ServiceFee, cost.ServiceFee, chargedReal.ServiceFee is not null);
                Count(MarketplaceFinanceCategories.Stoppage, cost.Stoppage, chargedReal.Stoppage is not null);
                Count(MarketplaceFinanceCategories.PaymentFee, cost.PaymentFee, false);
                if (chargedReal.ServiceFee is null && input.Own(store).TypedFee) Line(MarketplaceFinanceCategories.ServiceFee).Typed++;
                foreach (var (category, amount) in new[] { (MarketplaceFinanceCategories.ServiceFee, cost.ServiceFee), (MarketplaceFinanceCategories.Stoppage, cost.Stoppage), (MarketplaceFinanceCategories.PaymentFee, cost.PaymentFee) })
                    if (amount != 0m) channelCosts[(store, category)] = channelCosts.GetValueOrDefault((store, category)) + amount;
                if (chargedReal.Cargo is not null)
                {
                    Count(MarketplaceFinanceCategories.Cargo, cost.Cargo, true);
                    channelCosts[(store, MarketplaceFinanceCategories.Cargo)] = channelCosts.GetValueOrDefault((store, MarketplaceFinanceCategories.Cargo)) + cost.Cargo;
                    platformReal += cost.Cargo;
                    platformBilled++;
                }
                else
                {
                    // A typed amount asks no desi.
                    if (costed.TypedCargo) typedCargo++; else desiSources[costed.DesiSource] = desiSources.GetValueOrDefault(costed.DesiSource) + 1;
                    estimatedCargo[store] = estimatedCargo.GetValueOrDefault(store) + cost.Cargo;
                    platformCargo += cost.Cargo;
                }
                financeStores.Add(store);
            }
            foreach (var category in new[] { MarketplaceFinanceCategories.ServiceFee, MarketplaceFinanceCategories.Stoppage, MarketplaceFinanceCategories.PaymentFee })
                if (lines.TryGetValue(category, out var empty) && empty is { Amount: 0m, Records: 0, Typed: 0 }) lines.Remove(category);
            platformCargo = MoneyRounding.Round(platformCargo);
            foreach (var store in estimatedCargo.Keys.ToList()) estimatedCargo[store] = MoneyRounding.Round(estimatedCargo[store]);
            var allEstimated = (cargoEstimate ?? 0m) + platformCargo;
            decimal? average = sampleOrders > 0 ? MoneyRounding.Round(samples.Sum(sample => sample.Amount) / sampleOrders) : null;
            var cargoView = new ReportCargoCostView(realCargo, financeOrders.Count(order => billed.Contains(order.Order.Id)), unbilledShipments.Count,
                average, sampleOrders,
                cargoEstimate is null && platformOrders.Count == 0 ? null : allEstimated, realCargo + platformReal + allEstimated, platformOrders.Count, platformCargo,
                platformOrders.Count == platformBilled + storeCostsMissing + typedCargo ? null : new ReportDesiSourcesView(
                    desiSources.GetValueOrDefault(ReportParcelDesi.Marketplace), desiSources.GetValueOrDefault(ReportParcelDesi.Manual),
                    desiSources.GetValueOrDefault(ReportParcelDesi.Measured), desiSources.GetValueOrDefault(ReportParcelDesi.Default), (input.Desi ?? ReportDesiInput.None).Learned.Parcels),
                unbilledReturns.Count, unestimatedOrders,
                MoneyRounding.Round(returnCargo), financeOrders.Count(order => returnBilled.Contains(order.Order.Id)), MoneyRounding.Round(returnOperationFees), returnOperationRecords, platformReal, platformBilled, storeCostsMissing)
            { EstimateBasis = estimatedStores.Count == 0 ? null : OwnStoreCostTexts.TrendyolCargoBasis(input, estimatedStores, average, sampleOrders) };
            return (cargoView, estimatedCargo, platformVatFees);
        }

        public void EstimateTrendyolFees()
        {
            // The service fees and the withholding tax of the period's Trendyol orders. Trendyol bills them on invoices of a
            // payment day tied to no order (those are in Unlinked, by their date), so every order without a record of its own
            // is estimated, settled or not; the old invoices and these estimates are never added together.
            foreach (var store in financeOrders.GroupBy(order => order.Order.ConnectionId))
            {
                var feeOrders = store.Where(order => !linkedFees.Contains((order.Order.Id, MarketplaceFinanceCategories.ServiceFee))).ToList();
                var taxOrders = store.Where(order => !linkedFees.Contains((order.Order.Id, MarketplaceFinanceCategories.Stoppage))).ToList();
                if (feeOrders.Count == 0 && taxOrders.Count == 0) continue;
                var serviceFee = feeOrders.Sum(order => MoneyRounding.Round(TrendyolServiceFee(order, input.Own(store.Key))));
                var stoppage = taxOrders.Sum(order => MoneyRounding.Round(TrendyolStoppageBase(order) * StoppageRate));
                Line(MarketplaceFinanceCategories.ServiceFee).Estimate(serviceFee);
                if (input.Own(store.Key).TypedFee) Line(MarketplaceFinanceCategories.ServiceFee).Typed += feeOrders.Count;
                Line(MarketplaceFinanceCategories.Stoppage).Estimate(stoppage);
                channelCosts[(store.Key, MarketplaceFinanceCategories.ServiceFee)] = channelCosts.GetValueOrDefault((store.Key, MarketplaceFinanceCategories.ServiceFee)) + serviceFee;
                channelCosts[(store.Key, MarketplaceFinanceCategories.Stoppage)] = channelCosts.GetValueOrDefault((store.Key, MarketplaceFinanceCategories.Stoppage)) + stoppage;
                financeStores.Add(store.Key);
            }
        }

        // Null when the whole line is Trendyol's.
        private ReportCostShareView? TrendyolPart(string category)
        {
            if (!platformLines.TryGetValue(category, out var others) || (others.Amount == 0m && others.Records == 0)) return null;
            var line = lines[category];
            return new(MoneyRounding.Round(line.Amount - others.Amount), line.Records - others.Records, MoneyRounding.Round(line.Linked - others.Linked), MoneyRounding.Round(line.Estimated - others.Estimated));
        }

        public ReportCostsView View(ReportCargoCostView cargoView, Dictionary<Guid, decimal> estimatedCargo, decimal platformVatFees, bool read,
            DateTimeOffset? lastSynced, DateTimeOffset? coveredFrom, DateTimeOffset? coveredThrough)
        {
            // The commission is real where the marketplace's own record charged it: Trendyol's settled orders (above) and the
            // Hepsiburada, n11 and Pazarama orders whose finance records were read (their lines carry it, ReportBuilder.Facts);
            // the rest is estimated.
            // A settled order whose accepted return the statement does not show yet counts as an estimate: its commission for the part still sold.
            bool Awaited(ReportBuilder.OrderFact order) => order.RefundAwaited && settled.Contains(order.Order.Id) && !returnRecorded.Contains(order.Order.Id);
            bool Settled(ReportBuilder.OrderFact order) => settled.Contains(order.Order.Id) && !Awaited(order);
            bool Real(ReportBuilder.OrderFact order) => Settled(order) || order.RealCommission;
            decimal Expected(ReportBuilder.OrderFact order) => Awaited(order)
                ? MoneyRounding.Round(realCommission.GetValueOrDefault(order.Order.Id) * ReportCommissionRefunds.KeptShare(order.Lines)) : Estimated(order);
            decimal RealAmount(ReportBuilder.OrderFact order) => settled.Contains(order.Order.Id) ? realCommission.GetValueOrDefault(order.Order.Id) : Estimated(order);
            var settledFacts = orders.Where(Settled).ToList();
            var realFacts = orders.Where(Real).ToList();
            var trendyolReal = MoneyRounding.Round(settledFacts.Sum(order => realCommission.GetValueOrDefault(order.Order.Id)));
            var real = MoneyRounding.Round(realFacts.Sum(RealAmount));
            var estimatedSettled = MoneyRounding.Round(realFacts.Sum(order => settled.Contains(order.Order.Id) ? Estimated(order) : order.EstimatedCommission ?? 0m));
            var estimatedOther = MoneyRounding.Round(orders.Where(order => !Real(order)).Sum(Expected));
            var commissionView = new ReportRealCommissionView(real, realFacts.Count, estimatedSettled, estimatedOther, real + estimatedOther,
                orders.Count(order => !Real(order) && !Awaited(order) && CommissionUnknown(order)),
                orders.Count(order => !Real(order) && !Awaited(order) && order.Lines.Any(line => line.TypedCommission)) is > 0 and var typedRate ? typedRate : null);
            var settledFinanceOrders = financeOrders.Count(order => settled.Contains(order.Order.Id));

            // Trendyol's orders not settled yet, on its commission line as an estimate (the profit takes commissionView).
            var trendyolEstimate = financeOrders.Where(order => !Settled(order)).Sum(Expected);
            foreach (var order in financeOrders.Where(Awaited)) Line(MarketplaceFinanceCategories.Commission).Replace(realCommission.GetValueOrDefault(order.Order.Id));
            if (trendyolEstimate != 0m) Line(MarketplaceFinanceCategories.Commission).Estimate(trendyolEstimate);
            var lineViews = MarketplaceFinanceCategories.All.Where(lines.ContainsKey)
                .Select(category => new ReportCostLineView(category, Labels.GetValueOrDefault(category, category), TrendyolFinanceCategorizer.IsCost(category), MoneyRounding.Round(lines[category].Amount), lines[category].Records,
                    MoneyRounding.Round(lines[category].Linked), MoneyRounding.Round(lines[category].Estimated), TrendyolPart(category),
                    lines[category].Typed > 0 ? lines[category].Typed : null))
                .ToList();
            var unlinkedViews = MarketplaceFinanceCategories.All.Where(category => unlinked.TryGetValue(category, out var line) && MoneyRounding.Round(line.Amount) != 0m)
                .Select(category => new ReportUnlinkedCostView(category, Labels.GetValueOrDefault(category, category), TrendyolFinanceCategorizer.IsCost(category), MoneyRounding.Round(unlinked[category].Amount), unlinked[category].Records))
                .ToList();
            var unlinkedTotal = unlinkedViews.Where(line => line.IsCost).Sum(line => line.Amount);
            var coveredViews = MarketplaceFinanceCategories.All.Where(category => covered.TryGetValue(category, out var line) && MoneyRounding.Round(line.Amount) != 0m)
                .Select(category => new ReportUnlinkedCostView(category, Labels.GetValueOrDefault(category, category), true, MoneyRounding.Round(covered[category].Amount), covered[category].Records))
                .ToList();
            var channels = input.Channels.Values
                .Where(channel => orders.Any(order => order.Order.ConnectionId == channel.Id) || financeStores.Contains(channel.Id))
                .Select(channel =>
                {
                    var own = orders.Where(order => order.Order.ConnectionId == channel.Id).ToList();
                    var channelReal = MoneyRounding.Round(own.Where(Real).Sum(RealAmount));
                    var channelEstimate = MoneyRounding.Round(own.Where(order => !Real(order)).Sum(Expected));
                    var amounts = MarketplaceFinanceCategories.Costs.Where(category => category != MarketplaceFinanceCategories.Commission && channelCosts.ContainsKey((channel.Id, category)))
                        .Select(category => new ReportCostAmountView(category, MoneyRounding.Round(channelCosts[(channel.Id, category)])))
                        .ToList();
                    var channelCargo = estimatedCargo.GetValueOrDefault(channel.Id);
                    return new ReportCostChannelView(channel.Id, channel.PlatformCode, channel.DisplayName, financeStores.Contains(channel.Id) ? FinanceSource : EstimateSource,
                        channelReal, channelEstimate, amounts, channelCargo, channelReal + channelEstimate + amounts.Sum(amount => amount.Amount) + channelCargo);
                })
                .OrderByDescending(channel => channel.Total).ThenBy(channel => channel.DisplayName, StringComparer.Ordinal)
                .ToList();
            var productViews = products.Values
                .OrderByDescending(product => product.Commission).ThenBy(product => product.Line.Title, StringComparer.Ordinal)
                .Take(ProductCount)
                .Select(product => new ReportCostProductView(product.Line.VariantId, product.Line.Title, product.Line.Sku, product.Barcode, MoneyRounding.Round(product.Commission),
                    MoneyRounding.Round(product.Discount), MoneyRounding.Round(product.Coupon), product.Records))
                .ToList();
            // Without the estimated commission and cargo, which are in their own views.
            var total = MoneyRounding.Round(lineViews.Where(line => line.IsCost)
                .Sum(line => line.Category is MarketplaceFinanceCategories.Commission or MarketplaceFinanceCategories.Cargo ? line.OrderLinked : line.Amount));

            // The net VAT of the orders: the VAT in the sales not known to have gone abroad (an unknown country counts as Turkey,
            // owner 23 Dec 2026: an unknown VAT is never 0), less the VAT in their product cost and in
            // Trendyol's VAT-inclusive charges (the international service fee and the withholding tax carry none) on the
            // period's orders; a record tied to no order of the period (Unlinked) carries no VAT of theirs, but advertising does:
            // it is entered with its VAT (owner, 23 Dec 2026), names no order and is taken off the profit in full.
            var trendyolCommission = trendyolReal + MoneyRounding.Round(trendyolEstimate);
            var trendyolFees = linkedDomesticFees + financeOrders.Where(order => !linkedFees.Contains((order.Order.Id, MarketplaceFinanceCategories.ServiceFee))).Sum(order => TrendyolVatFee(order, input.Own(order.Order.ConnectionId)));
            var advertising = (lines.GetValueOrDefault(MarketplaceFinanceCategories.Advertising)?.Amount ?? 0m) + (unlinked.GetValueOrDefault(MarketplaceFinanceCategories.Advertising)?.Amount ?? 0m);
            var vatOrders = financeOrders.Concat(unreadOrders).Concat(platformOrders).ToList();
            var platformCommission = MoneyRounding.Round(platformOrders.Concat(unreadOrders).Sum(Estimated));
            var salesVat = vatOrders.Where(order => !ReportBuckets.Abroad(order.Country)).SelectMany(order => order.Lines).Sum(line => Vat(line.KeptAmount, line.Row.VatRate));
            var costVat = vatOrders.SelectMany(order => order.Lines).Where(line => line.Row.CostPrice is > 0).Sum(line => Vat(line.Row.CostPrice!.Value * line.KeptUnits, line.Row.VatRate));
            var expenseVat = Vat(trendyolCommission + platformCommission + cargoView.Combined + trendyolFees + platformVatFees + advertising, ExpenseVatRate);
            var netVat = new ReportNetVatView(MoneyRounding.Round(salesVat), MoneyRounding.Round(costVat), MoneyRounding.Round(expenseVat), MoneyRounding.Round(salesVat - costVat - expenseVat),
                vatOrders.Count(order => order.Country == ReportBuckets.UnknownCountry && order.Kept > 0m));
            return new(read ? FinanceSource : EstimateSource, lastSynced, coveredFrom, coveredThrough, financeOrders.Count, settledFinanceOrders,
                financeOrders.Count > 0 ? PercentRounding.Rate((decimal)settledFinanceOrders / financeOrders.Count) : null,
                total, commissionView, cargoView, lineViews, channels, productViews, netVat, unlinkedViews, unlinkedTotal, coveredViews);
        }
    }

    internal static bool IsCommissionInvoice(ReportFinanceRow row) =>
        row.Source == TrendyolFinanceRequestContract.OtherFinancials
        && string.Equals(row.RequestedType, TrendyolFinanceCategorizer.DeductionInvoices, StringComparison.OrdinalIgnoreCase)
        && row.Category == MarketplaceFinanceCategories.Commission;

    // The notes the costs add to the report's DataNotes.
    public static IEnumerable<string> Notes(ReportCostsView costs, ReportInput input, IReadOnlyList<ReportBuilder.OrderFact>? orders = null)
    {
        foreach (var note in NotesOfCosts(costs, input)) yield return note;
        if (StoreCostsMissingNote(costs, CultureInfo.GetCultureInfo("tr-TR")) is { } storeCosts) yield return storeCosts;
        if (orders is not null && UnknownCarrierNote(input, orders) is { } unknownCarrier) yield return unknownCarrier;
        if (orders is not null && UnstatedDesiNote(input, orders) is { } unstatedDesi) yield return unstatedDesi;
    }

    // The orders costed from a tariff whose parcel is over the desi its source prices (ReportPlatformCosts.UnstatedDesi)
    // take the last stated price as a floor; the note says that cargo is an assumption.
    private static string? UnstatedDesiNote(ReportInput input, IReadOnlyList<ReportBuilder.OrderFact> orders)
    {
        var carriers = Carriers(input);
        var platforms = orders.Where(order => Costed(order) && ReportPlatformOrderCost.Of(input, order, carriers).UnstatedDesi).Select(order => order.PlatformCode).ToList();
        return platforms.Count > 0
            ? $"Eksik: kargo fiyatı. {platforms.Count.ToString("N0", CultureInfo.GetCultureInfo("tr-TR"))} {string.Join(", ", platforms.Distinct().Select(code => PlatformProfile.TryOf(code)?.DisplayName ?? code))} siparişinin desisi için tarifede kesin fiyat yok; kargosu tarifedeki en yakın fiyattan varsayıldı, gerçek tutar daha yüksek olabilir."
            : null;
    }

    private static bool Costed(ReportBuilder.OrderFact order) => order.Currency == "TRY" && order.Amount > 0 && ReportPlatformCosts.Covers(order.PlatformCode);

    // Each package's carrier by order (the first named).
    internal static Dictionary<Guid, string?> Carriers(ReportInput input) =>
        input.Packages.Where(package => !string.IsNullOrWhiteSpace(package.CargoProvider))
            .GroupBy(package => package.OrderId).ToDictionary(group => group.Key, group => group.First().CargoProvider);

    // Review of 25 Nov 2026: the Hepsiburada orders costed above (ReportPlatformCosts) whose carrier is not known take the
    // hepsiJET table without a barem; that cargo is an assumption, so the note says so instead of passing it as known.
    private static string? UnknownCarrierNote(ReportInput input, IReadOnlyList<ReportBuilder.OrderFact> orders)
    {
        var carriers = Carriers(input);
        var unknown = orders.Count(order => Costed(order) && ReportPlatformOrderCost.Of(input, order, carriers).UnknownCarrier);
        return unknown > 0
            ? $"Eksik: kargo firması. {unknown.ToString("N0", CultureInfo.GetCultureInfo("tr-TR"))} Hepsiburada siparişinin kargo firması bilinmiyor; kargosu hepsiJET desi tablosundan (barem uygulanmadan) varsayıldı, gerçek tutar farklı olabilir."
            : null;
    }

    private static IEnumerable<string> NotesOfCosts(ReportCostsView costs, ReportInput input)
    {
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        string Money(decimal value) => $"{value.ToString("N2", tr)} ₺";
        string Time(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, input.Timezone).ToString("d MMMM yyyy HH:mm", tr);
        string Date(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, input.Timezone).ToString("d MMMM yyyy", tr);
        var stores = input.Finance?.States.Count ?? 0;
        if (costs.Source != FinanceSource)
        {
            yield return stores == 0
                ? "Gerçek masraf verisi yok: seçili mağazalarda canlı Trendyol mağazası yok; masraflar ve pazaryeri kaydı olmayan siparişlerin komisyonu tahminidir."
                : input.Finance!.States.Values.All(state => state?.CoveredThrough is null)
                    ? "Gerçek masraf verisi yok: Trendyol finans kayıtları henüz okunmadı; masraflar ve pazaryeri kaydı olmayan siparişlerin komisyonu tahminidir."
                    : "Trendyol finans kayıtlarında bu döneme ait kayıt yok; masraflar ve pazaryeri kaydı olmayan siparişlerin komisyonu tahminidir.";
            if (PlatformNote(costs, input, tr) is { } unread) yield return unread;
            if (RealCommissionNote(costs, tr) is { } read) yield return read;
            if (CommissionGapNote(costs, tr) is { } unknownCommission) yield return unknownCommission;
            if (UnreadStoreNote(costs, input, tr) is { } unreadStore) yield return unreadStore;
            yield break;
        }
        if (PlatformNote(costs, input, tr) is { } platforms) yield return platforms;
        yield return $"Gerçek masraflar Trendyol cari hesap ekstresinden okunur{(costs.LastSyncedAt is { } synced ? $" (son okuma {Time(synced)})" : " (okuma sürüyor)")}: siparişe bağlı kalemler siparişin dönemine yazılır. Trendyol hizmet bedelini ve stopajı ödeme günü faturasıyla keser; bu faturalar ödemenin siparişlerine paylaştırılır (hizmet bedeli paket başına, uluslararası hizmet bedeli yurt dışı satışa, stopaj satışa göre) ve o siparişlerle kâra girer. Faturası henüz gelmeyen siparişlerin hizmet bedeli ve stopajı tahmin edilir. Dönemin siparişlerine bağlı olmayan kesintiler (reklam, ceza) işlem tarihine göre sayılır ve Net Kâr'dan kendi satırında düşülür{(costs.UnlinkedTotal != 0m ? $" ({Money(costs.UnlinkedTotal)})" : "")}.";
        // The per-sale fee invoices left with no order: their payout's orders are not read yet, or they name no payout.
        var unsplit = input.Finance!.Rows.Where(ReportFeeAllocation.IsFeeInvoice).ToList();
        var awaiting = unsplit.Where(ReportFeeAllocation.IsPerSaleInvoice).Sum(row => TrendyolFinanceCategorizer.NetCost(row.Debt, row.Credit));
        var unreferenced = unsplit.Where(row => string.IsNullOrEmpty(row.PaymentOrderId)).Sum(row => TrendyolFinanceCategorizer.NetCost(row.Debt, row.Credit));
        if (awaiting != 0m)
            yield return $"{Money(awaiting)} hizmet bedeli ve stopaj faturası, Trendyol'un ödeme kayıtlarını henüz vermediği ödemelere ait: tahminle karşılandı. O ödemenin siparişlerinden bu kesintiler tahminle düşüldüğü için fatura ayrıca düşülmez (her masraf bir kez); ödeme kayıtları okununca (ödemeden bir gün sonra) siparişlerine paylaştırılır ve tahminin yerini alır.";
        if (unreferenced != 0m)
            yield return $"{Money(unreferenced)} hizmet bedeli ve stopaj faturasında Trendyol ne sipariş ne ödeme bilgisi veriyor: tahminle karşılandı. Faturanın siparişleri bilinmediği için bu kesintiler o siparişlerden tahminle düşülür; fatura ayrıca düşülmez (her masraf bir kez).";
        if (costs.Coverage is { } coverage)
            yield return $"Trendyol siparişlerinin {costs.SettledOrders.ToString("N0", tr)} / {costs.FinanceOrders.ToString("N0", tr)} kadarında ({ReportPercent.Of(coverage)}) hesap kesimi var; Trendyol kaydı teslimattan sonra yazar, kalan siparişlerin komisyonu tahminidir.";
        if (RealCommissionNote(costs, tr) is { } real) yield return real;
        if (costs.CoveredFrom is { } from && costs.CoveredThrough is { } through
            && (input.Period.Start < from || input.Period.End > through))
            yield return $"Trendyol finans kayıtları {Date(from)} – {Date(through)} aralığında okundu; dönemin bu aralık dışındaki kısmının masrafları eksik olabilir.";
        var others = costs.Lines.Where(line => line.Category == MarketplaceFinanceCategories.Other).Select(line => (line.Records, line.Amount))
            .Concat((costs.Unlinked ?? []).Where(line => line.Category == MarketplaceFinanceCategories.Other).Select(line => (line.Records, line.Amount))).ToList();
        if (others.Sum(other => other.Records) is > 0 and var otherRecords)
            yield return $"Sınıflandırılamayan {otherRecords.ToString("N0", tr)} finans kaydı ({Money(others.Sum(other => other.Amount))}) \"Diğer\" altında gösterilir ve toplam masrafa eklenmez.";
        var rejected = input.Finance!.States.Values.Where(state => !string.IsNullOrWhiteSpace(state?.RejectedTypes)).SelectMany(state => state!.RejectedTypes!.Split(',')).Distinct(StringComparer.Ordinal).ToList();
        if (rejected.Count > 0)
            yield return $"Trendyol şu kayıt türlerini vermedi, bu türler masraflarda yok: {string.Join(", ", rejected)}.";
        yield return "Trendyol'un komisyon faturaları, hesap kesimindeki komisyonun faturasıdır; komisyona ikinci kez eklenmez.";
        if (costs.Cargo is { } cargo && (cargo.BilledOrders > 0 || cargo.UnbilledOrders > 0 || cargo.UnbilledReturns > 0))
        {
            var billed = $"Kargo, Trendyol kargo faturalarının paket satırlarından okunur: {cargo.BilledOrders.ToString("N0", tr)} siparişin kargo faturası geldi ({Money(cargo.Real)}).";
            var unbilled = (cargo.UnbilledOrders > 0 ? $"{cargo.UnbilledOrders.ToString("N0", tr)} siparişin kargosu" : "")
                + (cargo.UnbilledOrders > 0 && cargo.UnbilledReturns > 0 ? " ve " : "")
                + (cargo.UnbilledReturns > 0 ? $"{cargo.UnbilledReturns.ToString("N0", tr)} iadenin dönüş kargosu" : "");
            var estimated = (cargo.Estimated ?? 0m) - cargo.PlatformEstimated;
            var missing = cargo.UnestimatedOrders > 0
                ? $" {cargo.UnestimatedOrders.ToString("N0", tr)} siparişin mağazasında son 60 günde faturalanmış kargo olmadığı için kargosu tahmin edilemedi; kargo toplamı bu siparişler olmadan, eksiktir."
                : "";
            yield return cargo.UnbilledOrders == 0 && cargo.UnbilledReturns == 0
                ? billed
                : cargo.EstimateBasis is { } basis
                    ? $"{billed} Trendyol kargoyu gönderiden haftalar sonra faturalar; faturası henüz gelmeyen {unbilled} {basis} tahmin edildi: {Money(estimated)}.{missing}"
                    : $"{billed} Faturası henüz gelmeyen {unbilled} tahmin edilemedi (son 60 günde faturalanmış kargo yok); kargo eksiktir.";
        }
        if (CommissionGapNote(costs, tr) is { } gap) yield return gap;
        if (UnreadStoreNote(costs, input, tr) is { } unreadStores) yield return unreadStores;
        yield return "Kargo ve hizmet bedelleri ürünlere paylaştırılmaz.";
    }

    // What the other platforms' cargo and fees rest on.
    private static string? PlatformNote(ReportCostsView costs, ReportInput input, CultureInfo tr) =>
        costs.Cargo is { PlatformOrders: > 0 } cargo && cargo.PlatformOrders - cargo.StoreCostsMissingOrders is > 0 and var costed
            ? $"Hepsiburada, N11, Pazarama, PttAVM ve Shopify'ın {costed.ToString("N0", tr)} siparişinden {cargo.PlatformBilledOrders.ToString("N0", tr)} tanesinin kargosu pazaryerinin finans kaydından alındı ({cargo.PlatformReal.ToString("N2", tr)} ₺), kalanınki ({cargo.PlatformEstimated.ToString("N2", tr)} ₺) 2026 tarifelerinden tahmin edildi; hizmet bedeli ve stopaj da kaydı varsa kayıttan, yoksa tarifeden (Hepsiburada hizmet bedeli, mağazanın yeterli yeni kaydı varsa onların ortalama oranından). Tarifede kargo, paketin kargo firması ve ürünlerin desisiyle (desi girilmemiş ürün 1 desi sayılır, barem sınırları uygulanır); pazaryeri siparişinin iadesinde (kısmi iadede de) dönüş kargosu da satıcıya yazılır.{StoreCostsNote(input, tr)}{OwnStoreCostTexts.Platforms(input)}"
            : null;

    // What the own stores' orders were costed at: the store's own figures, said when the stores with orders share them.
    private static string StoreCostsNote(ReportInput input, CultureInfo tr)
    {
        var sold = input.Orders.Select(order => order.ConnectionId).ToHashSet();
        var used = (input.StoreCosts ?? new Dictionary<Guid, StoreOrderCosts>()).Where(store => sold.Contains(store.Key)).Select(store => store.Value).Distinct().ToList();
        string Number(decimal value) => value.ToString("0.##", tr);
        return used switch
        {
            [] => "",
            [var costs] => $" Shopify'da sipariş başına {Number(costs.Cargo)} ₺ kargo ve kartlı ödemede %{Number(costs.CardPercent)} + {Number(costs.CardFixed)} ₺ kart, "
                + $"%{Number(costs.PlatformPercent)} Shopify kesintisi varsayıldı; havale ve kapıda ödemede bu iki kesinti yoktur.",
            _ => " Shopify siparişleri, her mağazanın kendi kargo ve kart masraflarıyla hesaplandı; havale ve kapıda ödemede kart ve Shopify kesintisi yoktur."
        };
    }

    // The own stores' orders whose shop entered no order costs: every total is short of their cargo and payment fee.
    private static string? StoreCostsMissingNote(ReportCostsView costs, CultureInfo tr) =>
        costs.Cargo is { StoreCostsMissingOrders: > 0 and var missing }
            ? $"Eksik: kargo ve ödeme kesintisi. {missing.ToString("N0", tr)} Shopify siparişinin mağazası sipariş masraflarını girmemiş; "
                + "bu siparişlerin kargosu ve kart kesintisi bilinmediği için Net Kâr hesaplanmaz."
            : null;

    // The orders whose commission the marketplace's own record gave (Trendyol's settlement, Hepsiburada's commission
    // records, n11's settlement lines, Pazarama's money movements), beside what the estimate said for them.
    private static string? RealCommissionNote(ReportCostsView costs, CultureInfo tr) =>
        costs.Commission is { RealOrders: > 0 } commission
            ? $"Gerçek Komisyon: pazaryerinin kendi kaydı olan {commission.RealOrders.ToString("N0", tr)} siparişte (Trendyol hesap kesimi, Hepsiburada muhasebe kayıtları, N11 hakediş kayıtları, Pazarama finans hareketleri) komisyon tahmin yerine gerçek tutarla (iadeler ve düzeltmeler düşülmüş) alındı: {commission.Real.ToString("N2", tr)} ₺, aynı siparişlerin tahmini {commission.EstimatedForSettled.ToString("N2", tr)} ₺. Kaydı olmayan siparişlerin komisyonu Tahmini Komisyon'dur: {commission.EstimatedForUnsettled.ToString("N2", tr)} ₺."
            : null;

    // Each store's commission rate over the period's lines that carry a commission (none: the store is not here).
    internal static Dictionary<Guid, decimal?> StoreCommissionRates(IEnumerable<ReportBuilder.OrderFact> orders) =>
        orders.SelectMany(order => order.Lines.Where(line => line.Commission is not null && line.KeptAmount > 0).Select(line => (order.Order.ConnectionId, line)))
            .GroupBy(item => item.ConnectionId)
            .ToDictionary(group => group.Key, group => (decimal?)(group.Sum(item => item.line.Commission!.Value) / group.Sum(item => item.line.KeptAmount)));

    // The own Shopify store pays no marketplace commission (its card fees are the payment fee, ReportPlatformCosts): a
    // known 0, not a missing one.
    internal static bool TakesNoCommission(string platformCode) => platformCode == PlatformCodes.Shopify;

    // A line's commission: the one the marketplace sent (or charged), else its kept sale at its store's rate; a line
    // with nothing kept, or on a platform without a commission, owes none. Null: unknown (no commission on the line and
    // no rate to estimate it at), never 0.
    internal static decimal? LineCommission(ReportBuilder.LineFact line, string platformCode, decimal? storeRate) =>
        line.Commission
        ?? (storeRate is { } rate ? line.KeptAmount * rate
            : line.KeptAmount <= 0m || TakesNoCommission(platformCode) ? 0m
            : null);

    // The orders whose commission is unknown (ReportRealCommissionView.MissingOrders).
    private static string? CommissionGapNote(ReportCostsView costs, CultureInfo tr) =>
        costs.Commission is { MissingOrders: > 0 } commission
            ? $"{commission.MissingOrders.ToString("N0", tr)} siparişin komisyonu bilinmiyor: siparişte komisyon oranı yok ve mağazanın bu dönemde oranı bilinen satışı yok. Tahmini komisyon bu siparişler olmadan, eksiktir."
            : null;

    internal static bool StoreRead(ReportFinance? finance, Guid connectionId) => finance?.Read(connectionId) == true;

    // The live Trendyol stores with orders in the period whose statement is not read (their costs are missing).
    private static int UnreadStoresWithOrders(ReportInput input) =>
        input.Orders.Select(order => order.ConnectionId).Distinct()
            .Count(connectionId => IsFinanceStore(input, connectionId) && !StoreRead(input.Finance, connectionId));

    // Review of 25 Nov 2026: the note names every cost of an unread store that is left out, not only its VAT, so the
    // cost total and the net profit are not read as complete.
    private static string? UnreadStoreNote(ReportCostsView costs, ReportInput input, CultureInfo tr) =>
        costs.NetVat is not null && UnreadStoresWithOrders(input) is > 0 and var unread
            ? $"Eksik: komisyon, kargo, hizmet bedeli, stopaj, KDV. {unread.ToString("N0", tr)} Trendyol mağazasının finans kayıtları henüz okunmadı; bu mağazanın siparişlerinin komisyonu, kargosu, hizmet bedeli ve stopajı masraf satırlarına girmedi ve tahmin de edilmedi, masraf toplamı eksik, Net Kâr gerçekte olduğundan yüksek görünebilir. Net KDV'ye bu siparişlerin satış ve maliyet KDV'si ile tahmini komisyonunun KDV'si girdi, kargo ve hizmet bedeli KDV'si girmedi (Net KDV bu kadar yüksek olabilir)."
            : null;

    private static bool IsFinanceStore(ReportInput input, Guid connectionId) =>
        input.Channels.TryGetValue(connectionId, out var channel) && channel.PlatformCode == PlatformCodes.Trendyol && !channel.IsTest;

    // The VAT inside a VAT-inclusive amount at a rate in percent, and a line's kept sale without its VAT.
    internal static decimal Vat(decimal amount, decimal rate) => rate > 0 ? amount * rate / (100m + rate) : 0m;
    internal static decimal VatFree(ReportBuilder.LineFact line) => line.KeptAmount - Vat(line.KeptAmount, line.Row.VatRate);

    // "Yurtdışı Operasyon İade Bedeli": what Trendyol charges for handling a cross-border order's return.
    internal static bool IsReturnOperationFee(ReportFinanceRow row) =>
        TrendyolFinanceCategorizer.Fold(row.TransactionType).Contains("operasyon iade", StringComparison.Ordinal);

    internal static bool IsInternationalFee(ReportFinanceRow row) =>
        TrendyolFinanceCategorizer.Fold(row.TransactionType).Contains("uluslararasi", StringComparison.Ordinal);


    private sealed class LineTotal
    {
        public decimal Amount;
        public decimal Linked;
        public decimal Estimated;
        public int Records;
        // The orders estimated at the figure the shop typed for the store.
        public int Typed;

        public void Estimate(decimal amount)
        {
            Amount += amount;
            Estimated += amount;
        }

        // A recorded amount an estimate stands in for.
        public void Replace(decimal recorded)
        {
            Amount -= recorded;
            Linked -= recorded;
        }

        public void Add(decimal amount)
        {
            Amount += amount;
            Linked += amount;
            Records++;
        }
    }

    private sealed class ProductTotal(ReportLineRow line, string barcode)
    {
        public ReportLineRow Line { get; } = line;
        public string Barcode { get; } = barcode;
        public decimal Commission;
        public decimal Discount;
        public decimal Coupon;
        public int Records;
    }
}
