using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Characterization of the marketplace product import (CatalogImportService.SyncProductsCore and UpsertCatalogProduct),
// recorded before the two methods were split into steps (9 Dec 2026). Each test runs one marketplace through a story of
// import runs (every mode: full, incremental, plain pull over a local edit, new only, existing only, prices and stock
// only, single lookup, mapping, options, archived and pending listings, a scan cut off and resumed, a model whose save
// conflicts and one that keeps failing) on a fixed clock, and after every run writes down:
//   - the job result (or what it threw) and the pages it read;
//   - every row of the tenant in every table that has a TenantId column (ids replaced by stable names made of the row's
//     content, times relative to the clock, hashes and durations masked), as each table's row count and hash;
//   - the SQL the run sent, in order, with SaveChanges calls and transaction events (parameter names masked), as a count
//     and a hash.
// The whole story is compared with its golden file under Fixtures/ProductImportCharacterization. The goldens were written
// by the code before the split: the same file after the split is the proof that the database ends the same and the same
// statements ran in the same order. MARKETPLACEHUB_WRITE_IMPORT_GOLDEN=1 rewrites them (only for an intended change, refused on CI);
// MARKETPLACEHUB_IMPORT_TRACE_DIR=<dir> also writes each story's full rows and statement list there, to diff two versions.
[Collection("postgres-integration")]
public sealed partial class ProductImportCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
    private static readonly FixedClock Clock = new(Now);
    private const string CategoryExternalId = "123";
    private const string BrandExternalId = "456";
    // The payload SalesJobService.EnqueueProductSyncAsync queues for "Varyant seçeneklerini yenile".
    private const string OptionsOnly = "{\"full\":true,\"existingOnly\":true,\"optionsOnly\":true,\"includeArchived\":true,\"includePendingApproval\":true,\"updateExistingProducts\":false}";

    // ---------------------------------------------------------------- Trendyol

    [PostgreSqlFact]
    public async Task Trendyol_story()
    {
        var story = new Story(fixture, "trendyol");
        var seed = await SeedAsync("TRENDYOL", story);
        var full = new List<RemoteCatalogProduct>
        {
            Ty(1, "TYA", "Kırmızı", "Kadın Kırmızı Bluz", ["S", "M"]),
            Ty(2, "TYA", "Mavi", "Kadın Mavi Bluz", ["S", "M"]),
            Ty(3, "TYB", "Siyah", "Kadın Siyah Etek", ["S"]),
            // Its only variant carries the stock code of a panel card no listing links: the card owns it.
            Ty(4, "TYD", "Yeşil", "Kadın Yeşil Bluz", ["S"], stockCodes: ["OWN-1"]),
            Ty(5, "TYE", "Beyaz", "Kadın Beyaz Bluz", ["S", "M"], archived: ["M"]),
            Ty(6, "TYF", "Gri", "Kadın Gri Bluz", ["S"]) with { IsPendingApproval = true, ApprovalStatus = "PENDING_APPROVAL" },
        };
        await story.RunAsync("01 full first import, two per page", seed, "{\"full\":true}", full, pageSize: 2);
        await story.RunAsync("02 full again, nothing changed", seed, "{\"full\":true}", full, pageSize: 2);

        var changed = full.Select(product => Is(product, 3) ? Ty(3, "TYB", "Siyah", "Kadın Siyah Uzun Etek", ["S", "M"], price: 450m) : product).ToList();
        await story.RunAsync("03 incremental, a title and a size changed", seed, "{}", changed);

        await LocalEditAsync(seed, Content(1));
        var withNewSize = changed.Select(product => Is(product, 1) ? Ty(1, "TYA", "Kırmızı", "Kadın Kırmızı Bluz Yeni", ["S", "M", "L"]) : product).ToList();
        await story.RunAsync("04 plain pull keeps the edited card and reports the new size", seed, "{\"updateExistingProducts\":false}", withNewSize);
        await story.RunAsync("05 plain pull with updates over the local edit", seed, "{\"updateExistingProducts\":true}", withNewSize);

        var withNewModel = withNewSize.Append(Ty(7, "TYC", "Mor", "Kadın Mor Bluz", ["S", "M"])).Select(product => Is(product, 2) ? Ty(2, "TYA", "Mavi", "Kadın Mavi Bluz", ["S", "M", "L", "XL"], stockCodes: [null, null, null, "PY-M"]) : product).ToList();
        await story.RunAsync("06 new only: a new model and a new size", seed, "{\"newOnly\":true}", withNewModel);
        await story.RunAsync("07 new only again: everything in the panel", seed, "{\"newOnly\":true}", withNewModel);

        var repriced = withNewModel.Select(product => Is(product, 1) || Is(product, 7) ? Ty(Is(product, 1) ? 1 : 7, product.ProductMainId!, Is(product, 1) ? "Kırmızı" : "Mor", product.Title, Is(product, 1) ? ["S", "M", "L", "XL"] : ["S", "M"], price: 777m, stock: 9) : product).ToList();
        // Two listings of a model code the panel holds: one no panel card owns, one whose sizes two panel cards own.
        var focusedEdges = repriced.Append(Ty(10, "MDZ", "Turuncu", "Kadın Turuncu Bluz", ["S"])).Append(Ty(11, "MDZ", "Lacivert", "Kadın Lacivert Bluz", ["S", "M"], stockCodes: ["PX-M", "PY-M"])).ToList();
        await story.RunAsync("08 prices and stock only", seed, "{\"existingOnly\":true,\"updatePrices\":true,\"updateStock\":true,\"updateExistingProducts\":false}", focusedEdges);
        await story.RunAsync("08b prices only, single lookup of a listing the panel lacks", seed, "{\"productLookup\":\"TYQ\",\"updatePrices\":true,\"updateExistingProducts\":false}", [.. repriced, Ty(12, "TYQ", "Bej", "Kadın Bej Bluz", ["S"])]);
        await story.RunAsync("09 prices only", seed, "{\"existingOnly\":true,\"updatePrices\":true,\"updateExistingProducts\":false}", repriced.Select(product => product with { Variants = [.. product.Variants.Select(variant => variant with { SalePrice = 701m })] }).ToList());
        await story.RunAsync("10 existing only with product updates", seed, "{\"existingOnly\":true,\"updateExistingProducts\":true}", repriced.Append(Ty(8, "TYG", "Pembe", "Kadın Pembe Bluz", ["S"])).Append(Ty(10, "MDZ", "Turuncu", "Kadın Turuncu Bluz", ["S"])).Append(Ty(11, "MDZ", "Lacivert", "Kadın Lacivert Bluz", ["S", "M"], stockCodes: ["PX-M", "PY-M"])).ToList());
        await story.RunAsync("11 single lookup", seed, "{\"productLookup\":\"TYB\",\"updateExistingProducts\":true}", repriced.Select(product => Is(product, 3) ? product with { Title = "Kadın Siyah Midi Etek" } : product).ToList());
        await story.RunAsync("11b lower-case single lookup", seed, "{\"productLookup\":\"tyb\",\"updateExistingProducts\":true}", repriced);
        await story.RunAsync("12 mapping only", seed, "{\"mappingOnly\":true}", repriced);
        await story.RunAsync("13 options only", seed, OptionsOnly, repriced);
        await story.RunAsync("13b options only, a card with more sizes than its listing", seed, OptionsOnly, repriced.Select(product => Is(product, 1) ? Ty(1, "TYA", "Kırmızı", product.Title, ["S"]) : product).ToList());
        await story.RunAsync("14 full with archived and pending", seed, "{\"full\":true,\"includeArchived\":true,\"includePendingApproval\":true,\"includeDrafts\":true}", repriced);

        // A scan the marketplace cuts off on its second page, then the same job resumes from the page it saved.
        var resumed = repriced.Append(Ty(9, "TYH", "Lila", "Kadın Lila Bluz", ["S"])).ToList();
        var job = await story.JobAsync(seed, "{\"full\":true}");
        await story.RunAsync("15 scan cut off on page two", seed, "{\"full\":true}", resumed, pageSize: 3, failAtPage: 2, jobId: job);
        await story.RunAsync("16 the same job resumes", seed, "{\"full\":true}", resumed, pageSize: 3, jobId: job);
        await story.RunAsync("16b the finished job runs again", seed, "{\"full\":true}", resumed, pageSize: 3, jobId: job);

        // A model whose save meets a version conflict once, one that meets a deadlock twice, one that always fails.
        var conflicts = resumed.Select(product =>
            Is(product, 3) ? product with { Title = "Kadın Siyah Etek Çakışma" }
            : Is(product, 7) ? product with { Title = "Kadın Mor Bluz Kilitlenme" }
            : Is(product, 9) ? product with { Title = "Kadın Lila Bluz Bozuk" }
            : product).ToList();
        var saves = new FailingSaves(("Çakışma", 1, FailingSaves.Kind.Version), ("Kilitlenme", 2, FailingSaves.Kind.Deadlock), ("Bozuk", int.MaxValue, FailingSaves.Kind.Version));
        await story.RunAsync("17 conflicts, a deadlock and a failing model", seed, "{\"full\":true,\"updateExistingProducts\":true}", conflicts, saves: saves);
        await story.RunAsync("18 incremental after the failure keeps the watermark", seed, "{}", resumed);
        // Every model fails: the run as a whole fails.
        await story.RunAsync("19 every model fails", seed, "{\"full\":true,\"updateExistingProducts\":true}", [Ty(9, "TYH", "Lila", "Kadın Lila Bluz Bozuk", ["S"])], saves: new FailingSaves(("Bozuk", int.MaxValue, FailingSaves.Kind.Version), ("", int.MaxValue, FailingSaves.Kind.Issue)));
        await story.AssertGoldenAsync();
    }

    // The read guards, a scan's saved position and cursor, a cancelled run, an unusable mapped category, a listing with no
    // id or listed twice.
    [PostgreSqlFact]
    public async Task Trendyol_edges_story()
    {
        var story = new Story(fixture, "trendyol-edges");
        var seed = await SeedAsync("TRENDYOL", story);
        List<RemoteCatalogProduct> listings =
        [
            Ty(1, "TYA", "Kırmızı", "Kadın Kırmızı Bluz", ["S", "M"]),
            Ty(2, "TYB", "Siyah", "Kadın Siyah Etek", ["S"]),
            Ty(3, "TYC", "Mor", "Kadın Mor Bluz", ["S"]),
        ];
        await story.RunAsync("01 first import", seed, "{\"full\":true}", listings);
        await story.RunAsync("02 a listing twice on two pages and one without an id", seed, "{\"full\":true,\"updateExistingProducts\":true}",
            [.. listings, listings[1], Ty(4, "TYD", "Gri", "Kadın Gri Bluz", ["S"]) with { ExternalProductId = "" }], pageSize: 1, saves: new FailingSaves(("", 1, FailingSaves.Kind.Issue)));
        await story.RunAsync("03 a page that says more without a next page", seed, "{\"full\":true}", listings, pageSize: 1, mode: PageMode.MissingNextCursor);
        await story.RunAsync("04 a page that names itself as the next", seed, "{\"full\":true}", listings, pageSize: 1, mode: PageMode.RepeatCursor);
        var capped = await story.JobAsync(seed, "{\"full\":true}");
        await story.SessionAsync(seed, capped, pageNumber: ProductImportPageCapForTest - 1, nextCursor: "0");
        await story.RunAsync("05 the page cap", seed, "{\"full\":true}", listings, pageSize: 1, jobId: capped);
        await story.CursorAsync(seed, opaque: "remote-cursor", watermark: null);
        await story.RunAsync("06 a full scan drops the saved remote cursor", seed, "{\"full\":true}", listings);
        await story.CategoryAsync(seed, active: true, leaf: false);
        await story.RunAsync("07 the mapped category was split", seed, "{\"full\":true,\"updateExistingProducts\":true}", [.. listings, Ty(5, "TYE", "Beyaz", "Kadın Beyaz Bluz", ["S"])]);
        await story.CategoryAsync(seed, active: false, leaf: true);
        await story.RunAsync("08 the mapped category was switched off", seed, "{\"full\":true,\"updateExistingProducts\":true}", [.. listings, Ty(6, "TYF", "Lila", "Kadın Lila Bluz", ["S"])]);
        await story.CategoryAsync(seed, active: true, leaf: true);
        using (var cancel = new CancellationTokenSource())
            await story.RunAsync("09 cancelled while a model saves", seed, "{\"full\":true,\"updateExistingProducts\":true}", listings.Select(product => Is(product, 2) ? product with { Title = "Kadın Siyah Etek İptal" } : product).ToList(), saves: new FailingSaves(("İptal", 1, FailingSaves.Kind.Cancel)) { Cancel = cancel }, cancel: cancel);
        await story.MappingsAsync(seed, "PENDING");
        await story.RunAsync("10 without category mappings the watermark goes", seed, "{}", listings);
        await story.EnvironmentAsync(seed, "SANDBOX");
        await story.RunAsync("11 a connection outside the live and test environments", seed, "{}", listings);
        await story.AssertGoldenAsync();
    }

    // UpsertCatalogProduct called on its own with saveChanges (as OrphanedOperationalIssuesPostgreSqlTests calls it): each
    // path that saves at its end.
    [PostgreSqlFact]
    public async Task Direct_upsert_story()
    {
        var story = new Story(fixture, "direct-upsert");
        var seed = await SeedAsync("TRENDYOL", story);
        var listing = Ty(1, "TYA", "Kırmızı", "Kadın Kırmızı Bluz", ["S", "M"]);
        await story.UpsertAsync("01 a new listing", seed, listing);
        await story.UpsertAsync("02 the same listing again", seed, listing);
        await LocalEditAsync(seed, Content(1));
        await story.UpsertAsync("03 the same listing over a local edit", seed, listing);
        await story.UpsertAsync("04 a listing whose size a panel card owns", seed, Ty(2, "TYD", "Yeşil", "Kadın Yeşil Bluz", ["S"], stockCodes: ["OWN-1"]), updatePrices: true);
        await story.UpsertAsync("05 new sizes only", seed, Ty(1, "TYA", "Kırmızı", "Kadın Kırmızı Bluz", ["S", "M", "L"]), onlyNewVariants: true);
        await story.UpsertAsync("06 an observed listing whose every size is another card's", seed, Flat("O-1", "Gözlenen", [V("O-1-1", "PX-M", null, "M"), V("O-1-2", "PY-M", null, "M")]), observeOnly: true, preferBarcode: true);
        await story.AssertGoldenAsync();
    }

    // L41-3: a listing that comes back with its sizes in another order leaves the card's rows where they were put.
    [PostgreSqlFact]
    public async Task Upsert_KeepsTheRowOrderOfTheCard()
    {
        var story = new Story(fixture, "row-order");
        var seed = await SeedAsync("TRENDYOL", story);
        await story.UpsertAsync("01 a new listing", seed, Ty(1, "TYA", "Kırmızı", "Kadın Kırmızı Bluz", ["S", "M"]));
        await using var db = fixture.CreateContext(Clock);
        Task<List<string>> Rows() => db.ProductVariants.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.ModelCode == "TYA").OrderBy(x => x.SortOrder).Select(x => x.OptionSignature + "#" + x.SortOrder).ToListAsync();
        var before = await Rows();
        await story.UpsertAsync("02 the sizes turned round", seed, Ty(1, "TYA", "Kırmızı", "Kadın Kırmızı Keten Bluz", ["M", "S"]));
        Assert.Equal(2, before.Count);
        Assert.Equal(before, await Rows());
    }

    // ---------------------------------------------------------------- Shopify (observe only, barcode first)

    [PostgreSqlFact]
    public async Task Shopify_story()
    {
        var story = new Story(fixture, "shopify");
        var seed = await SeedAsync("SHOPIFY", story);
        List<RemoteCatalogProduct> listings =
        [
            Flat("S-1", "Gömlek X", [V("S-1-1", "SX-M", "BX1", "M"), V("S-1-2", "SX-L", "BX2", "L")]),
            Flat("S-2", "İki Kart", [V("S-2-1", "SY-M", "BY1", "M"), V("S-2-2", "SZ-M", "BZ1", "M")]),
            Flat("S-3", "Yeni Gömlek", [V("S-3-1", "SN-M", "NEW1", "M")]),
            Flat("S-4", "Taslak", [V("S-4-1", "SD-M", "DRAFT1", "M")]) with { IsDraft = true },
            Flat("S-5", "Arşiv", [V("S-5-1", "SA-M", "BX3", "M", archived: true)]),
        ];
        await story.RunAsync("01 first import", seed, "{}", listings);
        await story.RunAsync("02 again", seed, "{}", listings);
        await story.RunAsync("03 existing only matches across cards", seed, "{\"existingOnly\":true}", listings);
        await story.RunAsync("04 prices and stock only", seed, "{\"existingOnly\":true,\"updatePrices\":true,\"updateStock\":true,\"updateExistingProducts\":false}", Reprice(listings, 333m, 7));
        await story.RunAsync("05 full with inactive", seed, "{\"full\":true,\"includeArchived\":true,\"updatePrices\":true,\"updateStock\":true}", Reprice(listings, 334m, 8));
        await story.RunAsync("06 mapping only", seed, "{\"mappingOnly\":true}", listings);
        // The listing now brings only a barcode of card Y while its link leads to card X.
        await story.RunAsync("07 a linked listing whose codes moved to another card", seed, "{}", [Flat("S-1", "Gömlek X", [V("S-1-1", "SX-M", "BY1", "M")])]);
        await story.AssertGoldenAsync();
    }

    // ---------------------------------------------------------------- Hepsiburada (barcode, stock code, model code)

    [PostgreSqlFact]
    public async Task Hepsiburada_story()
    {
        var story = new Story(fixture, "hepsiburada");
        var seed = await SeedAsync("HEPSIBURADA", story);
        List<RemoteCatalogProduct> listings =
        [
            Flat("H-1", "Barkodla", [V("HBV-1", "HX-M", "BX1", "M"), V("HBV-2", "HX-L", "BX2", "L")]),
            Flat("H-2", "Stok Koduyla", [V("HBV-3", "PY-M", null, "M")]),
            Flat("H-3", "Model Koduyla", [V("HBV-4", "HZ-M", null, "M", modelCode: "MDZ")]),
            Flat("H-4", "Eşleşmeyen", [V("HBV-5", "HU-M", "UNKNOWN1", "M")]),
        ];
        await story.RunAsync("01 first import", seed, "{}", listings);
        await story.RunAsync("02 again", seed, "{}", listings);
        await story.RunAsync("03 prices and stock", seed, "{\"full\":true,\"updatePrices\":true,\"updateStock\":true}", Reprice(listings, 444m, 5));
        await story.RunAsync("04 existing only", seed, "{\"existingOnly\":true,\"updatePrices\":true,\"updateStock\":true,\"updateExistingProducts\":false}", Reprice(listings, 445m, 6));
        await story.RunAsync("05 mapping only", seed, "{\"mappingOnly\":true}", listings);
        await story.RunAsync("06 options only", seed, "{\"optionsOnly\":true}", listings);
        await story.AssertGoldenAsync();
    }

    // ---------------------------------------------------------------- n11 (stock code first)

    [PostgreSqlFact]
    public async Task N11_story()
    {
        var story = new Story(fixture, "n11");
        var seed = await SeedAsync("N11", story);
        List<RemoteCatalogProduct> listings =
        [
            Flat("N-1", "Stok Koduyla", [V("N11-1", "PX-M", null, "M"), V("N11-2", "PX-L", null, "L")]),
            Flat("N-2", "İki Kart", [V("N11-3", "PY-M", null, "M"), V("N11-4", "PZ-M", null, "M")]),
            Flat("N-3", "Yeni Ürün", [V("N11-5", "PN-M", "NEWN1", "M")]),
        ];
        await story.RunAsync("01 first import", seed, "{}", listings);
        await story.RunAsync("02 again", seed, "{}", listings);
        await story.RunAsync("03 new only", seed, "{\"newOnly\":true}", [.. listings, Flat("N-4", "Daha Yeni", [V("N11-6", "PN2-M", "NEWN2", "M")])]);
        await story.RunAsync("04 prices and stock", seed, "{\"updatePrices\":true,\"updateStock\":true}", Reprice(listings, 555m, 4));
        await story.RunAsync("05 mapping only", seed, "{\"mappingOnly\":true}", listings);
        await story.AssertGoldenAsync();
    }

    // ---------------------------------------------------------------- Pazarama and PTT AVM (barcode)

    [PostgreSqlFact]
    public async Task Pazarama_story() => await FlatBarcodeStoryAsync("PAZARAMA", "pazarama");

    [PostgreSqlFact]
    public async Task PttAvm_story() => await FlatBarcodeStoryAsync("PTTAVM", "pttavm");

    private async Task FlatBarcodeStoryAsync(string platform, string name)
    {
        var story = new Story(fixture, name);
        var seed = await SeedAsync(platform, story);
        List<RemoteCatalogProduct> listings =
        [
            Flat("F-1", "Barkodla", [V("F1-1", "FX-M", "BX1", "M"), V("F1-2", "FX-L", "BX2", "L")]),
            Flat("F-2", "Yeni", [V("F2-1", "FN-M", "NEWF1", "M")]),
            Flat("F-3", "Onay Bekleyen", [V("F3-1", "FP-M", "BY1", "M")]) with { IsPendingApproval = true },
        ];
        await story.RunAsync("01 first import", seed, "{}", listings);
        await story.RunAsync("02 again", seed, "{}", listings);
        await story.RunAsync("03 prices and stock", seed, "{\"updatePrices\":true,\"updateStock\":true}", Reprice(listings, 666m, 3));
        await story.RunAsync("04 existing only", seed, "{\"existingOnly\":true,\"updateExistingProducts\":true}", listings);
        await story.RunAsync("05 mapping only", seed, "{\"mappingOnly\":true}", listings);
        await story.RunAsync("06 single lookup", seed, "{\"productLookup\":\"F-2\"}", listings);
        await story.AssertGoldenAsync();
    }

    // ---------------------------------------------------------------- listings

    private static RemoteCatalogProduct Ty(int content, string mainId, string colour, string title, string[] sizes, string?[]? stockCodes = null, string[]? archived = null, decimal price = 300m, int stock = 4)
    {
        string[] order = ["S", "M", "L", "XL"];
        var json = JsonSerializer.Serialize(new
        {
            content = new[]
            {
                new
                {
                    contentId = 7_000_000L + content,
                    productMainId = mainId,
                    title,
                    description = $"{title} açıklama.",
                    brand = new { id = long.Parse(BrandExternalId, CultureInfo.InvariantCulture), name = "Ravencia" },
                    category = new { id = long.Parse(CategoryExternalId, CultureInfo.InvariantCulture), name = "Bluz" },
                    images = new[] { new { url = $"https://cdn.example.test/{mainId}/{content}-1.jpg" } },
                    attributes = new[] { new { attributeName = "Renk", attributeValue = colour } },
                    variants = sizes.Select((size, index) => new
                    {
                        variantId = 8_000_000L + content * 10 + Array.IndexOf(order, size),
                        barcode = $"8690{content:00}{Array.IndexOf(order, size):00}",
                        stockCode = stockCodes?[index] ?? $"{mainId}-{content}-{size}",
                        attributes = new[] { new { attributeName = "Beden", attributeValue = size } },
                        salePrice = price,
                        listPrice = price + 100m,
                        quantity = stock,
                        vatRate = 10,
                        dimensionalWeight = 1.5m,
                        onSale = true,
                        archived = archived?.Contains(size) == true
                    }).ToList()
                }
            },
            page = 0,
            size = 100,
            totalPages = 1,
            totalElements = 1
        });
        return Assert.Single(TrendyolJsonMapper.CatalogProducts(json).Items);
    }

    // Trendyol's contentId of a listing made by Ty, its external product id.
    private static string Content(int content) => (7_000_000 + content).ToString(CultureInfo.InvariantCulture);

    private static bool Is(RemoteCatalogProduct product, int content) => product.ExternalProductId == Content(content);

    private static RemoteCatalogProduct Flat(string id, string title, IReadOnlyList<RemoteCatalogVariant> variants) =>
        new(id, $"GRP-{id}", title, $"{title} açıklama", BrandExternalId, "Ravencia", CategoryExternalId, "Bluz", [$"https://cdn.example.test/{id}.jpg"], variants, "{}");

    private static RemoteCatalogVariant V(string id, string sku, string? barcode, string size, bool archived = false, string? modelCode = null, decimal price = 250m, decimal stock = 2m) =>
        new(id, sku, barcode, modelCode, new Dictionary<string, string> { ["Beden"] = size }, archived, price, price + 50m, 10m, stock, "TRY", "{}", Desi: 1m, SaleState: "ON_SALE");

    private static List<RemoteCatalogProduct> Reprice(IEnumerable<RemoteCatalogProduct> listings, decimal price, decimal stock) =>
        [.. listings.Select(product => product with { Variants = [.. product.Variants.Select(variant => variant with { SalePrice = price, ListPrice = price + 50m, StockQuantity = stock })] })];

    // ---------------------------------------------------------------- seed

    private sealed record Seed(Guid TenantId, Guid ConnectionId, string Platform);

    // Seeded cards and variants get ids in the order they are made (each a millisecond apart), so a choice the import
    // makes by id (the first of two candidate cards) is the same in every run.
    private static int seededIds;
    private static Guid OrderedId() => Guid.CreateVersion7(Now.AddMilliseconds(Interlocked.Increment(ref seededIds)));

    private async Task<Seed> SeedAsync(string platform, Story story)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"importchar-{Guid.NewGuid():N}", DisplayName = "importchar", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{platform}-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var categoryId = Guid.CreateVersion7();
        var brandId = Guid.CreateVersion7();
        await using var db = fixture.CreateContext(Clock);
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", IsLeaf = true, IsActive = true, CreatedAt = Now, UpdatedAt = Now, Version = 1 });
        db.Brands.Add(new Brand { Id = brandId, TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = Now, UpdatedAt = Now, Version = 1 });
        ReferenceSnapshot Snapshot(string type, string scope) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = type, ScopeExternalId = scope, SourceVersion = type, ContentHash = $"hash-{type}", FetchedAt = Now, IsCurrent = true, ItemCount = 1 };
        ReferenceItem Item(Guid snapshotId, string type, string externalId, string name) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshotId, ResourceType = type, ExternalId = externalId, Name = name, NormalizedName = name.ToUpperInvariant(), Path = name, Depth = 0, IsLeaf = true, IsActive = true, PayloadHash = $"payload-{type}-{externalId}" };
        var categories = Snapshot("CATEGORIES", "");
        var brands = Snapshot("BRANDS", "");
        var attributes = Snapshot("CATEGORY_ATTRIBUTES", CategoryExternalId);
        db.ReferenceSnapshots.AddRange(categories, brands, attributes);
        db.ReferenceItems.AddRange(Item(categories.Id, "CATEGORIES", CategoryExternalId, "Bluz"), Item(brands.Id, "BRANDS", BrandExternalId, "Ravencia"));
        db.CategoryMappings.Add(new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = categories.Id, LocalId = categoryId, ExternalId = CategoryExternalId, Status = "VERIFIED", VerifiedAt = Now, Version = 1 });
        db.BrandMappings.Add(new BrandMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = brands.Id, LocalId = brandId, ExternalId = BrandExternalId, Status = "VERIFIED", VerifiedAt = Now, Version = 1 });
        // Panel cards no listing links yet: X (two sizes), Y, Z (model code MDZ) and OWN.
        void Card(string code, string? modelCode, params (string Sku, string Barcode, string Size)[] variants)
        {
            var card = new Product { Id = OrderedId(), TenantId = tenant.Id, Title = $"Kart {code}", Description = "Panel açıklaması", CategoryId = categoryId, BrandId = brandId, VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 1, Status = ProductStatus.Active, CreatedAt = Now, UpdatedAt = Now, Version = 1 };
            db.Products.Add(card);
            foreach (var (variant, order) in variants.Select((variant, order) => (variant, order)))
                db.ProductVariants.Add(new ProductVariant { Id = OrderedId(), TenantId = tenant.Id, ProductId = card.Id, Sku = variant.Sku, SkuNormalized = variant.Sku, Barcode = variant.Barcode, BarcodeNormalized = variant.Barcode, ModelCode = modelCode, OptionSignature = $"Beden: {variant.Size}", DefaultListPrice = 900m, DefaultSalePrice = 600m, Status = ProductStatus.Active, SortOrder = order, CreatedAt = Now, UpdatedAt = Now, Version = 1 });
        }
        Card("X", null, ("PX-M", "BX1", "M"), ("PX-L", "BX2", "L"));
        Card("Y", null, ("PY-M", "BY1", "M"));
        Card("Z", "MDZ", ("PZ-M", "BZ1", "M"));
        Card("OWN", null, ("OWN-1", "OWNB1", "S"));
        await db.SaveChangesAsync();
        story.Name(tenant.Id, "TENANT");
        story.Name(connection.Id, "CONNECTION");
        return new(tenant.Id, connection.Id, platform);
    }

    // The owner edits a card the import made: its title, a version bump and the dirty mark the editor writes.
    private async Task LocalEditAsync(Seed seed, string externalProductId)
    {
        await using var db = fixture.CreateContext(Clock);
        var link = await db.MarketplaceProductLinks.SingleAsync(row => row.TenantId == seed.TenantId && row.ConnectionId == seed.ConnectionId && row.ExternalId == externalProductId);
        var product = await db.Products.SingleAsync(row => row.Id == link.ProductId);
        product.Title = "Sahibin başlığı";
        product.BumpVersion();
        await db.SaveChangesAsync();
        await CatalogLocalEdits.MarkLinksDirtyAsync(db, seed.TenantId, [product.Id], CatalogLocalEdits.ProductField, CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private static string JobType(string platform) => platform switch
    {
        "SHOPIFY" => MarketplaceJobTypes.ShopifyProductSync,
        "HEPSIBURADA" => MarketplaceJobTypes.HepsiburadaProductSync,
        _ => MarketplaceJobTypes.ProductSync
    };

    // ---------------------------------------------------------------- the story and its record

    private sealed class Story(PostgreSqlTenantIsolationFixture fixture, string name)
    {
        private readonly StringBuilder record = new();
        private readonly StringBuilder trace = new();
        private readonly StringBuilder full = new();
        private readonly Dictionary<Guid, string> names = [];
        private int jobs;

        public void Name(Guid id, string label) => names[id] = label;

        public async Task<Guid> JobAsync(Seed seed, string payload)
        {
            var id = Guid.CreateVersion7();
            Name(id, $"JOB{++jobs}");
            await using var db = fixture.CreateContext(Clock);
            db.IntegrationJobs.Add(new IntegrationJob
            {
                Id = id,
                TenantId = seed.TenantId,
                ConnectionId = seed.ConnectionId,
                JobType = JobType(seed.Platform),
                PayloadJson = payload,
                PayloadVersion = 1,
                PayloadHash = "h",
                JobDedupKey = $"importchar:{id:N}",
                EffectIdempotencyKey = $"importchar:{id:N}",
                Status = JobStatus.Leased,
                AvailableAt = Now,
                CorrelationId = $"importchar-{jobs}",
                CreatedAt = Now,
                StartedAt = Now,
                AttemptCount = 1,
                Version = 1
            }.Stamped());
            await db.SaveChangesAsync();
            return id;
        }

        public async Task RunAsync(string step, Seed seed, string payload, IReadOnlyList<RemoteCatalogProduct> listings, int pageSize = 100, int? failAtPage = null, Guid? jobId = null, FailingSaves? saves = null, PageMode mode = PageMode.Normal, CancellationTokenSource? cancel = null)
        {
            var job = jobId ?? await JobAsync(seed, payload);
            var commands = new CommandTrace();
            var port = new PagedPort(listings, pageSize, failAtPage, mode);
            string outcome;
            await using (var db = Context(commands, saves))
            {
                var processor = new MarketplaceJobProcessor(db, null!, new EmptyReferencePort(), port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), Clock);
                try
                {
                    var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, JobType(seed.Platform), payload, $"importchar-{name}-{step[..2]}", cancel?.Token ?? CancellationToken.None, job);
                    outcome = $"{result.Kind} {result.ErrorCode ?? "-"} {Normalize(result.ErrorSummary ?? "-")}";
                }
                catch (Exception exception)
                {
                    outcome = Thrown(exception);
                }
            }
            Assert.Equal(0, port.Writes);
            await RecordAsync(step, $"payload {payload}\nresult {outcome}\nreads {string.Join(",", port.Reads)}", commands, seed);
        }

        private static string Thrown(Exception exception) =>
            UuidPattern().Replace(Regex.Replace($"exception {exception.GetType().Name} {Normalize(exception.Message)}{(exception.InnerException is { } inner ? $" / {inner.GetType().Name} {Normalize(inner.Message)}" : "")}", @"\s+", " "), "<uuid>");

        // UpsertCatalogProduct on its own, through reflection like OrphanedOperationalIssuesPostgreSqlTests, saving itself.
        public async Task UpsertAsync(string step, Seed seed, RemoteCatalogProduct listing, bool onlyNewVariants = false, bool observeOnly = false, bool preferBarcode = false, bool updatePrices = false)
        {
            var commands = new CommandTrace();
            string outcome;
            await using (var db = Context(commands, null))
            {
                var processor = new MarketplaceJobProcessor(db, null!, new EmptyReferencePort(), null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), Clock);
                var upsert = typeof(CatalogImportService).GetMethod("UpsertCatalogProduct", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                try
                {
                    var changed = await (Task<bool>)upsert.Invoke(processor.CatalogImport,
                        [seed.TenantId, seed.ConnectionId, listing, null, null, CancellationToken.None, true, onlyNewVariants, observeOnly, preferBarcode, false, true, false, updatePrices, false, false, false, null, Now, true, null, !observeOnly])!;
                    outcome = $"changed {changed}";
                }
                catch (Exception exception)
                {
                    outcome = Thrown(exception);
                }
            }
            await RecordAsync(step, $"upsert {listing.ExternalProductId} {outcome}", commands, seed);
        }

        private static AppDbContext Context(CommandTrace commands, FailingSaves? saves)
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!).AddInterceptors(commands);
            if (saves is not null) options.AddInterceptors(saves);
            return new AppDbContext(options.Options, Clock);
        }

        private async Task RecordAsync(string step, string header, CommandTrace commands, Seed seed)
        {
            record.Append("## ").Append(step).Append('\n').Append(header).Append('\n');
            record.Append("statements ").Append(commands.Lines.Count).Append(" sha ").Append(Sha(string.Join("\n", commands.Lines))[..16]).Append('\n');
            trace.Append("## ").Append(step).Append('\n');
            foreach (var line in commands.Lines) trace.Append(line).Append('\n');
            // The golden keeps each table's row count and the hash of its rows; the rows themselves go to the trace directory.
            var rows = await DumpAsync(seed.TenantId);
            foreach (var table in rows.GroupBy(line => line[..line.IndexOf(' ', StringComparison.Ordinal)], StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
                record.Append(table.Key).Append(" rows ").Append(table.Count()).Append(" sha ").Append(Sha(string.Join("\n", table))[..16]).Append('\n');
            full.Append("## ").Append(step).Append('\n');
            foreach (var line in rows) full.Append(line).Append('\n');
            record.Append('\n');
        }

        // A scan session of a job as a worker that stopped at the given page left it.
        public async Task SessionAsync(Seed seed, Guid jobId, int pageNumber, string nextCursor)
        {
            await using var db = fixture.CreateContext(Clock);
            db.ProductImportSessions.Add(new ProductImportSession { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobId = jobId, Phase = "SCANNING", NextCursor = nextCursor, PageNumber = pageNumber, ReceivedProducts = pageNumber, CreatedAt = Now, UpdatedAt = Now, Version = 1 });
            await db.SaveChangesAsync();
        }

        public async Task CursorAsync(Seed seed, string? opaque, DateTimeOffset? watermark)
        {
            await using var db = fixture.CreateContext(Clock);
            Assert.Equal(1, await db.SyncCursors.Where(row => row.TenantId == seed.TenantId && row.ConnectionId == seed.ConnectionId && row.ResourceType == "PRODUCTS")
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.OpaqueCursor, opaque).SetProperty(row => row.LastModifiedWatermark, watermark)));
        }

        public async Task CategoryAsync(Seed seed, bool active, bool leaf)
        {
            await using var db = fixture.CreateContext(Clock);
            await db.Categories.Where(row => row.TenantId == seed.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.IsActive, active).SetProperty(row => row.IsLeaf, leaf));
        }

        public async Task EnvironmentAsync(Seed seed, string environment)
        {
            await using var db = fixture.CreateContext(Clock);
            await db.PlatformConnections.Where(row => row.TenantId == seed.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Environment, environment));
        }

        public async Task MappingsAsync(Seed seed, string status)
        {
            await using var db = fixture.CreateContext(Clock);
            await db.CategoryMappings.Where(row => row.TenantId == seed.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Status, status));
        }

        public async Task AssertGoldenAsync()
        {
            await Task.CompletedTask;
            var directory = Path.Combine(TestRepository.TestProject(), "Fixtures", "ProductImportCharacterization");
            var path = Path.Combine(directory, $"{name}.txt");
            var actual = record.ToString();
            if (Environment.GetEnvironmentVariable("MARKETPLACEHUB_IMPORT_TRACE_DIR") is { Length: > 0 } traceDirectory)
            {
                Directory.CreateDirectory(traceDirectory);
                await File.WriteAllTextAsync(Path.Combine(traceDirectory, $"{name}.sql.txt"), trace.ToString(), new UTF8Encoding(false));
                await File.WriteAllTextAsync(Path.Combine(traceDirectory, $"{name}.txt"), actual, new UTF8Encoding(false));
                await File.WriteAllTextAsync(Path.Combine(traceDirectory, $"{name}.rows.txt"), full.ToString(), new UTF8Encoding(false));
            }
            // The switch names this story's own golden; GoldenUpdatePolicy refuses the rewrite on CI, where a rewrite would
            // pass without comparing anything.
            var golden = $"ProductImportCharacterization/{name}.txt";
            var update = GoldenUpdatePolicy.Decide(golden, Environment.GetEnvironmentVariable("MARKETPLACEHUB_WRITE_IMPORT_GOLDEN") == "1" ? golden : null, null, Environment.GetEnvironmentVariable("CI"));
            Assert.True(update.Refusal is null, update.Refusal);
            if (update.Rewrite)
            {
                Directory.CreateDirectory(directory);
                await File.WriteAllTextAsync(path, actual, new UTF8Encoding(false));
                return;
            }
            Assert.True(File.Exists(path), $"No golden file {path}; write it with MARKETPLACEHUB_WRITE_IMPORT_GOLDEN=1 on the code it characterizes.");
            var expected = (await File.ReadAllTextAsync(path)).Replace("\r\n", "\n", StringComparison.Ordinal);
            if (expected == actual) return;
            var expectedLines = expected.Split('\n');
            var actualLines = actual.Split('\n');
            var first = Enumerable.Range(0, Math.Min(expectedLines.Length, actualLines.Length)).FirstOrDefault(index => expectedLines[index] != actualLines[index], Math.Min(expectedLines.Length, actualLines.Length));
            var step = expectedLines.Take(first + 1).LastOrDefault(line => line.StartsWith("## ", StringComparison.Ordinal)) ?? "?";
            Assert.Fail($"{name}: the import no longer ends as recorded ({step}), line {first + 1}:\nexpected: {(first < expectedLines.Length ? expectedLines[first] : "<end>")}\nactual:   {(first < actualLines.Length ? actualLines[first] : "<end>")}");
        }

        // Every row of the tenant in every table with a TenantId column, made comparable between runs.
        private async Task<List<string>> DumpAsync(Guid tenantId)
        {
            await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!);
            await connection.OpenAsync();
            await using (var zone = new NpgsqlCommand("SET TIME ZONE 'UTC'", connection)) await zone.ExecuteNonQueryAsync();
            var tables = new List<string>();
            await using (var command = new NpgsqlCommand("SELECT table_schema, table_name FROM information_schema.columns WHERE column_name = 'TenantId' AND table_schema NOT IN ('pg_catalog', 'information_schema') AND table_name IN (SELECT table_name FROM information_schema.tables WHERE table_type = 'BASE TABLE') ORDER BY 1, 2", connection))
            await using (var reader = await command.ExecuteReaderAsync())
                while (await reader.ReadAsync()) tables.Add($"\"{reader.GetString(0)}\".\"{reader.GetString(1)}\"");
            var rows = new List<(string Table, JsonObject Row)>();
            foreach (var table in tables)
            {
                await using var command = new NpgsqlCommand($"SELECT row_to_json(t)::text FROM {table} t WHERE \"TenantId\" = @tenant", connection);
                command.Parameters.AddWithValue("tenant", tenantId);
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync()) rows.Add((table, JsonNode.Parse(reader.GetString(0))!.AsObject()));
            }
            // A row's name is its table and the hash of its content without ids and times, so it does not depend on the ids
            // a run happened to draw. Rows that agree in everything but ids share a name.
            var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, label) in names) aliases[id.ToString()] = label;
            foreach (var (table, row) in rows)
            {
                if (row["Id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var id) || !UuidPattern().IsMatch(id) || aliases.ContainsKey(id)) continue;
                var content = string.Join("|", row.Where(pair => pair.Key != "Id").OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={UuidPattern().Replace(Value(pair.Key, pair.Value), "<u>")}"));
                aliases[id] = $"{table.Split('.')[1].Trim('"')}#{Sha(content)[..8]}";
            }
            return [.. rows
                .Select(entry => $"{entry.Table} " + string.Join(" ", entry.Row.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => $"{pair.Key}={Alias(Value(pair.Key, pair.Value), aliases)}")))
                .Order(StringComparer.Ordinal)];
        }

        private static string Alias(string text, Dictionary<string, string> aliases) =>
            UuidPattern().Replace(text, match => aliases.TryGetValue(match.Value, out var alias) ? alias : "<uuid>");
    }

    private static readonly JsonSerializerOptions Unescaped = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // A column's value as comparable text; a measured duration is not part of the behaviour, nor is the order of a JSON
    // list stored as text (a set some writers fill in hash order).
    private static string Value(string column, JsonNode? value)
    {
        if (column.Contains("Duration", StringComparison.Ordinal) || column.Contains("Elapsed", StringComparison.Ordinal)) return "<duration>";
        if (value is JsonValue text && text.TryGetValue<string>(out var stored) && stored.StartsWith('[') && TryParseArray(stored) is { } list)
            return Normalize("list:" + string.Join(",", list.Select(item => item?.ToJsonString(Unescaped) ?? "null").Order(StringComparer.Ordinal)));
        return Normalize(value?.ToJsonString(Unescaped) ?? "null");
    }

    private static JsonArray? TryParseArray(string text)
    {
        try { return JsonNode.Parse(text) as JsonArray; }
        catch (JsonException) { return null; }
    }

    // Times relative to the clock, long hex (hashes, random keys) masked; ids are left to the caller.
    private static string Normalize(string text)
    {
        text = TimePattern().Replace(text, match =>
        {
            if (!DateTimeOffset.TryParse(match.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)) return match.Value;
            var offset = value - Now;
            return Math.Abs(offset.TotalDays) > 3_000 ? "<time>" : offset == TimeSpan.Zero ? "NOW" : $"NOW{(offset < TimeSpan.Zero ? "-" : "+")}{Math.Abs(offset.TotalMilliseconds).ToString(CultureInfo.InvariantCulture)}ms";
        });
        return HexPattern().Replace(text, "<hex>");
    }

    private static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex UuidPattern();

    [GeneratedRegex(@"\b[0-9a-fA-F]{32,}\b")]
    private static partial Regex HexPattern();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})?")]
    private static partial Regex TimePattern();

    [GeneratedRegex(@"@[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex ParameterPattern();

    // The statements a run sends, in order, one per line (whitespace folded, parameter names masked), with each
    // SaveChanges and each transaction event.
    private sealed class CommandTrace : DbCommandInterceptor, ISaveChangesInterceptor, IDbTransactionInterceptor
    {
        public List<string> Lines { get; } = [];

        // The statements of one batched command are sorted: EF orders a save's rows by their ids, drawn at random within a
        // millisecond, so only which statements a save sends is the import's behaviour, not their order inside the batch.
        private void Add(DbCommand command)
        {
            // A measured duration is set only when it differs from the stored one: timing, not behaviour.
            var text = Regex.Replace(ParameterPattern().Replace(Regex.Replace(command.CommandText, @"\s+", " ").Trim(), "@p"), @"""[A-Za-z]*Duration[A-Za-z]*"" = @p(, )?", "");
            Lines.Add(string.Join(" ; ", text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal)));
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) { Add(command); return result; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) { Add(command); return ValueTask.FromResult(result); }
        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) { Add(command); return result; }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) { Add(command); return ValueTask.FromResult(result); }
        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result) { Add(command); return result; }
        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default) { Add(command); return ValueTask.FromResult(result); }

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) { Lines.Add("-- SaveChanges"); return ValueTask.FromResult(result); }
        public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) { Lines.Add("-- SaveChanges"); return result; }
        public ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default) { Lines.Add($"-- BEGIN {eventData.IsolationLevel}"); return ValueTask.FromResult(result); }
        public InterceptionResult<DbTransaction> TransactionStarting(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result) { Lines.Add($"-- BEGIN {eventData.IsolationLevel}"); return result; }
        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) { Lines.Add("-- COMMIT"); return Task.CompletedTask; }
        public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Lines.Add("-- COMMIT");
        public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) { Lines.Add("-- ROLLBACK"); return Task.CompletedTask; }
        public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => Lines.Add("-- ROLLBACK");
    }

    // Throws on a save that writes a product whose title holds a marker, the given number of times per rule: a version
    // conflict, a deadlock or (Cancel) a cancellation of the run's token. An Issue rule throws on a save of a
    // PRODUCT_IMPORT_FAILED issue instead.
    private sealed class FailingSaves(params (string Marker, int Times, FailingSaves.Kind How)[] rules) : SaveChangesInterceptor
    {
        public enum Kind { Version, Deadlock, Issue, Cancel }

        private readonly Dictionary<int, int> thrown = [];

        public CancellationTokenSource? Cancel { get; init; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            var titles = tracker.Entries<Product>().Where(entry => entry.State is EntityState.Added or EntityState.Modified).Select(entry => entry.Entity.Title).ToList();
            var failureIssue = tracker.Entries<OperationalIssue>().Any(entry => entry.State is EntityState.Added or EntityState.Modified && entry.Entity.Code == "PRODUCT_IMPORT_FAILED");
            for (var index = 0; index < rules.Length; index++)
            {
                var (marker, times, how) = rules[index];
                if (how == Kind.Issue ? !failureIssue : !titles.Any(title => title.Contains(marker, StringComparison.Ordinal))) continue;
                var count = thrown.GetValueOrDefault(index);
                if (count >= times) continue;
                thrown[index] = count + 1;
                if (how == Kind.Cancel)
                {
                    Cancel!.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }
                throw how switch
                {
                    Kind.Deadlock => new PostgresException($"characterization deadlock on {marker}", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected),
                    Kind.Issue => new InvalidOperationException("characterization issue save failure"),
                    _ => new DbUpdateConcurrencyException($"characterization version conflict on {marker}")
                };
            }
            return ValueTask.FromResult(result);
        }
    }

    private const int ProductImportPageCapForTest = CatalogImportService.ProductImportPageCap;

    // How a page answers besides its listings: as it should, saying there is more without naming the next page, or
    // naming the page just read as the next one.
    private enum PageMode { Normal, MissingNextCursor, RepeatCursor }

    // Pages the listings in order; a page that is asked for the first time at failAtPage answers with an error once.
    private sealed class PagedPort(IReadOnlyList<RemoteCatalogProduct> listings, int pageSize, int? failAtPage, PageMode mode) : IProductPort
    {
        private bool failed;
        public int Writes { get; private set; }
        public List<string> Reads { get; } = [];

        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken)
        {
            var start = page.Cursor is null ? 0 : int.Parse(page.Cursor, CultureInfo.InvariantCulture);
            Reads.Add($"{start}{(filter.ModifiedAfter is null ? "" : "~")}{(filter.ProductMainId is null ? "" : $"?{filter.ProductMainId}")}");
            if (failAtPage is { } failing && !failed && start == (failing - 1) * pageSize)
            {
                failed = true;
                return Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Failure(new AdapterError(AdapterErrorClass.TransientNetwork, "CHAR_PAGE_FAILED", "Sayfa okunamadı.", 503, null, null)));
            }
            // A lookup matches the model code as written (Trendyol's productMainId filter is case-sensitive).
            IReadOnlyList<RemoteCatalogProduct> items = filter.ProductMainId is { } lookup
                ? [.. listings.Where(product => string.Equals(product.ProductMainId, lookup, StringComparison.Ordinal) || string.Equals(product.ExternalProductId, lookup, StringComparison.Ordinal))]
                : listings;
            var slice = items.Skip(start).Take(pageSize).ToList();
            var next = start + slice.Count;
            var more = next < items.Count;
            var nextCursor = !more ? null
                : mode == PageMode.MissingNextCursor ? null
                : mode == PageMode.RepeatCursor && page.Cursor is not null ? page.Cursor
                : next.ToString(CultureInfo.InvariantCulture);
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(slice, nextCursor, more, items.Count)));
        }

        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => Reject<RemoteOperationRef>();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => Reject<RemoteOperationRef>();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => Reject<RemoteOperationRef>();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => Reject<RemoteOperationRef>();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => Reject<RemoteOperationRef>();
        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => Reject<RemoteOperationRef>();

        private Task<AdapterResult<T>> Reject<T>()
        {
            Writes++;
            throw new InvalidOperationException("A product import never writes to the marketplace.");
        }
    }

    // Any reference the import reads that the seed lacks comes back empty, never from a marketplace.
    private sealed class EmptyReferencePort : IReferenceDataPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteReferenceItem>>> ReadAsync(AdapterContext context, ReferenceResource resource, AdapterPageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteReferenceItem>>.Success(new([], null, false, 0)));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
