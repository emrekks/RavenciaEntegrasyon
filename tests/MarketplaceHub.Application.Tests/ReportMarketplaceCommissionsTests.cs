using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// One rule on every marketplace: an order whose marketplace's own finance records charge its commission is costed and
// labelled with that real commission (net of refunds and corrections); every other order keeps the estimate, labelled
// as one.
public sealed class ReportMarketplaceCommissionsTests
{
    private static readonly Guid Store = Guid.NewGuid();

    private static ReportMarketplaceCommissions.Record Hb(string id, string type, string? order, string? package, decimal debt, decimal credit) =>
        new(Store, HepsiburadaFinanceSyncJobHandler.Source, id, type, HepsiburadaFinanceSyncJobHandler.Category(type), order, package, debt, credit, null);

    // n11's settlement "commission" is a rate; paid: the line's paymentAmount (stored as Credit). The stored line (RawJson)
    // carries its seller discount as text, the way N11SettlementMapper.RawJson keeps every field.
    private static ReportMarketplaceCommissions.Record N11(string item, string day, string order, decimal rate, decimal paid, bool returned = false, string discount = "0", string coupon = "0")
    {
        var raw = Raw(rate, paid, discount, coupon);
        var category = returned ? MarketplaceFinanceCategories.Return : MarketplaceFinanceCategories.Sale;
        return new(Store, N11SettlementSyncJobHandler.Source, $"{item}:{day}", "Ödendi", category, order, null,
            0m, paid, N11SettlementSyncJobHandler.Commission(rate, null, paid, category, N11SettlementSyncJobHandler.SellerDiscount(raw)), rate, raw);
    }

    private static string Raw(decimal rate, decimal paid, string discount = "0", string coupon = "0") =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["commission"] = rate.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["paymentAmount"] = paid.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["sellerDiscount"] = discount,
            ["sellerCouponDiscount"] = coupon
        });

    private static ReportMarketplaceCommissions.Record Pz(string code, string order, decimal? commission) =>
        new(Store, PazaramaFinanceSyncJobHandler.Source, code, "Ödeme Yapıldı", MarketplaceFinanceCategories.Sale, order, null, 0m, 0m, commission);

    [Fact]
    public void Hepsiburada_nets_the_commission_records_of_the_order_and_its_packages()
    {
        var (whole, refunded, byPackage, partly, none) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var orders = new List<ReportMarketplaceCommissions.Order>
        {
            new(whole, Store, "HEPSIBURADA", "4001", 1, ["P1"]),
            new(refunded, Store, "HEPSIBURADA", "4002", 1, ["P2"]),
            new(byPackage, Store, "HEPSIBURADA", "4003", 1, ["P3"]),
            new(partly, Store, "HEPSIBURADA", "4004", 2, ["P4", "P5"]),
            new(none, Store, "HEPSIBURADA", "4005", 1, ["P6"])
        };
        var records = new List<ReportMarketplaceCommissions.Record>
        {
            Hb("a", "Commission", "4001", "P1", 108m, 0m),
            // A VAT-difference correction paid back to the seller.
            Hb("b", "CommissionCorrection", "4001", "P1", 0m, 1.5m),
            Hb("c", "Commission", "4002", "P2", 90m, 0m),
            Hb("d", "CommissionRefund", "4002", "P2", 0m, 90m),
            // A record naming only its package.
            Hb("e", "Commission", null, "P3", 54.25m, 0m),
            // Only one of the order's two packages billed: the sum would be short, so the estimate stays.
            Hb("f", "Commission", "4004", "P4", 40m, 0m),
            // Not a commission record.
            Hb("g", "ShipmentCostSharingExpense", "4005", "P6", 75m, 0m)
        };

        var real = ReportMarketplaceCommissions.ByOrder(orders, records);

        Assert.Equal(106.5m, real[whole]);
        Assert.Equal(0m, real[refunded]);
        Assert.Equal(54.25m, real[byPackage]);
        Assert.False(real.ContainsKey(partly));
        Assert.False(real.ContainsKey(none));
    }

    [Fact]
    public void N11_charges_a_sale_lines_paid_amount_at_its_rate_and_gives_a_return_lines_back()
    {
        var (sold, returned, waiting, silent, legacy) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var orders = new List<ReportMarketplaceCommissions.Order>
        {
            new(sold, Store, "N11", "N-1", 2, []),
            new(returned, Store, "N11", "N-2", 1, []),
            new(waiting, Store, "N11", "N-3", 2, []),
            new(silent, Store, "N11", "N-4", 1, []),
            new(legacy, Store, "N11", "N-5", 1, [])
        };
        var records = new List<ReportMarketplaceCommissions.Record>
        {
            // Live, 5 Nov 2026: "commission" 20.34 is the rate; 799 paid → 162.52 (deductionAmount 185.76 adds the fees).
            N11("11", "20261101", "N-1", 20.34m, 799m),
            N11("12", "20261102", "N-1", 20.34m, 800.01m),
            N11("21", "20261101", "N-2", 20.34m, 875m),
            // The return line gives the commission back, whatever sign n11 writes it with.
            N11("21", "20261104", "N-2", 20.34m, -875m, returned: true),
            // One of two items settled so far.
            N11("31", "20261101", "N-3", 20.34m, 899m),
            // n11 left the rate out (read as 0): unknown, not 0.
            N11("41", "20261101", "N-4", 0m, 500m),
            // A row stored before 5 Nov 2026: the rate in CommissionAmount, no CommissionRate.
            new(Store, N11SettlementSyncJobHandler.Source, "51:20261101", "Ödendi", MarketplaceFinanceCategories.Sale, "N-5", null, 0m, 799m, 20.34m, null, Raw(20.34m, 799m))
        };

        var real = ReportMarketplaceCommissions.ByOrder(orders, records);

        Assert.Equal(162.52m, N11SettlementSyncJobHandler.Commission(20.34m, null, 799m, MarketplaceFinanceCategories.Sale, 0m));
        Assert.Equal(162.52m + 162.72m, real[sold]);
        Assert.Equal(0m, real[returned]);
        Assert.False(real.ContainsKey(waiting));
        Assert.False(real.ContainsKey(silent));
        Assert.Equal(162.52m, real[legacy]);
    }

    [Fact]
    public void The_payouts_show_an_n11_lines_commission_in_lira_not_its_rate()
    {
        var row = new PayoutRow { Source = N11SettlementSyncJobHandler.Source, PlatformCode = "N11", Category = MarketplaceFinanceCategories.Sale, Credit = 799m, Debt = 185.76m, CommissionRate = 20.34m, CommissionAmount = 162.52m, N11RawJson = Raw(20.34m, 799m) };
        Assert.Equal(162.52m, PayoutBuilder.Line(row, new DateOnly(2026, 11, 5)).Commission);
        // Stored before 5 Nov 2026: the rate sat in CommissionAmount.
        Assert.Equal(162.52m, PayoutBuilder.Line(row with { CommissionRate = null, CommissionAmount = 20.34m }, new DateOnly(2026, 11, 5)).Commission);
        // The payout itself is untouched: n11's settlement amount.
        Assert.Equal(613.24m, PayoutBuilder.Net(row with { SellerRevenue = 613.24m }));
    }

    // Live, 9 Dec 2026: n11 charges its commission on the paid amount less the seller's discount. The three discounted
    // lines stored by then (their shape, no buyer data) showed 21.06 TL too much; deductionAmount proves the base, e.g.
    // 285.76 = 799 × 20.34 % (162.52) + 7.99 + 1.60 + 5.33 + 1.06 + 100 discount + 7.26 withholding.
    [Theory]
    [InlineData("2", "725", "26", "13.98", "14.50")]
    [InlineData("20.34", "899", "100", "162.52", "182.86")]
    [InlineData("20.34", "800.01", "1.01", "162.52", "162.72")]
    public void N11_charges_its_commission_on_the_paid_amount_less_the_sellers_discount(string rateText, string paidText, string discount, string commissionText, string beforeText)
    {
        static decimal Money(string text) => decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        var (rate, paid, commission, before) = (Money(rateText), Money(paidText), Money(commissionText), Money(beforeText));
        var order = Guid.NewGuid();
        var record = N11("61", "20261022", "N-6", rate, paid, discount: discount);
        var row = new PayoutRow { Source = N11SettlementSyncJobHandler.Source, PlatformCode = "N11", Category = MarketplaceFinanceCategories.Sale, Credit = paid, CommissionRate = rate, CommissionAmount = before, N11RawJson = record.N11RawJson };

        // The report and the payout line read the stored line itself, whatever amount was stored before.
        Assert.Equal(commission, ReportMarketplaceCommissions.ByOrder([new(order, Store, "N11", "N-6", 1, [])], [record with { CommissionAmount = before }])[order]);
        Assert.Equal(commission, PayoutBuilder.Line(row, new DateOnly(2026, 12, 9)).Commission);
    }

    [Fact]
    public void An_n11_line_without_a_sellers_discount_keeps_its_commission_and_a_return_gives_the_discounted_one_back()
    {
        var sale = N11SettlementSyncJobHandler.SellerDiscount(Raw(20.34m, 799m));
        Assert.Equal(0m, sale);
        Assert.Equal(162.52m, N11SettlementSyncJobHandler.Commission(20.34m, null, 799m, MarketplaceFinanceCategories.Sale, sale));
        Assert.Equal(15.50m, N11SettlementSyncJobHandler.Commission(2m, null, 775m, MarketplaceFinanceCategories.Sale, 0m));

        // A return line gives the commission back, on the same discounted base, whatever sign n11 writes them with.
        Assert.Equal(-162.52m, N11SettlementSyncJobHandler.Commission(20.34m, null, -899m, MarketplaceFinanceCategories.Return, N11SettlementSyncJobHandler.SellerDiscount(Raw(20.34m, -899m, "-100"))));
        Assert.Equal(-177.98m, N11SettlementSyncJobHandler.Commission(20.34m, null, -875m, MarketplaceFinanceCategories.Return, 0m));
        var order = Guid.NewGuid();
        var records = new List<ReportMarketplaceCommissions.Record>
        {
            N11("71", "20261022", "N-7", 20.34m, 899m, discount: "100"),
            N11("71", "20261030", "N-7", 20.34m, -899m, returned: true, discount: "100")
        };
        Assert.Equal(0m, ReportMarketplaceCommissions.ByOrder([new(order, Store, "N11", "N-7", 1, [])], records)[order]);
    }

    // What is not known stays unknown: a coupon discount (none seen live yet, so its effect on the base is not known), an
    // unreadable discount, a line that cannot be read, or a discount above the paid amount.
    [Theory]
    [InlineData("0", "25")]
    [InlineData("12,50", "0")]
    public void An_n11_commission_whose_discount_is_not_known_is_unknown_not_guessed(string discount, string coupon)
    {
        var record = N11("81", "20261022", "N-8", 20.34m, 899m, discount: discount, coupon: coupon);
        Assert.Null(record.CommissionAmount);
        var order = Guid.NewGuid();
        Assert.False(ReportMarketplaceCommissions.ByOrder([new(order, Store, "N11", "N-8", 1, [])], [record]).ContainsKey(order));
        var row = new PayoutRow { Source = N11SettlementSyncJobHandler.Source, PlatformCode = "N11", Category = MarketplaceFinanceCategories.Sale, Credit = 899m, CommissionRate = 20.34m, N11RawJson = record.N11RawJson };
        Assert.Null(PayoutBuilder.Line(row, new DateOnly(2026, 12, 9)).Commission);

        Assert.Null(N11SettlementSyncJobHandler.SellerDiscount(null));
        Assert.Null(N11SettlementSyncJobHandler.SellerDiscount("not json"));
        // A discount field missing or empty is unknown, not 0; both there and 0 is no discount.
        Assert.Null(N11SettlementSyncJobHandler.SellerDiscount("{\"paymentAmount\":\"799\"}"));
        Assert.Null(N11SettlementSyncJobHandler.SellerDiscount("{\"sellerDiscount\":\"0\"}"));
        Assert.Null(N11SettlementSyncJobHandler.SellerDiscount("{\"sellerCouponDiscount\":\"0\"}"));
        Assert.Null(N11SettlementSyncJobHandler.SellerDiscount("{\"sellerDiscount\":\"\",\"sellerCouponDiscount\":\"0\"}"));
        Assert.Null(N11SettlementSyncJobHandler.SellerDiscount("{\"sellerDiscount\":\"0\",\"sellerCouponDiscount\":\" \"}"));
        Assert.Equal(0m, N11SettlementSyncJobHandler.SellerDiscount("{\"sellerDiscount\":\"0\",\"sellerCouponDiscount\":\"0\"}"));
        Assert.Null(N11SettlementSyncJobHandler.Commission(20.34m, null, 799m, MarketplaceFinanceCategories.Sale, N11SettlementSyncJobHandler.SellerDiscount("{\"paymentAmount\":\"799\"}")));
        Assert.Null(N11SettlementSyncJobHandler.Commission(20.34m, null, 50m, MarketplaceFinanceCategories.Sale, 100m));
    }

    [Fact]
    public void Pazarama_takes_the_money_movements_commission_unless_one_left_it_out()
    {
        var (read, unknown) = (Guid.NewGuid(), Guid.NewGuid());
        var orders = new List<ReportMarketplaceCommissions.Order> { new(read, Store, "PAZARAMA", "1", 1, []), new(unknown, Store, "PAZARAMA", "2", 1, []) };
        var records = new List<ReportMarketplaceCommissions.Record> { Pz("t1", "1", 75m), Pz("t2", "1", -15m), Pz("t3", "2", 50m), Pz("t4", "2", null) };

        var real = ReportMarketplaceCommissions.ByOrder(orders, records);

        Assert.Equal(60m, real[read]);
        Assert.False(real.ContainsKey(unknown));
    }

    [Theory]
    [InlineData("HEPSIBURADA", "Hepsiburada muhasebe")]
    [InlineData("N11", "N11 hakediş")]
    [InlineData("PAZARAMA", "Pazarama finans")]
    public void An_orders_profit_labels_the_real_commission_real_and_the_estimate_estimated(string platform, string source)
    {
        var (real, estimated) = (Guid.NewGuid(), Guid.NewGuid());
        var (lineA, lineB) = (Guid.NewGuid(), Guid.NewGuid());
        var start = new DateTimeOffset(2026, 11, 3, 21, 0, 0, TimeSpan.Zero);
        var at = start.AddHours(12);
        var input = new ReportInput(new ReportPeriod(new DateOnly(2026, 11, 4), new DateOnly(2026, 11, 4), start, start.AddDays(1)), ReportBuckets.Day,
            TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul"),
            new Dictionary<Guid, ReportChannelView> { [Store] = new(Store, platform, platform, false) },
            [
                new() { Id = real, ConnectionId = Store, OrderNumber = "R", DerivedStatus = "DELIVERED", Amount = 600m, LineValue = 600m, RealAt = at, OrderedAt = at },
                new() { Id = estimated, ConnectionId = Store, OrderNumber = "E", DerivedStatus = "DELIVERED", Amount = 600m, LineValue = 600m, RealAt = at, OrderedAt = at }
            ],
            new Dictionary<Guid, ReportOrderExtra>(),
            [
                new() { Id = lineA, OrderId = real, Title = "Ceket", Sku = "A", UnitPrice = 600m, OrderedQuantity = 1m, VatRate = 20m, CostPrice = 200m },
                new() { Id = lineB, OrderId = estimated, Title = "Ceket", Sku = "A", UnitPrice = 600m, OrderedQuantity = 1m, VatRate = 20m, CostPrice = 200m }
            ],
            new Dictionary<Guid, ReportLineExtra>
            {
                [lineA] = new() { Id = lineA, CommissionRate = "18" },
                [lineB] = new() { Id = lineB, CommissionRate = "18" }
            },
            [], [], new ReportCatalogNames(new Dictionary<Guid, string>(), new Dictionary<Guid, string>()), false,
            OrderCommissions: new Dictionary<Guid, decimal> { [real] = 120m });

        var views = ReportOrderProfit.Build(input, ReportBuilder.Facts(input).Orders).ToDictionary(view => view.OrderId);

        var gercek = views[real].Costs.Single(cost => cost.Key == "commission");
        Assert.Equal((120m, false, "Gerçek Komisyon"), (gercek.Amount, gercek.Estimated, gercek.Label));
        Assert.StartsWith(source, gercek.Source);
        var tahmini = views[estimated].Costs.Single(cost => cost.Key == "commission");
        // Pazarama sends no rate on the order: its estimate is the store's rate over the read orders. Hepsiburada adds 20 % VAT
        // to its rate (108 x 1.20).
        Assert.Equal((platform switch { "PAZARAMA" => 120m, "HEPSIBURADA" => 129.60m, _ => 108m }, true, "Tahmini Komisyon"), (tahmini.Amount, tahmini.Estimated, tahmini.Label));

        var previous = input with { Orders = [], Lines = [], LineExtras = new Dictionary<Guid, ReportLineExtra>(), OrderCommissions = null };
        var commission = ReportBuilder.Build(input, previous, new Dictionary<Guid, decimal>()).Costs.Commission!;
        Assert.Equal((120m, 1), (commission.Real, commission.RealOrders));
        // What the estimate said for the same order (Pazarama has no rate on the order to estimate from).
        Assert.Equal(platform switch { "PAZARAMA" => 0m, "HEPSIBURADA" => 129.60m, _ => 108m }, commission.EstimatedForSettled);
        Assert.Equal(commission.Real + commission.EstimatedForUnsettled, commission.Combined);
    }
}
