using System.Data.Common;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The safety net for splitting the price/stock build (PriceInventoryComposer.BuildForPlatformAsync and BuildPttAvmAsync, 15 Dec
// 2026): the branches the job goldens (PriceInventorySyncCharacterizationPostgreSqlTests, PriceStockJobGoldenPostgreSqlTests) do
// not reach, built straight through the composer on invented stores (never a real marketplace). Listing-profile (published)
// variants on Trendyol, Hepsiburada and Shopify with their link codes, health skips, listing waits, refusals, holds, resends,
// fulfilled listings and first prices; PTT AVM's product codes (own link, model code, model link), single-variant products,
// refusals (price, code, attributes, family limits), variant and product scopes, partial sends with mixed prices and the
// partial limit, resends with draft and ride-along siblings, and the 1000-product request limit. Every build pins its result,
// the request, the lines, what the composer left out and why, the statements it ran (kind and tables, in order) and how often
// it read the clock; every story ends with every row of the tenant. The goldens were written by the code before the split.
[Collection("postgres-integration")]
public sealed partial class PriceInventoryComposerBuildGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    private static readonly string[] StoryNames =
    [
        "trendyol-published", "trendyol-empty-stores", "hepsiburada-published", "shopify-published", "unsupported-holds",
        "pttavm-codes-and-refusals", "pttavm-empty-stores", "pttavm-model-link", "pttavm-partial", "pttavm-resend-siblings", "pttavm-request-limit"
    ];

    public static TheoryData<string> Stories => new(StoryNames);

    private static readonly HashSet<string> AllPlatforms = new(StringComparer.Ordinal)
    {
        PlatformCodes.Trendyol, PlatformCodes.Hepsiburada, PlatformCodes.N11, PlatformCodes.Pazarama, PlatformCodes.PttAvm, PlatformCodes.Shopify
    };

    [PostgreSqlTheory]
    [MemberData(nameof(Stories))]
    public async Task AStoryBuildsTheSameRequests(string story)
    {
        using var culture = JobGolden.InvariantCulture();
        var world = await Story(story);
        await world.MatchesAsync($"PriceInventoryBuilds/{story}.golden.json");
    }

    // With every platform deciding from the offer write model (and the mirror on, which the switch needs) the builds are the same:
    // no offer of these stores has a model record, so every decision falls back to the legacy marks.
    [PostgreSqlTheory]
    [MemberData(nameof(Stories))]
    public async Task AStoryBuildsTheSameRequestsWithEveryPlatformDecidingFromTheModel(string story)
    {
        using var culture = JobGolden.InvariantCulture();
        var deciding = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true, DecideFrom = AllPlatforms };
        World world;
        using (PostgreSqlTenantIsolationFixture.UseService(deciding)) world = await Story(story);
        await world.MatchesAsync($"PriceInventoryBuilds/{story}.golden.json");
        Assert.Equal((0L, 0L, 0L), (deciding.DecisionReadFailures, deciding.DecisionNoCode, deciding.DecisionAccepted));
    }

    private Task<World> Story(string story) => story switch
    {
        "trendyol-published" => TrendyolPublished(story),
        "trendyol-empty-stores" => TrendyolEmptyStores(story),
        "hepsiburada-published" => HepsiburadaPublished(story),
        "shopify-published" => ShopifyPublished(story),
        "unsupported-holds" => UnsupportedHolds(story),
        "pttavm-codes-and-refusals" => PttAvmCodesAndRefusals(story),
        "pttavm-empty-stores" => PttAvmEmptyStores(story),
        "pttavm-model-link" => PttAvmModelLink(story),
        "pttavm-partial" => PttAvmPartial(story),
        "pttavm-resend-siblings" => PttAvmResendSiblings(story),
        "pttavm-request-limit" => PttAvmRequestLimit(story),
        _ => throw new ArgumentOutOfRangeException(nameof(story), story, null)
    };

    // ---- the stores ----

    // A card of the store. ProductCode: its PTT AVM product link's code. ModelLinkCode: the card belongs to a model whose PTT AVM
    // model link carries this code (Model Kaydı Faz 2).
    private sealed record Card(string Key, ProductStatus Status = ProductStatus.Active, string? ProductCode = null, string? ModelLinkCode = null);

    // One variant with its offer, MAIN stock row (none when Available is null), marketplace link (none when Linked is false) and,
    // when Listed, the listing profile rows a publication from the panel leaves (LIVE).
    private sealed record Item(string Card, string Sku, string Code)
    {
        // The variant's own barcode; null: its code.
        public string? Barcode { get; init; }
        public string ModelCode { get; init; } = "CB-MODEL";
        public string? Options { get; init; }
        public decimal? Available { get; init; } = 5m;
        public long Projection { get; init; } = 2;
        public decimal List { get; init; } = 150m;
        public decimal Sale { get; init; } = 120m;
        public string Currency { get; init; } = "TRY";
        public string? PriceMark { get; init; }
        public long? StockMark { get; init; }
        public string? SentCode { get; init; }
        public decimal? SentQuantity { get; init; }
        public decimal? SentSale { get; init; }
        public string? Health { get; init; }
        public bool? Depot { get; init; }
        public bool Listed { get; init; }
        public string? ListingSku { get; init; }
        public string? ListingBarcode { get; init; }
        public bool Linked { get; init; } = true;
        public string? LinkId { get; init; }
        public string? LinkSku { get; init; }
        public string? LinkBarcode { get; init; }
        public decimal? PanelSale { get; init; }
    }

    // The values the marketplace confirmed last time, equal to what the offer carries now.
    private static Item Confirmed(Item item) => item with { PriceMark = "current", StockMark = item.Projection, SentCode = item.Code, SentQuantity = item.Available, SentSale = item.Sale };

    private static Item StockDue(Item item) => Confirmed(item) with { StockMark = item.Projection - 1 };

    private static Item PriceDue(Item item) => Confirmed(item) with { PriceMark = "OLD-PRICE-MARK" };

    // ---- stories: Trendyol, Hepsiburada, Shopify ----

    private async Task<World> TrendyolPublished(string story)
    {
        var w = await World.CreateAsync(fixture, story, PlatformCodes.Trendyol, [new("T1")],
        [
            // Published with a link whose code differs from the listing's: the link's code goes.
            StockDue(new Item("T1", "TP-A", "8690000000011") { Listed = true, ListingBarcode = "8690000000010", Options = "Renk=Siyah|Beden=S" }),
            // Published without a link: held since 21 Dec 2026 (ListingSendHold: Trendyol sends only confirmed links, "Eşleşmedi").
            PriceDue(new Item("T1", "TP-B", "8690000000020") { Listed = true, Linked = false, ListingBarcode = "8690000000020", Options = "Renk=Siyah|Beden=M" }),
            // Published, its code no longer known (NOT_FOUND): never sent.
            StockDue(new Item("T1", "TP-C", "8690000000030") { Listed = true, Health = MarketplaceVariantLinkHealth.NotFound, Options = "Renk=Siyah|Beden=L" }),
            // Published without a MAIN stock row.
            new Item("T1", "TP-D", "8690000000040") { Listed = true, ListingBarcode = "8690000000040", Available = null, Options = "Renk=Siyah|Beden=XL" },
            // Imported, waiting for its listing.
            new Item("T1", "TP-E", "8690000000050") { Health = MarketplaceVariantLinkHealth.ListingPending, Options = "Renk=Mavi|Beden=S" },
            // Imported, refused twice: out of bulk sends, sent when the user sends this variant alone.
            StockDue(new Item("T1", "TP-F", "8690000000060") { Health = MarketplaceVariantLinkHealth.Rejected, Options = "Renk=Mavi|Beden=M" }),
            // Published in another currency: refused.
            new Item("T1", "TP-G", "8690000000070") { Listed = true, ListingBarcode = "8690000000070", Currency = "EUR", Options = "Renk=Mavi|Beden=L" },
            // Imported, never sent: its price is a first-ever price.
            new Item("T1", "TP-H", "8690000000080") { Options = "Renk=Mavi|Beden=XL" }
        ]);
        await w.BuildAsync("hold-first-prices", _ => new() { Automatic = true, HoldFirstPrices = true });
        await w.BuildAsync("hold-price", _ => new() { Automatic = true, HoldPrice = true });
        await w.BuildAsync("hold-stock", _ => new() { Automatic = true, HoldStock = true });
        await w.BuildAsync("automatic", _ => new() { Automatic = true });
        await w.BuildAsync("manual-bulk", _ => new());
        await w.BuildAsync("manual-rejected-variant", w => new() { VariantId = w.Variant("TP-F") });
        await w.BuildAsync("manual-product", w => new() { ProductId = w.Card("T1") });
        await w.BuildAsync("resend", w => new() { Automatic = true, ResendVariantIds = [w.Variant("TP-A"), w.Variant("TP-B"), w.Variant("TP-H")], HoldPrice = true });
        await w.BuildAsync("resend-with-prices", w => new() { Automatic = true, ResendVariantIds = [w.Variant("TP-A"), w.Variant("TP-B"), w.Variant("TP-H")], ResendPrice = true, PriceHeldVariantIds = [w.Variant("TP-B")] });
        await w.BuildAsync("automatic-again", _ => new() { Automatic = true });
        return w;
    }

    private async Task<World> TrendyolEmptyStores(string story)
    {
        var w = await World.CreateAsync(fixture, story, PlatformCodes.Trendyol, [new("E1")],
        [
            StockDue(new Item("E1", "TE-A", "8690000000110") { Listed = true, Health = MarketplaceVariantLinkHealth.NotFound }),
            StockDue(new Item("E1", "TE-B", "8690000000120") { Health = MarketplaceVariantLinkHealth.NotFound })
        ]);
        await w.BuildAsync("every-code-unknown", _ => new() { Automatic = true });
        await w.EditAsync("codes-known-stock-rows-gone", async db =>
        {
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == w.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, (string?)null));
            await db.InventoryItems.Where(x => x.TenantId == w.TenantId).ExecuteDeleteAsync();
        });
        await w.BuildAsync("no-stock-rows", _ => new() { Automatic = true });
        await w.EditAsync("offers-passive", async db =>
            await db.ChannelOffers.Where(x => x.TenantId == w.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "PASSIVE")));
        await w.BuildAsync("no-active-offer", _ => new() { Automatic = true });
        return w;
    }

    private async Task<World> HepsiburadaPublished(string story)
    {
        var w = await World.CreateAsync(fixture, story, PlatformCodes.Hepsiburada, [new("H1")],
        [
            // Published, its listing link verified: goes.
            StockDue(new Item("H1", "HP-A", "8690000000210") { Listed = true, ListingSku = "HP-A", ListingBarcode = "8690000000210", LinkId = "HBV00000HPAGOLD" }),
            // Published without a link: no hbSku, refused.
            StockDue(new Item("H1", "HP-B", "8690000000220") { Listed = true, Linked = false, ListingSku = "HP-B", ListingBarcode = "8690000000220" }),
            // Published, the link carries no merchant SKU and the listing's differs from the panel's: refused.
            StockDue(new Item("H1", "HP-C", "8690000000230") { Listed = true, ListingSku = "HP-C-OTHER", ListingBarcode = "8690000000230", LinkId = "HBV00000HPCGOLD", LinkSku = "" }),
            // Imported with the merchant SKU where the hbSku belongs: left out.
            StockDue(new Item("H1", "HP-D", "8690000000240") { LinkId = "HP-D" }),
            // Imported, fulfilled by Hepsiburada, its price due.
            PriceDue(new Item("H1", "HP-E", "8690000000250") { LinkId = "HBV00000HPEGOLD", Depot = true }),
            // Imported, fulfilled by Hepsiburada, only its stock moved: nothing to send, settled.
            StockDue(new Item("H1", "HP-F", "8690000000260") { LinkId = "HBV00000HPFGOLD", Depot = true })
        ]);
        await w.BuildAsync("manual-bulk", _ => new());
        await w.BuildAsync("resend-fulfilled", w => new() { Automatic = true, ResendVariantIds = [w.Variant("HP-E"), w.Variant("HP-F")], HoldPrice = true });
        await w.BuildAsync("resend-fulfilled-price", w => new() { Automatic = true, ResendVariantIds = [w.Variant("HP-E"), w.Variant("HP-F")], ResendPrice = true, ResendFulfilledPrice = true });
        await w.BuildAsync("automatic", _ => new() { Automatic = true });
        await w.BuildAsync("automatic-again", _ => new() { Automatic = true });
        return w;
    }

    private async Task<World> ShopifyPublished(string story)
    {
        var w = await World.CreateAsync(fixture, story, PlatformCodes.Shopify, [new("S1")],
        [
            StockDue(new Item("S1", "SP-A", "8690000000310") { Listed = true, ListingBarcode = "8690000000310", LinkId = "gid://shopify/ProductVariant/7001" }),
            PriceDue(new Item("S1", "SP-B", "8690000000320") { Listed = true, Linked = false, ListingBarcode = "8690000000320" }),
            // Imported without a barcode: Shopify goes by the variant id.
            StockDue(new Item("S1", "SP-C", "8690000000330") { LinkId = "gid://shopify/ProductVariant/7003", LinkBarcode = "" })
        ]);
        await w.BuildAsync("hold-stock", _ => new() { HoldStock = true });
        await w.BuildAsync("hold-price", _ => new() { HoldPrice = true });
        await w.BuildAsync("automatic", _ => new() { Automatic = true });
        return w;
    }

    // n11, Pazarama and PTT AVM are not offered a partial send; Hepsiburada is (each part alone), and neither part at all never.
    private async Task<World> UnsupportedHolds(string story)
    {
        var w = await World.CreateAsync(fixture, story, PlatformCodes.N11, [new("U1")], [StockDue(new Item("U1", "UH-A", "8690000000410"))]);
        await w.BuildAsync("n11-hold-price", _ => new() { HoldPrice = true });
        await w.BuildAsync("n11-hold-stock", _ => new() { HoldStock = true });
        await w.BuildAsync("n11-hold-both", _ => new() { HoldPrice = true, HoldStock = true });
        await w.EditAsync("pazarama", async db =>
            await db.PlatformConnections.Where(x => x.Id == w.ConnectionId).ExecuteUpdateAsync(set => set.SetProperty(x => x.PlatformCode, PlatformCodes.Pazarama)));
        await w.BuildAsync("pazarama-hold-stock", _ => new() { HoldStock = true });
        await w.EditAsync("pttavm", async db =>
            await db.PlatformConnections.Where(x => x.Id == w.ConnectionId).ExecuteUpdateAsync(set => set.SetProperty(x => x.PlatformCode, PlatformCodes.PttAvm)));
        await w.BuildAsync("pttavm-hold-price", _ => new() { HoldPrice = true });
        return w;
    }

    // ---- stories: PTT AVM ----

    private async Task<World> PttAvmCodesAndRefusals(string story)
    {
        var w = await World.CreateAsync(fixture, story, PlatformCodes.PttAvm,
        [
            new("P1", ProductCode: "PT-ONE"), new("P3"), new("P4"), new("P5"),
            new("P6", ProductCode: "PT-ATTR"), new("P10", ProductCode: "PC4"), new("P11", ProductCode: "PT-NOATTR"), new("P7", ProductCode: "PT-MANY"), new("P8", ProductCode: "PT-CHEAP"), new("P9", ProductCode: "PT-LONG")
        ],
        [
            // Its own product link.
            new Item("P1", "PC-1S", "PC1S") { ModelCode = "PT-ONE", Options = "Renk=Siyah|Beden=S" },
            new Item("P1", "PC-1M", "PC1M") { ModelCode = "PT-ONE", Options = "Renk=Siyah|Beden=M", Sale = 130m },
            // The model code of a linked product: one PTT AVM product with P1.
            new Item("P3", "PC-3S", "PC3S") { ModelCode = "PT-ONE", Options = "Renk=Beyaz|Beden=S" },
            // A product without variants: its own code.
            new Item("P4", "PC-4", "PC4") { ModelCode = "PC-4-MODEL", Options = "Renk=Yeşil" },
            // A product whose PTT AVM code is the code P4 goes by: the request carries that code once.
            new Item("P10", "PC-10", "pc4") { Barcode = "PC10", ModelCode = "PC-10-MODEL", Options = "Renk=Yeşil" },
            // Several variants and no PTT AVM product code: named once for the product, and its change waits for the code.
            new Item("P5", "PC-5S", "PC5S") { ModelCode = "PC-5-MODEL", Options = "Renk=Mor|Beden=S" },
            new Item("P5", "PC-5M", "PC5M") { ModelCode = "PC-5-MODEL", Options = "Renk=Mor|Beden=M" },
            // A variant without colour or size.
            new Item("P6", "PC-6S", "PC6S") { ModelCode = "PT-ATTR", Options = "Renk=Gri|Beden=S" },
            new Item("P6", "PC-6X", "PC6X") { ModelCode = "PT-ATTR", Options = "Desen=Düz" },
            // No variant with a colour or size: nothing of the product can go.
            new Item("P11", "PC-11A", "PC11A") { ModelCode = "PT-NOATTR", Options = "Desen=Düz" },
            new Item("P11", "PC-11B", "PC11B") { ModelCode = "PT-NOATTR", Options = "Desen=Çizgili" },
            // Over the stock PTT AVM holds for one product.
            new Item("P7", "PC-7S", "PC7S") { ModelCode = "PT-MANY", Options = "Renk=Lacivert|Beden=S", Available = 6000m },
            new Item("P7", "PC-7M", "PC7M") { ModelCode = "PT-MANY", Options = "Renk=Lacivert|Beden=M", Available = 4500m },
            // A price of 1: refused, the whole product with it.
            new Item("P8", "PC-8S", "PC8S") { ModelCode = "PT-CHEAP", Options = "Renk=Pembe|Beden=S", Sale = 1m, List = 1m },
            new Item("P8", "PC-8M", "PC8M") { ModelCode = "PT-CHEAP", Options = "Renk=Pembe|Beden=M" },
            // A code longer than PTT AVM takes.
            new Item("P9", "PC-9S", new string('9', 251)) { Barcode = "PC9S", ModelCode = "PT-LONG", Options = "Renk=Turuncu|Beden=S" },
            new Item("P9", "PC-9M", "PC9M") { ModelCode = "PT-LONG", Options = "Renk=Turuncu|Beden=M" }
        ]);
        await w.BuildAsync("automatic", _ => new() { Automatic = true });
        await w.BuildAsync("manual-bulk", _ => new());
        await w.BuildAsync("manual-attributes", w => new() { ProductId = w.Card("P6") });
        await w.BuildAsync("manual-limit", w => new() { ProductId = w.Card("P7") });
        await w.BuildAsync("manual-cheap", w => new() { ProductId = w.Card("P8") });
        await w.BuildAsync("manual-long-code", w => new() { ProductId = w.Card("P9") });
        await w.BuildAsync("manual-model-product", w => new() { ProductId = w.Card("P3") });
        await w.BuildAsync("manual-variant", w => new() { VariantId = w.Variant("PC-1M") });
        await w.BuildAsync("manual-unknown-variant", _ => new() { VariantId = Guid.Parse("00000000-0000-7000-8000-000000000001") });
        await w.BuildAsync("resend-no-product-code", w => new() { Automatic = true, ResendVariantIds = [w.Variant("PC-5S"), w.Variant("PC-5M")], ResendRideAlong = true });
        await w.BuildAsync("resend-cheap-sibling", w => new() { Automatic = true, ResendVariantIds = [w.Variant("PC-8M")], ResendRideAlong = true });
        await w.BuildAsync("resend-single", w => new() { Automatic = true, ResendVariantIds = [w.Variant("PC-4")] });
        return w;
    }

    private async Task<World> PttAvmEmptyStores(string story)
    {
        var w = await World.CreateAsync(fixture, story, PlatformCodes.PttAvm, [new("Z1", ProductCode: "PZ-ONE")],
        [
            StockDue(new Item("Z1", "PZ-1S", "PZ1S") { ModelCode = "PZ-ONE", Options = "Renk=Siyah|Beden=S", Health = MarketplaceVariantLinkHealth.NotFound }),
            StockDue(new Item("Z1", "PZ-1M", "PZ1M") { ModelCode = "PZ-ONE", Options = "Renk=Siyah|Beden=M", Health = MarketplaceVariantLinkHealth.NotFound })
        ]);
        await w.BuildAsync("every-code-unknown", _ => new() { Automatic = true });
        await w.EditAsync("codes-known-stock-rows-gone", async db =>
        {
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == w.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, (string?)null));
            await db.InventoryItems.Where(x => x.TenantId == w.TenantId).ExecuteDeleteAsync();
        });
        await w.BuildAsync("no-stock-rows", _ => new() { Automatic = true });
        await w.EditAsync("offers-passive", async db =>
            await db.ChannelOffers.Where(x => x.TenantId == w.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "PASSIVE")));
        await w.BuildAsync("no-active-offer", _ => new() { Automatic = true });
        return w;
    }

    // A card without a link of its own reaches its model's PTT AVM product through the model link. It is the only card of the
    // store without a product link: the build reads the model links of such cards in the order the database returns them.
    private async Task<World> PttAvmModelLink(string story)
    {
        var w = await World.CreateAsync(fixture, story, PlatformCodes.PttAvm, [new("M1", ModelLinkCode: "PT-FAM"), new("M2", ProductCode: "PT-OWN")],
        [
            new Item("M1", "PM-1S", "PM1S") { ModelCode = "FAM-MC", Options = "Renk=Kırmızı|Beden=S" },
            new Item("M1", "PM-1M", "PM1M") { ModelCode = "FAM-MC", Options = "Renk=Kırmızı|Beden=M" },
            new Item("M2", "PM-2S", "PM2S") { ModelCode = "PT-OWN", Options = "Renk=Siyah|Beden=S" }
        ]);
        await w.BuildAsync("automatic", _ => new() { Automatic = true });
        await w.BuildAsync("manual-product", w => new() { ProductId = w.Card("M1") });
        return w;
    }

    private async Task<World> PttAvmPartial(string story)
    {
        var w = await World.CreateAsync(fixture, story, PlatformCodes.PttAvm,
            [new("Q1", ProductCode: "PQ-ONE"), new("Q2", ProductCode: "PQ-TWO"), new("Q3", ProductCode: "PQ-THREE"), new("Q4", ProductCode: "PQ-FOUR"), new("Q5", ProductCode: "PQ-FIVE")],
        [
            // Every price confirmed, one stock moved: the changed variant alone, without prices.
            StockDue(new Item("Q1", "PP-1S", "PP1S") { ModelCode = "PQ-ONE", Options = "Renk=Siyah|Beden=S" }),
            Confirmed(new Item("Q1", "PP-1M", "PP1M") { ModelCode = "PQ-ONE", Options = "Renk=Siyah|Beden=M" }),
            Confirmed(new Item("Q1", "PP-1L", "PP1L") { ModelCode = "PQ-ONE", Options = "Renk=Siyah|Beden=L" }),
            // Priced apart: goes whole, named.
            StockDue(new Item("Q2", "PP-2S", "PP2S") { ModelCode = "PQ-TWO", Options = "Renk=Mavi|Beden=S" }),
            Confirmed(new Item("Q2", "PP-2M", "PP2M") { ModelCode = "PQ-TWO", Options = "Renk=Mavi|Beden=M", Sale = 125m }),
            // Would go partially but the trial allows one product per request.
            StockDue(new Item("Q3", "PP-3S", "PP3S") { ModelCode = "PQ-THREE", Options = "Renk=Yeşil|Beden=S" }),
            Confirmed(new Item("Q3", "PP-3M", "PP3M") { ModelCode = "PQ-THREE", Options = "Renk=Yeşil|Beden=M" }),
            // A price PTT AVM never confirmed: whole.
            StockDue(new Item("Q4", "PP-4S", "PP4S") { ModelCode = "PQ-FOUR", Options = "Renk=Sarı|Beden=S" }),
            Confirmed(new Item("Q4", "PP-4M", "PP4M") { ModelCode = "PQ-FOUR", Options = "Renk=Sarı|Beden=M" }) with { SentSale = 99m },
            // Every variant's stock moved: whole.
            StockDue(new Item("Q5", "PP-5S", "PP5S") { ModelCode = "PQ-FIVE", Options = "Renk=Mor|Beden=S" }),
            StockDue(new Item("Q5", "PP-5M", "PP5M") { ModelCode = "PQ-FIVE", Options = "Renk=Mor|Beden=M" })
        ]);
        await w.BuildAsync("automatic", _ => new() { Automatic = true });
        await w.BuildAsync("automatic-named", _ => new() { Automatic = true, PttAvmPartialAllowed = ["PQ-THREE"] });
        await w.BuildAsync("automatic-named-none", _ => new() { Automatic = true, PttAvmPartialAllowed = [] });
        await w.BuildAsync("manual", _ => new());
        await w.EditAsync("partial-proven", db =>
        {
            db.SyncCursors.Add(new SyncCursor { Id = w.Run.NewId(), TenantId = w.TenantId, ConnectionId = w.ConnectionId, ResourceType = PttAvmPartialVariantPolicy.StateResource, OpaqueCursor = "{\"Verified\":5,\"Streak\":5}" });
            return Task.CompletedTask;
        });
        await w.BuildAsync("automatic-after-trial", _ => new() { Automatic = true });
        await w.EditAsync("partial-unsafe", async db =>
            await db.SyncCursors.Where(x => x.TenantId == w.TenantId && x.ResourceType == PttAvmPartialVariantPolicy.StateResource).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastErrorAt, Start)));
        await w.BuildAsync("automatic-unsafe", _ => new() { Automatic = true });
        return w;
    }

    private async Task<World> PttAvmResendSiblings(string story)
    {
        var w = await World.CreateAsync(fixture, story, PlatformCodes.PttAvm,
            [new("R1", ProductCode: "PR-ONE"), new("R2"), new("R3", ProductStatus.Draft), new("S1", ProductCode: "PS-ONE"), new("S2"), new("S3", ProductCode: "PS-OTHER")],
        [
            Confirmed(new Item("R1", "RS-1S", "RS1S") { ModelCode = "PR-ONE", Options = "Renk=Siyah|Beden=S" }),
            Confirmed(new Item("R1", "RS-1M", "RS1M") { ModelCode = "PR-ONE", Options = "Renk=Siyah|Beden=M" }),
            Confirmed(new Item("R2", "RS-2S", "RS2S") { ModelCode = "PR-ONE", Options = "Renk=Beyaz|Beden=S" }),
            // A draft card of the same PTT AVM product.
            Confirmed(new Item("R3", "RS-3S", "RS3S") { ModelCode = "PR-ONE", Options = "Renk=Kırmızı|Beden=S" }),
            Confirmed(new Item("S1", "SS-1S", "SS1S") { ModelCode = "PS-ONE", Options = "Renk=Mavi|Beden=S" }),
            Confirmed(new Item("S1", "SS-1M", "SS1M") { ModelCode = "PS-ONE", Options = "Renk=Mavi|Beden=M" }),
            // Another card of the same PTT AVM product (its model code).
            Confirmed(new Item("S2", "SS-2S", "SS2S") { ModelCode = "PS-ONE", Options = "Renk=Yeşil|Beden=S" }),
            // The same model code, but a PTT AVM product of its own: read with the resend, never sent by it.
            Confirmed(new Item("S3", "SS-3S", "SS3S") { ModelCode = "PS-ONE", Options = "Renk=Mor|Beden=S" }),
            Confirmed(new Item("S3", "SS-3M", "SS3M") { ModelCode = "PS-ONE", Options = "Renk=Mor|Beden=M" })
        ]);
        await w.BuildAsync("nothing-due", _ => new() { Automatic = true });
        await w.BuildAsync("resend-draft-sibling", w => new() { Automatic = true, ResendVariantIds = [w.Variant("RS-1S")], ResendRideAlong = true });
        await w.BuildAsync("resend-ride-along-unconfirmed", w => new() { Automatic = true, ResendVariantIds = [w.Variant("SS-1S")] });
        await w.BuildAsync("resend-ride-along", w => new() { Automatic = true, ResendVariantIds = [w.Variant("SS-1S")], ResendRideAlong = true });
        await w.BuildAsync("resend-whole-selection", w => new() { Automatic = true, ResendVariantIds = [w.Variant("SS-1S"), w.Variant("SS-1M"), w.Variant("SS-2S")] });
        await w.BuildAsync("manual-product", w => new() { ProductId = w.Card("S2") });
        return w;
    }

    // 1001 products without variants, each due: the request carries the first 1000 (PttAvmPriceInventoryRules.MaxItemsPerRequest).
    // Before them a product over the variant limit, refused whole.
    private async Task<World> PttAvmRequestLimit(string story)
    {
        const int products = 1001;
        // First a product of 101 variants: more than PTT AVM holds for one product (PttAvmPriceInventoryRules.MaxVariantsPerProduct).
        Card[] cards = [new("WIDE", ProductCode: "PL-WIDE"), .. Enumerable.Range(1, products).Select(n => new Card($"L{n:0000}", ProductCode: $"PL{n:0000}"))];
        Item[] items =
        [
            .. Enumerable.Range(1, 101).Select(n => new Item("WIDE", $"PW-{n:000}", $"PW{n:000}") { ModelCode = "PL-WIDE", Options = $"Renk=Siyah|Beden={n}" }),
            .. Enumerable.Range(1, products).Select(n => new Item($"L{n:0000}", $"PL-{n:0000}", $"PL{n:0000}") { ModelCode = $"PL{n:0000}", Options = "Renk=Siyah" })
        ];
        var w = await World.CreateAsync(fixture, story, PlatformCodes.PttAvm, cards, items, summarize: true);
        await w.BuildAsync("automatic", _ => new() { Automatic = true });
        return w;
    }

    // ---- the store and its builds ----

    private sealed class World
    {
        private PostgreSqlTenantIsolationFixture fixture = null!;
        private bool summarize;
        private readonly Dictionary<string, Guid> cards = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Guid> variants = new(StringComparer.Ordinal);
        private readonly List<object> steps = [];
        public GoldenRun Run = null!;
        public string Platform = null!;
        public Guid TenantId => Run.Tenant.Id;
        public Guid ConnectionId => Run.Connection.Id;
        public CountingClock Clock { get; } = new(Start);

        public Guid Card(string key) => cards[key];
        public Guid Variant(string sku) => variants[sku];

        // summarize: a store too large to pin row by row (the request limit): each build pins its counts and ends of the request.
        public static async Task<World> CreateAsync(PostgreSqlTenantIsolationFixture fixture, string story, string platform, Card[] cardSpecs, Item[] items, bool summarize = false)
        {
            var w = new World { fixture = fixture, summarize = summarize, Platform = platform, Run = new GoldenRun(fixture, platform) { ConnectionSettingsJson = "{\"ExternalWritesEnabled\":true}" } };
            await w.Run.SeedAsync(db =>
            {
                foreach (var spec in cardSpecs)
                {
                    Guid? familyId = null;
                    if (spec.ModelLinkCode is { } modelLinkCode)
                    {
                        var model = new ProductModel { Id = w.Run.NewId(), TenantId = w.TenantId, ModelCode = $"{story}-{spec.Key}", ModelCodeKey = $"{story}-{spec.Key}", Title = "Model", Description = "golden", VatRate = 20m, VatInclusion = "INCLUDED", CreatedAt = Start, UpdatedAt = Start };
                        db.ProductModels.Add(model);
                        w.Run.Known[model.Id] = $"model-{spec.Key}";
                        var modelLink = new MarketplaceModelLink { Id = w.Run.NewId(), TenantId = w.TenantId, ConnectionId = w.ConnectionId, ModelId = model.Id, ExternalId = $"ptt-model-{spec.Key}", ExternalCode = modelLinkCode, CreatedAt = Start };
                        db.MarketplaceModelLinks.Add(modelLink);
                        w.Run.Known[modelLink.Id] = $"model-link-{spec.Key}";
                        familyId = model.Id;
                    }
                    var product = new Product { Id = w.Run.NewId(), TenantId = w.TenantId, Title = $"Kart {spec.Key}", Description = "golden", Status = spec.Status, VatRate = 20m, VatInclusion = "INCLUDED", FamilyId = familyId, CreatedAt = Start, UpdatedAt = Start };
                    db.Products.Add(product);
                    w.cards[spec.Key] = product.Id;
                    w.Run.Known[product.Id] = $"card-{spec.Key}";
                    if (spec.ProductCode is { } productCode)
                    {
                        var productLink = new MarketplaceProductLink { Id = w.Run.NewId(), TenantId = w.TenantId, ConnectionId = w.ConnectionId, ProductId = product.Id, ExternalId = $"ptt-{spec.Key}", ExternalCode = productCode };
                        db.MarketplaceProductLinks.Add(productLink);
                        w.Run.Known[productLink.Id] = $"product-link-{spec.Key}";
                    }
                }
                var profiles = new Dictionary<string, Guid>(StringComparer.Ordinal);
                var sortOrder = 0;
                foreach (var item in items)
                {
                    var productId = w.cards[item.Card];
                    var variant = new ProductVariant { Id = w.Run.NewId(), TenantId = w.TenantId, ProductId = productId, Sku = item.Sku, SkuNormalized = item.Sku, Barcode = item.Barcode ?? item.Code, BarcodeNormalized = item.Barcode ?? item.Code, ModelCode = item.ModelCode, OptionSignature = item.Options ?? $"Renk=Siyah|Beden={item.Sku[^1]}", SortOrder = ++sortOrder, DefaultSalePrice = item.PanelSale, CreatedAt = Start, UpdatedAt = Start };
                    db.ProductVariants.Add(variant);
                    w.variants[item.Sku] = variant.Id;
                    w.Run.Known[variant.Id] = $"variant-{item.Sku}";
                    if (item.Available is { } available)
                    {
                        var inventory = new InventoryItem { Id = w.Run.NewId(), TenantId = w.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = available, Available = available, ProjectionVersion = item.Projection };
                        db.InventoryItems.Add(inventory);
                        w.Run.Known[inventory.Id] = $"inventory-{item.Sku}";
                    }
                    var offer = new ChannelOffer { Id = w.Run.NewId(), TenantId = w.TenantId, ConnectionId = w.ConnectionId, VariantId = variant.Id, ListPrice = item.List, SalePrice = item.Sale, Currency = item.Currency, VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" };
                    offer.LastPriceHash = item.PriceMark == "current" ? PriceInventoryComposer.CurrentPriceHash(platform, offer) : item.PriceMark;
                    offer.LastStockProjectionVersion = item.StockMark;
                    (offer.LastSentCode, offer.LastSentQuantity, offer.LastSentSalePrice) = (item.SentCode, item.SentQuantity, item.SentSale);
                    if (item.SentCode is not null) offer.LastSentAt = Start.AddHours(-1);
                    db.ChannelOffers.Add(offer);
                    w.Run.Known[offer.Id] = $"offer-{item.Sku}";
                    if (item.Linked)
                    {
                        var externalId = item.LinkId ?? item.Code;
                        var link = new MarketplaceVariantLink { Id = w.Run.NewId(), TenantId = w.TenantId, ConnectionId = w.ConnectionId, VariantId = variant.Id, ExternalId = externalId, ExternalBarcode = item.LinkBarcode is "" ? null : item.LinkBarcode ?? item.Code, ExternalSku = item.LinkSku is "" ? null : item.LinkSku ?? item.Sku, HealthStatus = item.Health, FulfilledByMarketplace = item.Depot, Version = 1 };
                        db.MarketplaceVariantLinks.Add(link);
                        w.Run.Known[link.Id] = $"link-{item.Sku}";
                    }
                    if (item.Listed)
                    {
                        if (!profiles.TryGetValue(item.Card, out var profileId))
                        {
                            var profile = new ChannelListingProfile { Id = w.Run.NewId(), TenantId = w.TenantId, ConnectionId = w.ConnectionId, ProductId = productId, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE" };
                            db.ChannelListingProfiles.Add(profile);
                            w.Run.Known[profile.Id] = $"profile-{item.Card}";
                            profiles[item.Card] = profileId = profile.Id;
                        }
                        var listing = new ChannelListingVariant { Id = w.Run.NewId(), TenantId = w.TenantId, ProfileId = profileId, VariantId = variant.Id, ExternalSku = item.ListingSku, ExternalBarcode = item.ListingBarcode, DesiredStatus = "LIVE", ActualStatus = "LIVE" };
                        db.ChannelListingVariants.Add(listing);
                        w.Run.Known[listing.Id] = $"listing-{item.Sku}";
                        var state = new MarketplaceListingState { Id = w.Run.NewId(), TenantId = w.TenantId, ConnectionId = w.ConnectionId, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = "LIVE" };
                        db.MarketplaceListingStates.Add(state);
                        w.Run.Known[state.Id] = $"listing-state-{item.Sku}";
                    }
                }
            });
            return w;
        }

        public async Task EditAsync(string label, Func<AppDbContext, Task> change)
        {
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            {
                await change(db);
                await db.SaveChangesAsync();
            }
            steps.Add(new { Edit = label });
        }

        // One build through the panel's composer, as the queueing paths build it (with a platform deciding from the model, an
        // observed send decision).
        public async Task BuildAsync(string label, Func<World, PriceInventoryBuildOptions> options)
        {
            var trace = new StatementTrace();
            await using var db = fixture.CreateContextWith(trace);
            var decisions = OfferWriteModel.Of(db).DecidesFromModel(Platform) ? new OfferWriteObservations() : null;
            var composer = new PriceInventoryComposer(db, decisions, Clock);
            var reads = Clock.Reads;
            var result = await composer.BuildAsync(TenantId, ConnectionId, options(this), CancellationToken.None);
            var draft = result.Value;
            steps.Add(new
            {
                Build = label,
                result.Succeeded,
                Error = result.Error is { } error ? new { error.Code, error.Message, error.Status } : null,
                Payload = draft is null ? null : summarize ? (object)new { Length = draft.PayloadJson.Length, Start = draft.PayloadJson[..Math.Min(200, draft.PayloadJson.Length)], End = draft.PayloadJson[^Math.Min(200, draft.PayloadJson.Length)..] } : draft.PayloadJson,
                Lines = draft is null ? null : summarize ? (object)new { draft.Lines.Count, First = draft.Lines[0], Last = draft.Lines[^1] } : draft.Lines,
                draft?.MissingInventorySkus,
                DraftInvalidOffers = draft?.InvalidOffers,
                draft?.PttAvmPartial,
                draft?.PttAvmMixedPrices,
                composer.InvalidOffers,
                composer.ListingPendingSkus,
                FirstPricesHeld = composer.FirstPricesHeld.Select(id => Run.Known.TryGetValue(id, out var name) ? name : id.ToString()).Order(StringComparer.Ordinal).ToList(),
                Statements = trace.Statements,
                ClockReads = Clock.Reads - reads
            });
        }

        public async Task MatchesAsync(string golden)
        {
            await using var check = fixture.CreateContext();
            object tables = summarize
                ? new { ChannelOffers = await check.ChannelOffers.CountAsync(x => x.TenantId == TenantId), Settled = await check.ChannelOffers.CountAsync(x => x.TenantId == TenantId && x.Version != 1) }
                : await JobGolden.TablesAsync(check, TenantId, Run.Known);
            JobGolden.Matches(golden, new { Steps = steps, Tables = tables }, Run.Known);
        }
    }

    // One second later at every reading, counted, so a split that reads the clock a time more or less shows.
    private sealed class CountingClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public int Reads { get; private set; }

        public override DateTimeOffset GetUtcNow()
        {
            Reads++;
            return now += TimeSpan.FromSeconds(1);
        }
    }

    // Each statement a build runs, as its kind and the tables it names in order: the order of the reads and writes is pinned without
    // the SQL text itself (which an EF update may word differently).
    private sealed partial class StatementTrace : DbCommandInterceptor
    {
        public List<string> Statements { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Record(DbCommand command)
        {
            var text = command.CommandText.TrimStart();
            var kind = text.Split([' ', '\n', '\r', '('], 2)[0].ToUpperInvariant();
            var tables = TablePattern().Matches(text).Select(match => match.Groups["table"].Value).ToList();
            Statements.Add($"{kind} {string.Join(" ", tables)}");
        }

        [GeneratedRegex("(?:FROM|JOIN|UPDATE|INTO)\\s+(?<table>(?:\"?[a-z_]+\"?\\.)?\"?[a-z_]+\"?)", RegexOptions.IgnoreCase)]
        private static partial Regex TablePattern();
    }
}
