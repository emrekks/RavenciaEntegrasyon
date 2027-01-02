using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The figures a shop typed for its own deal with a marketplace (OwnStoreCosts): what the marketplace really charged beats them, they beat the
// panel's estimate, and with nothing typed every cost is what it was.
public sealed class OwnStoreCostsTests
{
    private static readonly Guid Store = Guid.CreateVersion7();
    private static readonly Guid Order = Guid.CreateVersion7();
    private static readonly OwnStoreCosts Typed = new(CommissionRate: 15m, Cargo: 80m, ServiceFee: 5m);

    // One order of 1.000 TL (VAT 10 %, cost 300) on a store of the platform; returned: the whole of it went back.
    private static ReportInput Input(string platform, OwnStoreCosts? own, ReportLineExtra? line = null, ReportFinance? finance = null, decimal? realCommission = null,
        ReportOrderCharges? charges = null, bool returned = false, int orders = 1)
    {
        var day = new DateOnly(2026, 12, 20);
        var start = new DateTimeOffset(2026, 12, 19, 21, 0, 0, TimeSpan.Zero);
        var ids = Enumerable.Range(0, orders).Select(index => index == 0 ? Order : Guid.CreateVersion7()).ToList();
        var lines = ids.Select(id => new ReportLineRow { Id = Guid.CreateVersion7(), OrderId = id, Title = "Bluz", Sku = "B", UnitPrice = 1000m, OrderedQuantity = 1m, ReturnedQuantity = returned ? 1m : 0m, VatRate = 10m, CostPrice = 300m }).ToList();
        return new(new ReportPeriod(day, day, start, start.AddDays(1)), ReportBuckets.Day, TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul"),
            new Dictionary<Guid, ReportChannelView> { [Store] = new(Store, platform, "Mağaza", false) },
            [.. ids.Select((id, index) => new ReportOrderRow { Id = id, ConnectionId = Store, OrderNumber = $"O-{index + 1}", DerivedStatus = returned ? "RETURNED" : "DELIVERED", Amount = 1000m, LineValue = 1000m,
                LineBack = returned ? 1000m : 0m, StoreFrontCode = platform == "TRENDYOL" ? "TR" : null, RealAt = start.AddHours(12), OrderedAt = start.AddHours(12) })],
            new Dictionary<Guid, ReportOrderExtra>(), lines,
            // The first order's line carries the rate, the others none.
            line is null ? new Dictionary<Guid, ReportLineExtra>() : new Dictionary<Guid, ReportLineExtra> { [lines[0].Id] = line },
            [], [.. ids.Select(id => new ReportPackageRow { Id = Guid.CreateVersion7(), OrderId = id, CargoProvider = "Aras" })],
            new ReportCatalogNames(new Dictionary<Guid, string>(), new Dictionary<Guid, string>()), false, finance,
            OrderCommissions: realCommission is { } net ? new Dictionary<Guid, decimal> { [Order] = net } : null,
            OrderCharges: charges is null ? null : new Dictionary<Guid, ReportOrderCharges> { [Order] = charges },
            OwnCosts: own is null ? null : new Dictionary<Guid, OwnStoreCosts> { [Store] = own });
    }

    // neverBilled: no cargo invoice of the store was ever read (a new shop); else it had one before.
    private static ReportFinance Statement(bool read = true, decimal? learned = null, bool neverBilled = false, params ReportCargoItemRow[] items) => new([], items, new HashSet<(Guid, string)>(),
        new Dictionary<Guid, MarketplaceFinanceSyncState?> { [Store] = read ? new() { ConnectionId = Store, CoveredThrough = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero) } : null },
        learned is { } amount ? new Dictionary<Guid, ReportCargoSample> { [Store] = new(amount, 1) } : null, neverBilled ? new HashSet<Guid> { Store } : null);

    private static ReportCargoItemRow Bill(decimal amount, bool back = false) =>
        new() { ConnectionId = Store, InvoiceSerialNumber = "K-1", OrderNumber = "O-1", ShipmentPackageType = back ? "İade Kargo Bedeli" : "Gönderi Kargo Bedeli", Amount = amount };

    private static ReportOrderProfitView Profit(ReportInput input) => ReportOrderProfit.Build(input, ReportBuilder.Facts(input).Orders).First(order => order.OrderNumber == "O-1");
    private static ReportOrderProfitCostView Cost(ReportInput input, string key) => Profit(input).Costs.Single(cost => cost.Key == key);

    // Each platform's rate on the line of a 1.000 TL sale (Hepsiburada adds its VAT), and what the rate typed by the shop gives without one.
    [Theory]
    [InlineData("TRENDYOL", 200)]
    [InlineData("HEPSIBURADA", 240)]
    [InlineData("N11", 200)]
    [InlineData("PTTAVM", 200)]
    public void The_commission_is_the_records_then_the_lines_then_the_typed_one(string platform, int fromLine)
    {
        var line = new ReportLineExtra { Commission = platform == "TRENDYOL" ? "20" : null, CommissionRate = platform is "HEPSIBURADA" or "N11" ? "20" : null, Komisyon = platform == "PTTAVM" ? "20" : null };

        var finance = platform == "TRENDYOL" ? Statement() : null;
        Assert.Equal(fromLine, Cost(Input(platform, Typed, line, finance), "commission").Amount);
        // Typed as it is taken: no VAT is added, Hepsiburada's neither.
        var typed = Cost(Input(platform, Typed, finance: finance), "commission");
        Assert.Equal((150m, true, "Mağazanın girdiği komisyon oranından (%15)"), (typed.Amount, typed.Estimated, typed.Source));
        Assert.Null(Cost(Input(platform, null, finance: finance), "commission").Amount);
        if (platform is "HEPSIBURADA" or "N11")
            Assert.Equal((133m, false), (Cost(Input(platform, Typed, line, realCommission: 133m), "commission").Amount, Cost(Input(platform, Typed, line, realCommission: 133m), "commission").Estimated));
    }

    [Fact]
    public void Pazarama_sends_no_rate_so_the_typed_one_stands_until_its_record_comes()
    {
        Assert.Null(Profit(Input("PAZARAMA", null)).Profit);
        Assert.Equal(150m, Cost(Input("PAZARAMA", Typed), "commission").Amount);
        Assert.NotNull(Profit(Input("PAZARAMA", Typed)).Profit);
        var real = Cost(Input("PAZARAMA", Typed, realCommission: 110m), "commission");
        Assert.Equal((110m, false), (real.Amount, real.Estimated));
        Assert.Contains("mağazanın girdiği komisyon oranı kullanıldı (Mağaza %15)", string.Join(' ', ReportBuilder.Build(Input("PAZARAMA", Typed), Input("PAZARAMA", Typed), new Dictionary<Guid, decimal>()).DataNotes), StringComparison.Ordinal);
    }

    [Fact]
    public void The_typed_rate_comes_before_the_stores_average()
    {
        var line = new ReportLineExtra { Commission = "20" };
        decimal? Second(OwnStoreCosts? own)
        {
            var input = Input("TRENDYOL", own, line, Statement(), orders: 2);
            return ReportOrderProfit.Build(input, ReportBuilder.Facts(input).Orders).Single(order => order.OrderNumber == "O-2").Costs.Single(cost => cost.Key == "commission").Amount;
        }

        Assert.Equal(200m, Second(null));
        Assert.Equal(150m, Second(Typed));
    }

    [Theory]
    [InlineData("HEPSIBURADA", 13.19)]
    [InlineData("PAZARAMA", 8.28)]
    [InlineData("N11", 20.04)]
    [InlineData("PTTAVM", 15)]
    public void The_other_marketplaces_cargo_and_fee_are_the_records_then_the_typed_ones_then_the_tariffs(string platform, double fee)
    {
        var share = OwnStoreCosts.FeeIsShare(platform);
        Assert.Equal(platform is "N11" or "PTTAVM", share);
        var own = share ? new OwnStoreCosts(Cargo: 80m, ServiceFeeRate: 1m) : new OwnStoreCosts(Cargo: 80m, ServiceFee: 5m);

        var (cargo, service) = (Cost(Input(platform, own), "cargo"), Cost(Input(platform, own), "serviceFee"));
        Assert.Equal((80m, true, "Mağazanın girdiği kargo tutarından"), (cargo.Amount, cargo.Estimated, cargo.Source));
        Assert.Equal((share ? 10m : 5m, true, "Mağazanın girdiği hizmet bedelinden"), (service.Amount, service.Estimated, service.Source));

        var record = new ReportOrderCharges(98.40m, 6.87m, 7.26m);
        Assert.Equal((98.40m, false), (Cost(Input(platform, own, charges: record), "cargo").Amount, Cost(Input(platform, own, charges: record), "cargo").Estimated));
        Assert.Equal((6.87m, false), (Cost(Input(platform, own, charges: record), "serviceFee").Amount, Cost(Input(platform, own, charges: record), "serviceFee").Estimated));

        // Nothing typed: today's tariff, to the word.
        Assert.Equal("Platformun 2026 kargo tarifesinden", Cost(Input(platform, null), "cargo").Source);
        Assert.Equal(((decimal)fee, "Platformun 2026 tarifesinden"), (Cost(Input(platform, null), "serviceFee").Amount, Cost(Input(platform, null), "serviceFee").Source));
        Assert.NotEqual(80m, Cost(Input(platform, null), "cargo").Amount);
    }

    [Fact]
    public void A_typed_cargo_goes_both_ways_unless_the_shop_does_not_pay_the_return()
    {
        var own = new OwnStoreCosts(Cargo: 80m);
        Assert.Equal(160m, Cost(Input("N11", own, returned: true), "cargo").Amount);
        Assert.Equal(80m, Cost(Input("N11", own with { PaysReturnCargo = false }, returned: true), "cargo").Amount);
        var tariff = Cost(Input("N11", null, returned: true), "cargo").Amount;
        Assert.Equal(tariff, Cost(Input("N11", new OwnStoreCosts(PaysReturnCargo: true), returned: true), "cargo").Amount);
        Assert.Equal(Cost(Input("N11", null), "cargo").Amount, Cost(Input("N11", new OwnStoreCosts(PaysReturnCargo: false), returned: true), "cargo").Amount);

        // The record of the shipment is the whole of it when no way back is owed; else it stands and the return's parcel is estimated beside it.
        var shipment = new ReportOrderCharges(98.40m, null, null);
        var half = Cost(Input("N11", null, returned: true, charges: shipment), "cargo");
        Assert.Equal((98.40m + Cost(Input("N11", null), "cargo").Amount, true), (half.Amount, half.Estimated));
        var free = Cost(Input("N11", new OwnStoreCosts(PaysReturnCargo: false), returned: true, charges: shipment), "cargo");
        Assert.Equal((98.40m, false), (free.Amount, free.Estimated));
    }

    [Fact]
    public void A_trendyol_parcel_is_the_invoices_then_the_typed_then_the_learned_then_the_starting_amount()
    {
        var own = new OwnStoreCosts(Cargo: 80m);
        var billed = Cost(Input("TRENDYOL", own, finance: Statement(learned: 98.34m, items: Bill(121.50m))), "cargo");
        Assert.Equal((121.50m, false, "Kargo faturasından"), (billed.Amount, billed.Estimated, billed.Source));
        var typed = Cost(Input("TRENDYOL", own, finance: Statement(learned: 98.34m)), "cargo");
        Assert.Equal((80m, true, "Mağazanın girdiği kargo tutarından; fatura kesilince kesin tutar yansır"), (typed.Amount, typed.Estimated, typed.Source));
        var learned = Cost(Input("TRENDYOL", null, finance: Statement(learned: 98.34m)), "cargo");
        Assert.Equal((98.34m, "Mağazanın güncel kargo tarifesinden; fatura kesilince kesin tutar yansır"), (learned.Amount, learned.Source));
        var starting = Cost(Input("TRENDYOL", null, finance: Statement(neverBilled: true)), "cargo");
        Assert.Equal((100m, true), (starting.Amount, starting.Estimated));
        Assert.Contains("başlangıç tutarı 100,00 ₺", starting.Source, StringComparison.Ordinal);
        // A typed 0 is an amount.
        var free = Cost(Input("TRENDYOL", new OwnStoreCosts(Cargo: 0m), finance: Statement(learned: 98.34m)), "cargo");
        Assert.Equal((0m, true), (free.Amount, free.Estimated));
    }

    [Fact]
    public void A_trendyol_return_costs_nothing_when_the_shop_does_not_pay_it_unless_it_was_billed()
    {
        Assert.Equal(200m, Cost(Input("TRENDYOL", null, finance: Statement(neverBilled: true), returned: true), "cargo").Amount);
        var free = new OwnStoreCosts(PaysReturnCargo: false);
        Assert.Equal(100m, Cost(Input("TRENDYOL", free, finance: Statement(neverBilled: true), returned: true), "cargo").Amount);
        Assert.Equal(190m, Cost(Input("TRENDYOL", free, finance: Statement(items: [Bill(100m), Bill(90m, back: true)]), returned: true), "cargo").Amount);
    }

    // A store that had a cargo invoice once and none in the 60 days before the period's end: its cargo is as unknown as before the starting
    // amount came, in the order's profit and in the period's report, whose sentences are the same to the word.
    [Fact]
    public void A_store_that_was_billed_before_never_starts_again()
    {
        var input = Input("TRENDYOL", null, new ReportLineExtra { Commission = "20" }, Statement());
        var facts = ReportBuilder.Facts(input).Orders;
        var (costs, profit) = (ReportCosts.Build(input, facts), Profit(input));
        var cargo = profit.Costs.Single(cost => cost.Key == "cargo");

        Assert.Equal((null, null, false, "Kargo faturası henüz yok ve son 60 günde faturalanmış kargo olmadığı için tahmin edilemedi"), (profit.Profit, cargo.Amount, cargo.Estimated, cargo.Source));
        Assert.Equal((1, 1, 0m), (costs.Cargo!.UnbilledOrders, costs.Cargo.UnestimatedOrders, costs.Cargo.Combined));
        Assert.Null(costs.Cargo.Estimated);
        Assert.Contains("Kargo, Trendyol kargo faturalarının paket satırlarından okunur: 0 siparişin kargo faturası geldi (0,00 ₺). Faturası henüz gelmeyen 1 siparişin kargosu tahmin edilemedi "
            + "(son 60 günde faturalanmış kargo yok); kargo eksiktir.", ReportCosts.Notes(costs, input, facts));
        Assert.Null(ReportPriceAssumptions.Build(input, facts, null).Stores.Single().Cargo);
        Assert.Null(OwnStoreCosts.None.TrendyolCargo(null, neverBilled: false));
    }

    // Until the statement is read the sales report leaves the store's costs out, so what the shop typed waits for it on both pages.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Before_the_statement_is_read_the_typed_figures_and_the_starting_amount_wait(bool neverBilled)
    {
        ReportInput Unread(OwnStoreCosts? own) => Input("TRENDYOL", own, new ReportLineExtra { Commission = "20" }, Statement(read: false, neverBilled: neverBilled));
        ReportOrderProfitView today = Profit(Unread(null)), typed = Profit(Unread(Typed));

        Assert.Null(typed.Profit);
        Assert.Equal(today.Costs, typed.Costs);
        string Costs(ReportInput input) => System.Text.Json.JsonSerializer.Serialize(ReportCosts.Build(input, ReportBuilder.Facts(input).Orders));
        Assert.Equal(Costs(Unread(null)), Costs(Unread(Typed)));
    }

    // Two stores, one waiting for its cargo invoice and one whose orders are all billed: the sentence names only the first one's amount.
    [Fact]
    public void The_estimate_note_leaves_out_a_store_whose_cargo_is_all_billed()
    {
        var other = Guid.CreateVersion7();
        var input = Input("TRENDYOL", Typed, new ReportLineExtra { Commission = "20" }, orders: 2);
        var billed = input.Orders[1];
        input = input with
        {
            Channels = new Dictionary<Guid, ReportChannelView>(input.Channels) { [other] = new(other, "TRENDYOL", "Öteki", false) },
            Orders = [input.Orders[0], new ReportOrderRow { Id = billed.Id, ConnectionId = other, OrderNumber = "X-1", DerivedStatus = "DELIVERED", Amount = 1000m, LineValue = 1000m, StoreFrontCode = "TR", RealAt = billed.RealAt, OrderedAt = billed.OrderedAt }],
            OwnCosts = new Dictionary<Guid, OwnStoreCosts> { [Store] = Typed, [other] = new(Cargo: 65m) },
            Finance = new ReportFinance([], [new() { ConnectionId = other, InvoiceSerialNumber = "K-9", OrderNumber = "X-1", ShipmentPackageType = "Gönderi Kargo Bedeli", Amount = 70m }], new HashSet<(Guid, string)>(),
                new Dictionary<Guid, MarketplaceFinanceSyncState?> { [Store] = new() { ConnectionId = Store, CoveredThrough = billed.RealAt }, [other] = new() { ConnectionId = other, CoveredThrough = billed.RealAt } })
        };
        var facts = ReportBuilder.Facts(input).Orders;
        var notes = string.Join(' ', ReportCosts.Notes(ReportCosts.Build(input, facts), input, facts));

        Assert.Contains("mağazanın girdiği kargo tutarıyla (80,00 ₺) tahmin edildi: 80,00 ₺.", notes, StringComparison.Ordinal);
        Assert.DoesNotContain("65,00", notes, StringComparison.Ordinal);
    }

    // A typed 0 is an estimate too: the report says how many orders were estimated at it, so the profit keeps its "Tahmini"; nothing typed
    // adds nothing to the answer.
    [Theory]
    [InlineData("TRENDYOL")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public void A_typed_zero_is_reported_as_an_estimate(string platform)
    {
        ReportCostsView Costs(OwnStoreCosts? own, ReportOrderCharges? charges = null)
        {
            var line = platform == "N11" ? new ReportLineExtra { CommissionRate = "20" } : new ReportLineExtra { Commission = "20" };
            var input = Input(platform, own, line, platform == "TRENDYOL" ? Statement(learned: 98.34m) : null, charges: charges);
            return ReportCosts.Build(input, ReportBuilder.Facts(input).Orders);
        }
        ReportCostLineView Fee(ReportCostsView costs) => costs.Lines.Single(line => line.Category == MarketplaceFinanceCategories.ServiceFee);

        var free = Costs(OwnStoreCosts.FeeIsShare(platform) ? new(CommissionRate: 0m, Cargo: 0m, ServiceFeeRate: 0m) : new(CommissionRate: 0m, Cargo: 0m, ServiceFee: 0m));
        Assert.Equal((0m, 0m, 1), (Fee(free).Amount, Fee(free).Estimated, Fee(free).TypedOrders));
        Assert.Equal((0m, 0), (free.Cargo!.Estimated, free.Cargo.UnestimatedOrders));
        if (platform == "TRENDYOL") Assert.Equal(1, free.Cargo.UnbilledOrders);
        Assert.Equal(platform == "PAZARAMA" ? 1 : null, free.Commission!.TypedOrders);

        Assert.DoesNotContain("TypedOrders", System.Text.Json.JsonSerializer.Serialize(Costs(null)), StringComparison.Ordinal);
        if (platform != "TRENDYOL") Assert.Null(Fee(Costs(Typed, new ReportOrderCharges(98.40m, 6.87m, 7.26m))).TypedOrders);
    }

    // The period's report counts what the order profits show, to the kuruş (the net VAT is rounded once, the orders' part by part), and its
    // note names the amount used.
    [Theory]
    [InlineData(true, "mağazanın girdiği kargo tutarıyla (80,00 ₺)", 160)]
    [InlineData(false, "100,00 ₺ başlangıç tutarıyla (mağazaya henüz kargo faturası gelmedi)", 200)]
    public void The_sales_report_counts_the_same_trendyol_amounts(bool entered, string basis, int cargo)
    {
        var input = Input("TRENDYOL", entered ? Typed : null, new ReportLineExtra { Commission = "20" }, Statement(neverBilled: true), orders: 2);
        var facts = ReportBuilder.Facts(input).Orders;
        var costs = ReportCosts.Build(input, facts);
        var profits = ReportOrderProfit.Build(input, facts);

        Assert.Equal((cargo, 0), (costs.Cargo!.Estimated, costs.Cargo.UnestimatedOrders));
        Assert.Equal(profits.Sum(order => order.Costs.Single(cost => cost.Key == "cargo").Amount), costs.Cargo.Combined);
        Assert.Equal(entered ? 10m : 26.38m, costs.Lines.Single(line => line.Category == MarketplaceFinanceCategories.ServiceFee).Amount);
        Assert.Equal(profits.Sum(order => order.Costs.Single(cost => cost.Key == "commission").Amount), costs.Commission!.Combined);
        Assert.InRange(costs.NetVat!.Net - profits.Sum(order => order.Costs.Single(cost => cost.Key == "netVat").Amount)!.Value, -0.03m, 0.03m);
        Assert.Contains(basis, string.Join(' ', ReportCosts.Notes(costs, input, facts)), StringComparison.Ordinal);
    }

    [Fact]
    public void The_trendyol_fee_names_the_figure_used()
    {
        Assert.Equal((5m, "Mağazanın girdiği tutar: 5,00 ₺"), (Cost(Input("TRENDYOL", Typed, finance: Statement()), "serviceFee").Amount, Cost(Input("TRENDYOL", Typed, finance: Statement()), "serviceFee").Source));
        Assert.Equal((13.19m, "Sipariş başına 10,99 ₺ + KDV"), (Cost(Input("TRENDYOL", null), "serviceFee").Amount, Cost(Input("TRENDYOL", null), "serviceFee").Source));
    }

    [Fact]
    public void The_other_marketplaces_note_says_whose_amounts_are_the_shops()
    {
        string Notes(OwnStoreCosts? own)
        {
            var input = Input("PAZARAMA", own);
            var facts = ReportBuilder.Facts(input).Orders;
            return string.Join(' ', ReportCosts.Notes(ReportCosts.Build(input, facts), input, facts));
        }

        Assert.Contains("Kendi tutarı girilen mağazalarda (Mağaza) tarifenin yerine mağazanın girdiği tutarlar kullanıldı.", Notes(Typed), StringComparison.Ordinal);
        Assert.DoesNotContain("mağazanın girdiği", Notes(null), StringComparison.Ordinal);
    }

    // A parcel without a carrier (Hepsiburada) or heavier than the price list (n11) makes the tariff an assumption; a typed amount is none.
    [Theory]
    [InlineData("HEPSIBURADA", 1, true, false)]
    [InlineData("N11", 150, false, true)]
    public void A_typed_cargo_asks_neither_the_carrier_nor_the_desi(string platform, int desi, bool unknownCarrier, bool unstatedDesi)
    {
        var input = Input(platform, Typed) with { Desi = new ReportDesiInput(ReportDesiInput.None.Learned, new Dictionary<Guid, decimal> { [Order] = desi }) };
        var facts = ReportBuilder.Facts(input).Orders;
        var carriers = new Dictionary<Guid, string?> { [Order] = unknownCarrier ? null : "Aras Kargo" };
        var costed = ReportPlatformOrderCost.Of(input, facts[0], carriers);
        Assert.Equal((80m, true, false, false), (costed.Cost.Cargo, costed.TypedCargo, costed.UnknownCarrier, costed.UnstatedDesi));
        Assert.Null(ReportCosts.Build(input, facts).Cargo!.DesiSources);
        var tariff = ReportPlatformOrderCost.Of(input with { OwnCosts = null }, facts[0], carriers);
        Assert.Equal((false, unknownCarrier, unstatedDesi), (tariff.TypedCargo, tariff.UnknownCarrier, tariff.UnstatedDesi));
    }

    // Komisyon Tarifeleri and the promotions price a unit with the shop's fee in place of the platform's.
    [Fact]
    public void A_units_profit_takes_the_typed_fee()
    {
        var (_, panel) = UnitProfit.Of(1000m, 200m, new(300m, 10m, 100m));
        var (_, typed) = UnitProfit.Of(1000m, 200m, new(300m, 10m, 100m, 5m));
        Assert.Equal((13.19m, 5m), (panel!.ServiceFee, typed!.ServiceFee));
        Assert.Equal((13.19m, 5m), (PromotionOfferService.Ranged(1000m, 20m, 300m, 300m, new(300m, null, null, VatRate: 10m, Cargo: 100m)).Costs!.ServiceFee,
            PromotionOfferService.Ranged(1000m, 20m, 300m, 300m, new(300m, null, null, VatRate: 10m, Cargo: 100m, ServiceFee: 5m)).Costs!.ServiceFee));
    }

    // Fiyat Hesapla's hints name the shop's figures as its own, and a new shop's starting cargo as one.
    [Fact]
    public void The_price_hints_name_the_typed_figures()
    {
        PriceAssumptionStoreView Hint(string platform, OwnStoreCosts? own)
        {
            var input = Input(platform, own, finance: platform == "TRENDYOL" ? Statement(neverBilled: true) : null);
            return ReportPriceAssumptions.Build(input, ReportBuilder.Facts(input).Orders, null).Stores.Single();
        }

        var trendyol = Hint("TRENDYOL", Typed);
        // The typed commission needs no orders to be measured on; Hepsiburada's is typed with its VAT.
        Assert.Equal((15m, null), (trendyol.CommissionRate, trendyol.CommissionRateBeforeVat));
        Assert.Equal((15m, 12.5m), (Hint("HEPSIBURADA", Typed).CommissionRate, Hint("HEPSIBURADA", Typed).CommissionRateBeforeVat));
        Assert.Null(Hint("TRENDYOL", null).CommissionRate);
        Assert.Equal((80m, "own", 5m, "own"), (trendyol.Cargo, trendyol.CargoSource, trendyol.ServiceFee, trendyol.ServiceFeeSource));
        var starting = Hint("TRENDYOL", null);
        Assert.Equal((100m, "start", 13.19m, "tariff"), (starting.Cargo, starting.CargoSource, starting.ServiceFee, starting.ServiceFeeSource));
        var n11 = Hint("N11", new OwnStoreCosts(ServiceFeeRate: 1.5m));
        Assert.Equal(("tariff", 0m, 1.5m, "own"), (n11.CargoSource, n11.ServiceFee, n11.ServiceFeeRate, n11.ServiceFeeSource));
    }
}
