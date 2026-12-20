using Xunit;

namespace MarketplaceHub.Application.Tests;

// n11, 20 Dec 2026 (MarketplaceComparisonPolicy.DiscountShown): ms/product-query names one sale price, and for nine listings it was a
// campaign's or a discount's (sent and applied at 725/725, read 656.02 with the list price 725). Such a price is no difference: the
// seller's own price cannot be read, nothing is sent again. The live figures are the cases; no rate is computed or guessed.
public sealed class MarketplaceDiscountShownTests
{
    [Theory]
    // panel sale, panel list, read sale, read list, confirmed sale, confirmed list
    [InlineData(725, 725, 656.02, 725, 725, 725, true)]
    [InlineData(825, 825, 727.07, 825, 825, 825, true)]
    [InlineData(1275, 1275, 1165.32, 1275, 1275, 1275, true)]
    // A seller discount of the panel (sale under list), taken and shown lower still.
    [InlineData(700, 800, 650, 800, 700, 800, true)]
    // The read price is the panel's, or higher: compared as before (same, or a difference that goes).
    [InlineData(725, 725, 725, 725, 725, 725, false)]
    [InlineData(725, 725, 790, 790, 725, 725, false)]
    // Another list price on the marketplace: the listing does not hold what the panel sent; a difference.
    [InlineData(725, 725, 656.02, 700, 725, 725, false)]
    // The marketplace never confirmed the panel's current prices there (a new panel price, a send that failed): it goes once.
    [InlineData(700, 725, 656.02, 725, 725, 725, false)]
    [InlineData(725, 725, 656.02, 725, 750, 750, false)]
    [InlineData(725, 750, 656.02, 750, 725, 725, false)]
    public void A_price_shown_below_the_one_the_marketplace_took_is_no_difference(double panelSale, double panelList, double readSale, double readList, double sale, double list, bool shown) =>
        Assert.Equal(shown, MarketplaceComparisonPolicy.DiscountShown((decimal)panelSale, (decimal)panelList, (decimal)readSale, (decimal)readList, (decimal)sale, (decimal)list));

    [Fact]
    public void Any_unknown_part_leaves_the_cell_as_compared()
    {
        Assert.False(MarketplaceComparisonPolicy.DiscountShown(null, 725m, 656.02m, 725m, 725m, 725m));
        Assert.False(MarketplaceComparisonPolicy.DiscountShown(725m, null, 656.02m, 725m, 725m, 725m));
        Assert.False(MarketplaceComparisonPolicy.DiscountShown(725m, 725m, null, 725m, 725m, 725m));
        Assert.False(MarketplaceComparisonPolicy.DiscountShown(725m, 725m, 656.02m, null, 725m, 725m));
        Assert.False(MarketplaceComparisonPolicy.DiscountShown(725m, 725m, 656.02m, 725m, null, 725m));
        Assert.False(MarketplaceComparisonPolicy.DiscountShown(725m, 725m, 656.02m, 725m, 725m, null));
        Assert.False(MarketplaceComparisonPolicy.DiscountShown(725m, 725m, 0m, 725m, 725m, 725m));
    }

    // The nightly and hourly plans: such a cell is an unknown the send cannot change, so the variant is not sent and its line is no
    // open problem; a stock difference beside it still goes, judged on the stock alone.
    [Fact]
    public void The_nightly_plan_sends_nothing_for_it_and_judges_a_stock_difference_beside_it_alone()
    {
        var campaign = new NightlyReadCell(MarketplaceComparisonFields.SalePrice, MarketplaceComparisonOutcomes.Unreadable, 725m, 656.02m, MarketplaceComparisonNotes.MarketplaceDiscountShown);
        var list = new NightlyReadCell(MarketplaceComparisonFields.ListPrice, MarketplaceComparisonOutcomes.Same, 725m, 725m, null);
        var (alone, withStock) = (Guid.NewGuid(), Guid.NewGuid());
        var rows = new[]
        {
            new NightlyReadRow(alone, MarketplaceComparisonOutcomes.Unreadable, [new(MarketplaceComparisonFields.Stock, MarketplaceComparisonOutcomes.Same, 2m, 2m, null), campaign, list], MarketplaceComparisonNotes.MarketplaceDiscountShown),
            new NightlyReadRow(withStock, MarketplaceComparisonOutcomes.Different, [new(MarketplaceComparisonFields.Stock, MarketplaceComparisonOutcomes.Different, 2m, 3m, null), campaign, list], null)
        };

        var selection = NightlyDiffPolicy.Select(rows, [alone, withStock]);

        var choices = selection.Choices.ToDictionary(choice => choice.VariantId);
        Assert.Equal((NightlyReadKinds.UnreadableNotSendable, MarketplaceComparisonNotes.MarketplaceDiscountShown), (choices[alone].Kind, choices[alone].Note));
        Assert.Equal((NightlyReadKinds.Different, ",STOCK,", false), (choices[withStock].Kind, choices[withStock].DiffFields, choices[withStock].PriceDiff));
        Assert.Equal([withStock], selection.Send);
        Assert.False(NightlyReconcileOutcomes.CountsAsProblem(NightlyReconcileOutcomes.NotSendable, NightlyReadKinds.UnreadableNotSendable, 2m));
    }

    [Fact]
    public void Only_n11_reads_its_sale_price_so_and_only_trendyol_refuses_writes_for_a_closure()
    {
        Assert.Equal(["N11"], PlatformProfile.All.Where(profile => profile.SalePriceReadMayShowDiscount).Select(profile => profile.Code));
        Assert.Equal(["TRENDYOL"], PlatformProfile.All.Where(profile => profile.SaleReasonsRefusingPriceStock.Count > 0).Select(profile => profile.Code));
        Assert.Equal([Domain.ListingSaleState.Blacklisted], PlatformProfile.Of(PlatformCodes.Trendyol).SaleReasonsRefusingPriceStock);
    }
}
