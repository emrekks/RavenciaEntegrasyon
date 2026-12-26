using MarketplaceHub.Api.Security;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// B14B-I03 and its review: READONLY gets sales, quantities, the marketplaces' charges and stock quantities, but no product
// cost, profit, capital or profit rate, nor a figure one of them can be worked back from; filters and sorts on them are
// not applied for it. The working roles (the catalogue workbook's rule, SEC-009) get the very same answers.
public sealed class CostProfitVisibilityTests
{
    public static TheoryData<string> WorkingRoles => new() { "OWNER", "ADMINISTRATOR", "OPERATIONS", "ACCOUNTING" };

    [Theory]
    [InlineData("OWNER", true)]
    [InlineData("ADMINISTRATOR", true)]
    [InlineData("OPERATIONS", true)]
    [InlineData("ACCOUNTING", true)]
    [InlineData("READONLY", false)]
    [InlineData("READ_ONLY", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("GUEST", false)]
    public void The_working_roles_see_cost_and_profit_as_they_may_download_the_catalogue_workbook(string? role, bool sees) =>
        Assert.Equal(sees, CostProfitVisibility.CanSee(role));

    private static readonly UnitProfitCostsView Costs = new(Cost: 80m, Cargo: 40m, ServiceFee: 8m, Stoppage: 1.5m, NetVat: 3m, VatRate: 10m);

    private static ProductView Product() => new(Guid.NewGuid(), "Elbise", "", null, null, "ACTIVE", DateTimeOffset.UtcNow, 3,
        [new ProductVariantView(Guid.NewGuid(), "SKU-1", "868", "MZ", "Beden: M", "ACTIVE", 2, CostPrice: 80m, SalePrice: 300m, ListPrice: 350m)]);

    [Fact]
    public void Readonly_gets_products_without_the_variants_cost_and_with_everything_else()
    {
        var product = Product();
        var masked = CostProfitVisibility.ForRole(product, "READONLY");
        var variant = Assert.Single(masked.Variants);
        Assert.Null(variant.CostPrice);
        Assert.Equal((300m, 350m, "SKU-1", 2L), (variant.SalePrice!.Value, variant.ListPrice!.Value, variant.Sku, variant.Version));
        Assert.Equal(product.Version, masked.Version);
        Assert.Null(Assert.Single(CostProfitVisibility.ForRole(new PageResult<ProductView>([product], "next", true), "READONLY").Items).Variants[0].CostPrice);
        Assert.Null(CostProfitVisibility.ForRole(ServiceResult<ProductView>.Ok(product), "READONLY").Value!.Variants[0].CostPrice);
        var missing = ServiceResult<ProductView>.Fail("NOT_FOUND", "yok", 404);
        Assert.Same(missing, CostProfitVisibility.ForRole(missing, "READONLY"));
    }

    [Theory]
    [MemberData(nameof(WorkingRoles))]
    public void A_working_role_gets_every_answer_unchanged(string role)
    {
        var product = Product();
        Assert.Same(product, CostProfitVisibility.ForRole(product, role));
        var tariff = ServiceResult<CommissionTariffRowPage>.Ok(new([Row()], 1, 0, 50));
        Assert.Same(tariff, CostProfitVisibility.ForRole(tariff, role));
        var profit = ProfitPage();
        Assert.Same(profit, CostProfitVisibility.ForRole(profit, role));
    }

    private static CommissionTariffRowView Row() => new(Guid.NewGuid(), "868", "SKU-1", "MZ", "Elbise", "M", 300m, 300m, 20m, 2, 20m, [new CommissionBandView(1, 0m, 250m, 15m)], null, true,
        CostPrice: 80m, Choices: [new CommissionChoiceView(1, 250m, 15m, 37.5m, 80m, Costs)], RecommendedTier: 1);

    [Fact]
    public void Readonly_gets_tariff_rows_without_cost_profit_or_the_profit_pick_in_either_form()
    {
        var masked = CostProfitVisibility.ForRole(ServiceResult<CommissionTariffRowPage>.Ok(new([Row()], 1, 0, 50) { NextCursor = "c", HasMore = true }), "READONLY").Value!;
        var row = Assert.Single(masked.Items);
        Assert.Equal((null, null), (row.CostPrice, row.RecommendedTier));
        var choice = Assert.Single(row.Choices!);
        Assert.Equal((null, null), (choice.Costs, choice.Remaining));
        Assert.Equal((250m, 15m, 37.5m), (choice.Price, choice.Rate, choice.Commission));
        Assert.Equal(("c", true), (masked.NextCursor, masked.HasMore));
        // The short form the panel reads carries none (14: costPrice, 16: recommendedTier, 20: shared costs; choice 3: remaining, 4: costs).
        var compact = Assert.Single(CommissionTariffCompactRows.Of(masked).Rows);
        Assert.Equal((null, null, null), (compact[14], compact[16], compact[20]));
        var compactChoice = ((IReadOnlyList<object?[]>)compact[15]!)[0];
        Assert.Equal((null, null), (compactChoice[3], compactChoice[4]));
    }

    [Fact]
    public void Readonly_tariff_filters_and_sorts_on_cost_or_profit_are_not_applied()
    {
        var filter = new CommissionTariffRowFilter(2, true, "Elbise", Sort: "tier3", Descending: true, ProfitTier: 1, MinProfit: 10m, MaxProfit: 50m, MinShare: 5m, MaxShare: 30m);
        var readonlyFilter = CostProfitVisibility.ForRole(filter, "READONLY");
        Assert.Equal(filter with { HasCost = null, ProfitTier = null, MinProfit = null, MaxProfit = null, MinShare = null, MaxShare = null, Sort = null, Descending = false }, readonlyFilter);
        Assert.False(readonlyFilter.FiltersProfit);
        Assert.Equal(("name", true), (CostProfitVisibility.ForRole(filter with { Sort = "name" }, "READONLY").Sort, CostProfitVisibility.ForRole(filter with { Sort = "name" }, "READONLY").Descending));
        Assert.Same(filter, CostProfitVisibility.ForRole(filter, "ACCOUNTING"));
    }

    [Fact]
    public void Readonly_gets_promotion_offers_without_cost_or_profit()
    {
        var price = new PromotionPriceView(250m, 15m, 37.5m, 80m, 90m, Costs);
        var detail = new PromotionOfferDetail(new("PLUS", "plus.xlsx", DateTimeOffset.UtcNow, null, 1, 1),
            [new PlusOfferView("868", "SKU-1", "MZ", "Elbise", "M", "Siyah", null, 5m, 80m, price, price, 10m, null)],
            [new AdvantageOfferView("868", "MZ", "Elbise", "M", "Siyah", null, 5m, 80m, true, 1, price, [new AdvantageStarView(1, null, 260m, price)], null)],
            [new FlashOfferView("MZ", ["868"], "Elbise", "Siyah", null, 5m, 70m, 90m, true, false, price, [new FlashSlotView("24", null, null, price)], null)]);

        var masked = CostProfitVisibility.ForRole(ServiceResult<PromotionOfferDetail>.Ok(detail), "READONLY").Value!;

        static void Bare(PromotionPriceView? price)
        {
            Assert.NotNull(price);
            Assert.Equal((null, null, null), (price.Costs, price.Remaining, price.RemainingHigh));
            Assert.Equal((250m, 15m, 37.5m), (price.Price, price.Rate, price.Commission));
        }
        var plus = Assert.Single(masked.Plus!);
        Assert.Equal((null, null), (plus.CostPrice, plus.Gain));
        Bare(plus.Now); Bare(plus.Plus);
        var advantage = Assert.Single(masked.Advantage!);
        Assert.Null(advantage.CostPrice);
        Bare(advantage.Now); Bare(Assert.Single(advantage.Stars).Price);
        var flash = Assert.Single(masked.Flash!);
        Assert.Equal((null, null), (flash.CostLow, flash.CostHigh));
        Bare(flash.Now); Bare(Assert.Single(flash.Slots).Price);
        Assert.Same(detail, CostProfitVisibility.ForRole(ServiceResult<PromotionOfferDetail>.Ok(detail), "ACCOUNTING").Value);
    }

    private static ReportOrderProfitPage ProfitPage() => new(
        [new ReportOrderProfitView(Guid.NewGuid(), "1001", "TRENDYOL", "Mağaza", null, false, DateTimeOffset.UtcNow, "SOLD", 300m, 80m, 120m, 150m, 40m,
            [new ReportOrderProfitCostView("commission", "Gerçek Komisyon", 45m, false, null), new ReportOrderProfitCostView("netVat", "Net KDV", 12m, false, null)],
            [new ReportOrderProfitLineView(Guid.NewGuid(), Guid.NewGuid(), "Elbise", "868", "SKU-1", 1m, 0m, 300m, 15m, 45m, 80m, 10m)])],
        1, 0, 50, 300m, 120m, 1, 300m, 1, 40m, 0);

    [Fact]
    public void Readonly_gets_order_profitability_with_its_amounts_and_charges_but_no_cost_profit_or_net_vat()
    {
        var masked = CostProfitVisibility.ForRole(ProfitPage() with { NextCursor = "n", HasMore = true }, "READONLY");
        var order = Assert.Single(masked.Items);
        Assert.Equal((null, null, null, null), (order.Cost, order.Profit, order.ProfitOnCost, order.Margin));
        Assert.Equal(300m, order.Amount);
        Assert.Equal(45m, order.Costs.Single(cost => cost.Key == "commission").Amount);
        Assert.Null(order.Costs.Single(cost => cost.Key == "netVat").Amount);
        Assert.Null(Assert.Single(order.Lines).CostPrice);
        Assert.Equal((300m, 15m, 45m), (order.Lines[0].Amount, order.Lines[0].CommissionRate!.Value, order.Lines[0].Commission!.Value));
        Assert.Equal((null, null, 0m, 0, 0), (masked.Profit, masked.Margin, masked.ProfitAmount, masked.ProfitOrders, masked.MissingCost));
        Assert.Equal((300m, 1, "n", true), (masked.Amount, masked.TotalCount, masked.NextCursor, masked.HasMore));
        // Sorting by what cost or profit makes falls back to the default (date) for READONLY only.
        foreach (var sort in new[] { "profit", "profitOnCost", "margin" })
        {
            Assert.Null(CostProfitVisibility.OrderProfitSort(sort, "READONLY"));
            Assert.Equal(sort, CostProfitVisibility.OrderProfitSort(sort, "OPERATIONS"));
        }
        Assert.Equal("amount", CostProfitVisibility.OrderProfitSort("amount", "READONLY"));
    }

    [Fact]
    public void Readonly_gets_the_stock_report_without_capital_profit_or_margins_and_keeps_units_and_values()
    {
        var item = new ReportStockItemView("k", Guid.NewGuid(), null, "Elbise", null, "MZ", "Elbise", null, 10m, 800m, 3000m, 2m, 1m, 30m);
        var group = new ReportStockGroupView("g", "Elbise", true, 1, 1, 10m, 800m, 3000m, 10m, 10m, 2m, 30m);
        var summary = new ReportStockSummaryView(10m, 10m, 1, 1, 1, 1, 0, 0, 800m, 727m, 1, 2m, 3000m, 10m, 0m, 2200m, 73m, 275m, 2m, 0.1m, 100m, 1, 4m, 320m);
        var view = new ReportInventoryView(DateTimeOffset.UtcNow, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), 30, 60, summary, [], [group], [group], [group], [group], [group], [item], [item], []);

        var masked = CostProfitVisibility.ForRole(view, "READONLY");

        Assert.Equal((0m, null, 0, 0m, null, null, null, 0m),
            (masked.Summary.Capital, masked.Summary.CapitalExVat, masked.Summary.MissingCostVariants, masked.Summary.MissingCostUnits, masked.Summary.Profit, masked.Summary.Margin, masked.Summary.ProfitOnCost, masked.Summary.DeadCapital));
        Assert.Equal((10m, 3000m, 1, 4m), (masked.Summary.Units, masked.Summary.Value!.Value, masked.Summary.DeadVariants, masked.Summary.DeadUnits));
        foreach (var groups in new[] { masked.Categories, masked.Colors, masked.Sizes, masked.PriceBands, masked.Cover })
            Assert.Equal((0m, 10m, 3000m), (Assert.Single(groups).Capital, groups[0].Units, groups[0].Value!.Value));
        Assert.Empty(masked.TopCapital);
        Assert.Null(Assert.Single(masked.Dead).Capital);
        Assert.Equal(3000m, masked.Dead[0].Value);
        Assert.Same(view, CostProfitVisibility.ForRole(view, "OPERATIONS"));
    }

    [Fact]
    public void Readonly_gets_the_sales_report_with_sales_and_charges_but_no_cost_profit_or_net_vat()
    {
        var summary = new ReportSummaryView(10, 1, 0.1m, 12m, 1m, 11m, 1, 0.08m, 10, 3000m, 250m, 2750m, 300m, 0, 0, 0, 3500m, 500m);
        var commission = new ReportCommissionView(2750m, 1m, 400m, 2350m, 0.145m);
        var cost = new ReportCostView(11m, 10m, 0.9m, 900m, 2500m, 1600m, 0.64m, 10m, 0.9m, 2500m, 900m, 360m, 1240m, 0.5m, 4, 2600m, 2750m);
        var costs = new ReportCostsView("trendyol-finance", null, null, null, 10, 8, 0.8m, 700m, null, null, [new ReportCostLineView("COMMISSION", "Komisyon", true, 400m, 8, 400m)], [], [],
            new ReportNetVatView(450m, 150m, 120m, 180m));
        var view = new ReportSalesView(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), "day", false, DateTimeOffset.UtcNow,
            summary, summary, commission, cost, [], [], [], [], [], [], [], [], [], new ReportCancellationView(0, 0m, null, 0m, [], []), [], [], new ReportCustomerView(0, 0, 0, 0, null, null),
            new ReportInvoiceView([], []), new ReportStockView(30, [], []), [], [], costs, new ReportGeographyView([], [], [], 0), PreviousAccount: new ReportPreviousAccountView(commission, cost, costs));

        // The notes that tell how much of the cost is entered go with it; the others stay, in their order.
        var costNotes = ReportCostNotes.Of(cost).ToList();
        Assert.Equal(2, costNotes.Count);
        Assert.All(costNotes, note => Assert.Contains("maliyet", note, StringComparison.OrdinalIgnoreCase));
        view = view with { DataNotes = ["Komisyon notu.", .. costNotes, "Kargo notu."] };

        var masked = CostProfitVisibility.ForRole(view, "READONLY");

        Assert.Equal(["Komisyon notu.", "Kargo notu."], masked.DataNotes);
        foreach (var masks in new[] { masked.Cost, masked.PreviousAccount!.Cost })
        {
            Assert.Equal((0m, 0m, 0m, null, 0m, 0m, null, 0), (masks.CostTotal, masks.GrossProfit, masks.NetProfit, masks.GrossMargin, masks.ProfitCost, masks.CostedRevenue, masks.NetMargin, masks.CostedVariants));
            Assert.Equal((11m, 2750m), (masks.KeptQuantity, masks.KeptRevenue));
        }
        Assert.Null(masked.Costs.NetVat);
        Assert.Null(masked.PreviousAccount.Costs.NetVat);
        // Sales and what the marketplaces charge stay.
        Assert.Same(summary, masked.Summary);
        Assert.Same(commission, masked.Commission);
        Assert.Equal((700m, 400m), (masked.Costs.RealCostTotal!.Value, masked.Costs.Lines[0].Amount));
        Assert.Same(view, CostProfitVisibility.ForRole(view, "ACCOUNTING"));
    }

    [Fact]
    public void Readonly_gets_no_monthly_profit_rate()
    {
        var view = new ReportProfitRateView([new ReportMonthProfitRateView(new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), 34.5m)]);
        var masked = CostProfitVisibility.ForRole(view, "READONLY");
        Assert.Equal((new DateOnly(2026, 10, 1), (decimal?)null), (masked.Months[0].From, masked.Months[0].Rate));
        Assert.Same(view, CostProfitVisibility.ForRole(view, "OWNER"));
    }

    [Fact]
    public void Readonly_reads_that_a_cost_changed_in_product_activity_but_not_the_values()
    {
        ProductActivityView Row(string? field, string? before, string? after) => new(Guid.NewGuid(), DateTimeOffset.UtcNow, "FIELD", "FIELD", Guid.NewGuid(), "Elbise", null, null, "SKU-1", null, null, null,
            null, null, null, null, null, null, null, null, null, null, "PANEL", null, null, null, null, null, null, null, null, null, null, field, before, after);
        var page = new PageResult<ProductActivityView>([Row(ProductChangeFields.Cost, "80,00", "95,00"), Row(ProductChangeFields.Cost, null, "95,00"), Row(ProductChangeFields.Desi, "1", "2")], null, false);

        var masked = CostProfitVisibility.ForRole(page, "READONLY").Items;

        Assert.Equal((CostProfitVisibility.Masked, CostProfitVisibility.Masked), (masked[0].PreviousValue, masked[0].NewValue));
        Assert.Equal((null, CostProfitVisibility.Masked), (masked[1].PreviousValue, masked[1].NewValue));
        Assert.Equal(("1", "2"), (masked[2].PreviousValue, masked[2].NewValue));
        Assert.Same(page, CostProfitVisibility.ForRole(page, "OWNER"));
    }
}
