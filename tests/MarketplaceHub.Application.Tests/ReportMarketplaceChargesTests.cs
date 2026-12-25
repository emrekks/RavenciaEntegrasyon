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
        Assert.Equal(new ReportOrderCharges(98.39m, 20.06m, 7.26m, false), sale);

        // A return: the cargo twice, the payment fee and the tax given back.
        var returned = Of("HEPSIBURADA", [Hb("a", "ShipmentCostSharingExpense", 98.39m), Hb("b", "ShipmentCostSharingExpense", 98.39m), Hb("c", "PaymentServiceCostReflection", 6.87m),
            Hb("d", "PaymentServiceCostReflectionRefund", 0m, 6.87m), Hb("e", "Stoppage", 7.26m), Hb("f", "StoppageRefund", 0m, 7.26m)], 1, "P1");
        Assert.Equal(new ReportOrderCharges(196.78m, 0m, 0m, true), returned);
        Assert.Equal(196.78m, returned.CargoOf(true));
        // Only the way out billed: the record is short of a fully returned order.
        Assert.Null(sale.CargoOf(true));
        Assert.Equal(98.39m, sale.CargoOf(false));

        // One of two packages billed, and an amount in another currency: unknown.
        Assert.Equal(ReportOrderCharges.None, Of("HEPSIBURADA", [Hb("a", "ShipmentCostSharingExpense", 98.39m)], 1, "P1", "P2"));
        Assert.Null(Of("HEPSIBURADA", [Hb("a", "ShipmentCostSharingExpense", 3m, currency: "USD"), Hb("d", "Stoppage", 7.26m)], 1, "P1").Cargo);
        // A record that says nothing of the service fee leaves it unknown, never 0.
        Assert.Null(Of("HEPSIBURADA", [Hb("a", "ShipmentCostSharingExpense", 98.39m)], 1, "P1").ServiceFee);
    }

    private static ReportMarketplaceCommissions.Record N11(string item, decimal cargo, decimal settled, bool back = false, decimal deducted = 185.76m, decimal paid = 799m)
    {
        string Text(decimal value) => value.ToString(CultureInfo.InvariantCulture);
        var raw = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["paymentAmount"] = Text(paid),
            ["deductionAmount"] = Text(deducted),
            ["cargoPrice"] = Text(cargo),
            ["settlementAmount"] = Text(settled),
            ["serviceFee"] = "5.33",
            ["serviceFeeVat"] = "1.06",
            ["adFee"] = "7.99",
            ["adFeeVat"] = "1.60"
        });
        return new(Store, N11SettlementSyncJobHandler.Source, $"{item}:20261101", "Success", back ? MarketplaceFinanceCategories.Return : MarketplaceFinanceCategories.Sale, "O-1", null, 0m, paid, 162.52m, 20.34m, raw);
    }

    [Fact]
    public void N11_takes_the_cargo_its_settlement_proves_and_the_fees_of_a_sale()
    {
        Assert.Equal(new ReportOrderCharges(222.30m, 15.98m, null, false), Of("N11", [N11("1", 222.30m, 390.94m)]));
        // 0 is n11 not naming the cargo, and a line whose settlement does not add up proves none.
        Assert.Null(Of("N11", [N11("1", 0m, 613.24m)]).Cargo);
        Assert.Null(Of("N11", [N11("1", 222.30m, 613.24m)]).Cargo);
        // One of two items settled so far.
        Assert.Equal(ReportOrderCharges.None, Of("N11", [N11("1", 222.30m, 390.94m)], 2));
        // A return line's fees are of an unknown sign: the estimate stays.
        Assert.Null(Of("N11", [N11("1", 111.15m, 502.09m), N11("1", 0m, -613.24m, true, -185.76m, -799m)]).ServiceFee);
    }

    private static ReportMarketplaceCommissions.Record Pz(string code, decimal amount, decimal commission, decimal allowance, decimal fee, decimal cargo, decimal stoppage, bool listed = true) =>
        new(Store, PazaramaFinanceSyncJobHandler.Source, code, "Ödeme Yapıldı", amount < 0 ? MarketplaceFinanceCategories.Return : MarketplaceFinanceCategories.Sale, "O-1", null, 0m, 0m, listed ? commission : null,
            RawJson: JsonSerializer.Serialize(new RemoteFinanceTransaction(code, "Ödeme Yapıldı", amount, commission, allowance, 0m, fee, cargo, stoppage, 0, DateTimeOffset.UnixEpoch, null)));

    [Fact]
    public void Pazarama_takes_the_amounts_that_add_up_to_the_allowance()
    {
        var sale = Pz("1", 799m, 115.05m, 556.08m, 8.28m, 112.33m, 7.26m);
        Assert.Equal(new ReportOrderCharges(112.33m, 8.28m, 7.26m, false), Of("PAZARAMA", [sale]));
        // A refund names its cargo debt without the ways it covers: the cargo stays an estimate, the tax comes back.
        Assert.Equal(new ReportOrderCharges(null, 8.28m, 0m, false), Of("PAZARAMA", [sale, Pz("1:RETURN", -799m, -115.05m, -676.69m, 0m, 224.66m, 7.26m)]));
        Assert.Equal(ReportOrderCharges.None, Of("PAZARAMA", [Pz("1", 799m, 115.05m, 600m, 8.28m, 112.33m, 7.26m)]));
        Assert.Equal(ReportOrderCharges.None, Of("PAZARAMA", [Pz("1", 799m, 115.05m, 556.08m, 8.28m, 112.33m, 7.26m, listed: false)]));
    }

    private static ReportInput Input(string platform, string? carrier, IReadOnlyDictionary<Guid, ReportOrderCharges>? charges, decimal paid, decimal discount = 0m, int orders = 1, ReportFinance? finance = null,
        IReadOnlyDictionary<Guid, ReportOrderExtra>? extras = null)
    {
        var day = new DateOnly(2026, 11, 10);
        var start = new DateTimeOffset(2026, 11, 9, 21, 0, 0, TimeSpan.Zero);
        var ids = Enumerable.Range(0, orders).Select(index => index == 0 ? Id : Guid.NewGuid()).ToList();
        return new(new ReportPeriod(day, day, start, start.AddDays(1)), ReportBuckets.Day, TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul"),
            new Dictionary<Guid, ReportChannelView> { [Store] = new(Store, platform, platform, false) },
            [.. ids.Select((id, index) => new ReportOrderRow { Id = id, ConnectionId = Store, OrderNumber = $"O-{index + 1}", DerivedStatus = "DELIVERED", Amount = paid + discount, LineValue = paid + discount, RealAt = start.AddHours(12), OrderedAt = start.AddHours(12) })],
            extras ?? new Dictionary<Guid, ReportOrderExtra>(),
            [.. ids.Select(id => new ReportLineRow { Id = Guid.NewGuid(), OrderId = id, Title = "Bluz", Sku = "B", UnitPrice = paid, PlatformDiscount = discount, OrderedQuantity = 1m, VatRate = 10m, CostPrice = 100m })],
            new Dictionary<Guid, ReportLineExtra>(), [], [.. ids.Select(id => new ReportPackageRow { Id = Guid.NewGuid(), OrderId = id, CargoProvider = carrier })],
            new ReportCatalogNames(new Dictionary<Guid, string>(), new Dictionary<Guid, string>()), false, finance, OrderCharges: charges);
    }

    // Two orders, one billed: the report's totals are the order profits' added up, and only the unbilled one is an estimate.
    [Fact]
    public void The_report_takes_the_recorded_charges_and_estimates_only_the_other_order()
    {
        var input = Input("HEPSIBURADA", "hepsiJET", new Dictionary<Guid, ReportOrderCharges> { [Id] = new(98.40m, 6.87m, 7.26m, false) }, 880m, orders: 2);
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
        Assert.Equal(expected == "TR" ? 100m : 0m, ReportCosts.Build(input, orders).NetVat!.SalesVat);
    }
}
