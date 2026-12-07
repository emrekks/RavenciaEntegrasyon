using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// SEC-003 (audit 6 Dec 2026): the Excel apply's role line and price guard.
public sealed class ProductTransferPriceGuardTests
{
    private static ProductTransferChange Change(ProductTransferStockChange? stock = null, IReadOnlyList<ProductTransferPriceChange>? prices = null, ProductTransferPanelPriceChange? panel = null, bool cost = false) =>
        new(Guid.NewGuid(), 1, cost, cost ? 5m : null, false, null, stock, prices, PanelPrice: panel);

    [Fact]
    public void StockPricesPanelPricesAndBrands_NeedTheElevatedRole_TheCatalogueFieldsDoNot()
    {
        Assert.True(ProductTransferPriceGuard.NeedsElevatedRole(new([Change(stock: new(3, 4))])));
        Assert.True(ProductTransferPriceGuard.NeedsElevatedRole(new([Change(prices: [new(Guid.NewGuid(), 1, 10, 10)])])));
        Assert.True(ProductTransferPriceGuard.NeedsElevatedRole(new([Change(panel: new(10, 10))])));
        Assert.True(ProductTransferPriceGuard.NeedsElevatedRole(new([], [new ProductTransferProductChange(Guid.NewGuid(), 1, null, null, Brand: "Ravencia")])));
        Assert.False(ProductTransferPriceGuard.NeedsElevatedRole(new([Change(cost: true), new ProductTransferChange(Guid.NewGuid(), 1, false, null, true, 2m, Barcode: "8690000000001", SetModelCode: true, ModelCode: "M-1")],
            [new ProductTransferProductChange(Guid.NewGuid(), 1, "Yeni Ad", 20m, Description: "<p>a</p>")])));
        Assert.False(ProductTransferPriceGuard.NeedsElevatedRole(new([Change(prices: [])])));
        Assert.False(ProductTransferPriceGuard.NeedsElevatedRole(new(null)));
    }

    [Theory]
    // 50 changes is the limit, the 51st trips it; 30 % is the share limit, a little more trips it.
    [InlineData(50, 100, 120, false)]
    [InlineData(51, 100, 101, true)]
    [InlineData(1, 100, 130, false)]
    [InlineData(1, 100, 131, true)]
    [InlineData(1, 100, 69, true)]
    public void TheGuardIsTheNightlyChecks(int count, int before, int after, bool trips)
    {
        var (changes, _, tripped) = ProductTransferPriceGuard.Evaluate(Enumerable.Repeat(((decimal?)before, (decimal)after, (decimal?)before, (decimal)before), count));
        Assert.Equal((count, trips), (changes, tripped));
    }

    [Fact]
    public void AFirstPriceOnlyCounts_AListPriceJumpTrips_AndTheShownShareStaysANumber()
    {
        // Owner rule K1 (5 Dec 2026): an event send sends a first price; it has no share, it only counts.
        var first = ProductTransferPriceGuard.Evaluate([(null, 100m, null, 100m), (0m, 50m, 0m, 50m)]);
        Assert.Equal((2, 0.0, false), first);
        Assert.True(ProductTransferPriceGuard.Evaluate(Enumerable.Repeat(((decimal?)null, 100m, (decimal?)null, 100m), 51)).Trips);
        Assert.Equal(ProductTransferPriceGuard.MaximumShownShare, ProductTransferPriceGuard.Evaluate([(1m, 1000m, 1m, 1m)]).LargestShare);
        var list = ProductTransferPriceGuard.Evaluate([(100m, 100m, 100m, 200m)]);
        Assert.Equal((1.0, true), (list.LargestShare, list.Trips));
        Assert.Equal((0, 0.0, false), ProductTransferPriceGuard.Evaluate([]));
    }

    [Fact]
    public void ThePairs_SkipAPriceThatAlreadyHolds_AndCarryTheOldPrices()
    {
        var offer = Guid.NewGuid();
        var same = Guid.NewGuid();
        var unknown = Guid.NewGuid();
        var variant = Guid.NewGuid();
        ProductTransferChange[] changes =
        [
            new(variant, 1, false, null, false, null, Prices: [new(offer, 1, 120, 150), new(same, 1, 50, 60), new(unknown, 1, 10, 10)], PanelPrice: new(90, 100)),
            new(Guid.NewGuid(), 1, false, null, false, null, PanelPrice: new(40, 40))
        ];
        var pairs = ProductTransferService.PriceGuardPairs(changes,
            id => id == offer ? (100m, 150m) : id == same ? (50m, 60m) : null,
            id => id == variant ? (80m, 100m) : (40m, 40m)).ToList();
        List<(decimal?, decimal, decimal?, decimal)> expected = [(100m, 120m, 150m, 150m), (null, 10m, null, 10m), (80m, 90m, 100m, 100m)];
        Assert.Equal(expected, pairs);
    }
}
