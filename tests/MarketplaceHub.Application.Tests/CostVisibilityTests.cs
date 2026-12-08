using MarketplaceHub.Api.Security;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// B14B-I03: every answer that carries a product's unit cost leaves it out for READONLY and keeps it for the working roles
// (the catalogue workbook's rule, SEC-009). Only the cost goes: the prices, commissions and profits stay.
public sealed class CostVisibilityTests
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
    public void The_working_roles_see_cost_prices_as_they_may_download_the_catalogue_workbook(string? role, bool sees) =>
        Assert.Equal(sees, CostVisibility.CanSee(role));

    private static readonly UnitProfitCostsView Costs = new(Cost: 80m, Cargo: 40m, ServiceFee: 8m, Stoppage: 1.5m, NetVat: 3m, VatRate: 10m);

    private static ProductView Product() => new(Guid.NewGuid(), "Elbise", "", null, null, "ACTIVE", DateTimeOffset.UtcNow, 3,
        [new ProductVariantView(Guid.NewGuid(), "SKU-1", "868", "MZ", "Beden: M", "ACTIVE", 2, CostPrice: 80m, SalePrice: 300m, ListPrice: 350m)]);

    [Fact]
    public void Readonly_gets_products_without_the_variants_cost_and_with_everything_else()
    {
        var product = Product();
        var masked = CostVisibility.ForRole(product, "READONLY");
        var variant = Assert.Single(masked.Variants);
        Assert.Null(variant.CostPrice);
        Assert.Equal((300m, 350m, "SKU-1", 2L), (variant.SalePrice!.Value, variant.ListPrice!.Value, variant.Sku, variant.Version));
        Assert.Equal(product.Version, masked.Version);
        Assert.Null(Assert.Single(CostVisibility.ForRole(new PageResult<ProductView>([product], "next", true), "READONLY").Items).Variants[0].CostPrice);
        Assert.Null(CostVisibility.ForRole(ServiceResult<ProductView>.Ok(product), "READONLY").Value!.Variants[0].CostPrice);
        var missing = ServiceResult<ProductView>.Fail("NOT_FOUND", "yok", 404);
        Assert.Same(missing, CostVisibility.ForRole(missing, "READONLY"));
    }

    [Theory]
    [MemberData(nameof(WorkingRoles))]
    public void A_working_role_gets_every_answer_unchanged(string role)
    {
        var product = Product();
        Assert.Same(product, CostVisibility.ForRole(product, role));
        var tariff = ServiceResult<CommissionTariffRowPage>.Ok(new([Row()], 1, 0, 50));
        Assert.Same(tariff, CostVisibility.ForRole(tariff, role));
        var profit = ProfitPage();
        Assert.Same(profit, CostVisibility.ForRole(profit, role));
    }

    private static CommissionTariffRowView Row() => new(Guid.NewGuid(), "868", "SKU-1", "MZ", "Elbise", "M", 300m, 300m, 20m, 2, 20m, [new CommissionBandView(1, 0m, 250m, 15m)], null, true,
        CostPrice: 80m, Choices: [new CommissionChoiceView(1, 250m, 15m, 37.5m, 80m, Costs)]);

    [Fact]
    public void Readonly_gets_tariff_rows_without_the_cost_or_its_breakdown_in_either_form()
    {
        var masked = CostVisibility.ForRole(ServiceResult<CommissionTariffRowPage>.Ok(new([Row()], 1, 0, 50) { NextCursor = "c", HasMore = true }), "READONLY").Value!;
        var row = Assert.Single(masked.Items);
        Assert.Null(row.CostPrice);
        var choice = Assert.Single(row.Choices!);
        Assert.Null(choice.Costs);
        Assert.Equal((250m, 37.5m, 80m), (choice.Price, choice.Commission, choice.Remaining!.Value));
        Assert.Equal(("c", true), (masked.NextCursor, masked.HasMore));
        // The short form the panel reads carries neither (index 14: costPrice, 20: the shared costs, choice index 4: costs).
        var compact = Assert.Single(CommissionTariffCompactRows.Of(masked).Rows);
        Assert.Null(compact[14]);
        Assert.Null(compact[20]);
        Assert.Null(((IReadOnlyList<object?[]>)compact[15]!)[0][4]);
    }

    [Fact]
    public void Readonly_gets_promotion_offers_without_costs()
    {
        var price = new PromotionPriceView(250m, 15m, 37.5m, 80m, Costs: Costs);
        var detail = new PromotionOfferDetail(new("PLUS", "plus.xlsx", DateTimeOffset.UtcNow, null, 1, 1),
            [new PlusOfferView("868", "SKU-1", "MZ", "Elbise", "M", "Siyah", null, 5m, 80m, price, price, 10m, null)],
            [new AdvantageOfferView("868", "MZ", "Elbise", "M", "Siyah", null, 5m, 80m, true, 1, price, [new AdvantageStarView(1, null, 260m, price)], null)],
            [new FlashOfferView("MZ", ["868"], "Elbise", "Siyah", null, 5m, 70m, 90m, true, false, price, [new FlashSlotView("24", null, null, price)], null)]);

        var masked = CostVisibility.ForRole(ServiceResult<PromotionOfferDetail>.Ok(detail), "READONLY").Value!;

        var plus = Assert.Single(masked.Plus!);
        Assert.Null(plus.CostPrice);
        Assert.Null(plus.Now!.Costs);
        Assert.Null(plus.Plus!.Costs);
        Assert.Equal((80m, 10m), (plus.Now.Remaining!.Value, plus.Gain!.Value));
        var advantage = Assert.Single(masked.Advantage!);
        Assert.Null(advantage.CostPrice);
        Assert.Null(advantage.Now!.Costs);
        Assert.Null(Assert.Single(advantage.Stars).Price.Costs);
        var flash = Assert.Single(masked.Flash!);
        Assert.Equal((null, null), (flash.CostLow, flash.CostHigh));
        Assert.Null(flash.Now!.Costs);
        Assert.Null(Assert.Single(flash.Slots).Price.Costs);
        Assert.Same(detail, CostVisibility.ForRole(ServiceResult<PromotionOfferDetail>.Ok(detail), "ACCOUNTING").Value);
    }

    private static ReportOrderProfitPage ProfitPage() => new(
        [new ReportOrderProfitView(Guid.NewGuid(), "1001", "TRENDYOL", "Mağaza", null, false, DateTimeOffset.UtcNow, "SOLD", 300m, 80m, 120m, 150m, 40m,
            [new ReportOrderProfitCostView("commission", "Gerçek Komisyon", 45m, false, null)],
            [new ReportOrderProfitLineView(Guid.NewGuid(), Guid.NewGuid(), "Elbise", "868", "SKU-1", 1m, 0m, 300m, 15m, 45m, 80m, 10m)])],
        1, 0, 50, 300m, 120m, 0, 300m, 1, 40m, 0);

    [Fact]
    public void Readonly_gets_order_profitability_without_the_product_cost_and_its_return_on_cost()
    {
        var masked = CostVisibility.ForRole(ProfitPage() with { NextCursor = "n", HasMore = true }, "READONLY");
        var order = Assert.Single(masked.Items);
        Assert.Equal((null, null), (order.Cost, order.ProfitOnCost));
        Assert.Null(Assert.Single(order.Lines).CostPrice);
        Assert.Equal((300m, 120m, 40m), (order.Amount, order.Profit!.Value, order.Margin!.Value));
        Assert.Equal(("n", true), (masked.NextCursor, masked.HasMore));
    }

    [Fact]
    public void Readonly_gets_the_stock_report_items_without_their_capital_and_keeps_the_totals()
    {
        var item = new ReportStockItemView("k", Guid.NewGuid(), null, "Elbise", null, "MZ", "Elbise", null, 10m, 800m, 3000m, 2m, 1m, 30m);
        var summary = new ReportStockSummaryView(10m, 10m, 1, 1, 1, 1, 0, 0, 800m, 727m, 0, 0m, 3000m, 10m, 0m, 2200m, 73m, 275m, 2m, 0.1m, 100m, 0, 0m, 0m);
        var view = new ReportInventoryView(DateTimeOffset.UtcNow, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), 30, 60, summary, [], [], [], [], [], [], [item], [item], []);

        var masked = CostVisibility.ForRole(view, "READONLY");

        Assert.Null(Assert.Single(masked.TopCapital).Capital);
        Assert.Null(Assert.Single(masked.Dead).Capital);
        Assert.Equal(3000m, masked.TopCapital[0].Value);
        Assert.Equal(800m, masked.Summary.Capital);
        Assert.Same(view, CostVisibility.ForRole(view, "OPERATIONS"));
    }

    [Fact]
    public void Readonly_reads_that_a_cost_changed_in_product_activity_but_not_the_values()
    {
        ProductActivityView Row(string? field, string? before, string? after) => new(Guid.NewGuid(), DateTimeOffset.UtcNow, "FIELD", "FIELD", Guid.NewGuid(), "Elbise", null, null, "SKU-1", null, null, null,
            null, null, null, null, null, null, null, null, null, null, "PANEL", null, null, null, null, null, null, null, null, null, null, field, before, after);
        var page = new PageResult<ProductActivityView>([Row(ProductChangeFields.Cost, "80,00", "95,00"), Row(ProductChangeFields.Cost, null, "95,00"), Row(ProductChangeFields.Desi, "1", "2")], null, false);

        var masked = CostVisibility.ForRole(page, "READONLY").Items;

        Assert.Equal((CostVisibility.Masked, CostVisibility.Masked), (masked[0].PreviousValue, masked[0].NewValue));
        Assert.Equal((null, CostVisibility.Masked), (masked[1].PreviousValue, masked[1].NewValue));
        Assert.Equal(("1", "2"), (masked[2].PreviousValue, masked[2].NewValue));
        Assert.Same(page, CostVisibility.ForRole(page, "OWNER"));
    }
}
