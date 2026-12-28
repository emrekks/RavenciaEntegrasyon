using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Plan 4.2: a Shopify order is costed from what its own shop entered; with nothing entered its cargo and card costs are unknown, never
// another shop's figures and never 0.
public sealed class StoreOrderCostsTests
{
    private const string Entered = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":true,"OrderCosts":{"Cargo":80,"CardPercent":3.5,"CardFixed":0,"PlatformPercent":1,"PaysReturnCargo":true}}""";

    // Settings stored before the invoice switch existed carry none: saving another setting must not turn it on (review, 28 Dec 2026).
    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"ExternalWritesEnabled":true}""", false)]
    [InlineData("""{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":true}""", true)]
    public void A_shop_stored_without_the_invoice_switch_reads_it_off(string settingsJson, bool expected) =>
        Assert.Equal(expected, MarketplaceConnectionService.ReadShopifySettings(new()
        {
            PlatformCode = "SHOPIFY",
            Environment = "PRODUCTION",
            DisplayName = "Shopify",
            ExternalStoreId = "store",
            Status = "ACTIVE",
            ApiVersion = "v1",
            SettingsJson = settingsJson
        }).InvoiceCreationEnabled);

    [Fact]
    public void The_entered_costs_are_read_whole_or_not_at_all()
    {
        Assert.Equal(new StoreOrderCosts(80m, 3.5m, 0m, 1m, true), StoreOrderCosts.Read(Entered));
        Assert.Null(StoreOrderCosts.Read("""{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":true}"""));
        Assert.Null(StoreOrderCosts.Read(Entered.Replace("\"CardFixed\":0,", "", StringComparison.Ordinal)));
        Assert.Null(StoreOrderCosts.Read(Entered.Replace("\"Cargo\":80", "\"Cargo\":-80", StringComparison.Ordinal)));
        Assert.Null(StoreOrderCosts.Read("not json"));
        Assert.Null(StoreOrderCosts.Read(null));
    }

    [Theory]
    [InlineData(null, 63.15)]
    [InlineData("[]", 63.15)]
    [InlineData("""["iyzico"]""", 63.15)]
    [InlineData("""["gift_card"]""", 63.15)]
    [InlineData("""["iyzico","Cash on Delivery (COD)"]""", 63.15)]
    [InlineData("""["Cash on Delivery (COD)"]""", 0)]
    [InlineData("""["Kapıda Ödeme"]""", 0)]
    [InlineData("""["Bank Deposit"]""", 0)]
    [InlineData("""["Havale / EFT"]""", 0)]
    [InlineData("not json", 63.15)]
    public void The_card_costs_are_taken_unless_the_order_was_paid_by_transfer_or_at_the_door(string? gateways, decimal expected) =>
        Assert.Equal(expected, StoreOrderCosts.Host.PaymentFee(1000m, gateways));

    [Fact]
    public void A_shop_that_pays_the_return_cargo_pays_both_ways()
    {
        var store = new StoreOrderCosts(80m, 0m, 0m, 0m, PaysReturnCargo: true);
        Assert.Equal(160m, ReportPlatformCosts.For("SHOPIFY", 1000m, 0m, true, null, null, store: store).Cargo);
        Assert.Equal(80m, ReportPlatformCosts.For("SHOPIFY", 1000m, 0m, false, null, null, store: store).Cargo);
    }

    [Fact]
    public void A_shop_that_entered_nothing_has_unknown_costs_and_no_profit()
    {
        var unknown = Input(null);
        var view = Assert.Single(ReportOrderProfit.Build(unknown, ReportBuilder.Facts(unknown).Orders));
        Assert.Null(view.Costs.Single(cost => cost.Key == "cargo").Amount);
        Assert.Null(view.Costs.Single(cost => cost.Key == "paymentFee").Amount);
        Assert.Null(view.Profit);
        Assert.Equal((1, 0), (ReportOrderProfit.Totals([view]).MissingCargo, ReportOrderProfit.Totals([view]).ProfitOrders));

        var report = ReportBuilder.Build(unknown, unknown with { Orders = [], Lines = [] }, new Dictionary<Guid, decimal>());
        var cargo = report.Costs.Cargo!;
        Assert.Equal((1, 1, 0m, 0m), (cargo.PlatformOrders, cargo.StoreCostsMissingOrders, cargo.PlatformEstimated, cargo.Combined));
        Assert.Null(cargo.DesiSources);
        Assert.DoesNotContain(report.Costs.Lines, line => line.Category == "PAYMENT_FEE");
        Assert.Contains(report.DataNotes, note => note.StartsWith("Eksik: kargo ve ödeme kesintisi. 1 Shopify siparişinin", StringComparison.Ordinal));
        Assert.DoesNotContain(report.DataNotes, note => note.Contains("120 ₺", StringComparison.Ordinal));
        // No profit rate either: Stok's Tahmini Kâr would count the unknown costs as none.
        Assert.Null(ReportProfitRate.Of(report));
    }

    [Fact]
    public void The_reports_cost_an_order_with_its_shops_own_figures()
    {
        var input = Input(new StoreOrderCosts(80m, 3.5m, 0m, 1m, false));
        var view = Assert.Single(ReportOrderProfit.Build(input, ReportBuilder.Facts(input).Orders));
        Assert.Equal((80m, 45m), (view.Costs.Single(cost => cost.Key == "cargo").Amount, view.Costs.Single(cost => cost.Key == "paymentFee").Amount));
        Assert.NotNull(view.Profit);
        var report = ReportBuilder.Build(input, input with { Orders = [], Lines = [] }, new Dictionary<Guid, decimal>());
        Assert.Equal((80m, 0), (report.Costs.Cargo!.PlatformEstimated, report.Costs.Cargo.StoreCostsMissingOrders));
        Assert.NotNull(ReportProfitRate.Of(report));
        Assert.Contains(report.DataNotes, note => note.Contains("sipariş başına 80 ₺ kargo ve kartlı ödemede %3,5 + 0 ₺ kart, %1 Shopify", StringComparison.Ordinal));
    }

    private static ReportInput Input(StoreOrderCosts? costs)
    {
        var (store, order, line) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var day = new DateOnly(2026, 12, 20);
        var start = new DateTimeOffset(2026, 12, 19, 21, 0, 0, TimeSpan.Zero);
        return new ReportInput(new ReportPeriod(day, day, start, start.AddDays(1)), ReportBuckets.Day, TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul"),
            new Dictionary<Guid, ReportChannelView> { [store] = new(store, "SHOPIFY", "Shopify", false) },
            [new() { Id = order, ConnectionId = store, OrderNumber = "S-1", DerivedStatus = "DELIVERED", Amount = 1000m, LineValue = 1000m, RealAt = start.AddHours(12), OrderedAt = start.AddHours(12) }],
            new Dictionary<Guid, ReportOrderExtra>(),
            [new() { Id = line, OrderId = order, Title = "Bluz", Sku = "B-1", UnitPrice = 1000m, OrderedQuantity = 1m, VatRate = 10m, CostPrice = 150m }],
            new Dictionary<Guid, ReportLineExtra>(), [], [], new ReportCatalogNames(new Dictionary<Guid, string>(), new Dictionary<Guid, string>()), false,
            StoreCosts: costs is null ? null : new Dictionary<Guid, StoreOrderCosts> { [store] = costs });
    }
}
