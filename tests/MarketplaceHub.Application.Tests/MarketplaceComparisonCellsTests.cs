using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Pazaryeri Karşılaştırması, the fields beside the stock and Shopify's location stock: each cell compares what the send
// would carry with what the read gave; an unknown side is "Okunamadı" with its reason, never an empty or 0 value.
public sealed class MarketplaceComparisonCellsTests
{
    private static readonly MarketplaceComparisonCells.Panel Panel = new(120m, 150m, "869100000001", "SC-1", true, "Keten Gömlek", 10m, "Ravencia", "B-7", "C-9", "Siyah", "M", 4, 1.5m, "<p>Yazlık  keten</p>");

    private static RemoteCatalogVariant Variant(Action<Dictionary<string, string>>? options = null)
    {
        var values = new Dictionary<string, string> { ["Renk"] = "Siyah", ["Beden"] = "M" };
        options?.Invoke(values);
        return new RemoteCatalogVariant("V1", "sc-1", " 869100000001 ", null, values, false, 120m, 150m, 10m, 3m, "TRY", "{}", Desi: 1.5m, SaleState: ListingSaleState.OnSale);
    }

    private static RemoteCatalogProduct Product(RemoteCatalogVariant variant) =>
        new("P1", "M1", "Keten Gömlek", "Yazlık keten", "B-7", "Ravencia", "C-9", "Gömlek", ["a", "b", "c", "d"], [variant], "{}");

    private static MarketplaceComparisonCell Cell(string field, MarketplaceComparisonCells.Panel? panel = null, RemoteCatalogVariant? variant = null, RemoteCatalogProduct? product = null, string platform = "TRENDYOL")
    {
        var v = variant ?? Variant();
        return MarketplaceComparisonCells.Compare(platform, field, panel ?? Panel, product ?? Product(v), v);
    }

    [Fact]
    public void A_listing_matching_the_panel_is_the_same_in_every_field()
    {
        foreach (var field in MarketplaceComparisonFields.All.Where(field => field != MarketplaceComparisonFields.Stock))
            Assert.True(Cell(field).Outcome == MarketplaceComparisonOutcomes.Same, field);
    }

    [Theory]
    [InlineData("SHOPIFY", MarketplaceComparisonOutcomes.Same)]
    [InlineData("TRENDYOL", MarketplaceComparisonOutcomes.Unreadable)]
    public void A_card_without_a_brand_goes_to_Shopify_under_the_workspace_name(string platform, string outcome) =>
        Assert.Equal(outcome, Cell(MarketplaceComparisonFields.Brand, Panel with { BrandName = " ", BrandExternalId = null, Workspace = "Örnek Butik" }, product: Product(Variant()) with { BrandName = "Örnek Butik" }, platform: platform).Outcome);

    [Fact]
    public void Prices_compare_to_the_kurus_and_an_unknown_side_is_never_zero()
    {
        var cheaper = Cell(MarketplaceComparisonFields.SalePrice, variant: Variant() with { SalePrice = 119.99m });
        Assert.Equal((MarketplaceComparisonOutcomes.Different, "120.00", "119.99"), (cheaper.Outcome, cheaper.Panel, cheaper.Marketplace));
        var noPanel = Cell(MarketplaceComparisonFields.SalePrice, Panel with { SalePrice = null });
        Assert.Equal((MarketplaceComparisonOutcomes.Unreadable, MarketplaceComparisonNotes.NoPanelValue), (noPanel.Outcome, noPanel.Note));
        Assert.Equal(MarketplaceComparisonNotes.NoMarketplaceValue, Cell(MarketplaceComparisonFields.ListPrice, variant: Variant() with { ListPrice = null }).Note);
        // Shopify keeps no compare-at price when list equals sale (the send leaves it empty): its list price is the sale price.
        var shopify = Cell(MarketplaceComparisonFields.ListPrice, Panel with { ListPrice = 120m }, Variant() with { ListPrice = null }, platform: "SHOPIFY");
        Assert.Equal(MarketplaceComparisonOutcomes.Same, shopify.Outcome);
    }

    [Fact]
    public void Codes_ignore_case_and_spaces_and_the_sale_state_counts_a_stock_zero_closure_as_open()
    {
        Assert.Equal(MarketplaceComparisonOutcomes.Same, Cell(MarketplaceComparisonFields.StockCode).Outcome);
        Assert.Equal(MarketplaceComparisonOutcomes.Different, Cell(MarketplaceComparisonFields.Barcode, variant: Variant() with { Barcode = "869100000009" }).Outcome);
        Assert.Equal(MarketplaceComparisonOutcomes.Same, Cell(MarketplaceComparisonFields.SaleState, variant: Variant() with { SaleState = ListingSaleState.OffSale, SaleStateReason = ListingSaleState.StockZero }).Outcome);
        var closed = Cell(MarketplaceComparisonFields.SaleState, variant: Variant() with { SaleState = ListingSaleState.OffSale, SaleStateReason = ListingSaleState.BySeller });
        Assert.Equal((MarketplaceComparisonOutcomes.Different, "Satışta", "Satışa Kapalı"), (closed.Outcome, closed.Panel, closed.Marketplace));
        Assert.Equal(MarketplaceComparisonOutcomes.Unreadable, Cell(MarketplaceComparisonFields.SaleState, variant: Variant() with { SaleState = null }).Outcome);
    }

    [Fact]
    public void Texts_compare_as_the_send_writes_them()
    {
        // Hepsiburada's name goes with the brand in front.
        Assert.Equal(MarketplaceComparisonOutcomes.Same, Cell(MarketplaceComparisonFields.Title, product: Product(Variant()) with { Title = "Ravencia Keten Gömlek" }, platform: "HEPSIBURADA").Outcome);
        Assert.Equal(MarketplaceComparisonOutcomes.Different, Cell(MarketplaceComparisonFields.Title, product: Product(Variant()) with { Title = "Keten gömlek" }).Outcome);
        // HTML tags, entities and whitespace runs do not make a description differ; an empty answer is unknown.
        Assert.Equal(MarketplaceComparisonOutcomes.Same, Cell(MarketplaceComparisonFields.Description, product: Product(Variant()) with { Description = "<div>Yazlık&nbsp;<b>keten</b></div>" }).Outcome);
        Assert.Equal(MarketplaceComparisonOutcomes.Unreadable, Cell(MarketplaceComparisonFields.Description, product: Product(Variant()) with { Description = "" }).Outcome);
    }

    [Fact]
    public void Brand_category_desi_variant_values_and_pictures_follow_the_send()
    {
        // Trendyol and Hepsiburada by the verified mapping's id; without one the panel side is unknown.
        Assert.Equal(MarketplaceComparisonOutcomes.Different, Cell(MarketplaceComparisonFields.Brand, product: Product(Variant()) with { BrandExternalId = "B-8" }).Outcome);
        Assert.Equal(MarketplaceComparisonNotes.NoMapping, Cell(MarketplaceComparisonFields.Category, Panel with { CategoryExternalId = null }).Note);
        // n11 by name, case-insensitive.
        Assert.Equal(MarketplaceComparisonOutcomes.Same, Cell(MarketplaceComparisonFields.Brand, product: Product(Variant()) with { BrandExternalId = null, BrandName = "RAVENCIA" }, platform: "N11").Outcome);
        // PTT AVM takes the desi rounded up.
        Assert.Equal(MarketplaceComparisonOutcomes.Same, Cell(MarketplaceComparisonFields.Desi, variant: Variant() with { Desi = 2m }, platform: "PTTAVM").Outcome);
        // A size only one side names is not compared; a different colour is a difference.
        Assert.Equal(MarketplaceComparisonOutcomes.Same, Cell(MarketplaceComparisonFields.VariantValues, variant: Variant(values => values.Remove("Beden"))).Outcome);
        Assert.Equal(MarketplaceComparisonOutcomes.Different, Cell(MarketplaceComparisonFields.VariantValues, variant: Variant(values => values["Renk"] = "Lacivert")).Outcome);
        Assert.Equal(MarketplaceComparisonOutcomes.Unreadable, Cell(MarketplaceComparisonFields.VariantValues, variant: Variant(values => values.Clear())).Outcome);
        Assert.Equal(MarketplaceComparisonOutcomes.Different, Cell(MarketplaceComparisonFields.ImageCount, product: Product(Variant()) with { ImageUrls = ["a"] }).Outcome);
        Assert.Equal(MarketplaceComparisonOutcomes.Unreadable, Cell(MarketplaceComparisonFields.ImageCount, product: Product(Variant()) with { ImageUrls = [] }).Outcome);
    }

    [Fact]
    public void A_price_read_as_zero_is_unknown_and_a_read_finding_almost_nothing_is_flagged()
    {
        var zero = Cell(MarketplaceComparisonFields.SalePrice, variant: Variant() with { SalePrice = 0m });
        Assert.Equal((MarketplaceComparisonOutcomes.Unreadable, MarketplaceComparisonNotes.NoMarketplaceValue), (zero.Outcome, zero.Note));
        // Live PTT AVM, 2 Dec 2026: 20 of 3,020 linked variants found.
        Assert.Contains("güvenilir değil", MarketplaceComparisonPolicy.LowMatchWarning(20, 3020));
        Assert.Null(MarketplaceComparisonPolicy.LowMatchWarning(20, 100));
        Assert.Null(MarketplaceComparisonPolicy.LowMatchWarning(1, 10));
    }

    [Fact]
    public void The_history_keeps_five_runs_none_older_than_30_days_the_newest_always_and_rows_for_the_newest_two()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var settings = MarketplaceComparisonRetention.Settings.Default;
        (Guid, DateTimeOffset, bool) Run(int daysAgo, bool purged = false) => (Guid.NewGuid(), now.AddDays(-daysAgo), purged);
        var seven = Enumerable.Range(0, 7).Select(day => Run(day)).ToList();
        var plan = MarketplaceComparisonRetention.Plan(seven, settings, now);
        Assert.Equal(seven.Skip(5).Select(x => x.Item1), plan.Remove);
        Assert.Equal(seven.Skip(2).Take(3).Select(x => x.Item1), plan.PurgeRows);
        // Older than 30 days goes even inside the five; the newest stays whatever its age; purged rows are not purged again.
        var aged = new List<(Guid, DateTimeOffset, bool)> { Run(40), Run(41, purged: true), Run(45) };
        var agedPlan = MarketplaceComparisonRetention.Plan(aged, settings, now);
        Assert.Equal(aged.Skip(1).Select(x => x.Item1), agedPlan.Remove);
        Assert.Empty(agedPlan.PurgeRows);
        var mixed = new List<(Guid, DateTimeOffset, bool)> { Run(1), Run(2), Run(3, purged: true), Run(31) };
        var mixedPlan = MarketplaceComparisonRetention.Plan(mixed, settings, now);
        Assert.Equal([mixed[3].Item1], mixedPlan.Remove);
        Assert.Empty(mixedPlan.PurgeRows);
    }

    [Fact]
    public void A_row_is_different_when_one_field_differs_and_names_the_fields()
    {
        var cells = new[]
        {
            new MarketplaceComparisonCell(MarketplaceComparisonFields.Stock, MarketplaceComparisonOutcomes.Same, "3", "3", null),
            new MarketplaceComparisonCell(MarketplaceComparisonFields.Desi, MarketplaceComparisonOutcomes.Unreadable, "1", null, "x"),
            new MarketplaceComparisonCell(MarketplaceComparisonFields.SalePrice, MarketplaceComparisonOutcomes.Different, "120.00", "125.00", null)
        };
        Assert.Equal(MarketplaceComparisonOutcomes.Different, MarketplaceComparisonCells.RowOutcome(cells));
        Assert.Equal(",SALE_PRICE,", MarketplaceComparisonCells.DifferingFields(cells));
        Assert.Equal(MarketplaceComparisonOutcomes.Unreadable, MarketplaceComparisonCells.RowOutcome(cells.Take(2).ToArray()));
        Assert.Null(MarketplaceComparisonCells.DifferingFields(cells.Take(2)));
    }

    [Fact]
    public void The_price_compared_is_the_one_in_force_with_the_platforms_outbound_rules()
    {
        var variant = new ProductVariant { Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), ProductId = Guid.NewGuid(), Sku = "SC", SkuNormalized = "SC", OptionSignature = "SC", DefaultSalePrice = 200m, DefaultListPrice = 250m };
        ChannelOffer Offer(bool follows, decimal sale = 120m) => new() { Id = Guid.NewGuid(), TenantId = variant.TenantId, VariantId = variant.Id, ListPrice = 150m, SalePrice = sale, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", FollowsPanelPrice = follows };
        var own = Offer(false);
        var cards = new Dictionary<Guid, CardPanelPrice>();
        // Özel Fiyat: the offer's own price; following the panel: the variant's panel price.
        Assert.Equal(((decimal?)150m, (decimal?)120m), PriceInventoryComposer.ComparisonPrices("TRENDYOL", own, variant, cards));
        var following = Offer(true);
        Assert.Equal((decimal?)200m, PriceInventoryComposer.ComparisonPrices("HEPSIBURADA", following, variant, cards).SalePrice);
        // PTT AVM holds one price.
        Assert.Equal(((decimal?)null, (decimal?)200m), PriceInventoryComposer.ComparisonPrices("PTTAVM", following, variant, cards));
        // No price in force (an offer price of 0 without a panel price): unknown, never 0.
        var none = new ProductVariant { Id = variant.Id, TenantId = variant.TenantId, ProductId = variant.ProductId, Sku = "SC", SkuNormalized = "SC", OptionSignature = "SC" };
        var zero = Offer(false, 0m);
        Assert.Equal(((decimal?)null, (decimal?)null), PriceInventoryComposer.ComparisonPrices("N11", zero, none, cards));
    }

    private static JsonElement Node(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string Flag(bool value) => value ? "true" : "false";

    private static string Level(string location, bool active, int? available) =>
        "{\"location\":{\"id\":\"gid://shopify/Location/" + location + "\",\"name\":\"Depo " + location + "\",\"isActive\":" + Flag(active) + "},\"quantities\":["
        + (available is { } amount ? "{\"name\":\"available\",\"quantity\":" + amount + "}" : "") + "]}";

    private static string Item(bool tracked, bool more, params string[] levels) =>
        "{\"id\":\"gid://shopify/ProductVariant/1\",\"inventoryItem\":{\"tracked\":" + Flag(tracked) + ",\"inventoryLevels\":{\"nodes\":[" + string.Join(',', levels) + "],\"pageInfo\":{\"hasNextPage\":" + Flag(more) + "}}}}";

    [Fact]
    public void Shopify_stock_is_the_available_quantity_of_the_one_active_location_the_send_writes_to()
    {
        var variant = new RemoteCatalogVariant("1", "SKU", "869", null, new Dictionary<string, string>(), false, 10m, 10m, null, 99m, "TRY", "{}");
        // An inactive location beside the active one does not count (the send filters it out too).
        var one = ShopifyHttpClient.WithInventoryLevels(variant, Node(Item(true, false, Level("1", true, 4), Level("2", false, 50))));
        Assert.Equal((4m, 1, (string?)null), (one.StockQuantity, one.InventoryLevels!.Count, one.StockReadNote));
        var two = ShopifyHttpClient.WithInventoryLevels(variant, Node(Item(true, false, Level("1", true, 4), Level("2", true, 5))));
        Assert.Equal(((decimal?)null, 2), (two.StockQuantity, two.InventoryLevels!.Count));
        Assert.Equal(MarketplaceComparisonNotes.MultiLocation, MarketplaceComparisonJob.UnreadableStockNote("SHOPIFY", two, null, false));
        Assert.Equal(ShopifyHttpClient.InventoryNotTrackedNote, ShopifyHttpClient.WithInventoryLevels(variant, Node(Item(false, false, Level("1", true, 4)))).StockReadNote);
        Assert.Equal(ShopifyHttpClient.InventoryLevelsIncompleteNote, ShopifyHttpClient.WithInventoryLevels(variant, Node(Item(true, true, Level("1", true, 4)))).StockReadNote);
        Assert.Equal(MarketplaceComparisonNotes.ShopifyNoActiveLocation, ShopifyHttpClient.WithInventoryLevels(variant, Node(Item(true, false, Level("2", false, 1)))).StockReadNote);
        Assert.Equal(ShopifyHttpClient.InventoryQuantityMissingNote, ShopifyHttpClient.WithInventoryLevels(variant, Node(Item(true, false, Level("1", true, null)))).StockReadNote);
        var gone = ShopifyHttpClient.WithInventoryLevels(variant, null);
        Assert.Equal(((decimal?)null, ShopifyHttpClient.InventoryItemMissingNote), (gone.StockQuantity, gone.StockReadNote));
        // The level query stays inside Shopify's single-query cost budget.
        Assert.True(ShopifyHttpClient.InventoryLevelBatch * (1 + 1 + 2 + 10) < 1000);
        Assert.Contains("isActive", ShopifyHttpClient.InventoryLevelsQuery, StringComparison.Ordinal);
    }
}
