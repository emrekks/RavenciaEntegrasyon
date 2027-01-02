using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The cargo, service fee and withholding tax of a Hepsiburada, n11 or Pazarama order come from the marketplace's own
// finance records where they say them; every other amount keeps its tariff estimate, labelled as one.
public sealed class ReportMarketplaceChargesTests
{
    private static readonly Guid Store = Guid.NewGuid();
    private static readonly Guid Id = Guid.NewGuid();

    private static ReportMarketplaceCommissions.Record Hb(string id, string type, decimal debt, decimal credit = 0m, string? package = "P1", string currency = "TRY") =>
        new(Store, HepsiburadaFinanceSyncJobHandler.Source, id, type, HepsiburadaFinanceSyncJobHandler.Category(type), "O-1", package, debt, credit, null, Currency: currency);

    private static ReportOrderCharges Of(string platform, IReadOnlyList<ReportMarketplaceCommissions.Record> records, int lines = 1, params string[] packages) =>
        ReportMarketplaceCharges.ByOrder([new(Id, Store, platform, "O-1", lines, packages)], records).GetValueOrDefault(Id) ?? ReportOrderCharges.None;

    [Fact]
    public void Hepsiburada_nets_each_kind_of_charge_and_leaves_an_incomplete_one_unknown()
    {
        var sale = Of("HEPSIBURADA", [Hb("a", "ShipmentCostSharingExpense", 98.39m), Hb("b", "PaymentServiceCostReflection", 6.87m), Hb("c", "ProcessingFeeExpense", 13.19m), Hb("d", "Stoppage", 7.26m), Hb("e", "Commission", 162m)], 1, "P1");
        Assert.Equal(new ReportOrderCharges(98.39m, 20.06m, 7.26m), sale);

        // A return: the cargo twice, the payment fee and the tax given back.
        var returned = Of("HEPSIBURADA", [Hb("a", "ShipmentCostSharingExpense", 98.39m), Hb("b", "ShipmentCostSharingExpense", 98.39m, package: "R1"), Hb("c", "PaymentServiceCostReflection", 6.87m),
            Hb("d", "PaymentServiceCostReflectionRefund", 0m, 6.87m), Hb("e", "Stoppage", 7.26m), Hb("f", "StoppageRefund", 0m, 7.26m)], 1, "P1");
        Assert.Equal(new ReportOrderCharges(196.78m, 0m, 0m, true, true, true), returned);
        Assert.Equal(returned, returned.WithReturn());
        // Only the way out billed and nothing given back yet: the records are short of a returned order.
        Assert.Equal(ReportOrderCharges.None, sale.WithReturn());
        // Hepsiburada writes a parcel's cargo once per order line: three records of one parcel are no way back.
        var lines = Of("HEPSIBURADA", [Hb("a", "ShipmentCostSharingExpense", 40m), Hb("b", "ShipmentCostSharingExpense", 30m), Hb("c", "ShipmentCostSharingExpense", 28.39m)], 3, "P1");
        Assert.Equal((98.39m, false), (lines.Cargo, lines.ReturnCargo));
        Assert.Null(lines.WithReturn().Cargo);

        // One of two packages billed, and an amount in another currency: unknown.
        Assert.Equal(ReportOrderCharges.None, Of("HEPSIBURADA", [Hb("a", "ShipmentCostSharingExpense", 98.39m)], 1, "P1", "P2"));
        Assert.Null(Of("HEPSIBURADA", [Hb("a", "ShipmentCostSharingExpense", 3m, currency: "USD"), Hb("d", "Stoppage", 7.26m)], 1, "P1").Cargo);
        // A record that says nothing of the service fee leaves it unknown, never 0.
        Assert.Null(Of("HEPSIBURADA", [Hb("a", "ShipmentCostSharingExpense", 98.39m)], 1, "P1").ServiceFee);
    }

    private static ReportMarketplaceCommissions.Record N11(string item, decimal cargo, decimal settled, bool back = false, decimal deducted = 185.76m, decimal paid = 799m, params (string Name, string Value)[] more)
    {
        string Text(decimal value) => value.ToString(CultureInfo.InvariantCulture);
        var fields = new Dictionary<string, string>
        {
            ["paymentAmount"] = Text(paid),
            ["deductionAmount"] = Text(deducted),
            ["cargoPrice"] = Text(cargo),
            ["settlementAmount"] = Text(settled),
            ["serviceFee"] = "5.33",
            ["serviceFeeVat"] = "1.06",
            ["adFee"] = "7.99",
            ["adFeeVat"] = "1.60"
        };
        foreach (var (name, value) in more) fields[name] = value;
        var raw = JsonSerializer.Serialize(fields);
        return new(Store, N11SettlementSyncJobHandler.Source, $"{item}:20261101", "Success", back ? MarketplaceFinanceCategories.Return : MarketplaceFinanceCategories.Sale, "O-1", null, 0m, paid, 162.52m, 20.34m, raw);
    }

    [Fact]
    public void N11_takes_the_cargo_its_settlement_proves_and_the_fees_of_a_sale()
    {
        Assert.Equal(new ReportOrderCharges(222.30m, 15.98m, null), Of("N11", [N11("1", 222.30m, 390.94m)]));
        // n11 writes a two-line order's cargo on one line only; 0 on every line is n11 not naming it, and a line whose
        // settlement does not add up proves none.
        Assert.Equal(222.30m, Of("N11", [N11("1", 222.30m, 390.94m), N11("2", 0m, 613.24m)], 2).Cargo);
        Assert.Null(Of("N11", [N11("1", 0m, 613.24m)]).Cargo);
        Assert.Null(Of("N11", [N11("1", 222.30m, 613.24m)]).Cargo);
        // One of two items settled so far.
        Assert.Equal(ReportOrderCharges.None, Of("N11", [N11("1", 222.30m, 390.94m)], 2));
        // A return line's fees are of an unknown sign: the estimate stays.
        Assert.Null(Of("N11", [N11("1", 111.15m, 502.09m), N11("1", 0m, -613.24m, true, -185.76m, -799m)]).ServiceFee);
        // So does it beside an export fee, whose meaning is not known.
        Assert.Null(Of("N11", [N11("1", 222.30m, 390.94m, more: ("exportSalesFee", "12.50"))]).ServiceFee);
        Assert.Null(Of("N11", [N11("1", 222.30m, 390.94m, more: ("exportSalesFeeVat", "2.50"))]).ServiceFee);
    }

    // 799 x 20.34 % + 15.98 of fees + the tax = 185.76, the tax 1 % of the VAT-free 726.36, whose VAT is 72.64.
    [Fact]
    public void N11_takes_the_withholding_tax_that_closes_the_deduction()
    {
        decimal? Tax(string vat, string rate, string discount = "0", string coupon = "0") =>
            Of("N11", [N11("1", 222.30m, 390.94m, more: [("taxDeduction", vat), ("taxDeductionRate", rate), ("sellerDiscount", discount), ("sellerCouponDiscount", coupon)])]).Stoppage;
        Assert.Equal(7.26m, Tax("72.64", "10"));
        // Missing, 0 or not adding up: the estimate stays.
        Assert.Null(Tax("0", "10"));
        Assert.Null(Tax("72.64", "0"));
        Assert.Null(Tax("72.64", "20"));
        Assert.Null(Tax("72.64", "10", coupon: "5"));
        Assert.Null(Of("N11", [N11("1", 222.30m, 390.94m)]).Stoppage);
        // A return: neither the tax nor the fees are known to have come back.
        var sold = Of("N11", [N11("1", 222.30m, 390.94m, more: [("taxDeduction", "72.64"), ("taxDeductionRate", "10"), ("sellerDiscount", "0"), ("sellerCouponDiscount", "0")])]);
        Assert.Equal(ReportOrderCharges.None, sold.WithReturn());
    }

    private static ReportMarketplaceCommissions.Record Pz(string code, decimal amount, decimal commission, decimal allowance, decimal fee, decimal cargo, decimal stoppage, bool listed = true) =>
        new(Store, PazaramaFinanceSyncJobHandler.Source, code, "Ödeme Yapıldı", amount < 0 ? MarketplaceFinanceCategories.Return : MarketplaceFinanceCategories.Sale, "O-1", null, 0m, 0m, listed ? commission : null,
            RawJson: JsonSerializer.Serialize(new RemoteFinanceTransaction(code, "Ödeme Yapıldı", amount, commission, allowance, 0m, fee, cargo, stoppage, 0, DateTimeOffset.UnixEpoch, null)));

    [Fact]
    public void Pazarama_takes_the_amounts_that_add_up_to_the_allowance()
    {
        var sale = Pz("1", 799m, 115.05m, 556.08m, 8.28m, 112.33m, 7.26m);
        Assert.Equal(new ReportOrderCharges(112.33m, 8.28m, 7.26m, ReturnFee: true), Of("PAZARAMA", [sale]));
        // A refund names its cargo debt without the ways it covers: the cargo stays an estimate, the tax comes back.
        Assert.Equal(new ReportOrderCharges(null, 8.28m, 0m, ReturnFee: true, ReturnTax: true), Of("PAZARAMA", [sale, Pz("1:RETURN", -799m, -115.05m, -676.69m, 0m, 224.66m, 7.26m)]));
        Assert.Equal(ReportOrderCharges.None, Of("PAZARAMA", [Pz("1", 799m, 115.05m, 600m, 8.28m, 112.33m, 7.26m)]));
        Assert.Equal(ReportOrderCharges.None, Of("PAZARAMA", [Pz("1", 799m, 115.05m, 556.08m, 8.28m, 112.33m, 7.26m, listed: false)]));
    }

    private static ReportInput Input(string platform, string? carrier, IReadOnlyDictionary<Guid, ReportOrderCharges>? charges, decimal paid, decimal discount = 0m, int orders = 1, ReportFinance? finance = null,
        IReadOnlyDictionary<Guid, ReportOrderExtra>? extras = null, decimal units = 1m, decimal returned = 0m, Guid? otherStore = null)
    {
        var store = otherStore ?? Store;
        var day = new DateOnly(2026, 11, 10);
        var start = new DateTimeOffset(2026, 11, 9, 21, 0, 0, TimeSpan.Zero);
        var ids = Enumerable.Range(0, orders).Select(index => index == 0 && otherStore is null ? Id : Guid.NewGuid()).ToList();
        return new(new ReportPeriod(day, day, start, start.AddDays(1)), ReportBuckets.Day, TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul"),
            new Dictionary<Guid, ReportChannelView> { [store] = new(store, platform, platform, false) },
            [.. ids.Select((id, index) => new ReportOrderRow { Id = id, ConnectionId = store, OrderNumber = $"O-{index + 1}", DerivedStatus = "DELIVERED", Amount = paid + discount, LineValue = paid + discount, LineBack = (paid + discount) * returned / units, RealAt = start.AddHours(12), OrderedAt = start.AddHours(12) })],
            extras ?? new Dictionary<Guid, ReportOrderExtra>(),
            [.. ids.Select(id => new ReportLineRow { Id = Guid.NewGuid(), OrderId = id, Title = "Bluz", Sku = "B", UnitPrice = paid / units, PlatformDiscount = discount / units, OrderedQuantity = units, ReturnedQuantity = returned, VatRate = 10m, CostPrice = 100m })],
            new Dictionary<Guid, ReportLineExtra>(), [], [.. ids.Select(id => new ReportPackageRow { Id = Guid.NewGuid(), OrderId = id, CargoProvider = carrier })],
            new ReportCatalogNames(new Dictionary<Guid, string>(), new Dictionary<Guid, string>()), false, finance, OrderCharges: charges,
            StoreCosts: platform == "SHOPIFY" ? new Dictionary<Guid, StoreOrderCosts> { [store] = StoreOrderCosts.Host } : null);
    }

    // The cargo bands begin at exactly 200 and 400 TL paid; Hepsiburada's own discount beside it must not leave a remainder below them.
    [Theory]
    [InlineData(400, 60, 98.39)]
    [InlineData(399.99, 60, 91.19)]
    [InlineData(200, 40, 91.19)]
    [InlineData(199.99, 40, 52.79)]
    public void A_payment_exactly_on_a_cargo_band_is_in_that_band(decimal paid, decimal discount, decimal cargo)
    {
        var input = Input("HEPSIBURADA", "hepsiJET", null, paid, discount);
        var order = Assert.Single(ReportBuilder.Facts(input).Orders);
        Assert.Equal(paid, ReportPlatformOrderCost.Paid(order));
        Assert.Equal(cargo, ReportCosts.Build(input, [order]).Cargo!.Combined);
    }

    // Two orders, one billed: the report's totals are the order profits' added up, and only the unbilled one is an estimate.
    [Fact]
    public void The_report_takes_the_recorded_charges_and_estimates_only_the_other_order()
    {
        var input = Input("HEPSIBURADA", "hepsiJET", new Dictionary<Guid, ReportOrderCharges> { [Id] = new(98.40m, 6.87m, 7.26m) }, 880m, orders: 2);
        var orders = ReportBuilder.Facts(input).Orders;

        var costs = ReportCosts.Build(input, orders);
        var profits = ReportOrderProfit.Build(input, orders);

        var cargo = costs.Cargo!;
        Assert.Equal((2, 98.40m, 1, 98.39m, 196.79m, 0m), (cargo.PlatformOrders, cargo.PlatformReal, cargo.PlatformBilledOrders, cargo.PlatformEstimated, cargo.Combined, cargo.Real));
        var fee = costs.Lines.Single(line => line.Category == MarketplaceFinanceCategories.ServiceFee);
        Assert.Equal((6.87m, 13.19m, 20.06m), (fee.OrderLinked, fee.Estimated, fee.Amount));
        var tax = costs.Lines.Single(line => line.Category == MarketplaceFinanceCategories.Stoppage);
        Assert.Equal((7.26m, 8.00m), (tax.OrderLinked, tax.Estimated));
        Assert.Equal(1, cargo.DesiSources!.Default);
        foreach (var (key, total) in new[] { ("cargo", cargo.Combined), ("serviceFee", fee.Amount), ("stoppage", tax.Amount) })
        {
            var rows = profits.Select(profit => profit.Costs.Single(cost => cost.Key == key)).ToList();
            Assert.Equal(total, rows.Sum(row => row.Amount));
            Assert.Equal([false, true], rows.Select(row => row.Estimated));
            Assert.Equal("Hepsiburada finans kaydından", rows[0].Source);
        }
        var channel = Assert.Single(costs.Channels);
        Assert.Equal(98.39m, channel.EstimatedCargo);
        Assert.Equal(98.40m, channel.Amounts.Single(amount => amount.Category == MarketplaceFinanceCategories.Cargo).Amount);
    }

    // Live: 298.86 paid beside Hepsiburada's own 226.14 discount was billed 91.19 = 75.99 + VAT, the barem of 200 to 400 TL.
    [Fact]
    public void Hepsiburadas_barem_goes_by_what_the_customer_paid()
    {
        var input = Input("HEPSIBURADA", "hepsiJET", null, 298.86m, 226.14m);
        Assert.Equal(91.19m, ReportCosts.Build(input, ReportBuilder.Facts(input).Orders).Cargo!.PlatformEstimated);
        // The other marketplaces' barem still goes by the order's amount.
        var n11 = Input("N11", "Aras Kargo", null, 298.86m, 226.14m);
        Assert.Equal(MoneyRounding.Round(90.50m * 1.0235m * 1.2m), ReportCosts.Build(n11, ReportBuilder.Facts(n11).Orders).Cargo!.PlatformEstimated);
    }

    // Advertising is entered with its VAT and names no order: 10,000 TL carries 1,666.67 TL of VAT to deduct. A penalty none.
    [Fact]
    public void The_vat_inside_the_periods_advertising_is_deducted()
    {
        ReportFinanceRow Row(string category, decimal debt) => new() { ConnectionId = Store, Source = "OTHER_FINANCIALS", ExternalId = category, RequestedType = "DeductionInvoices", TransactionType = category, Category = category, Debt = debt };
        decimal Expense(params ReportFinanceRow[] rows)
        {
            var input = Input("TRENDYOL", null, null, 1100m, finance: new ReportFinance(rows, [], new HashSet<(Guid, string)>(), new Dictionary<Guid, MarketplaceFinanceSyncState?>
            {
                [Store] = new() { ConnectionId = Store, CoveredThrough = DateTimeOffset.UnixEpoch }
            }));
            return ReportCosts.Build(input, ReportBuilder.Facts(input).Orders).NetVat!.ExpenseVat;
        }
        var without = Expense();
        Assert.InRange(Expense(Row(MarketplaceFinanceCategories.Advertising, 10_000m)) - without, 1666.66m, 1666.67m);
        Assert.Equal(without, Expense(Row(MarketplaceFinanceCategories.Penalty, 500m)));
    }

    [Theory]
    [InlineData("Germany", "DE")]
    [InlineData("United States", "US")]
    [InlineData("de", "DE")]
    [InlineData("Turkey", "TR")]
    [InlineData("Türkiye", "TR")]
    [InlineData("TR", "TR")]
    [InlineData(null, "TR")]
    [InlineData("Atlantis", ReportBuckets.UnknownCountry)]
    public void A_shopify_order_goes_to_the_country_its_address_names(string? country, string expected)
    {
        var input = Input("SHOPIFY", null, null, 1100m, extras: new Dictionary<Guid, ReportOrderExtra> { [Id] = new() { Id = Id, CountryName = country } });
        var orders = ReportBuilder.Facts(input).Orders;
        Assert.Equal(expected, Assert.Single(orders).Country);
        // An unknown country's sale carries VAT as in Turkey (never 0 %), as an estimate.
        var unknown = expected == ReportBuckets.UnknownCountry;
        var netVat = ReportCosts.Build(input, orders).NetVat!;
        Assert.Equal((expected == "TR" || unknown ? 100m : 0m, unknown ? 1 : 0), (netVat.SalesVat, netVat.UnknownCountryOrders));
        var profit = Assert.Single(ReportOrderProfit.Build(input, orders)).Costs.Single(cost => cost.Key == "netVat");
        Assert.Equal((netVat.Net, unknown), (profit.Amount, profit.Estimated));
        var notes = ReportBuilder.Build(input, input with { Orders = [] }, new Dictionary<Guid, decimal>()).DataNotes;
        Assert.Equal(unknown, notes.Any(note => note.StartsWith("1 siparişin ülkesi okunamadı", StringComparison.Ordinal)));
    }

    // One of two units came back and only the way out is billed: what was billed stands, the parcel back is estimated on top, and what was
    // not given back stays an estimate.
    [Fact]
    public void A_partial_return_without_its_own_records_estimates_the_way_back()
    {
        var charges = new ReportOrderCharges(98.40m, 6.87m, 14.52m);
        foreach (var (charged, real) in new[] { (charges, false), (charges with { ReturnCargo = true, ReturnFee = true, ReturnTax = true }, true) })
        {
            var input = Input("HEPSIBURADA", "hepsiJET", new Dictionary<Guid, ReportOrderCharges> { [Id] = charged }, 880m, units: 2m, returned: 1m);
            var orders = ReportBuilder.Facts(input).Orders;
            Assert.True(orders[0].Back > 0m && orders[0].Kept > 0m);
            var cargo = ReportCosts.Build(input, orders).Cargo!;
            Assert.Equal(real ? (98.40m, 1, 0m) : (0m, 0, 98.40m + 98.39m), (cargo.PlatformReal, cargo.PlatformBilledOrders, cargo.PlatformEstimated));
            foreach (var cost in Assert.Single(ReportOrderProfit.Build(input, orders)).Costs.Where(cost => cost.Key is "cargo" or "serviceFee" or "stoppage"))
                Assert.Equal(!real, cost.Estimated);
        }
    }

    // Nothing billed yet: a part sent back is a second parcel on every marketplace; not where the shop does not pay for it, nor in the own shop.
    [Theory]
    [InlineData("HEPSIBURADA", "hepsiJET")]
    [InlineData("N11", "Aras Kargo")]
    [InlineData("PAZARAMA", "Aras Kargo")]
    [InlineData("PTTAVM", null)]
    public void A_partial_return_costs_two_parcels_while_none_is_billed(string platform, string? carrier)
    {
        decimal? Cargo(decimal returned, bool pays = true)
        {
            var input = Input(platform, carrier, null, 880m, units: 2m, returned: returned) with { OwnCosts = new Dictionary<Guid, OwnStoreCosts> { [Store] = new(PaysReturnCargo: pays) } };
            return ReportCosts.Build(input, ReportBuilder.Facts(input).Orders).Cargo!.PlatformEstimated;
        }
        var oneWay = Cargo(0m);
        Assert.InRange(Cargo(1m)!.Value - 2m * oneWay!.Value, -0.01m, 0.01m);
        Assert.Equal((Cargo(2m), oneWay), (Cargo(1m), Cargo(1m, pays: false)));
    }

    // Live: list 1,040 TL, 157.50 of it Hepsiburada's own discount. Hepsiburada takes its service fee as a share of the 882.50 the customer paid,
    // and the withholding tax as 1 % of it without VAT. Without enough records of the store the fee stays the tariff's; a typed one wins.
    [Fact]
    public void Hepsiburadas_fee_and_tax_go_by_what_the_customer_paid()
    {
        var plain = Input("HEPSIBURADA", "hepsiJET", null, 882.50m, 157.50m);
        (decimal? Fee, decimal? Tax, string? Source) Of(ReportInput input)
        {
            var orders = ReportBuilder.Facts(input).Orders;
            var view = Assert.Single(ReportOrderProfit.Build(input, orders)).Costs.ToDictionary(cost => cost.Key);
            var lines = ReportCosts.Build(input, orders).Lines.ToDictionary(line => line.Category, line => line.Amount);
            Assert.Equal((view["serviceFee"].Amount, view["stoppage"].Amount), (lines.GetValueOrDefault(MarketplaceFinanceCategories.ServiceFee), lines.GetValueOrDefault(MarketplaceFinanceCategories.Stoppage)));
            return (view["serviceFee"].Amount, view["stoppage"].Amount, view["serviceFee"].Source);
        }
        Assert.Equal((13.19m, 8.02m, "Platformun 2026 tarifesinden"), Of(plain));
        var learned = plain with { LearnedFees = new Dictionary<Guid, ReportLearnedFee> { [Store] = new(0.0087m, 7m) } };
        Assert.Equal((7.68m, 8.02m, "Mağazanın son 60 gündeki Hepsiburada kayıtlarının ortalama oranından"), Of(learned));
        Assert.Equal(5m, Of(learned with { OwnCosts = new Dictionary<Guid, OwnStoreCosts> { [Store] = new(ServiceFee: 5m) } }).Fee);
        // Half of it sent back: the fee and the tax of the half still sold.
        var half = Input("HEPSIBURADA", "hepsiJET", null, 882.50m, 157.50m, units: 2m, returned: 1m) with { LearnedFees = learned.LearnedFees };
        Assert.Equal((3.84m, 4.01m), (Of(half).Fee, Of(half).Tax));
    }

    [Fact]
    public void A_stores_fee_is_learned_from_enough_settled_orders_without_a_return()
    {
        ReportLearnedFees.OrderFees Order(decimal paid, decimal fees, bool returned = false) => new(Store, paid, fees, returned);
        List<ReportLearnedFees.OrderFees> orders = [Order(1000m, 8.7m), Order(1000m, 8.7m), Order(500m, 4.35m), Order(500m, 4.35m + 13.19m), Order(1000m, 13.19m, returned: true), Order(0m, 8m)];
        Assert.Empty(ReportLearnedFees.Learn(orders));
        orders.Add(Order(1000m, 8.7m));
        var fee = ReportLearnedFees.Learn(orders)[Store];
        Assert.Equal((47.99m / 4000m, 47.99m / 5m), (fee.Share, fee.PerOrder));
    }

    // Trendyol's statement table reads its own part of a line: another marketplace's order, recorded or estimated, changes
    // the report's line but not that part.
    [Fact]
    public void Another_marketplaces_order_leaves_trendyols_statement_as_it_was()
    {
        var trendyol = Input("TRENDYOL", null, null, 1100m, finance: new ReportFinance(
            [new() { ConnectionId = Store, Source = "OTHER_FINANCIALS", ExternalId = "1", RequestedType = "DeductionInvoices", TransactionType = "Ceza", Category = MarketplaceFinanceCategories.ServiceFee, Debt = 13.19m, OrderNumber = "O-1" }],
            [new() { ConnectionId = Store, OrderNumber = "O-1", Amount = 98.34m }], new HashSet<(Guid, string)>(),
            new Dictionary<Guid, MarketplaceFinanceSyncState?> { [Store] = new() { ConnectionId = Store, CoveredThrough = DateTimeOffset.UnixEpoch } }));
        var hepsiburada = Input("HEPSIBURADA", "hepsiJET", null, 880m, orders: 2, otherStore: Guid.NewGuid());
        var both = trendyol with
        {
            Channels = trendyol.Channels.Concat(hepsiburada.Channels).ToDictionary(),
            Orders = [.. trendyol.Orders, .. hepsiburada.Orders],
            Lines = [.. trendyol.Lines, .. hepsiburada.Lines],
            Packages = [.. trendyol.Packages, .. hepsiburada.Packages],
            OrderCharges = new Dictionary<Guid, ReportOrderCharges> { [hepsiburada.Orders[0].Id] = new(98.40m, 6.87m, 7.26m) }
        };
        var before = ReportCosts.Build(trendyol, ReportBuilder.Facts(trendyol).Orders).Lines;
        var after = ReportCosts.Build(both, ReportBuilder.Facts(both).Orders).Lines;
        Assert.All(before, line => Assert.Null(line.Trendyol));
        foreach (var category in new[] { MarketplaceFinanceCategories.Cargo, MarketplaceFinanceCategories.ServiceFee, MarketplaceFinanceCategories.Stoppage })
        {
            var alone = before.Single(line => line.Category == category);
            var line = after.Single(line => line.Category == category);
            Assert.True(line.Amount > alone.Amount);
            Assert.Equal(new ReportCostShareView(alone.Amount, alone.Records, alone.OrderLinked, alone.Estimated), line.Trendyol);
        }
    }
}
