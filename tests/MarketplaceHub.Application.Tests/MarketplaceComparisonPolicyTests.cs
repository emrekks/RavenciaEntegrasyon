using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Pazaryeri Karşılaştırması, slice 1 (stock on Trendyol): the stock cell's rule (an unknown side is "Okunamadı", never 0),
// the notes beside a difference, the quantity the panel would send, and that the job is a manual background read only.
public sealed class MarketplaceComparisonPolicyTests
{
    private static readonly DateTimeOffset Started = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Equal_numbers_are_the_same_and_a_difference_names_its_direction()
    {
        Assert.Equal(new StockCellOutcome(MarketplaceComparisonOutcomes.Same, null, 0, null), MarketplaceComparisonPolicy.CompareStock(4, 4, null));
        Assert.Equal(new StockCellOutcome(MarketplaceComparisonOutcomes.Different, MarketplaceComparisonDirections.MarketplaceHigher, 2, null), MarketplaceComparisonPolicy.CompareStock(0, 2, null));
        Assert.Equal(new StockCellOutcome(MarketplaceComparisonOutcomes.Different, MarketplaceComparisonDirections.MarketplaceLower, -7, null), MarketplaceComparisonPolicy.CompareStock(10, 3, null));
    }

    [Fact]
    public void An_unknown_side_is_unreadable_and_never_compared_as_zero()
    {
        var noAnswer = MarketplaceComparisonPolicy.CompareStock(0, null, null);
        Assert.Equal((MarketplaceComparisonOutcomes.Unreadable, MarketplaceComparisonNotes.NoStockInAnswer, (decimal?)null), (noAnswer.Outcome, noAnswer.Note, noAnswer.Difference));
        Assert.Equal(MarketplaceComparisonNotes.NoInventory, MarketplaceComparisonPolicy.CompareStock(null, 0, null).Note);
        Assert.Equal(MarketplaceComparisonNotes.MarketplaceFulfilled, MarketplaceComparisonPolicy.CompareStock(5, 0, MarketplaceComparisonNotes.MarketplaceFulfilled).Note);
    }

    [Fact]
    public void A_difference_says_what_may_make_it_momentary_without_hiding_it()
    {
        Assert.Null(MarketplaceComparisonPolicy.StockNote(false, false, Started.AddHours(-1), Started.AddMinutes(-30), Started));
        Assert.Equal("Fiyat-stok gönderimi yolda", MarketplaceComparisonPolicy.StockNote(true, false, null, null, Started));
        Assert.Contains("gönderim bekliyor", MarketplaceComparisonPolicy.StockNote(false, true, null, null, Started));
        Assert.Contains("Okuma sırasında stok gönderildi", MarketplaceComparisonPolicy.StockNote(false, false, Started.AddMinutes(1), null, Started));
        // An order just before the run started is within the clock margin.
        Assert.Contains("sipariş veya iptal", MarketplaceComparisonPolicy.StockNote(false, false, null, Started.AddSeconds(-90), Started));
    }

    [Fact]
    public void The_read_names_what_makes_a_listing_stock_incomparable()
    {
        var plain = new RemoteCatalogVariant("V1", "SKU", "869", null, new Dictionary<string, string>(), false, 10, 10, 20, 3, "TRY", "{}");
        Assert.Null(MarketplaceComparisonJob.UnreadableStockNote("TRENDYOL", plain, null, noActiveOffer: false));
        Assert.Equal(MarketplaceComparisonNotes.NoActiveOffer, MarketplaceComparisonJob.UnreadableStockNote("TRENDYOL", plain, null, noActiveOffer: true));
        Assert.Equal(MarketplaceComparisonNotes.MarketplaceFulfilled, MarketplaceComparisonJob.UnreadableStockNote("HEPSIBURADA", plain with { FulfilledByMarketplace = true }, null, false));
        Assert.Equal(MarketplaceComparisonNotes.MarketplaceFulfilled, MarketplaceComparisonJob.UnreadableStockNote("N11", plain, true, false));
        var twoLocations = plain with { InventoryLevels = [new("L1", null, 1, "{}"), new("L2", null, 2, "{}")] };
        Assert.Equal(MarketplaceComparisonNotes.MultiLocation, MarketplaceComparisonJob.UnreadableStockNote("SHOPIFY", twoLocations, null, false));
    }

    [Theory]
    // Available less safety stock, whole units, never below 0: what the stock send puts on the marketplace.
    [InlineData("HEPSIBURADA", 10.7, 2, 8)]
    [InlineData("SHOPIFY", 3, 5, 0)]
    [InlineData("N11", 7, 1, 6)]
    [InlineData("PAZARAMA", 4.9, 0, 4)]
    // Trendyol caps a barcode's stock at 20,000.
    [InlineData("TRENDYOL", 25_000, 0, 20_000)]
    [InlineData("TRENDYOL", 12, 2, 10)]
    public void The_panel_side_is_the_quantity_the_stock_send_would_put_on_the_marketplace(string platform, double available, double safety, double expected) =>
        Assert.Equal((decimal)expected, PanelStockExpectation.Quantity(platform, (decimal)available, (decimal)safety));

    [Fact]
    public void Slice_one_compares_the_stock_on_trendyol_only()
    {
        Assert.True(MarketplaceComparisonFields.Available("TRENDYOL", MarketplaceComparisonFields.Stock));
        foreach (var platform in new[] { "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY" })
            Assert.False(MarketplaceComparisonFields.Available(platform, MarketplaceComparisonFields.Stock));
    }

    [Fact]
    public void The_comparison_is_a_catalog_lane_read_on_the_products_lock_that_nothing_schedules()
    {
        var priority = JobPriorityPolicy.For(MarketplaceJobTypes.MarketplaceComparison, userInitiated: false);
        Assert.Equal("katalog", DispatcherLanes.LaneFor(MarketplaceJobTypes.MarketplaceComparison, priority));
        Assert.Equal("product-catalog", WorkerLanes.LaneFor(MarketplaceJobTypes.MarketplaceComparison, priority));
        Assert.Equal("products", MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.MarketplaceComparison));
        Assert.Contains(MarketplaceJobTypes.MarketplaceComparison, MarketplaceJobTypes.ProcessorJobTypes);
        Assert.DoesNotContain(MarketplaceJobTypes.MarketplaceComparison, JobTypeRegistry.WritingJobTypes);
        // Its trigger leaves it in the quota's background share (a "user" trigger would take it out).
        Assert.False(QuotaAwareWorkSettings.IsUserTriggered(MarketplaceComparisonPolicy.Trigger));
        // No sync policy queues it: it exists only when the owner starts it.
        Assert.DoesNotContain(ScheduledJobProducer.DefaultPolicies(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()), policy => policy.ResourceType.Contains("COMPARISON", StringComparison.Ordinal));
    }
}
