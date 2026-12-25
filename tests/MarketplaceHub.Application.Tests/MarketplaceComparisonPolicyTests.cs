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
        Assert.Equal("Bu teklif gönderilemiyor, nedeni Sorunlar'da", MarketplaceComparisonPolicy.StockNote(false, true, null, null, Started, unsendable: true));
        Assert.Contains("Okuma sırasında stok gönderildi", MarketplaceComparisonPolicy.StockNote(false, false, Started.AddMinutes(1), null, Started));
        // An order just before the run started is within the clock margin.
        Assert.Contains("sipariş veya iptal", MarketplaceComparisonPolicy.StockNote(false, false, null, Started.AddSeconds(-90), Started));
    }

    [Fact]
    public void A_trendyol_listing_is_its_barcode_not_its_variant_id()
    {
        // Live 9 Dec 2026: variantId 1013134938 listed under three barcodes; the panel links one of them.
        var linked = Guid.NewGuid();
        var other = Guid.NewGuid();
        IReadOnlyList<MarketplaceComparisonJob.LinkCodes> links = [new(linked, "1013134938", "TYBX9I6EE63XZA0M92", "TYBX9I6EE63XZA0M92", null, null)];
        var empty = new Dictionary<string, IReadOnlyList<(Guid Id, string? ModelCode, string? OptionSignature)>>();
        static RemoteCatalogVariant Listing(string id, string? barcode) => new(id, barcode ?? "", barcode, null, new Dictionary<string, string>(), false, 10, 10, 20, 0, "TRY", "{}");
        var product = new RemoteCatalogProduct("767428994", "0014", "Ürün", "", null, null, null, null, [], [Listing("1013134938", "TYBX9I6EE63XZA0M92")], "{}");
        (Guid?, string?) Match(string platform, RemoteCatalogVariant variant, IReadOnlyList<MarketplaceComparisonJob.LinkCodes> with)
        {
            var (id, note, _) = MarketplaceComparisonJob.Match(platform, variant, product, with, empty);
            return (id, note);
        }

        Assert.Equal((linked, (string?)null), Match("TRENDYOL", Listing("1013134938", "tybx9i6ee63xza0m92 "), links));
        // Another barcode under the same variantId is not the link's listing.
        Assert.Equal(((Guid?)null, MarketplaceComparisonNotes.NoLink), Match("TRENDYOL", Listing("1013134938", "0101010101421"), links));
        // ... unless a link holds that barcode itself.
        Assert.Equal((other, (string?)null), Match("TRENDYOL", Listing("1013134938", "0101010101421"), [.. links, new(other, "0101010101421", "0101010101421", "0101010101421", null, null)]));
        // A listing without a barcode, a link without one, and other marketplaces match by the id as before.
        Assert.Equal((linked, (string?)null), Match("TRENDYOL", Listing("1013134938", null), links));
        Assert.Equal((linked, (string?)null), Match("TRENDYOL", Listing("1013134938", "0101010101421"), [links[0] with { ExternalBarcode = null }]));
        Assert.Equal((linked, (string?)null), Match("HEPSIBURADA", Listing("1013134938", "0101010101421"), links));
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
        // Shopify's stock is that of the one active location the send writes to; what the level read could not give says why.
        Assert.Equal(MarketplaceComparisonNotes.ShopifyNoActiveLocation, MarketplaceComparisonJob.UnreadableStockNote("SHOPIFY", plain, null, false));
        Assert.Equal("izlemiyor", MarketplaceComparisonJob.UnreadableStockNote("SHOPIFY", plain with { StockReadNote = "izlemiyor" }, null, false));
        Assert.Null(MarketplaceComparisonJob.UnreadableStockNote("SHOPIFY", plain with { InventoryLevels = [new("L1", null, 10, "{}")] }, null, false));
    }

    [Fact]
    public void Hepsiburada_skips_a_link_without_a_verified_merchant_sku_and_hb_sku()
    {
        Assert.Null(MarketplaceComparisonJob.PlatformSkipNote("HEPSIBURADA", ("HBC00001ABCDE", "MS-1")));
        Assert.Equal(MarketplaceComparisonNotes.HepsiburadaLinkUnverified, MarketplaceComparisonJob.PlatformSkipNote("HEPSIBURADA", ("HBC00001ABCDE", null)));
        Assert.Equal(MarketplaceComparisonNotes.HepsiburadaLinkUnverified, MarketplaceComparisonJob.PlatformSkipNote("HEPSIBURADA", ("MS-1", "MS-1")));
        Assert.Null(MarketplaceComparisonJob.PlatformSkipNote("HEPSIBURADA", null));
        Assert.Null(MarketplaceComparisonJob.PlatformSkipNote("N11", ("MS-1", null)));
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
    public void Each_field_compares_where_the_marketplace_read_gives_it_and_says_why_not_elsewhere()
    {
        var platforms = new[] { "TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY" };
        // Field × marketplace: the start window's table (2 Dec 2026).
        var missing = new HashSet<(string, string)>
        {
            ("PTTAVM", MarketplaceComparisonFields.ListPrice), ("SHOPIFY", MarketplaceComparisonFields.SaleState), ("SHOPIFY", MarketplaceComparisonFields.Vat),
            ("PTTAVM", MarketplaceComparisonFields.Brand), ("SHOPIFY", MarketplaceComparisonFields.Category), ("SHOPIFY", MarketplaceComparisonFields.Desi)
        };
        Assert.Equal(14, MarketplaceComparisonFields.All.Count);
        foreach (var platform in platforms)
            foreach (var field in MarketplaceComparisonFields.All)
            {
                var reason = MarketplaceComparisonFields.Unavailable(platform, field);
                Assert.Equal(missing.Contains((platform, field)), reason is not null);
            }
        Assert.False(MarketplaceComparisonFields.Available("AMAZON", MarketplaceComparisonFields.Stock));
        Assert.False(MarketplaceComparisonFields.Available("TRENDYOL", "COST"));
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

    [Fact]
    public void Option_values_give_the_colour_and_the_size()
    {
        Assert.Equal(("Siyah", "M"), MarketplaceComparisonPolicy.ColourAndSize("Renk: Siyah | Beden: M"));
        Assert.Equal(((string?)null, "42"), MarketplaceComparisonPolicy.ColourAndSize("Beden: 42"));
        Assert.Equal(("Kırmızı", (string?)null), MarketplaceComparisonPolicy.ColourAndSize(new Dictionary<string, string> { ["Web Color"] = "Kırmızı" }));
    }

    [Fact]
    public void The_compared_listing_is_the_one_the_send_addresses_then_one_not_archived()
    {
        var own = new RemoteCatalogVariant("869", "SKU", "869", null, new Dictionary<string, string>(), false, 1, 1, 20, 1, "TRY", "{}");
        Assert.Equal(3, MarketplaceComparisonJob.PrimaryRank("TRENDYOL", own, ("869", null, "869")));
        Assert.Equal(2, MarketplaceComparisonJob.PrimaryRank("TRENDYOL", own with { Archived = true }, ("869", null, "869")));
        Assert.Equal(1, MarketplaceComparisonJob.PrimaryRank("TRENDYOL", own with { ExternalVariantId = "OLD", Barcode = null, Sku = "" }, ("869", null, "869")));
        Assert.Equal(0, MarketplaceComparisonJob.PrimaryRank("TRENDYOL", own with { ExternalVariantId = "OLD", Barcode = null, Sku = "", Archived = true }, ("869", null, "869")));
    }

    [Theory]
    // Each send's address: Hepsiburada the hbSku (the link's id), n11 the stock code, PTT AVM and Shopify the link's id,
    // Pazarama the barcode. A listing that shares only another code is not the send's.
    [InlineData("HEPSIBURADA", "HBC1", "MS-1", "869", "HBC1", "MS-9", "000", 3)]
    [InlineData("HEPSIBURADA", "HBC1", "MS-1", "869", "HBC9", "MS-1", "869", 1)]
    [InlineData("N11", "555", "STK-1", null, "777", "stk-1", null, 3)]
    [InlineData("N11", "555", "STK-1", null, "555", "STK-9", null, 1)]
    [InlineData("PTTAVM", "PT1", null, "869", "PT1", "", "000", 3)]
    [InlineData("PAZARAMA", "PZ1", null, "869", "PZ9", "", "869", 3)]
    [InlineData("SHOPIFY", "gid://shopify/ProductVariant/1", "SKU", "869", "gid://shopify/ProductVariant/2", "SKU", "869", 1)]
    public void Each_marketplace_compares_the_listing_its_stock_send_addresses(string platform, string linkId, string? linkSku, string? linkBarcode, string variantId, string sku, string? barcode, int expected) =>
        Assert.Equal(expected, MarketplaceComparisonJob.PrimaryRank(platform,
            new RemoteCatalogVariant(variantId, sku, barcode, null, new Dictionary<string, string>(), false, 1, 1, 20, 1, "TRY", "{}"), (linkId, linkSku, linkBarcode)));

    [Fact]
    public void Passive_offers_show_both_values_in_their_own_group()
    {
        var cell = MarketplaceComparisonPolicy.PassiveOfferCell(5, 3, offerExists: true);
        Assert.Equal((MarketplaceComparisonOutcomes.PassiveOffer, (decimal?)-2, MarketplaceComparisonNotes.PassiveOfferNote), (cell.Outcome, cell.Difference, cell.Note));
        Assert.Equal(MarketplaceComparisonNotes.NoOfferNote, MarketplaceComparisonPolicy.PassiveOfferCell(null, 3, offerExists: false).Note);
    }

    private static MarketplaceComparisonRowView Row(string outcome, string model, Guid product, string? size, string? panel, string? marketplace, string? direction = null, Guid? modelId = null) =>
        new(Guid.NewGuid(), outcome, outcome, outcome is MarketplaceComparisonOutcomes.Unmatched or MarketplaceComparisonOutcomes.Missing or MarketplaceComparisonOutcomes.SecondListing ? null : MarketplaceComparisonFields.Stock, null, direction,
            Guid.NewGuid(), outcome == MarketplaceComparisonOutcomes.Unmatched ? null : product, model, $"{model}-{size}", null, $"Ürün {model}", panel, marketplace, null, null, null, modelId, "Marka", outcome == MarketplaceComparisonOutcomes.Unmatched ? "Siyah" : null, size);

    [Fact]
    public void The_result_groups_by_model_and_colour_with_the_differences_first_and_totals_of_the_compared_listings()
    {
        var calm = Guid.NewGuid();
        var busy = Guid.NewGuid();
        var busyColour = Guid.NewGuid();
        var rows = new List<MarketplaceComparisonRowView>
        {
            Row(MarketplaceComparisonOutcomes.Same, "AAA", calm, "M", "3", "3", modelId: Guid.NewGuid()),
            Row(MarketplaceComparisonOutcomes.Same, "ZZZ", busy, "S", "4", "4", modelId: busyColour),
            Row(MarketplaceComparisonOutcomes.Different, "ZZZ", busy, "M", "0", "2", MarketplaceComparisonDirections.MarketplaceHigher, busyColour),
            Row(MarketplaceComparisonOutcomes.SecondListing, "ZZZ", busy, "M", null, "5", modelId: busyColour),
            Row(MarketplaceComparisonOutcomes.Unmatched, "XX9", Guid.Empty, "L", null, "1", MarketplaceComparisonDirections.MarketplaceOnSale),
            Row(MarketplaceComparisonOutcomes.Unmatched, "XX1", Guid.Empty, "L", null, "0")
        };
        var groups = MarketplaceComparisonGrouping.Group(rows, _ => true, truncated: false);
        Assert.Equal("ZZZ,AAA", string.Join(",", groups.Models.Select(x => x.ModelCode)));
        var zzz = groups.Models[0];
        Assert.True(zzz.HasDifference);
        // Totals of the compared listings only: the second listing adds nothing.
        Assert.Equal((4m, 6m, 1, 1, 1), (zzz.PanelTotal, zzz.MarketplaceTotal, zzz.Counts.Same, zzz.Counts.Different, zzz.Counts.SecondListing));
        Assert.Equal("S,M,M", string.Join(",", zzz.Colours.Single().Rows.Select(x => x.Size)));
        // The listing the marketplace sells without a panel match comes first among the unmatched, and first in the file.
        Assert.Equal("XX9,XX1", string.Join(",", groups.Unmatched.Select(x => x.ModelCode)));
        Assert.Equal("XX9", MarketplaceComparisonGrouping.Ordered(groups).First().ModelCode);
        // A filter keeps the counts and totals of the whole group and lists only its rows.
        var differencesOnly = MarketplaceComparisonGrouping.Group(rows, row => row.Outcome == MarketplaceComparisonOutcomes.Different, truncated: false);
        Assert.Equal((1, 1), (differencesOnly.Models.Count, differencesOnly.Models[0].Counts.Same));
    }

    // A list read by position can move under the read (Hepsiburada, 8 Dec 2026): which reads drop a listing read again,
    // when a moved total counts, and that a linked variant such a read did not see is an unknown, not a missing one.
    [Fact]
    public void A_moving_list_leaves_what_it_did_not_see_unknown_and_the_night_sends_it_but_not_the_missing_one()
    {
        Assert.Equal([true, true, true, true, false, false], new[] { "HEPSIBURADA", "N11", "TRENDYOL", "PTTAVM", "SHOPIFY", "PAZARAMA" }.Select(MarketplaceComparisonPolicy.ReadByPosition).ToArray());
        Assert.Equal([true, true, false, false, false, false], new[] { "SHOPIFY", "HEPSIBURADA", "TRENDYOL", "N11", "PTTAVM", "PAZARAMA" }.Select(MarketplaceComparisonPolicy.OneListingPerCode).ToArray());
        Assert.True(MarketplaceComparisonPolicy.TotalMoved(3, 3435, 3436));
        // The first page has nothing to differ from; a page without a total says nothing.
        Assert.False(MarketplaceComparisonPolicy.TotalMoved(0, 3435, 3436));
        Assert.False(MarketplaceComparisonPolicy.TotalMoved(3, 3435, 3435));
        Assert.False(MarketplaceComparisonPolicy.TotalMoved(3, null, 3435));
        Assert.False(MarketplaceComparisonPolicy.TotalMoved(3, 3435, null));
        Assert.True(MarketplaceComparisonNotes.ListShifted.Length <= 512);

        // Unknown instead of "Pazaryerinde Yok": the deep run still sends it (the missing one it no longer sends: owner, 25 Dec 2026), the hourly cycle
        // still holds it, both counted with the unknowns.
        var variant = Guid.NewGuid();
        var missing = NightlyDiffPolicy.Choose(new NightlyReadRow(variant, MarketplaceComparisonOutcomes.Missing, [], MarketplaceComparisonNotes.NotListed));
        var shifted = NightlyDiffPolicy.Choose(new NightlyReadRow(variant, MarketplaceComparisonOutcomes.Unreadable, [], MarketplaceComparisonNotes.ListShifted));
        Assert.Equal((NightlyReadKinds.Missing, NightlyReadKinds.UnreadableSent), (missing.Kind, shifted.Kind));
        Assert.Equal((false, true), (NightlyReadKinds.Sends(missing.Kind), NightlyReadKinds.Sends(shifted.Kind)));
        Assert.Equal((missing.DiffFields, missing.StockDiff, missing.PriceDiff), (shifted.DiffFields, shifted.StockDiff, shifted.PriceDiff));
        Assert.Equal((false, false), (NightlyGatePolicy.OutsideDiff(missing.Kind), NightlyGatePolicy.OutsideDiff(shifted.Kind)));
        var facts = new HourlyFacts(InFlight: false, NotReflectedStreak: 0, OrderSyncFresh: true, OrderActivity: false, SeenBefore: true);
        Assert.Equal(HourlyDecisions.UnreadableHeld, HourlyReconcilePolicy.Decide(missing, 4, null, facts));
        Assert.Equal(HourlyDecisions.UnreadableHeld, HourlyReconcilePolicy.Decide(shifted, 4, null, facts));
    }
}
