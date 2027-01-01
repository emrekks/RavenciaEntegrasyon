using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Regression (owner, 12.11.2026: "Trendyol'dan ürün çekimlerinde de doğru eşleşme ile çekileceğinden ürünlerin sorunsuz
// çekileceğini de test et"): the Trendyol product import (PRODUCT_SYNC through TrendyolJsonMapper.CatalogProducts and
// MarketplaceJobProcessor.SyncProducts / UpsertCatalogProduct) of an MZ051BYC-shaped model after the family gallery
// (a6692297b), the model fields written to every colour card (91dadde7d, 1bdfac872) and the per-variant picture lists
// (f680abdd1, 1bdfac872). Trendyol lists one content (contentId) per colour, all under the model's productMainId; the
// import opens one panel card per content, every variant carrying the productMainId as its model code (the family).
[Collection("postgres-integration")]
public sealed partial class TrendyolImportRegressionPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string ModelCode = "MZ051BYC";
    private const string BrandExternalId = "456";
    private const string CategoryExternalId = "123";
    private const string Chart = "beden-tablosu";
    private static readonly string[] Sizes = ["S", "M", "L", "XL", "XXL"];
    private static readonly (string Colour, string Key, int Pictures, decimal Desi)[] Colours =
    [
        ("Bordo", "bordo", 3, 1.5m), ("Haki", "haki", 3, 1.5m), ("Gri", "gri", 9, 1.5m), ("Siyah", "siyah", 3, 1.5m),
        ("Lacivert", "lacivert", 3, 2m), ("Kahverengi", "kahve", 3, 1.5m), ("Mürdüm", "murdum", 3, 1.5m)
    ];

    private static string Url(string name) => $"https://cdn.dsmcdn.com/mz051byc/{name}.jpg";
    private static string[] OwnPictures(string key, int count) => [.. Enumerable.Range(1, count).Select(index => Url($"{key}-{index}"))];
    // What Trendyol shows on a colour's content: its own pictures, the size chart last.
    private static string[] ContentPictures(string key, int count) => [.. OwnPictures(key, count), Url(Chart)];
    private static int ColourIndex(string colour) => Array.FindIndex(Colours, entry => entry.Colour == colour);
    private static string ContentId(string colour) => (1_500_000 + ColourIndex(colour)).ToString(System.Globalization.CultureInfo.InvariantCulture);
    // Barcode and stock code differ on purpose, so a match by one is not a match by the other.
    private static string Barcode(int colour, int size) => $"86905100{colour:00}{size:00}";
    private static string StockCode(int colour, int size) => $"{ModelCode}-{colour * 10 + size:00}";
    private static string VariantId(int colour, int size) => (900_000 + colour * 100 + size).ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static string Title(string colour) => $"Kadın {colour} Triko Bluz";

    private sealed record ContentSpec(string Colour, string[] Sizes, string? Title = null, string[]? Pictures = null, int Stock = 4, string? Description = null, string? StockCodePrefix = null, decimal SalePrice = 630m, decimal ListPrice = 900m, string[]? ArchivedSizes = null, string? MainId = null, string? BrandExternal = null, string? BrandName = null, bool NoVat = false);

    private static ContentSpec Spec(string colour) => new(colour, Sizes);

    private static string Page(IEnumerable<ContentSpec> contents) => JsonSerializer.Serialize(new
    {
        content = contents.Select(Content).ToList(),
        page = 0,
        size = 100,
        totalPages = 1,
        totalElements = contents.Count()
    });

    private static object Content(ContentSpec spec)
    {
        var (colour, key, count, desi) = Colours.Single(entry => entry.Colour == spec.Colour);
        var colourIndex = ColourIndex(colour);
        return new
        {
            contentId = long.Parse(ContentId(colour), System.Globalization.CultureInfo.InvariantCulture),
            productMainId = spec.MainId ?? ModelCode,
            title = spec.Title ?? Title(colour),
            description = spec.Description ?? "Yumuşak dokulu triko bluz.",
            brand = new { id = long.Parse(spec.BrandExternal ?? BrandExternalId, System.Globalization.CultureInfo.InvariantCulture), name = spec.BrandName ?? "Ravencia" },
            category = new { id = long.Parse(CategoryExternalId, System.Globalization.CultureInfo.InvariantCulture), name = "Bluz" },
            images = (spec.Pictures ?? ContentPictures(key, count)).Select(url => new { url }).ToList(),
            attributes = new[] { new { attributeName = "Renk", attributeValue = colour } },
            variants = spec.Sizes.Select(size =>
            {
                var sizeIndex = Array.IndexOf(SizeOrder, size);
                return new
                {
                    variantId = long.Parse(VariantId(colourIndex, sizeIndex), System.Globalization.CultureInfo.InvariantCulture),
                    barcode = Barcode(colourIndex, sizeIndex),
                    stockCode = spec.StockCodePrefix is null ? StockCode(colourIndex, sizeIndex) : $"{spec.StockCodePrefix}-{colourIndex * 10 + sizeIndex:00}",
                    attributes = new[] { new { attributeName = "Beden", attributeValue = size } },
                    salePrice = spec.SalePrice,
                    listPrice = spec.ListPrice,
                    quantity = spec.Stock,
                    vatRate = spec.NoVat ? (int?)null : 10,
                    dimensionalWeight = desi,
                    onSale = true,
                    archived = spec.ArchivedSizes?.Contains(size) == true
                };
            }).ToList()
        };
    }

    // XS is a size Trendyol adds later; its index keeps the earlier sizes' codes stable.
    private static readonly string[] SizeOrder = ["S", "M", "L", "XL", "XXL", "XS"];

    private static IReadOnlyList<RemoteCatalogProduct> Read(IEnumerable<ContentSpec> contents) => TrendyolJsonMapper.CatalogProducts(Page(contents)).Items;

    // 1. First import: one card per colour content, every barcode on its colour+size, nothing twice, the model fields.
    [PostgreSqlFact]
    public async Task FirstImport_PutsEachColourOnItsOwnCard_EachBarcodeOnItsColourAndSize_WithTheModelFields()
    {
        var seed = await SeedAsync();
        var port = new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour))));
        await RunAsync(seed, port, "{\"full\":true}");

        await using var db = fixture.CreateContext();
        var cards = await CardsAsync(db, seed);
        Assert.Equal(Colours.Length, cards.Count);
        foreach (var (colour, key, count, _) in Colours)
        {
            var card = cards[ContentId(colour)];
            var colourIndex = ColourIndex(colour);
            Assert.Equal(Title(colour), card.Product.Title);
            Assert.Equal("Yumuşak dokulu triko bluz.", card.Product.Description);
            Assert.Equal(seed.BrandId, card.Product.BrandId);
            Assert.Equal(seed.CategoryId, card.Product.CategoryId);
            Assert.Equal(10m, card.Product.VatRate);
            // A listing carries no panel warranty: the new card starts at 0 (no warranty), as a new editor form does.
            Assert.Equal(0, card.Product.WarrantyMonths);
            Assert.Equal(Sizes.Length, card.Variants.Count);
            foreach (var (size, sizeIndex) in Sizes.Select((size, index) => (size, index)))
            {
                var variant = Assert.Single(card.Variants, row => row.Barcode == Barcode(colourIndex, sizeIndex));
                Assert.Equal(StockCode(colourIndex, sizeIndex), variant.Sku);
                Assert.Equal(ModelCode, variant.ModelCode);
                Assert.Contains($"Renk: {colour}", variant.OptionSignature, StringComparison.Ordinal);
                Assert.Contains($"Beden: {size}", variant.OptionSignature, StringComparison.Ordinal);
                // KATALOG-14 phase D5b: the desi is the model's, what most sizes brought (the Lacivert sizes' 2 is told).
                Assert.Equal(1.5m, variant.Desi);
                var link = Assert.Single(seed.VariantLinks(db), row => row.VariantId == variant.Id);
                Assert.Equal((VariantId(colourIndex, sizeIndex), Barcode(colourIndex, sizeIndex), StockCode(colourIndex, sizeIndex)), (link.ExternalId, link.ExternalBarcode, link.ExternalSku));
            }

            // Pictures: the card's gallery is the content's pictures with the chart last; the colour's first size holds
            // the same list (Trendyol's content pictures), the other sizes hold none of their own.
            Assert.Equal(ContentPictures(key, count), await MediaUrlsAsync(db, card.Product.Id, null));
            var first = card.Variants.Single(row => row.Barcode == Barcode(colourIndex, 0));
            Assert.Equal(ContentPictures(key, count), await MediaUrlsAsync(db, card.Product.Id, first.Id));
            foreach (var other in card.Variants.Where(row => row.Id != first.Id))
                Assert.Empty(await MediaUrlsAsync(db, card.Product.Id, other.Id));
        }

        // No duplicates: 35 variants, 35 variant links, 7 product links, every barcode once in the tenant.
        var variants = await db.ProductVariants.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
        Assert.Equal(Colours.Length * Sizes.Length, variants.Count);
        Assert.Equal(variants.Count, variants.Select(row => row.BarcodeNormalized).Distinct().Count());
        Assert.Equal(variants.Count, await db.MarketplaceVariantLinks.CountAsync(row => row.TenantId == seed.TenantId));
        Assert.Equal(Colours.Length, await db.MarketplaceProductLinks.CountAsync(row => row.TenantId == seed.TenantId));
        Assert.All(variants, row => Assert.Equal(ModelCode, row.ModelCode));

        // The same read again changes nothing and adds nothing.
        var before = await StateAsync(seed);
        await RunAsync(seed, port, "{\"full\":true}");
        Assert.Equal(before, await StateAsync(seed));
    }

    // Platformdan Ürün Aktar (owner, 13 Nov 2026: "boş olarak normal kaydedilsin"): a listing without a brand and without
    // desi opens a normal card on sale with those fields empty; the server's required-field rule (editor, API, Excel
    // saves) neither refuses it nor turns it into a draft.
    [PostgreSqlFact]
    public async Task FirstImport_OfAListingMissingRequiredFields_SavesANormalCardWithTheFieldsEmpty()
    {
        var seed = await SeedAsync();
        var page = System.Text.Json.Nodes.JsonNode.Parse(Page([Spec("Bordo")]))!;
        var content = page["content"]![0]!.AsObject();
        content.Remove("brand");
        foreach (var variant in content["variants"]!.AsArray()) variant!.AsObject().Remove("dimensionalWeight");
        await RunAsync(seed, new TrendyolCatalogPort(TrendyolJsonMapper.CatalogProducts(page.ToJsonString()).Items), "{\"full\":true}");

        await using var db = fixture.CreateContext();
        var card = Assert.Single(await CardsAsync(db, seed)).Value;
        Assert.Equal((ProductStatus.Active, (Guid?)null), (card.Product.Status, card.Product.BrandId));
        Assert.Equal(Sizes.Length, card.Variants.Count);
        Assert.All(card.Variants, variant => Assert.Equal((ProductStatus.Active, (decimal?)null), (variant.Status, variant.Desi)));
        Assert.NotEmpty(ProductRequiredFields.Missing(new ProductRequiredFields.Card(card.Product.Title, card.Product.BrandId, card.Product.CategoryId, true, true, card.Product.DefaultListPrice, card.Product.DefaultSalePrice,
            [.. card.Variants.Select(variant => new ProductRequiredFields.Row(variant.Sku, variant.Barcode, variant.ModelCode, variant.Desi, variant.DefaultListPrice, variant.DefaultSalePrice))])));
    }

    // 2. Re-import of a family the owner edited: matched by the listing link, nothing doubled or moved, and the owner's
    // per-variant pictures and gallery order kept although Trendyol now sends other pictures and another title.
    [PostgreSqlFact]
    public async Task ReImport_MatchesByLink_MovesNothing_AndKeepsTheOwnersPictureAssignmentsAndGalleryOrder()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        var siyah = await OwnerEditsSiyahAsync(seed);
        var placementBefore = await PlacementAsync(seed);
        var untouchedMediaBefore = await MediaRowsAsync(seed, exceptProductId: siyah.ProductId);

        // Trendyol now sends Siyah with its pictures reversed and a new title, every colour with other stock.
        var changed = Colours.Select(entry => entry.Colour == "Siyah"
            ? Spec("Siyah") with { Title = "Trendyol Siyah Başlık", Pictures = [.. ContentPictures("siyah", 3).Reverse()], Stock = 9 }
            : Spec(entry.Colour) with { Stock = 9 });
        await RunAsync(seed, new TrendyolCatalogPort(Read(changed)), "{\"full\":true}");

        Assert.Equal(placementBefore, await PlacementAsync(seed));
        Assert.Equal(siyah.Media, await MediaRowsAsync(seed, onlyProductId: siyah.ProductId));
        // The cards the owner did not touch keep their pictures row for row (same pictures, same order).
        Assert.Equal(untouchedMediaBefore, await MediaRowsAsync(seed, exceptProductId: siyah.ProductId));
        await using (var db = fixture.CreateContext())
        {
            // The owner's edit holds: the full import preserves an edited card (LOCAL_CHANGES_PENDING), title included.
            Assert.Equal(Title("Siyah"), (await db.Products.AsNoTracking().SingleAsync(row => row.Id == siyah.ProductId)).Title);
            var link = await db.MarketplaceProductLinks.AsNoTracking().SingleAsync(row => row.ProductId == siyah.ProductId);
            Assert.Equal("LOCAL_CHANGES_PENDING", link.SyncStatus);
        }

        // "Tekil ürün çekimi" with "Mevcut Ürün Bilgilerini Güncelle" overwrites the owner's edit (ProductImportMergePolicy.
        // OverwriteLocalChanges, owner decision 7 Nov) and still keeps the owner's pictures. KATALOG-14 phase D5b (owner,
        // 17 Nov 2026): the name is the model's and an import never moves a model, so Trendyol's other name for this one
        // colour is not taken, unwarned. The warranty is never touched: a listing carries none. KATALOG-14 D5 step B2b: the
        // warranty is the model's (24 here, the card's copy a stale 7); the import leaves the model's, and the stale copy of the
        // row it writes is healed to it while the copies are kept (ModelFieldCopyHold).
        Guid modelId;
        await using (var db = fixture.CreateContext())
        {
            modelId = (await db.Products.AsNoTracking().SingleAsync(row => row.Id == siyah.ProductId)).FamilyId!.Value;
            await db.ProductModels.Where(row => row.Id == modelId).ExecuteUpdateAsync(s => s.SetProperty(row => row.WarrantyMonths, 24));
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog.products SET "WarrantyMonths" = 7 WHERE "Id" = {siyah.ProductId}""");
        }
        await RunAsync(seed, new TrendyolCatalogPort(Read(changed)), $"{{\"productLookup\":\"{ModelCode}\",\"updateExistingProducts\":true}}");
        Assert.Equal(placementBefore, await PlacementAsync(seed));
        Assert.Equal(siyah.Media, await MediaRowsAsync(seed, onlyProductId: siyah.ProductId));
        await using (var db = fixture.CreateContext())
        {
            var card = await EffectiveCatalog.Products(db).SingleAsync(row => row.Id == siyah.ProductId);
            Assert.Equal((Title("Siyah"), (int?)24), (card.Title, card.WarrantyMonths));
            Assert.Equal((int?)24, (await db.ProductModels.AsNoTracking().SingleAsync(row => row.Id == modelId)).WarrantyMonths);
            // A name difference is not warned about (owner, 17 Nov 2026: only a VAT difference is).
            Assert.False(await db.OperationalIssues.AsNoTracking().AnyAsync(row => row.TenantId == seed.TenantId && row.Code == ProductModelValues.DifferCode && row.Status == IssueStatus.Open));
        }

        // The lookup cleared the card's marks; a later changed full import still keeps the pictures, because the card
        // gallery holds the editor's ORDERED_ rows (MediaIsUserManagedAsync).
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour) with { Stock = 11 }))), "{\"full\":true}");
        Assert.Equal(placementBefore, await PlacementAsync(seed));
        Assert.Equal(siyah.Media, await MediaRowsAsync(seed, onlyProductId: siyah.ProductId));
    }

    // Tenant plan 5.1: an import that does not fit the workspace's product limit writes nothing; one that fits, one that only updates and one
    // whose products the panel already holds run as ever. Counting only, everything runs.
    [PostgreSqlFact]
    public async Task AnImportOverTheProductLimit_WritesNothing_UnlessItIsOnlyCounted()
    {
        var seed = await SeedAsync();
        await using (var db = fixture.CreateContext())
        {
            var other = Guid.CreateVersion7();
            db.Tenants.Add(new Tenant { Id = other, Code = $"host-{other:N}"[..20], DisplayName = "Kurulum", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            db.TenantQuotas.Add(new TenantQuota { TenantId = seed.TenantId, Overrides = WorkspaceLimitOverrides.None with { Products = 6 }, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            await HostMarker.SetAsync(db, other);
        }
        async Task<int> CardsHeldAsync() { await using var db = fixture.CreateContext(); return await db.Products.CountAsync(row => row.TenantId == seed.TenantId); }
        TenantQuotas Quotas(bool enforces) => new(enforces, TimeProvider.System);
        TrendyolCatalogPort Port(int colours) => new(Read(Colours.Take(colours).Select(entry => Spec(entry.Colour))));

        await RunAsync(seed, Port(7), "{\"full\":true}", quotas: Quotas(true), refusedAs: TenantQuotas.ReachedCode);
        Assert.Equal(0, await CardsHeldAsync());
        await RunAsync(seed, Port(5), "{\"full\":true}", quotas: Quotas(true));
        await RunAsync(seed, Port(7), "{\"newOnly\":true}", quotas: Quotas(true), refusedAs: TenantQuotas.ReachedCode);
        Assert.Equal(5, await CardsHeldAsync());
        await RunAsync(seed, Port(7), "{\"existingOnly\":true}", quotas: Quotas(true));
        await using (var db = fixture.CreateContext())
        {
            // Without their links the cards are found by their codes: nothing new, although five more would not fit.
            await db.MarketplaceVariantLinks.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await db.MarketplaceProductLinks.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
        }
        await RunAsync(seed, Port(5), "{\"full\":true}", quotas: Quotas(true));
        Assert.Equal(5, await CardsHeldAsync());
        await RunAsync(seed, Port(7), "{\"full\":true}", quotas: Quotas(false));
        Assert.Equal(7, await CardsHeldAsync());
        // Hepsiburada opens no card for a listing the panel does not hold, so a workspace without room still reads it.
        seed = await SeedAsync();
        await using (var db = fixture.CreateContext())
        {
            db.TenantQuotas.Add(new TenantQuota { TenantId = seed.TenantId, Overrides = WorkspaceLimitOverrides.None with { Products = 6 }, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            await db.PlatformConnections.Where(row => row.Id == seed.ConnectionId).ExecuteUpdateAsync(set => set.SetProperty(row => row.PlatformCode, PlatformCodes.Hepsiburada));
        }
        await RunAsync(seed, Port(7), "{\"full\":true}", quotas: Quotas(true));
        Assert.Equal(0, await CardsHeldAsync());
    }

    // 2b. A card whose pictures are still the import's own follows Trendyol's new picture order (it is not the owner's).
    [PostgreSqlFact]
    public async Task ReImport_OfAnUneditedCard_TakesTrendyolsNewPictureOrder()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        var reversed = ContentPictures("haki", 3).Reverse().ToArray();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => entry.Colour == "Haki" ? Spec("Haki") with { Pictures = reversed } : Spec(entry.Colour)))), "{\"full\":true}");

        await using var db = fixture.CreateContext();
        var haki = (await CardsAsync(db, seed))[ContentId("Haki")];
        Assert.Equal(reversed, await MediaUrlsAsync(db, haki.Product.Id, null));
        Assert.Equal(reversed, await MediaUrlsAsync(db, haki.Product.Id, haki.Variants.Single(row => row.Barcode == Barcode(ColourIndex("Haki"), 0)).Id));
    }

    // 2c. A family whose listing links are gone (published from the panel, links lost) is found by its stock codes:
    // nothing is opened twice and no variant changes card.
    [PostgreSqlFact]
    public async Task ReImport_WithoutLinks_FindsTheCardsByStockCode_AndOpensNothingTwice()
    {
        var seed = await SeedAsync();
        var port = new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour))));
        await RunAsync(seed, port, "{\"full\":true}");
        var placementBefore = await PlacementAsync(seed);
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await db.MarketplaceProductLinks.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
        }

        await RunAsync(seed, port, "{\"full\":true}");
        Assert.Equal(placementBefore, await PlacementAsync(seed));
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(Colours.Length, await db.Products.CountAsync(row => row.TenantId == seed.TenantId));
            // The import alone leaves the listing unlinked (it only brings stock and prices to the owner's card);
            // "Ürün Eşleme" links it.
            Assert.Equal(0, await db.MarketplaceVariantLinks.CountAsync(row => row.TenantId == seed.TenantId));
        }

        await RunAsync(seed, port, "{\"mappingOnly\":true}");
        Assert.Equal(placementBefore, await PlacementAsync(seed));
        await using (var db = fixture.CreateContext())
        {
            var links = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                               join variant in db.ProductVariants.AsNoTracking() on link.VariantId equals variant.Id
                               where link.TenantId == seed.TenantId
                               select new { link.ExternalId, variant.Barcode }).ToListAsync();
            Assert.Equal(Colours.Length * Sizes.Length, links.Count);
            foreach (var (colour, _, _, _) in Colours)
                foreach (var sizeIndex in Enumerable.Range(0, Sizes.Length))
                    Assert.Equal(Barcode(ColourIndex(colour), sizeIndex), links.Single(link => link.ExternalId == VariantId(ColourIndex(colour), sizeIndex)).Barcode);
        }
    }

    // 2d. Ürün Eşleme opens the offers of the variants it links while the automatic writes are on (MappedVariantOffers), at the panel price and
    // counted as sent: a store whose writes were on before its first mapping had 739 links and no offer, so its stock never went there. With
    // the writes off nothing opens (switching them on does), and a link the store already had stays without one ("Eksik Teklifleri Aç").
    [PostgreSqlTheory]
    [InlineData(PlatformCodes.Trendyol, true)]
    [InlineData(PlatformCodes.Hepsiburada, true)]
    [InlineData(PlatformCodes.Shopify, true)]
    [InlineData(PlatformCodes.Hepsiburada, false)]
    public async Task Mapping_OpensTheOffersOfTheVariantsItLinks_WhileTheAutomaticWritesAreOn(string platform, bool writesOn)
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Haki"), Spec("Bordo")])), "{\"full\":true}");
        List<Guid> haki, bordo;
        await using (var db = fixture.CreateContext())
        {
            async Task<List<Guid>> VariantsOf(string colour) => await db.ProductVariants.Where(row => row.TenantId == seed.TenantId && row.Barcode != null
                && Sizes.Select((_, size) => Barcode(ColourIndex(colour), size)).Contains(row.Barcode)).Select(row => row.Id).ToListAsync();
            (haki, bordo) = (await VariantsOf("Haki"), await VariantsOf("Bordo"));
            // Haki is linked before the run, Bordo is not; neither has an offer.
            await db.ChannelPriceHistory.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await db.ChannelOffers.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await db.MarketplaceVariantLinks.Where(row => row.TenantId == seed.TenantId && bordo.Contains(row.VariantId)).ExecuteDeleteAsync();
            await db.MarketplaceProductLinks.Where(row => row.TenantId == seed.TenantId && row.ExternalId == ContentId("Bordo")).ExecuteDeleteAsync();
            await db.ProductVariants.Where(row => row.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(row => row.DefaultSalePrice, 450m).SetProperty(row => row.DefaultListPrice, 500m));
            await db.PlatformConnections.Where(row => row.Id == seed.ConnectionId).ExecuteUpdateAsync(set => set.SetProperty(row => row.PlatformCode, platform).SetProperty(row => row.SettingsJson, "{\"ExternalWritesEnabled\":true}"));
            foreach (var policy in new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock })
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, ResourceType = policy, Enabled = writesOn, IntervalSeconds = 60, Version = 1 });
            await db.SaveChangesAsync();
        }
        Assert.Equal((Sizes.Length, Sizes.Length), (haki.Count, bordo.Count));

        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Haki"), Spec("Bordo")])), "{\"mappingOnly\":true}");

        await using var after = fixture.CreateContext();
        Assert.Equal(Sizes.Length, await after.MarketplaceVariantLinks.CountAsync(row => row.TenantId == seed.TenantId && bordo.Contains(row.VariantId)));
        var offers = await after.ChannelOffers.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
        Assert.Equal(writesOn ? bordo.ToHashSet() : [], offers.Select(row => row.VariantId).ToHashSet());
        Assert.All(offers, offer => Assert.Equal(("ACTIVE", true, 450m, PriceInventoryComposer.CurrentPriceHash(platform, offer), null),
            (offer.Status, offer.FollowsPanelPrice, offer.SalePrice, offer.LastPriceHash, offer.LastSentCode)));
        Assert.Equal(offers.Count, await after.ChannelPriceHistory.CountAsync(row => row.TenantId == seed.TenantId));
        Assert.Equal(0, await after.IntegrationJobs.CountAsync(row => row.TenantId == seed.TenantId));
        if (!writesOn) return;
        // Counted as sent: a stock and price build finds nothing to send.
        var build = await new PriceInventoryComposer(after).BuildAsync(seed.TenantId, seed.ConnectionId, new() { Automatic = true }, CancellationToken.None);
        Assert.False(build.Succeeded && build.Value!.Lines.Count > 0);
    }

    // 2e. While a new store's first send waits, the mapping notes what the store asks and holds (FirstSendObservations): the panel's stock and
    // price stay as they are, and so does everything of a store that sends already.
    [PostgreSqlTheory]
    [InlineData(PlatformCodes.Trendyol, FirstSendStates.Products)]
    [InlineData(PlatformCodes.Hepsiburada, FirstSendStates.Products)]
    [InlineData(PlatformCodes.N11, FirstSendStates.Products)]
    [InlineData(PlatformCodes.Trendyol, null)]
    public async Task Mapping_OfAStoreWhoseFirstSendWaits_NotesTheStoresPriceAndStock(string platform, string? firstSend)
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Haki"), Spec("Bordo")])), "{\"full\":true}");
        await using (var before = fixture.CreateContext())
        {
            await before.ChannelPriceHistory.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await before.ChannelOffers.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await before.MarketplaceVariantLinks.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await before.MarketplaceProductLinks.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await before.InventoryItems.Where(row => row.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(row => row.OnHand, 1m).SetProperty(row => row.Available, 1m));
            await before.ProductVariants.Where(row => row.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(row => row.DefaultSalePrice, 450m).SetProperty(row => row.DefaultListPrice, 500m));
            await before.PlatformConnections.Where(row => row.Id == seed.ConnectionId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.PlatformCode, platform).SetProperty(row => row.FirstSendState, firstSend).SetProperty(row => row.SettingsJson, "{\"ExternalWritesEnabled\":true}"));
        }

        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Haki") with { Stock = 8, SalePrice = 1000m }, Spec("Bordo") with { Stock = 0, SalePrice = 1000m }])), "{\"mappingOnly\":true}");

        await using var after = fixture.CreateContext();
        Assert.Equal(Sizes.Length * 2, await after.MarketplaceVariantLinks.CountAsync(row => row.TenantId == seed.TenantId));
        var stock = await after.InventoryItems.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
        Assert.All(stock, item => Assert.Equal((1m, 1m), (item.OnHand, item.Available)));
        var offers = await after.ChannelOffers.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
        if (firstSend is null)
        {
            Assert.Empty(offers);
            return;
        }
        Assert.Equal((Sizes.Length, Sizes.Length), (offers.Count(offer => offer.LastSentQuantity == 8m), offers.Count(offer => offer.LastSentQuantity == 0m)));
        Assert.All(offers, offer => Assert.Equal((450m, 1000m, null), (offer.SalePrice, offer.LastSentSalePrice, offer.LastSentCode)));
        // "Yeni Ürünleri Aktar" leaves the linked products as they are, and still notes what the store holds of them now.
        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Haki") with { Stock = 6, SalePrice = 1000m }, Spec("Bordo") with { Stock = 0, SalePrice = 1000m }])), "{\"newOnly\":true}");
        Assert.Equal(Sizes.Length, await after.ChannelOffers.CountAsync(row => row.TenantId == seed.TenantId && row.LastSentQuantity == 6m && row.SalePrice == 450m && row.LastSentCode == null));
        // The owner keeps the first send off for a while: what the store shows then is what it starts from when they open it.
        await after.PlatformConnections.Where(row => row.Id == seed.ConnectionId).ExecuteUpdateAsync(set => set.SetProperty(row => row.FirstSendState, FirstSendStates.Off));
        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Haki") with { Stock = 3, SalePrice = 900m }, Spec("Bordo") with { Stock = 3, SalePrice = 900m }])), "{\"mappingOnly\":true}");
        Assert.Equal(Sizes.Length * 2, await after.ChannelOffers.CountAsync(row => row.TenantId == seed.TenantId && row.LastSentQuantity == 3m && row.LastSentSalePrice == 900m && row.SalePrice == 450m && row.LastSentCode == null));
        Assert.Equal(0, await after.IntegrationJobs.CountAsync(row => row.TenantId == seed.TenantId));
    }

    // 3. Trendyol adds a size to an existing colour and a new colour later.
    [PostgreSqlFact]
    public async Task VariantsAddedOnTrendyolLater_LandOnTheirColoursCard()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Where(entry => entry.Colour != "Mürdüm").Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        var siyah = await OwnerEditsSiyahAsync(seed);

        // XS joins Bordo (untouched card) and Siyah (the owner's card); Mürdüm appears as a new content.
        var later = Colours.Select(entry => entry.Colour is "Bordo" or "Siyah" ? Spec(entry.Colour) with { Sizes = [.. Sizes, "XS"] } : Spec(entry.Colour)).ToList();
        var port = new TrendyolCatalogPort(Read(later));
        await RunAsync(seed, port, "{\"full\":true}");

        await using (var db = fixture.CreateContext())
        {
            var cards = await CardsAsync(db, seed);
            Assert.Equal(Colours.Length, cards.Count);
            var bordo = cards[ContentId("Bordo")];
            var bordoXs = Assert.Single(bordo.Variants, row => row.Barcode == Barcode(ColourIndex("Bordo"), 5));
            Assert.Contains("Renk: Bordo", bordoXs.OptionSignature, StringComparison.Ordinal);
            Assert.Contains("Beden: XS", bordoXs.OptionSignature, StringComparison.Ordinal);
            Assert.Equal(ModelCode, bordoXs.ModelCode);
            // The new size is not its colour's first size on Trendyol: it gets no picture list of its own (the card's
            // gallery stands for it), the Bordo gallery is unchanged.
            Assert.Empty(await MediaUrlsAsync(db, bordo.Product.Id, bordoXs.Id));
            Assert.Equal(ContentPictures("bordo", 3), await MediaUrlsAsync(db, bordo.Product.Id, null));

            var murdum = cards[ContentId("Mürdüm")];
            Assert.Equal(Sizes.Length, murdum.Variants.Count);
            Assert.All(murdum.Variants, row => Assert.Contains("Renk: Mürdüm", row.OptionSignature, StringComparison.Ordinal));
            Assert.All(murdum.Variants, row => Assert.Equal(ModelCode, row.ModelCode));
            Assert.Equal(ContentPictures("murdum", 3), await MediaUrlsAsync(db, murdum.Product.Id, null));
            Assert.Equal(ContentPictures("murdum", 3), await MediaUrlsAsync(db, murdum.Product.Id, murdum.Variants.Single(row => row.Barcode == Barcode(ColourIndex("Mürdüm"), 0)).Id));

            // The owner's Siyah card is preserved by the full import, so its new XS is not added by it.
            Assert.DoesNotContain(cards[ContentId("Siyah")].Variants, row => row.Barcode == Barcode(ColourIndex("Siyah"), 5));
        }

        // "Ekli Olmayan Ürünler" (newOnly) adds the new size to the owner's card, without pictures of its own and without
        // touching the owner's picture rows.
        await RunAsync(seed, port, "{\"newOnly\":true}");
        await using (var db = fixture.CreateContext())
        {
            var cards = await CardsAsync(db, seed);
            var siyahCard = cards[ContentId("Siyah")];
            var siyahXs = Assert.Single(siyahCard.Variants, row => row.Barcode == Barcode(ColourIndex("Siyah"), 5));
            Assert.Contains("Renk: Siyah", siyahXs.OptionSignature, StringComparison.Ordinal);
            Assert.Empty(await MediaUrlsAsync(db, siyahCard.Product.Id, siyahXs.Id));
            Assert.Equal(Colours.Length * Sizes.Length + 2, await db.ProductVariants.CountAsync(row => row.TenantId == seed.TenantId));
        }
        Assert.Equal(siyah.Media, await MediaRowsAsync(seed, onlyProductId: siyah.ProductId));
    }

    // 4. Model fields: Trendyol brings another title and description for one colour only. KATALOG-14 phase D5b (owner,
    // 17 Nov 2026): the name and description are the model's and an import never moves a model, so that colour keeps the
    // model's, unwarned (only a VAT difference is warned about).
    [PostgreSqlFact]
    public async Task ChangedTitleOfOneColour_MovesNoColour_AndAnOwnersFamilyEditHoldsOnEveryCard()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        var bordoChanged = Colours.Select(entry => entry.Colour == "Bordo"
            ? Spec("Bordo") with { Title = "Kadın Bordo Triko Bluz Yeni", Description = "Yeni açıklama." }
            : Spec(entry.Colour)).ToList();
        await RunAsync(seed, new TrendyolCatalogPort(Read(bordoChanged)), "{\"full\":true}");

        await using (var db = fixture.CreateContext())
        {
            var cards = await CardsAsync(db, seed);
            foreach (var (colour, _, _, _) in Colours)
                Assert.Equal((Title(colour), "Yumuşak dokulu triko bluz."), (cards[ContentId(colour)].Product.Title, cards[ContentId(colour)].Product.Description));
            // A name or description difference is not warned about (owner, 17 Nov 2026: only a VAT difference is).
            Assert.False(await db.OperationalIssues.AsNoTracking().AnyAsync(row => row.TenantId == seed.TenantId && row.Code == ProductModelValues.DifferCode && row.Status == IssueStatus.Open));
        }

        // The owner writes the description to the whole family (the editor's model field marks every colour card's
        // link dirty and bumps every card). A later full import with yet another Trendyol text keeps the owner's on all.
        await using (var db = fixture.CreateContext())
        {
            var products = await db.Products.Where(row => row.TenantId == seed.TenantId).ToListAsync();
            foreach (var product in products) { db.GiveModelDescription(product, "Sahibin model açıklaması."); product.Version++; }
            await db.SaveChangesAsync();
            await CatalogLocalEdits.MarkLinksDirtyAsync(db, seed.TenantId, [.. products.Select(row => row.Id)], CatalogLocalEdits.ProductField, CancellationToken.None);
            await db.SaveChangesAsync();
        }
        var bordoAgain = Colours.Select(entry => entry.Colour == "Bordo"
            ? Spec("Bordo") with { Title = "Bordo Üçüncü", Description = "Trendyol üçüncü açıklama." }
            : Spec(entry.Colour) with { Stock = 7 }).ToList();
        await RunAsync(seed, new TrendyolCatalogPort(Read(bordoAgain)), "{\"full\":true}");
        await using (var db = fixture.CreateContext())
        {
            var products = await EffectiveCatalog.Products(db).Where(row => row.TenantId == seed.TenantId).ToListAsync();
            Assert.All(products, row => Assert.Equal("Sahibin model açıklaması.", row.Description));
            Assert.Equal(Title("Bordo"), products.Single(row => row.Title.StartsWith("Kadın Bordo", StringComparison.Ordinal)).Title);
        }
    }

    // 2d. Variant links lost (the card links kept) and Bordo's stock codes renamed on Trendyol (live: MZ052BOD-16 →
    // MZ051BYC-16): every variant is found again by its stock code, else by its barcode inside its card; nothing is
    // opened twice, nothing changes colour, the renamed stock codes are taken and the links come back.
    [PostgreSqlFact]
    public async Task ReImport_WithoutVariantLinks_FindsVariantsByStockCodeThenBarcode_AndTakesARenamedStockCode()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        Dictionary<string, Guid> idsByBarcode;
        await using (var db = fixture.CreateContext())
        {
            idsByBarcode = await db.ProductVariants.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToDictionaryAsync(row => row.Barcode!, row => row.Id);
            await db.MarketplaceVariantLinks.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
        }

        var renamed = Colours.Select(entry => entry.Colour == "Bordo" ? Spec("Bordo") with { StockCodePrefix = "MZ052BOD" } : Spec(entry.Colour));
        await RunAsync(seed, new TrendyolCatalogPort(Read(renamed)), "{\"full\":true}");

        await using (var db = fixture.CreateContext())
        {
            var cards = await CardsAsync(db, seed);
            Assert.Equal(Colours.Length, await db.Products.CountAsync(row => row.TenantId == seed.TenantId));
            var variants = await db.ProductVariants.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
            Assert.Equal(Colours.Length * Sizes.Length, variants.Count);
            Assert.All(variants, row => Assert.Equal(idsByBarcode[row.Barcode!], row.Id));
            foreach (var (colour, _, _, _) in Colours)
                Assert.All(cards[ContentId(colour)].Variants, row => Assert.Contains($"Renk: {colour}", row.OptionSignature, StringComparison.Ordinal));
            var bordo = ColourIndex("Bordo");
            Assert.All(cards[ContentId("Bordo")].Variants, row => Assert.StartsWith("MZ052BOD-", row.Sku, StringComparison.Ordinal));
            var links = await db.MarketplaceVariantLinks.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
            Assert.Equal(variants.Count, links.Count);
            Assert.All(links, link => Assert.Equal(variants.Single(row => row.Id == link.VariantId).Barcode, link.ExternalBarcode));
            Assert.Equal(StockCode(bordo, 0).Replace(ModelCode, "MZ052BOD", StringComparison.Ordinal), links.Single(link => link.ExternalId == VariantId(bordo, 0)).ExternalSku);
        }
    }

    // A size Trendyol adds later to an owner-edited colour card, by pull option (owner, 12 Nov 2026):
    // "Mevcut Ürün Bilgilerini Güncelle: Bu mevcut ürünü Trendyol'dan günceller ve yeni eklenen bedenlerini ekler."
    // "Ekli Olmayan Ürünler: Bu ürünleri güncellemez, yeni ürünleri yakalar." A plain pull keeps the card whole (stock
    // and prices only) and says the new size is there. The owner's picture assignments hold in every mode.
    private static IEnumerable<ContentSpec> SiyahWithXs() => Colours.Select(entry => entry.Colour == "Siyah" ? Spec("Siyah") with { Sizes = [.. Sizes, "XS"] } : Spec(entry.Colour));

    [PostgreSqlFact]
    public async Task FullImport_WithUpdateExisting_UpdatesAnOwnerEditedCard_AndOpensItsNewTrendyolSize()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        var siyah = await OwnerEditsSiyahAsync(seed);
        await RunAsync(seed, new TrendyolCatalogPort(Read(SiyahWithXs())), "{\"full\":true,\"updateExistingProducts\":true}");

        await using var db = fixture.CreateContext();
        var card = (await CardsAsync(db, seed))[ContentId("Siyah")];
        var xs = Assert.Single(card.Variants, row => row.Barcode == Barcode(ColourIndex("Siyah"), 5));
        Assert.Contains("Renk: Siyah", xs.OptionSignature, StringComparison.Ordinal);
        Assert.Contains("Beden: XS", xs.OptionSignature, StringComparison.Ordinal);
        Assert.Equal(StockCode(ColourIndex("Siyah"), 5), xs.Sku);
        Assert.Single(seed.VariantLinks(db), row => row.VariantId == xs.Id);
        Assert.Equal(4m, (await db.InventoryItems.AsNoTracking().SingleAsync(row => row.VariantId == xs.Id)).OnHand);
        // The card takes Trendyol's information over the owner's edit; the owner's pictures stay as they were.
        Assert.Equal(Title("Siyah"), card.Product.Title);
        Assert.Equal(siyah.Media, await MediaRowsAsync(seed, onlyProductId: siyah.ProductId));
        Assert.False(await db.OperationalIssues.AnyAsync(row => row.TenantId == seed.TenantId && row.Code == "PRODUCT_NEW_SIZES_NOT_IMPORTED" && row.Status == IssueStatus.Open));
    }

    // "Mevcut Ürün Bilgilerini Güncelle" writes what the marketplace holds also when the listing itself did not change since
    // the last pull: over a panel edit (edited), and over a card a plain pull had left as it was while it noted the listing's
    // new payload (the card's own version never moved, so nothing but the ticked option says it is behind). Only the option the
    // owner ticked (rewriteUnchanged) does: the publish card's Durumu Yenile and a failed model's own retry read one product with
    // updateExistingProducts true as well, and leave a panel edit not sent yet as it is while the listing did not change.
    [PostgreSqlTheory]
    [InlineData(true, "{\"full\":true,\"updateExistingProducts\":true,\"rewriteUnchanged\":true}", true)]
    [InlineData(false, "{\"full\":true,\"updateExistingProducts\":true,\"rewriteUnchanged\":true}", true)]
    [InlineData(true, "{\"productLookup\":\"MZ051BYC\",\"updateExistingProducts\":true,\"rewriteUnchanged\":true}", true)]
    [InlineData(true, "{\"productLookup\":\"MZ051BYC\",\"updateExistingProducts\":true}", false)]
    public async Task UpdateExisting_WritesAnUnchangedListingTooWhenTheOwnerTickedIt(bool edited, string payload, bool written)
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Siyah")])), "{\"full\":true}");
        var barcode = Barcode(ColourIndex("Siyah"), 1);
        var latest = edited ? Spec("Siyah") : Spec("Siyah") with { StockCodePrefix = "YENI" };
        if (edited)
            await using (var db = fixture.CreateContext())
            {
                var variant = await db.ProductVariants.SingleAsync(row => row.TenantId == seed.TenantId && row.Barcode == barcode);
                (variant.Sku, variant.SkuNormalized) = ("PANEL-M", "PANEL-M");
                (await db.Products.SingleAsync(row => row.Id == variant.ProductId)).Version++;
                await db.SaveChangesAsync();
                await CatalogLocalEdits.MarkLinksDirtyAsync(db, seed.TenantId, [variant.ProductId], CatalogLocalEdits.ProductField, CancellationToken.None);
                await db.SaveChangesAsync();
            }
        else
            await RunAsync(seed, new TrendyolCatalogPort(Read([latest])), "{\"full\":true,\"updateExistingProducts\":false}");
        async Task<string> SkuAsync()
        {
            await using var db = fixture.CreateContext();
            return (await db.ProductVariants.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId && row.Barcode == barcode)).Sku;
        }
        Assert.Equal(edited ? "PANEL-M" : StockCode(ColourIndex("Siyah"), 1), await SkuAsync());

        await RunAsync(seed, new TrendyolCatalogPort(Read([latest])), payload);

        Assert.Equal(!written ? "PANEL-M" : edited ? StockCode(ColourIndex("Siyah"), 1) : $"YENI-{ColourIndex("Siyah") * 10 + 1:00}", await SkuAsync());
    }

    // Only a request that names the option as ticked carries it as the owner's: Durumu Yenile names none and still updates.
    [PostgreSqlTheory]
    [InlineData(null, false, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    public async Task AQueuedPull_NamesTheOptionTheOwnerTicked(bool? ticked, bool mappingOnly, bool updates, bool rewrites)
    {
        var seed = await SeedAsync();
        await using var db = fixture.CreateContext();
        var service = new MarketplaceSalesService(db, null!, new ConfigurationBuilder().Build(), null!, null!, null!, null!, fixture.TimeProvider);
        var queued = await service.EnqueueProductSyncAsync(seed.TenantId, seed.ConnectionId, false, false, false, mappingOnly, false, true, false, false, ticked, false, false, mappingOnly ? null : ModelCode, "pull", CancellationToken.None);
        Assert.True(queued.Succeeded, queued.Error?.Message);

        using var payload = JsonDocument.Parse((await db.IntegrationJobs.AsNoTracking().SingleAsync(row => row.Id == queued.Value)).PayloadJson);
        Assert.Equal((updates, rewrites), (payload.RootElement.GetProperty("updateExistingProducts").GetBoolean(), payload.RootElement.GetProperty("rewriteUnchanged").GetBoolean()));
    }

    [PostgreSqlFact]
    public async Task NewOnlyImport_OpensTheNewTrendyolSize_WithoutTouchingTheOwnerEditedCard()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        var siyah = await OwnerEditsSiyahAsync(seed);
        await RunAsync(seed, new TrendyolCatalogPort(Read(SiyahWithXs())), "{\"newOnly\":true}");

        await using var db = fixture.CreateContext();
        var card = (await CardsAsync(db, seed))[ContentId("Siyah")];
        var xs = Assert.Single(card.Variants, row => row.Barcode == Barcode(ColourIndex("Siyah"), 5));
        Assert.Contains("Renk: Siyah", xs.OptionSignature, StringComparison.Ordinal);
        Assert.Single(seed.VariantLinks(db), row => row.VariantId == xs.Id);
        Assert.Equal(Title("Siyah"), card.Product.Title);
        Assert.Equal(siyah.Media, await MediaRowsAsync(seed, onlyProductId: siyah.ProductId));
        Assert.Equal(Colours.Length * Sizes.Length + 1, await db.ProductVariants.CountAsync(row => row.TenantId == seed.TenantId));
    }

    [PostgreSqlFact]
    public async Task PlainFullImport_KeepsTheOwnerEditedCardWhole_AndReportsTheNewTrendyolSize()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        var siyah = await OwnerEditsSiyahAsync(seed);
        var port = new TrendyolCatalogPort(Read(SiyahWithXs()));
        await RunAsync(seed, port, "{\"full\":true,\"updateExistingProducts\":false}");

        await using (var db = fixture.CreateContext())
        {
            var card = (await CardsAsync(db, seed))[ContentId("Siyah")];
            Assert.DoesNotContain(card.Variants, row => row.Barcode == Barcode(ColourIndex("Siyah"), 5));
            Assert.Equal(Title("Siyah"), card.Product.Title);
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId && row.Code == "PRODUCT_NEW_SIZES_NOT_IMPORTED");
            Assert.Equal(IssueStatus.Open, issue.Status);
            Assert.Contains("1 yeni beden var; eklemek için Yeni Ürünleri Çek ya da Mevcut Ürün Bilgilerini Güncelle ile çekin.", issue.Summary, StringComparison.Ordinal);
        }
        Assert.Equal(siyah.Media, await MediaRowsAsync(seed, onlyProductId: siyah.ProductId));

        // "Ekli Olmayan Ürünler" then adds it and the notice closes.
        await RunAsync(seed, port, "{\"newOnly\":true}");
        await using (var db = fixture.CreateContext())
        {
            Assert.Single((await CardsAsync(db, seed))[ContentId("Siyah")].Variants, row => row.Barcode == Barcode(ColourIndex("Siyah"), 5));
            Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId && row.Code == "PRODUCT_NEW_SIZES_NOT_IMPORTED")).Status);
        }
    }

    // The new size starts with the pictures every size of its colour holds as its own list (the editor's add rule), in
    // the card gallery's order; no other row changes.
    [PostgreSqlFact]
    public async Task NewTrendyolSize_StartsWithThePicturesEverySizeOfItsColourHolds()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        Guid productId;
        await using (var db = fixture.CreateContext())
        {
            var card = (await CardsAsync(db, seed))[ContentId("Siyah")];
            productId = card.Product.Id;
            var gallery = await db.ProductMedia.AsNoTracking().Where(row => row.ProductId == productId && row.VariantId == null && row.Status == "ACTIVE").OrderBy(row => row.SortOrder).ToListAsync();
            // Every size after the first gets pictures 2 and 1 of the gallery (in that order); the first keeps the full list.
            foreach (var variant in card.Variants.Where(row => row.Barcode != Barcode(ColourIndex("Siyah"), 0)))
            {
                db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = productId, VariantId = variant.Id, FileAssetId = gallery[1].FileAssetId, MediaRole = "PRIMARY", SortOrder = 0, Status = "ACTIVE" });
                db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = productId, VariantId = variant.Id, FileAssetId = gallery[0].FileAssetId, MediaRole = "GALLERY", SortOrder = 1, Status = "ACTIVE" });
            }
            await db.SaveChangesAsync();
            await CatalogLocalEdits.MarkMediaEditedAsync(db, seed.TenantId, [productId], DateTimeOffset.UtcNow, CancellationToken.None);
            await db.SaveChangesAsync();
        }
        var before = await MediaRowsAsync(seed, onlyProductId: productId);
        await RunAsync(seed, new TrendyolCatalogPort(Read(SiyahWithXs())), "{\"newOnly\":true}");

        Guid xsId;
        await using (var db = fixture.CreateContext())
        {
            var card = (await CardsAsync(db, seed))[ContentId("Siyah")];
            xsId = card.Variants.Single(row => row.Barcode == Barcode(ColourIndex("Siyah"), 5)).Id;
            Assert.Equal([Url("siyah-1"), Url("siyah-2")], await MediaUrlsAsync(db, productId, xsId));
        }
        var others = (await MediaRowsAsync(seed, onlyProductId: productId)).Split('\n').Where(row => !row.Contains($"|{xsId}|", StringComparison.Ordinal));
        Assert.Equal(before, string.Join("\n", others));
    }

    // The owner assigns pictures to one size only (the editor writes a size's own list with PRIMARY/GALLERY roles and
    // marks the card's links "media"); the card gallery keeps the import's roles. A lookup with "Mevcut Ürün Bilgilerini
    // Güncelle" clears that mark when it finishes, and a later full import that sees any change on Trendyol (stock) must
    // still leave the size's own list alone.
    // Was a finding (the lookup reset the link's marks and the next changed import archived size M's two rows); the
    // protection no longer rests on the marks: a size's own list that is not the import's copy of the card gallery is
    // the owner's (VariantPicturesAreOwnersAsync).
    [PostgreSqlFact]
    public async Task OwnersSizeOnlyAssignment_SurvivesAnOverwritingLookup_AndALaterImport()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        Guid productId;
        await using (var db = fixture.CreateContext())
        {
            var card = (await CardsAsync(db, seed))[ContentId("Haki")];
            productId = card.Product.Id;
            var gallery = await db.ProductMedia.AsNoTracking().Where(row => row.ProductId == productId && row.VariantId == null && row.Status == "ACTIVE").OrderBy(row => row.SortOrder).ToListAsync();
            var sizeM = card.Variants.Single(row => row.Barcode == Barcode(ColourIndex("Haki"), 1));
            db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = productId, VariantId = sizeM.Id, FileAssetId = gallery[1].FileAssetId, MediaRole = "PRIMARY", SortOrder = 0, Status = "ACTIVE" });
            db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = productId, VariantId = sizeM.Id, FileAssetId = gallery[0].FileAssetId, MediaRole = "GALLERY", SortOrder = 1, Status = "ACTIVE" });
            await db.SaveChangesAsync();
            await CatalogLocalEdits.MarkMediaEditedAsync(db, seed.TenantId, [productId], DateTimeOffset.UtcNow, CancellationToken.None);
            await db.SaveChangesAsync();
        }
        var assigned = await MediaRowsAsync(seed, onlyProductId: productId);

        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour) with { Stock = 5 }))), $"{{\"productLookup\":\"{ModelCode}\",\"updateExistingProducts\":true}}");
        Assert.Equal(assigned, await MediaRowsAsync(seed, onlyProductId: productId));
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour) with { Stock = 6 }))), "{\"full\":true}");
        Assert.Equal(assigned, await MediaRowsAsync(seed, onlyProductId: productId));
    }

    // 5. Order lines still find their variant by barcode after the import.
    [PostgreSqlFact]
    public async Task OrderLines_ResolveByBarcode_ToTheRightColourCard()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");

        await using var db = fixture.CreateContext();
        var lines = Colours.SelectMany(entry => Enumerable.Range(0, Sizes.Length).Select(sizeIndex => new OrderLine
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.TenantId,
            OrderId = Guid.CreateVersion7(),
            ExternalLineId = $"line-{entry.Key}-{sizeIndex}",
            // A Trendyol line whose merchant sku the panel does not know: only the barcode can find it.
            Sku = $"UNKNOWN-{entry.Key}-{sizeIndex}",
            Barcode = Barcode(ColourIndex(entry.Colour), sizeIndex),
            TitleSnapshot = Title(entry.Colour),
            RawStatus = "Created"
        })).ToList();
        var catalog = await OrderLineCatalog.LoadAsync(db, seed.TenantId, lines, _ => seed.ConnectionId, CancellationToken.None);
        var cards = await CardsAsync(db, seed);
        foreach (var line in lines)
        {
            var variant = catalog.Variant(line);
            Assert.NotNull(variant);
            Assert.Equal(line.Barcode, variant.Barcode);
            var colour = Colours.Single(entry => line.ExternalLineId.StartsWith($"line-{entry.Key}-", StringComparison.Ordinal)).Colour;
            Assert.Equal(cards[ContentId(colour)].Product.Id, variant.ProductId);
        }
    }

    // --- Pull options by mode (owner, 12 Nov 2026) ---
    // "Mevcut Ürün Bilgilerini Güncelle" off, prices and/or stock ticked: only those are written ("fiyatsa sadece fiyat,
    // stoksa stok, ikisi ise ikisi"). "Ürün Eşleme" only links. "Yeni Ürünleri Aktar" only adds what the panel lacks.

    private static IEnumerable<ContentSpec> Repriced(int stock, decimal sale, decimal list) =>
        Colours.Select(entry => Spec(entry.Colour) with { Stock = stock, SalePrice = sale, ListPrice = list });

    private const string FocusedBoth = "{\"existingOnly\":true,\"updateExistingProducts\":false,\"updatePrices\":true,\"updateStock\":true}";
    private const string FocusedPrices = "{\"existingOnly\":true,\"updateExistingProducts\":false,\"updatePrices\":true,\"updateStock\":false}";
    private const string FocusedStock = "{\"existingOnly\":true,\"updateExistingProducts\":false,\"updatePrices\":false,\"updateStock\":true}";

    // An offer whose rate alone differs from the model's takes the model's: no new price version, no history row, and the sent
    // mark keeps what it says, a price still due included, so nothing is queued or lost.
    [PostgreSqlFact]
    public async Task AnOfferWhoseVatAloneChanges_KeepsItsPriceVersionAndItsMark()
    {
        var seed = await SeedAsync();
        var catalog = Colours.Select(entry => Spec(entry.Colour)).ToList();
        await RunAsync(seed, new TrendyolCatalogPort(Read(catalog)), "{\"full\":true}");
        await using var db = fixture.CreateContext();
        var offers = db.ChannelOffers.AsNoTracking().Where(row => row.TenantId == seed.TenantId).OrderBy(row => row.Id);
        var due = await offers.Select(row => row.Id).FirstAsync();
        await db.ChannelOffers.Where(row => row.TenantId == seed.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.VatRate, 0m));
        await db.ChannelOffers.Where(row => row.Id == due).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.LastPriceHash, "due"));
        var before = await offers.Select(row => new { row.Id, row.PriceVersion, row.SalePrice, row.LastPriceHash }).ToListAsync();
        var history = await db.ChannelPriceHistory.CountAsync(row => row.TenantId == seed.TenantId);

        await RunAsync(seed, new TrendyolCatalogPort(Read(catalog)), FocusedPrices);

        Assert.All(await offers.Select(row => row.VatRate).ToListAsync(), rate => Assert.Equal(10m, rate));
        Assert.Equal(before, await offers.Select(row => new { row.Id, row.PriceVersion, row.SalePrice, row.LastPriceHash }).ToListAsync());
        Assert.Equal(history, await db.ChannelPriceHistory.CountAsync(row => row.TenantId == seed.TenantId));
    }

    // The same Trendyol answer through the full path and the focused path writes the same prices, stock, stock moves and
    // price history, an owner-edited card and a card found by its stock code (variant links lost) included.
    [PostgreSqlFact]
    public async Task FocusedPriceStock_WritesExactlyWhatTheFullPathWrites()
    {
        var full = await SeedAsync();
        var focused = await SeedAsync();
        foreach (var seed in new[] { full, focused })
        {
            await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
            await OwnerEditsSiyahAsync(seed);
            await using var db = fixture.CreateContext();
            // Bordo's variant links are gone (MZ052BOD-16 → MZ051BYC-16 on live): its variants are found by stock code.
            var bordo = (await CardsAsync(db, seed))[ContentId("Bordo")].Variants.Select(row => row.Id).ToList();
            await db.MarketplaceVariantLinks.Where(row => row.TenantId == seed.TenantId && bordo.Contains(row.VariantId)).ExecuteDeleteAsync();
        }
        Assert.Equal(await PriceStockAsync(full), await PriceStockAsync(focused));

        var changed = Repriced(9, 555m, 820m).ToList();
        await RunAsync(full, new TrendyolCatalogPort(Read(changed)), "{\"existingOnly\":true,\"updateExistingProducts\":true,\"updatePrices\":true,\"updateStock\":true}");
        await AgeReferenceSnapshotsAsync(focused);
        var references = new RefusingReferencePort();
        await RunAsync(focused, new TrendyolCatalogPort(Read(changed)), FocusedBoth, references);

        var written = await PriceStockAsync(focused);
        Assert.Equal(await PriceStockAsync(full), written);
        Assert.Equal(0, references.Calls);
        // Every variant took the new prices and stock (through the ledger, MARKETPLACE_STOCK_IMPORT).
        Assert.Equal(Colours.Length * Sizes.Length, written.Split('\n').Count(line => line.StartsWith("offer ", StringComparison.Ordinal) && line.Contains(" 820 555 ", StringComparison.Ordinal)));
        Assert.Equal(Colours.Length * Sizes.Length, written.Split('\n').Count(line => line.StartsWith("stock ", StringComparison.Ordinal) && line.Contains(" 9 0 9 9 ", StringComparison.Ordinal) && line.Contains(MarketplaceStockImportPolicy.MovementType + ":5:", StringComparison.Ordinal)));
    }

    // Prices alone leave stock and everything else; stock alone leaves prices and everything else. Neither reads a
    // Trendyol reference, builds a category context, or touches content, attributes, pictures, links or local-change marks.
    [PostgreSqlFact]
    public async Task FocusedPriceOnly_AndStockOnly_WriteOnlyTheirOwnField()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        await OwnerEditsSiyahAsync(seed);
        await AgeReferenceSnapshotsAsync(seed);
        var before = await RowsAsync(seed);
        var linksBefore = await VariantLinkRowsAsync(seed);
        var references = new RefusingReferencePort();

        // Prices only: Trendyol also sends other stock, another title and other pictures; none of it is taken.
        var changed = Colours.Select(entry => Spec(entry.Colour) with { Stock = 9, SalePrice = 555m, ListPrice = 820m, Title = "Trendyol Yeni Başlık", Pictures = [.. ContentPictures(entry.Key, entry.Pictures).Reverse()] }).ToList();
        var prices = await RunAsync(seed, new TrendyolCatalogPort(Read(changed)), FocusedPrices, references);
        var afterPrices = await RowsAsync(seed);
        // "Fiyat ve Stokları Güncelle" (owner decision of 18 Nov 2026) writes Trendyol's price as the panel price too.
        AssertTablesEqual(before, afterPrices, nameof(ChannelOffer), nameof(ChannelPriceHistory), nameof(ProductVariant));
        Assert.All(afterPrices[nameof(ProductVariant)].Values, json => Assert.Contains("\"DefaultSalePrice\":555", json, StringComparison.Ordinal));
        Assert.Equal(linksBefore, await VariantLinkRowsAsync(seed));
        Assert.All(afterPrices[nameof(ChannelOffer)].Values, json => Assert.Contains("\"SalePrice\":555", json, StringComparison.Ordinal));
        Assert.Equal(before[nameof(ChannelPriceHistory)].Count + Colours.Length * Sizes.Length, afterPrices[nameof(ChannelPriceHistory)].Count);
        Assert.Equal(0, prices.AttributeReads);

        // Stock only: the prices Trendyol now sends differ again and stay as they were.
        var restocked = changed.Select(spec => spec with { Stock = 2, SalePrice = 444m }).ToList();
        var stock = await RunAsync(seed, new TrendyolCatalogPort(Read(restocked)), FocusedStock, references);
        var afterStock = await RowsAsync(seed);
        AssertTablesEqual(afterPrices, afterStock, nameof(InventoryItem), nameof(StockLedgerEntry));
        Assert.Equal(linksBefore, await VariantLinkRowsAsync(seed));
        Assert.All(afterStock[nameof(InventoryItem)].Values, json => Assert.Contains("\"OnHand\":2", json, StringComparison.Ordinal));
        Assert.Equal(afterPrices[nameof(StockLedgerEntry)].Count + Colours.Length * Sizes.Length, afterStock[nameof(StockLedgerEntry)].Count);
        Assert.Equal(0, stock.AttributeReads);
        Assert.Equal(0, references.Calls);

        // The owner's card keeps its marks; Trendyol's title reached no card.
        await using var db = fixture.CreateContext();
        Assert.All(await db.Products.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync(), row => Assert.NotEqual("Trendyol Yeni Başlık", row.Title));
    }

    // A size Trendyol lists that the panel lacks is reported, never added, by the focused path; the full path adds it.
    [PostgreSqlFact]
    public async Task FocusedPriceStock_ReportsANewSize_WithoutAddingIt()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        await RunAsync(seed, new TrendyolCatalogPort(Read(SiyahWithXs())), FocusedStock);

        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(Colours.Length * Sizes.Length, await db.ProductVariants.CountAsync(row => row.TenantId == seed.TenantId));
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId && row.Code == "PRODUCT_NEW_SIZES_NOT_IMPORTED");
            Assert.Equal(IssueStatus.Open, issue.Status);
            Assert.Contains("1 yeni beden var", issue.Summary, StringComparison.Ordinal);
        }

        await RunAsync(seed, new TrendyolCatalogPort(Read(SiyahWithXs())), "{\"existingOnly\":true,\"updateExistingProducts\":true,\"updatePrices\":false,\"updateStock\":true}");
        await using (var db = fixture.CreateContext())
        {
            Assert.Single((await CardsAsync(db, seed))[ContentId("Siyah")].Variants, row => row.Barcode == Barcode(ColourIndex("Siyah"), 5));
            Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId && row.Code == "PRODUCT_NEW_SIZES_NOT_IMPORTED")).Status);
        }
    }

    // "Fiyat ve Stokları Güncelle" reads the whole catalog (19 Nov 2026): a listing whose stock changed at Trendyol without
    // entering the changed-since window (MZ040RCY: Trendyol 50, panel 44 after job 01a1f0bc read 13 of 1,013 contents) is
    // still updated. Before, the run took the PRODUCTS watermark and read only the window's contents.
    [PostgreSqlFact]
    public async Task FocusedPriceStock_ReadsTheWholeCatalog_NotTheChangedSinceWindow()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        await using (var db = fixture.CreateContext())
            Assert.NotNull((await db.SyncCursors.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId && row.ConnectionId == seed.ConnectionId && row.ResourceType == "PRODUCTS")).LastModifiedWatermark);

        // Trendyol now has 50 of every size; only Siyah's content falls in the changed-since window.
        var port = new TrendyolCatalogPort(Read(Repriced(50, 555m, 820m)), new HashSet<string>(StringComparer.Ordinal) { ContentId("Siyah") });
        await RunAsync(seed, port, FocusedBoth);

        Assert.All(port.Filters, filter => Assert.Null(filter.ModifiedAfter));
        await using var check = fixture.CreateContext();
        var stock = await check.InventoryItems.AsNoTracking().Where(row => row.TenantId == seed.TenantId).Select(row => row.OnHand).ToListAsync();
        Assert.Equal(Colours.Length * Sizes.Length, stock.Count);
        Assert.All(stock, onHand => Assert.Equal(50m, onHand));
        Assert.All(await check.ChannelOffers.AsNoTracking().Where(row => row.TenantId == seed.TenantId).Select(row => row.SalePrice).ToListAsync(), sale => Assert.Equal(555m, sale));
    }

    // Query budget: a focused pull of 7 cards × 5 sizes stays within ~9 commands per variant (12 Nov 2026: 327), a third
    // below the full path even here, where the category has no attribute values (live: ~4,000 queries per model), and reads
    // no attribute or reference table.
    [PostgreSqlFact]
    public async Task FocusedPriceStock_StaysWithinItsQueryBudget()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        var fullRun = await RunAsync(seed, new TrendyolCatalogPort(Read(Repriced(6, 600m, 880m))), "{\"existingOnly\":true,\"updateExistingProducts\":true,\"updatePrices\":true,\"updateStock\":true}");
        var focusedRun = await RunAsync(seed, new TrendyolCatalogPort(Read(Repriced(7, 610m, 890m))), FocusedBoth);

        Assert.Equal(0, focusedRun.AttributeReads);
        // 28 Nov 2026 (no timing assertion outside the Load lane): the budget is the commands sent; the time is only reported.
        // One more per colour card: the model's VAT rate, read once per card (CatalogOfferVatRate).
        Assert.True(focusedRun.Commands <= 30 + Colours.Length * (Sizes.Length * 9 + 1), $"focused run sent {focusedRun.Commands} commands in {focusedRun.Elapsed}, full {fullRun.Commands}");
        Assert.True(focusedRun.Commands * 3 < fullRun.Commands * 2, $"focused {focusedRun.Commands} commands, full {fullRun.Commands}");
    }

    // "Ürün Eşleme" makes the variant links and nothing else: content, prices, stock, pictures, attributes, mappings and
    // the product links' marks stay byte for byte; no Trendyol reference is read.
    [PostgreSqlFact]
    public async Task MappingOnly_ChangesNothingButTheVariantLinks()
    {
        var seed = await SeedAsync();
        var port = new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour))));
        await RunAsync(seed, port, "{\"full\":true}");
        await OwnerEditsSiyahAsync(seed);
        string linksBefore;
        await using (var db = fixture.CreateContext())
        {
            linksBefore = string.Join("\n", await db.MarketplaceVariantLinks.AsNoTracking().Where(row => row.TenantId == seed.TenantId).OrderBy(row => row.ExternalId).Select(row => row.ExternalId + ">" + row.VariantId).ToListAsync());
            await db.MarketplaceVariantLinks.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
        }
        await AgeReferenceSnapshotsAsync(seed);
        var before = await RowsAsync(seed);
        var references = new RefusingReferencePort();
        // Trendyol's answer differs in stock, price and title: a mapping takes none of it.
        var run = await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour) with { Stock = 8, SalePrice = 500m, Title = "Başka Başlık" }))), "{\"mappingOnly\":true,\"includeArchived\":true}", references);

        AssertTablesEqual(before, await RowsAsync(seed));
        Assert.Equal(0, references.Calls);
        Assert.Equal(0, run.AttributeReads);
        await using (var db = fixture.CreateContext())
            Assert.Equal(linksBefore, string.Join("\n", await db.MarketplaceVariantLinks.AsNoTracking().Where(row => row.TenantId == seed.TenantId).OrderBy(row => row.ExternalId).Select(row => row.ExternalId + ">" + row.VariantId).ToListAsync()));
    }

    // The archive choice decides whether archived Trendyol variants are matched too; the mapping reads the whole catalog
    // either way (archived panel variants are candidates like any other).
    [PostgreSqlFact]
    public async Task MappingOnly_MatchesArchivedTrendyolVariants_OnlyWhenTheArchiveChoiceIsOn()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
        var archivedBordoS = new TrendyolCatalogPort(Read(Colours.Select(entry => entry.Colour == "Bordo" ? Spec("Bordo") with { ArchivedSizes = ["S"] } : Spec(entry.Colour))));

        await RunAsync(seed, archivedBordoS, "{\"mappingOnly\":true,\"includeArchived\":false}");
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(Colours.Length * Sizes.Length - 1, await db.MarketplaceVariantLinks.CountAsync(row => row.TenantId == seed.TenantId));
            Assert.False(await db.MarketplaceVariantLinks.AnyAsync(row => row.TenantId == seed.TenantId && row.ExternalId == VariantId(ColourIndex("Bordo"), 0)));
        }

        await RunAsync(seed, archivedBordoS, "{\"mappingOnly\":true,\"includeArchived\":true}");
        await using (var db = fixture.CreateContext())
            Assert.Equal(Colours.Length * Sizes.Length, await db.MarketplaceVariantLinks.CountAsync(row => row.TenantId == seed.TenantId));
    }

    // "Yeni Ürünleri Aktar" adds the new colour card and the new size and nothing else: every row that existed stays
    // byte for byte (an unlinked panel variant found by its stock code is not linked, an empty desi stays empty).
    [PostgreSqlFact]
    public async Task NewOnly_AddsOnlyWhatThePanelLacks_AndLeavesEveryExistingRowAsItWas()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Where(entry => entry.Colour != "Mürdüm").Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        await OwnerEditsSiyahAsync(seed);
        Guid bordoM;
        await using (var db = fixture.CreateContext())
        {
            var bordo = (await CardsAsync(db, seed))[ContentId("Bordo")].Variants;
            bordoM = bordo.Single(row => row.Barcode == Barcode(ColourIndex("Bordo"), 1)).Id;
            await db.MarketplaceVariantLinks.Where(row => row.TenantId == seed.TenantId && row.VariantId == bordoM).ExecuteDeleteAsync();
        }
        var before = await RowsAsync(seed);
        var later = Colours.Select(entry => entry.Colour == "Siyah" ? Spec("Siyah") with { Sizes = [.. Sizes, "XS"], Stock = 9, SalePrice = 500m } : Spec(entry.Colour) with { Stock = 9, SalePrice = 500m, Title = "Başka Başlık" });
        await RunAsync(seed, new TrendyolCatalogPort(Read(later)), "{\"newOnly\":true}");

        var after = await RowsAsync(seed);
        // Opening the new colour card builds its category context, which re-verifies the category mapping it uses
        // (VerifiedAt, Version): the one existing row the addition itself needs to touch.
        AssertExistingRowsUnchanged(before, after, nameof(CategoryMapping));
        await using (var db = fixture.CreateContext())
            Assert.Equal(before[nameof(CategoryMapping)].Count, await db.CategoryMappings.CountAsync(row => row.TenantId == seed.TenantId));
        await using (var db = fixture.CreateContext())
        {
            var cards = await CardsAsync(db, seed);
            Assert.Equal(Sizes.Length, cards[ContentId("Mürdüm")].Variants.Count);
            Assert.Single(cards[ContentId("Siyah")].Variants, row => row.Barcode == Barcode(ColourIndex("Siyah"), 5));
            Assert.Equal(Colours.Length * Sizes.Length + 1, await db.ProductVariants.CountAsync(row => row.TenantId == seed.TenantId));
            Assert.False(await db.MarketplaceVariantLinks.AnyAsync(row => row.TenantId == seed.TenantId && row.VariantId == bordoM));
        }
    }

    // A new-only pull that finds everything in the panel builds no category context and reads no Trendyol reference.
    [PostgreSqlFact]
    public async Task NewOnly_WithEverythingInThePanel_ReadsNoReferenceAndBuildsNoContext()
    {
        var seed = await SeedAsync();
        var port = new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour))));
        await RunAsync(seed, port, "{\"full\":true}");
        await AgeReferenceSnapshotsAsync(seed);
        var before = await RowsAsync(seed);
        var references = new RefusingReferencePort();
        var run = await RunAsync(seed, port, "{\"newOnly\":true}", references);

        AssertTablesEqual(before, await RowsAsync(seed));
        Assert.Equal(0, references.Calls);
        Assert.Equal(0, run.AttributeReads);
        Assert.True(run.Commands <= 80, $"new-only run with nothing new sent {run.Commands} commands");
    }

    // A product new-only adds is the one the full path opens: same card, variants, pictures, prices and stock.
    [PostgreSqlFact]
    public async Task NewOnly_OpensANewProduct_TheWayTheFullPathDoes()
    {
        var full = await SeedAsync();
        var newOnly = await SeedAsync();
        var catalog = new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour))));
        await RunAsync(full, catalog, "{\"full\":true}");
        await RunAsync(newOnly, new TrendyolCatalogPort(Read(Colours.Where(entry => entry.Colour != "Mürdüm").Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        await RunAsync(newOnly, catalog, "{\"newOnly\":true}");

        async Task<string> MurdumAsync(Seed seed)
        {
            await using var db = fixture.CreateContext();
            var card = (await CardsAsync(db, seed))[ContentId("Mürdüm")];
            var lines = new List<string> { $"{card.Product.Title}|{card.Product.Description}|{card.Product.VatRate}|{card.Product.BrandId == seed.BrandId}|{card.Product.CategoryId == seed.CategoryId}", string.Join(",", await MediaUrlsAsync(db, card.Product.Id, null)) };
            foreach (var variant in card.Variants.OrderBy(row => row.Barcode))
                lines.Add($"{variant.Barcode}|{variant.Sku}|{variant.ModelCode}|{variant.OptionSignature}|{variant.Desi}|{string.Join(",", await MediaUrlsAsync(db, card.Product.Id, variant.Id))}");
            var ids = card.Variants.Select(row => row.Id).ToList();
            lines.AddRange(await db.ChannelOffers.AsNoTracking().Where(row => ids.Contains(row.VariantId)).OrderBy(row => row.ListPrice).ThenBy(row => row.SalePrice).Select(row => $"{row.ListPrice}/{row.SalePrice}/{row.Status}").ToListAsync());
            lines.AddRange(await db.InventoryItems.AsNoTracking().Where(row => ids.Contains(row.VariantId)).OrderBy(row => row.OnHand).Select(row => $"{row.OnHand}/{row.Available}").ToListAsync());
            lines.Add((await db.ProductAttributeAssignments.CountAsync(row => row.TenantId == seed.TenantId && row.ProductId == card.Product.Id)).ToString(System.Globalization.CultureInfo.InvariantCulture));
            return string.Join("\n", lines);
        }
        Assert.Equal(await MurdumAsync(full), await MurdumAsync(newOnly));
    }

    // MZ002K (14 Nov 2026): one version conflict on a model's save cost all its 12 cards. The model is now read and
    // written once more from a clean change tracker: the run opens every card once, counts nothing failed and the
    // progress counts each product once.
    [PostgreSqlFact]
    public async Task VersionConflictOnAModelsSave_IsRetriedOnce_AndEveryCardOpensOnce()
    {
        var seed = await SeedAsync();
        var conflict = new ConflictOnProductSave(times: 1);
        // The run reports its progress on its job row (a finished one, so no lease test in this database takes it).
        var jobId = Guid.CreateVersion7();
        await using (var queue = fixture.CreateContext())
        {
            queue.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = MarketplaceJobTypes.ProductSync, PayloadJson = "{\"full\":true}", PayloadHash = "h", JobDedupKey = $"product-sync:{jobId:N}", EffectIdempotencyKey = $"product-sync:{jobId:N}", CorrelationId = "trendyol-import-regression", ResourceType = "products", OperationType = "read", TriggerType = "user", Status = JobStatus.Succeeded, AvailableAt = fixture.Now.ToUniversalTime(), CreatedAt = fixture.Now.ToUniversalTime() });
            await queue.SaveChangesAsync();
        }
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}", saveInterceptor: conflict, jobId: jobId);

        Assert.Equal(1, conflict.Thrown);
        await using var db = fixture.CreateContext();
        Assert.Equal(Colours.Length, (await CardsAsync(db, seed)).Count);
        Assert.Equal(Colours.Length * Sizes.Length, await db.ProductVariants.CountAsync(row => row.TenantId == seed.TenantId));
        Assert.False(await db.ProductImportStagingRecords.AnyAsync(row => row.TenantId == seed.TenantId && row.State != "COMPLETED"));
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId && row.Id == jobId);
        Assert.Equal((Colours.Length, 0), (job.ProgressProcessed, job.ProgressFailed));
    }

    // 25-9: a mapping-only pull that reads a model again after a version conflict counts its codes once, not once per attempt.
    [PostgreSqlFact]
    public async Task VersionConflictInAMappingOnlyPull_CountsEachCodeOnce()
    {
        var seed = await SeedAsync();
        var port = new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour))));
        await RunAsync(seed, port, "{\"full\":true}");
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await db.MarketplaceProductLinks.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
        }
        var conflict = new ConflictOnLinkSave();
        var jobId = await QueueFinishedJobAsync(seed, "{\"mappingOnly\":true}");
        await RunAsync(seed, port, "{\"mappingOnly\":true}", saveInterceptor: conflict, jobId: jobId);

        Assert.True(conflict.Thrown);
        await using var check = fixture.CreateContext();
        var codes = Colours.Length * Sizes.Length;
        Assert.Equal(codes, await check.MarketplaceVariantLinks.CountAsync(row => row.TenantId == seed.TenantId));
        var label = (await check.IntegrationJobs.AsNoTracking().SingleAsync(row => row.Id == jobId)).ProgressLabel;
        Assert.Contains($"Eşlenen: {codes}, Zaten eşli: 0, Panelde karşılığı yok: 0, Çakışma: 0", label);
    }

    // 25-9: the run died after it read the last page (READY) and before it marked the links the catalog no longer holds. The next run reads
    // nothing again and marks them.
    [PostgreSqlFact]
    public async Task ARunThatDiedAfterTheLastPage_StillMarksTheMissingLinks()
    {
        const string payload = "{\"full\":true,\"includePendingApproval\":true}";
        var seed = await SeedAsync();
        var port = new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour))));
        await RunAsync(seed, port, payload);
        var jobId = await QueueFinishedJobAsync(seed, payload);
        var scannedAt = fixture.Now.ToUniversalTime().AddHours(-1);
        Guid missing;
        await using (var db = fixture.CreateContext())
        {
            var links = db.MarketplaceVariantLinks.Where(row => row.TenantId == seed.TenantId);
            missing = await links.OrderBy(row => row.Id).Select(row => row.Id).FirstAsync();
            await links.ExecuteUpdateAsync(set => set.SetProperty(row => row.LastSeenAt, row => row.Id == missing ? scannedAt.AddDays(-1) : scannedAt.AddMinutes(1)).SetProperty(row => row.HealthChangedAt, (DateTimeOffset?)null));
            db.ProductImportSessions.Add(new ProductImportSession { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobId = jobId, Phase = "READY", PageNumber = 1, CreatedAt = scannedAt, UpdatedAt = scannedAt, Version = 1 });
            await db.SaveChangesAsync();
        }
        port.Filters.Clear();

        await RunAsync(seed, port, payload, jobId: jobId);

        Assert.Empty(port.Filters);
        await using var check = fixture.CreateContext();
        var marked = await check.MarketplaceVariantLinks.AsNoTracking().Where(row => row.TenantId == seed.TenantId && row.HealthStatus != null).ToListAsync();
        Assert.Equal((missing, MarketplaceVariantLinkHealth.Suspect), (Assert.Single(marked).Id, marked[0].HealthStatus));
    }

    // The links not found and the notice about them are one write: a run that fails at the notice leaves the links as they were, so the
    // next run marks them and opens it.
    [PostgreSqlFact]
    public async Task ARunThatDiesAtTheNotFoundNotice_LeavesTheLinksToTheNextRun()
    {
        const string payload = "{\"full\":true,\"includePendingApproval\":true}";
        var seed = await SeedAsync();
        var port = new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour))));
        await RunAsync(seed, port, payload);
        var jobId = await QueueFinishedJobAsync(seed, payload);
        var scannedAt = fixture.Now.ToUniversalTime().AddHours(-1);
        Guid missing;
        await using (var db = fixture.CreateContext())
        {
            var links = db.MarketplaceVariantLinks.Where(row => row.TenantId == seed.TenantId);
            missing = await links.OrderBy(row => row.Id).Select(row => row.Id).FirstAsync();
            await links.ExecuteUpdateAsync(set => set.SetProperty(row => row.LastSeenAt, row => row.Id == missing ? scannedAt.AddDays(-2) : scannedAt.AddMinutes(1)));
            await links.Where(row => row.Id == missing).ExecuteUpdateAsync(set => set.SetProperty(row => row.HealthStatus, MarketplaceVariantLinkHealth.Suspect).SetProperty(row => row.HealthChangedAt, scannedAt.AddDays(-1)));
            db.ProductImportSessions.Add(new ProductImportSession { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobId = jobId, Phase = "READY", PageNumber = 1, CreatedAt = scannedAt, UpdatedAt = scannedAt, Version = 1 });
            await db.SaveChangesAsync();
        }
        async Task<(string? Health, int Notices)> StateAsync()
        {
            await using var db = fixture.CreateContext();
            return (await db.MarketplaceVariantLinks.Where(row => row.Id == missing).Select(row => row.HealthStatus).SingleAsync(),
                await db.OperationalIssues.CountAsync(row => row.TenantId == seed.TenantId && row.Code == "VARIANT_LINK_NOT_FOUND" && row.Status == IssueStatus.Open));
        }

        var died = new FailingNotFoundNotice();
        await Assert.ThrowsAnyAsync<Exception>(() => RunAsync(seed, port, payload, saveInterceptor: died, jobId: jobId));
        Assert.True(died.Thrown);
        Assert.Equal((MarketplaceVariantLinkHealth.Suspect, 0), await StateAsync());

        await RunAsync(seed, port, payload, jobId: jobId);
        Assert.Equal((MarketplaceVariantLinkHealth.NotFound, 1), await StateAsync());
    }

    // Review (17 Nov 2026): a new colour of a model whose listing carries no VAT got an offer without it and an OFFER_VAT_UNKNOWN
    // warning saying the card had none, though the model held one (the card's copy is filled from the model only at the
    // save). The offer now takes the model's VAT and nothing is warned.
    [PostgreSqlFact]
    public async Task ANewColourWithoutAListingVat_GetsItsModelsVatOnTheOffer_AndNoWarning()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Bordo")])), "{\"full\":true}");
        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Bordo"), Spec("Haki") with { NoVat = true }])), "{\"full\":true}");

        await using var db = fixture.CreateContext();
        var haki = (await CardsAsync(db, seed))[ContentId("Haki")];
        var variantIds = haki.Variants.Select(row => row.Id).ToList();
        var offers = await db.ChannelOffers.AsNoTracking().Where(row => variantIds.Contains(row.VariantId)).ToListAsync();
        Assert.NotEmpty(offers);
        Assert.All(offers, offer => Assert.Equal(10m, offer.VatRate));
        Assert.Equal(10m, (await EffectiveCatalog.Products(db).SingleAsync(row => row.Id == haki.Product.Id)).VatRate);
        Assert.False(await db.OperationalIssues.AnyAsync(row => row.TenantId == seed.TenantId && row.Code == "OFFER_VAT_UNKNOWN"));
    }

    // Owner (17 Nov 2026, "ilk çekilen"): a new model takes its values from the first listing the marketplace sent (page and
    // row order), not from a clock tie or a random id; pulling the same catalog into two empty tenants gives the same model.
    [PostgreSqlFact]
    public async Task TheSameCatalogPulledTwiceFromScratch_GivesTheSameModel_FromTheFirstListing()
    {
        var specs = Colours.Select(entry => entry.Colour == "Bordo" ? Spec("Bordo") with { Title = "Kadın Bordo Triko Bluz Özel", Description = "İlk ilanın açıklaması." } : Spec(entry.Colour)).ToList();
        async Task<(string Title, string Description, decimal? Vat, string HakiTitle)> PullAsync()
        {
            var seed = await SeedAsync();
            await RunAsync(seed, new TrendyolCatalogPort(Read(specs)), "{\"full\":true}");
            await using var db = fixture.CreateContext();
            var model = await db.ProductModels.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId);
            var haki = (await CardsAsync(db, seed))[ContentId("Haki")].Product;
            return (model.Title, model.Description, model.VatRate, haki.Title);
        }
        var first = await PullAsync();
        var second = await PullAsync();
        Assert.Equal(("Kadın Bordo Triko Bluz Özel", "İlk ilanın açıklaması.", (decimal?)10m, "Kadın Haki Triko Bluz Özel"), first);
        Assert.Equal(first, second);
    }

    [PostgreSqlFact]
    public async Task ADeadlockOnAModelsSave_IsRetried_AndEveryCardOpensOnce()
    {
        var seed = await SeedAsync();
        var deadlock = new DeadlockOnProductSave(times: 2);
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}", saveInterceptor: deadlock);

        Assert.Equal(2, deadlock.Thrown);
        await using var db = fixture.CreateContext();
        Assert.Equal(Colours.Length, (await CardsAsync(db, seed)).Count);
        Assert.False(await db.ProductImportStagingRecords.AnyAsync(row => row.TenantId == seed.TenantId && row.State != "COMPLETED"));
        Assert.False(await db.OperationalIssues.AnyAsync(row => row.TenantId == seed.TenantId && row.Code == "PRODUCT_IMPORT_FAILED"));
    }

    // Review (30 Nov 2026) of KATALOG-14 D5 step C: each model of an import is a unit of work of its own. A model whose save
    // fails for good leaves its values nowhere (no model, card or Ürün Hareketleri row holds them) and the next model of the
    // run saves its own; a model retried after a deadlock is written once, as a run without the deadlock writes it.
    [PostgreSqlFact]
    public async Task AModelThatFails_LeavesItsValuesNowhere_AndTheNextModelSavesItsOwn()
    {
        var seed = await SeedAsync();
        var failing = new ConflictOnCardTitled("Bordo");
        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Bordo") with { MainId = "MZFAIL", StockCodePrefix = "MZFAIL", Description = "SIZINTI açıklaması." }, Spec("Haki")])), "{\"full\":true}", saveInterceptor: failing, allowImportFailures: true);

        Assert.Equal(2, failing.Thrown);
        await using var db = fixture.CreateContext();
        var model = await db.ProductModels.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId);
        Assert.Equal((ModelCode, "Yumuşak dokulu triko bluz."), (model.ModelCode, model.Description));
        Assert.Equal([ContentId("Haki")], (await CardsAsync(db, seed)).Keys.ToArray());
        Assert.All(await EffectiveCatalog.Products(db).Where(row => row.TenantId == seed.TenantId).ToListAsync(), card => Assert.Equal("Yumuşak dokulu triko bluz.", card.Description));
        Assert.False(await db.ProductChangeEntries.AnyAsync(row => row.TenantId == seed.TenantId && row.NewValue != null && row.NewValue.Contains("SIZINTI")));
        Assert.True(await db.OperationalIssues.AnyAsync(row => row.TenantId == seed.TenantId && row.Code == "PRODUCT_IMPORT_FAILED" && row.Status == IssueStatus.Open));
    }

    [PostgreSqlFact]
    public async Task AModelRetriedAfterADeadlock_IsWrittenOnce_AsARunWithoutTheDeadlockWritesIt()
    {
        var specs = Colours.Select(entry => Spec(entry.Colour)).ToList();
        async Task<(string, string, decimal?, decimal?, long, long)> PullAsync(Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor)
        {
            var seed = await SeedAsync();
            await RunAsync(seed, new TrendyolCatalogPort(Read(specs)), "{\"full\":true}", saveInterceptor: interceptor);
            await using var db = fixture.CreateContext();
            var model = await db.ProductModels.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId);
            var cardVersions = await db.Products.AsNoTracking().Where(row => row.TenantId == seed.TenantId).SumAsync(row => row.Version);
            return (model.Title, model.Description, model.VatRate, model.Desi, model.Version, cardVersions);
        }
        var clean = await PullAsync(null);
        var deadlock = new DeadlockOnProductSave(times: 1);
        var retried = await PullAsync(deadlock);
        Assert.Equal(1, deadlock.Thrown);
        Assert.Equal(clean, retried);
    }

    // A second panel brand, Lavian, mapped to Trendyol brand 789.
    private async Task<Guid> AddLavianAsync(Seed seed)
    {
        await using var setup = fixture.CreateContext();
        var now = DateTimeOffset.UtcNow;
        var lavian = Guid.CreateVersion7();
        setup.Brands.Add(new Brand { Id = lavian, TenantId = seed.TenantId, Name = "Lavian", NormalizedName = "LAVIAN", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        var brands = await setup.ReferenceSnapshots.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId && row.ResourceType == "BRANDS");
        setup.ReferenceItems.Add(new ReferenceItem { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, SnapshotId = brands.Id, ResourceType = "BRANDS", ExternalId = "789", Name = "Lavian", NormalizedName = "LAVIAN", Path = "Lavian", Depth = 0, IsLeaf = true, IsActive = true, PayloadHash = "payload-BRANDS-789" });
        setup.BrandMappings.Add(new BrandMapping { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, SnapshotId = brands.Id, LocalId = lavian, ExternalId = "789", Status = "VERIFIED", VerifiedAt = now, Version = 1 });
        await setup.SaveChangesAsync();
        return lavian;
    }

    // The live case (17 Nov 2026, KENE01): the panel holds Ravencia's model of a code; a later pull brings a Lavian listing
    // under the same code. It comes in and opens Lavian's own model; Ravencia's model and cards are not touched.
    [PostgreSqlFact]
    public async Task ALaterListingOfAnotherBrandUnderAHeldCode_OpensItsOwnModel_AndLeavesTheHeldModelAlone()
    {
        var seed = await SeedAsync();
        var lavian = await AddLavianAsync(seed);
        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Bordo"), Spec("Haki")])), "{\"full\":true}");
        ProductModel held;
        await using (var db = fixture.CreateContext()) held = await db.ProductModels.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId);

        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Bordo"), Spec("Haki"), Spec("Gri") with { BrandExternal = "789", BrandName = "Lavian" }])), "{\"full\":true}");

        await using var check = fixture.CreateContext();
        var cards = await CardsAsync(check, seed);
        Assert.Equal(lavian, cards[ContentId("Gri")].Product.BrandId);
        var models = await check.ProductModels.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
        Assert.Equal(2, models.Count);
        var after = models.Single(model => model.Id == held.Id);
        Assert.Equal((held.BrandId, held.Title, held.Version), (after.BrandId, after.Title, after.Version));
        Assert.Equal([held.Id, held.Id], [cards[ContentId("Bordo")].Product.FamilyId!.Value, cards[ContentId("Haki")].Product.FamilyId!.Value]);
        var lavianModel = models.Single(model => model.Id != held.Id);
        Assert.Equal((lavian, ModelCode, lavianModel.Id), (lavianModel.BrandId!.Value, lavianModel.ModelCodeKey, cards[ContentId("Gri")].Product.FamilyId!.Value));
        Assert.False(await check.OperationalIssues.AnyAsync(row => row.TenantId == seed.TenantId && row.Code == ProductModelLinks.AmbiguousCode && row.Status == IssueStatus.Open));
    }

    // Today's behaviour, pinned (review, 17 Nov 2026): Trendyol brings a colour the panel holds under another brand (the
    // listing's brand changed there) and the run writes the card ("Mevcut Ürün Bilgilerini Güncelle"). An import moves no
    // model: the card takes the listing's brand and goes to that brand's model of the code (opened here), the other colours
    // stay on their brand's model, untouched.
    [PostgreSqlFact]
    public async Task AHeldColourComingBackUnderAnotherBrand_MovesAloneToThatBrandsModel_TheOthersStay()
    {
        var seed = await SeedAsync();
        var lavian = await AddLavianAsync(seed);
        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Bordo"), Spec("Haki")])), "{\"full\":true}");
        ProductModel held;
        await using (var db = fixture.CreateContext()) held = await db.ProductModels.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId);

        await RunAsync(seed, new TrendyolCatalogPort(Read([Spec("Bordo"), Spec("Haki") with { BrandExternal = "789", BrandName = "Lavian" }])), "{\"full\":true,\"updateExistingProducts\":true}");

        await using var check = fixture.CreateContext();
        var cards = await CardsAsync(check, seed);
        Assert.Equal((seed.BrandId, held.Id), (cards[ContentId("Bordo")].Product.BrandId!.Value, cards[ContentId("Bordo")].Product.FamilyId!.Value));
        Assert.Equal(lavian, cards[ContentId("Haki")].Product.BrandId);
        var hakiModel = await check.ProductModels.AsNoTracking().SingleAsync(row => row.Id == cards[ContentId("Haki")].Product.FamilyId);
        Assert.Equal((lavian, ModelCode), (hakiModel.BrandId!.Value, hakiModel.ModelCodeKey));
        Assert.Equal(held.BrandId, (await check.ProductModels.AsNoTracking().SingleAsync(row => row.Id == held.Id)).BrandId);
        Assert.False(await check.OperationalIssues.AnyAsync(row => row.TenantId == seed.TenantId && row.Code == ProductModelLinks.AmbiguousCode && row.Status == IssueStatus.Open));
    }

    // Owner (17 Nov 2026, "farklı markalar aynı model kodunu kullanabiliyor"): one import group bringing the same model code
    // under two brands opens two models, one per brand; every listing comes in and nothing is warned about.
    [PostgreSqlFact]
    public async Task TwoBrandsUnderOneCodeInOneGroup_OpenTwoModels_AndEveryListingComesIn()
    {
        var seed = await SeedAsync();
        var lavian = await AddLavianAsync(seed);
        var port = new TrendyolCatalogPort(Read([Spec("Bordo"), Spec("Haki"), Spec("Gri") with { BrandExternal = "789", BrandName = "Lavian" }]));
        await RunAsync(seed, port, "{\"full\":true}");

        await using var db = fixture.CreateContext();
        var cards = await CardsAsync(db, seed);
        Assert.Equal([ContentId("Bordo"), ContentId("Haki"), ContentId("Gri")], cards.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(lavian, cards[ContentId("Gri")].Product.BrandId);
        var models = await db.ProductModels.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
        Assert.Equal(2, models.Count);
        Assert.All(models, model => Assert.Equal(ModelCode, model.ModelCodeKey));
        Assert.Equal(new Guid?[] { seed.BrandId, lavian }.Order(), models.Select(model => model.BrandId).Order());
        Assert.Equal(models.Single(model => model.BrandId == lavian).Id, cards[ContentId("Gri")].Product.FamilyId);
        Assert.Equal(cards[ContentId("Bordo")].Product.FamilyId, cards[ContentId("Haki")].Product.FamilyId);
        Assert.False(await db.OperationalIssues.AnyAsync(row => row.TenantId == seed.TenantId && (row.Code == "PRODUCT_IMPORT_FAILED" || row.Code == ProductModelLinks.AmbiguousCode)));
    }

    // A conflict that comes back on the retry fails the model as before, and the issue names the conflicting rows.
    [PostgreSqlFact]
    public async Task VersionConflictAgainOnTheRetry_FailsTheModel_AndNamesTheConflictingRows()
    {
        var seed = await SeedAsync();
        var conflict = new ConflictOnProductSave(times: int.MaxValue);
        await using var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!).AddInterceptors(conflict).Options, fixture.TimeProvider);
        var processor = new MarketplaceJobProcessor(db, null!, new RefusingReferencePort(), new TrendyolCatalogPort(Read([Spec("Bordo")])), null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ProductSync, "{\"full\":true}", $"trendyol-import-regression-{Guid.NewGuid():N}", CancellationToken.None);

        Assert.Equal(2, conflict.Thrown);
        await using var check = fixture.CreateContext();
        Assert.Empty(await CardsAsync(check, seed));
        var issue = Assert.Single(await check.OperationalIssues.AsNoTracking().Where(row => row.TenantId == seed.TenantId && row.Code == "PRODUCT_IMPORT_FAILED").ToListAsync());
        Assert.Contains("DbUpdateConcurrencyException", issue.Summary, StringComparison.Ordinal);
        Assert.Contains("rows=catalog.products Id=", issue.Summary, StringComparison.Ordinal);
        var staging = Assert.Single(await check.ProductImportStagingRecords.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync());
        Assert.Equal("FAILED", staging.State);
        Assert.Contains("Çakışan kayıtlar: catalog.products", staging.ErrorSummary, StringComparison.Ordinal);
    }

    // ISLEYICI-1 (15 Nov 2026): one failed model no longer moves the PRODUCTS watermark past it; the run still succeeds
    // and the other model opens its cards.
    [PostgreSqlFact]
    public async Task AFailedModel_KeepsTheProductsWatermark_AndTheRunSucceeds()
    {
        var seed = await SeedAsync();
        // timestamptz keeps microseconds; the clock's 100 ns ticks would not come back.
        var threeHoursAgo = fixture.Now.AddHours(-3).ToUniversalTime();
        var watermark = new DateTimeOffset(threeHoursAgo.UtcTicks - threeHoursAgo.UtcTicks % 10, TimeSpan.Zero);
        await SeedProductsCursorAsync(seed, watermark);
        var failing = new ConflictOnCardTitled("Haki");
        await using var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!).AddInterceptors(failing).Options, fixture.TimeProvider);
        var port = new TrendyolCatalogPort(Read([Spec("Bordo"), Spec("Haki") with { MainId = "MZ999HK" }]));
        var processor = new MarketplaceJobProcessor(db, null!, new RefusingReferencePort(), port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ProductSync, "{\"full\":true}", $"trendyol-import-regression-{Guid.NewGuid():N}", CancellationToken.None);

        Assert.True(result.Succeeded, result.ErrorSummary);
        Assert.True(failing.Thrown > 0);
        await using var check = fixture.CreateContext();
        Assert.Single(await CardsAsync(check, seed));
        var cursor = await check.SyncCursors.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId && row.ConnectionId == seed.ConnectionId && row.ResourceType == "PRODUCTS");
        Assert.Equal(watermark, cursor.LastModifiedWatermark);
    }

    // ISLEYICI-1 retry (16 Nov 2026): the failed model is listed for a retry and gets a single-product import job of its
    // own half an hour later; that job, once the model stores, takes it off the list and resolves its issue.
    [PostgreSqlFact]
    public async Task AFailedModel_IsReadAgainByItsOwnJob_AndItsIssueResolvesWhenItStores()
    {
        var seed = await SeedAsync();
        var failing = new ConflictOnCardTitled("Haki");
        var port = new TrendyolCatalogPort(Read([Spec("Bordo"), Spec("Haki") with { MainId = "MZ999HK" }]));
        await using (var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!).AddInterceptors(failing).Options, fixture.TimeProvider))
        {
            var processor = new MarketplaceJobProcessor(db, null!, new RefusingReferencePort(), port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ProductSync, "{\"full\":true}", $"trendyol-import-regression-{Guid.NewGuid():N}", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }

        IntegrationJob retryJob;
        await using (var check = fixture.CreateContext())
        {
            var retries = await check.SyncCursors.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId && row.ResourceType == ProductImportRetryPolicy.CursorResource);
            var entry = Assert.Single(ProductImportRetryPolicy.Parse(retries.OpaqueCursor));
            Assert.Equal("MZ999HK", entry.LookupKey);
            retryJob = await check.IntegrationJobs.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId && row.JobDedupKey.StartsWith("product-import-retry:"));
            Assert.Equal(MarketplaceJobTypes.ProductSync, retryJob.JobType);
            Assert.Contains("\"productLookup\":\"MZ999HK\"", retryJob.PayloadJson, StringComparison.Ordinal);
            Assert.Contains("\"importRetry\":true", retryJob.PayloadJson, StringComparison.Ordinal);
            Assert.True(await check.OperationalIssues.AnyAsync(row => row.TenantId == seed.TenantId && row.Code == "PRODUCT_IMPORT_FAILED" && row.Status == IssueStatus.Open));
        }

        await using (var db = fixture.CreateContext())
        {
            var processor = new MarketplaceJobProcessor(db, null!, new RefusingReferencePort(), port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ProductSync, retryJob.PayloadJson, $"trendyol-import-regression-{Guid.NewGuid():N}", CancellationToken.None, retryJob.Id);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }

        await using (var check = fixture.CreateContext())
        {
            var retries = await check.SyncCursors.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId && row.ResourceType == ProductImportRetryPolicy.CursorResource);
            Assert.Null(retries.OpaqueCursor);
            Assert.False(await check.OperationalIssues.AnyAsync(row => row.TenantId == seed.TenantId && row.Code == "PRODUCT_IMPORT_FAILED" && row.Status == IssueStatus.Open));
            Assert.Equal(2, (await CardsAsync(check, seed)).Count);
        }
    }

    // L20-03: a model stored after its failure (by its retry or by a later pull) that fails again gets its tries anew, although the first
    // try's job is still kept; one that only goes on failing does not.
    [PostgreSqlTheory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task AModelThatRecoveredAndFailsAgain_IsRetriedAgain(bool recovered, int expectedJobs)
    {
        var seed = await SeedAsync();
        async Task ImportAsync(string colour, bool failing)
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!);
            if (failing) options.AddInterceptors(new ConflictOnCardTitled(colour));
            await using var db = TestDb.New(options.Options, fixture.TimeProvider);
            string[] haki = colour == "Haki" ? ["Haki"] : ["Haki", colour];
            var port = new TrendyolCatalogPort(Read([Spec("Bordo"), .. haki.Select(name => Spec(name) with { MainId = "MZ999HK" })]));
            var processor = new MarketplaceJobProcessor(db, null!, new RefusingReferencePort(), port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ProductSync, "{\"full\":true}", $"trendyol-import-regression-{Guid.NewGuid():N}", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        await ImportAsync("Haki", failing: true);
        if (recovered) await ImportAsync("Haki", failing: false);
        // The model left the list: stored, or given up.
        await using (var db = fixture.CreateContext())
            await db.SyncCursors.Where(row => row.TenantId == seed.TenantId && row.ResourceType == ProductImportRetryPolicy.CursorResource).ExecuteUpdateAsync(set => set.SetProperty(row => row.OpaqueCursor, (string?)null));

        await ImportAsync(recovered ? "Siyah" : "Haki", failing: true);

        await using var check = fixture.CreateContext();
        Assert.Equal(expectedJobs, await check.IntegrationJobs.CountAsync(row => row.TenantId == seed.TenantId && row.JobDedupKey.StartsWith("product-import-retry:")));
    }

    // Y5 review (23-24 Nov 2026): a product's import failure is resolved by a later run that writes the product whole, as
    // the retry run does. A run that writes a part of it says nothing about the write that failed: "Yeni Ürünleri Çek"
    // adding a new size to a card whose update failed leaves the failure open; the next full update of the card closes it.
    [PostgreSqlFact]
    public async Task AnImportFailure_IsResolvedByALaterRunThatWritesTheProductWhole_NotByANewSizesRun()
    {
        var seed = await SeedAsync();
        var port = new TrendyolCatalogPort(Read([Spec("Bordo"), Spec("Haki") with { MainId = "MZ999HK" }]));
        async Task ImportAsync(string payload, Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? failing = null)
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!);
            if (failing is not null) options.AddInterceptors(failing);
            await using var db = TestDb.New(options.Options, fixture.TimeProvider);
            var processor = new MarketplaceJobProcessor(db, null!, new RefusingReferencePort(), port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ProductSync, payload, $"trendyol-import-regression-{Guid.NewGuid():N}", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        async Task<Dictionary<string, OperationalIssue>> IssuesAsync()
        {
            await using var check = fixture.CreateContext();
            return await check.OperationalIssues.AsNoTracking().Where(row => row.TenantId == seed.TenantId && row.Code == "PRODUCT_IMPORT_FAILED").ToDictionaryAsync(row => row.DedupeKey);
        }

        // A new product whose create failed is written whole by the next full pull: its failure closes.
        await ImportAsync("{\"full\":true}", new ConflictOnCardTitled("Haki"));
        var hakiKey = Assert.Single(await IssuesAsync()).Key;
        await ImportAsync("{\"full\":true}");
        Assert.Equal(IssueStatus.Resolved, (await IssuesAsync())[hakiKey].Status);

        // The update of the Bordo card failed (the issue its failure leaves).
        var bordoKey = $"product-sync-import:{seed.ConnectionId}:{ContentId("Bordo")}";
        await using (var setup = fixture.CreateContext())
        {
            Assert.True(await setup.MarketplaceProductLinks.AnyAsync(row => row.TenantId == seed.TenantId && row.ConnectionId == seed.ConnectionId && row.ExternalId == ContentId("Bordo")));
            setup.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, DedupeKey = bordoKey, Code = "PRODUCT_IMPORT_FAILED", Summary = "güncelleme hatası", Status = IssueStatus.Open, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now, OccurrenceCount = 1 });
            await setup.SaveChangesAsync();
        }

        // "Yeni Ürünleri Çek" adds Bordo's new size (the card is written, but not by the update that failed): stays open.
        port = new TrendyolCatalogPort(Read([Spec("Bordo") with { Sizes = [.. Sizes, "XS"] }, Spec("Haki") with { MainId = "MZ999HK" }]));
        await ImportAsync("{\"newOnly\":true}");
        await using (var check = fixture.CreateContext())
            Assert.Contains(await check.ProductVariants.AsNoTracking().Where(row => row.TenantId == seed.TenantId).Select(row => row.OptionSignature).ToListAsync(), signature => signature != null && signature.Contains("Beden: XS", StringComparison.Ordinal));
        Assert.Equal(IssueStatus.Open, (await IssuesAsync())[bordoKey].Status);

        // The next full update writes the card whole: closes.
        port = new TrendyolCatalogPort(Read([Spec("Bordo") with { Sizes = [.. Sizes, "XS"], Title = "Bordo Yeni Başlık" }, Spec("Haki") with { MainId = "MZ999HK" }]));
        await ImportAsync("{\"full\":true,\"updateExistingProducts\":true}");
        var closed = (await IssuesAsync())[bordoKey];
        Assert.Equal(IssueStatus.Resolved, closed.Status);
        Assert.NotNull(closed.ResolvedAt);
    }

    // ISLEYICI-1: the products a run filters out (here a content whose every size is archived) no longer count towards
    // "not all failed": a run whose only processed model failed is not a success.
    [PostgreSqlFact]
    public async Task ARunWhoseOnlyProcessedModelFailed_IsNotASuccess_EvenWithFilteredProducts()
    {
        var seed = await SeedAsync();
        var failing = new ConflictOnCardTitled("Bordo");
        await using var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!).AddInterceptors(failing).Options, fixture.TimeProvider);
        var port = new TrendyolCatalogPort(Read([Spec("Bordo"), Spec("Haki") with { MainId = "MZ999HK", ArchivedSizes = Sizes }]));
        var processor = new MarketplaceJobProcessor(db, null!, new RefusingReferencePort(), port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ProductSync, "{\"full\":true}", $"trendyol-import-regression-{Guid.NewGuid():N}", CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PRODUCT_IMPORT_ALL_FAILED", result.ErrorCode);
    }

    private async Task SeedProductsCursorAsync(Seed seed, DateTimeOffset watermark)
    {
        await using var db = fixture.CreateContext();
        db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, ResourceType = "PRODUCTS", LastModifiedWatermark = watermark, LastSuccessAt = watermark, Version = 1 });
        await db.SaveChangesAsync();
    }

    // Throws a version conflict on every save that adds a card whose title holds `fragment`.
    private sealed class ConflictOnCardTitled(string fragment) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public int Thrown { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var added = eventData.Context!.ChangeTracker.Entries<Product>().FirstOrDefault(entry => entry.State == EntityState.Added && entry.Entity.Title.Contains(fragment, StringComparison.Ordinal));
            if (added is not null)
            {
                Thrown++;
                throw new DbUpdateConcurrencyException("simulated version conflict", [((Microsoft.EntityFrameworkCore.Infrastructure.IInfrastructure<Microsoft.EntityFrameworkCore.ChangeTracking.Internal.InternalEntityEntry>)added).Instance]);
            }
            return ValueTask.FromResult(result);
        }
    }

    // Throws a version conflict, naming the card being added, on the first `times` saves that add a card.
    // KATALOG-14 phase D5b review 3: a deadlock with another save of the same model (Excel, Toplu Değer Ata) fails a
    // model save that wrote nothing; the import reads and writes the model again instead of counting its cards failed.
    private sealed class DeadlockOnProductSave(int times) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public int Thrown { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<Product>().Any(entry => entry.State == EntityState.Added) && Thrown < times)
            {
                Thrown++;
                throw new InvalidOperationException("transient", new Npgsql.PostgresException("deadlock detected", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.DeadlockDetected));
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ConflictOnProductSave(int times) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public int Thrown { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var added = eventData.Context!.ChangeTracker.Entries<Product>().FirstOrDefault(entry => entry.State == EntityState.Added);
            if (added is not null && Thrown < times)
            {
                Thrown++;
                throw new DbUpdateConcurrencyException("simulated version conflict", [((Microsoft.EntityFrameworkCore.Infrastructure.IInfrastructure<Microsoft.EntityFrameworkCore.ChangeTracking.Internal.InternalEntityEntry>)added).Instance]);
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailingNotFoundNotice : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Thrown { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!eventData.Context!.ChangeTracker.Entries<OperationalIssue>().Any(entry => entry.State == EntityState.Added && entry.Entity.Code == "VARIANT_LINK_NOT_FOUND")) return ValueTask.FromResult(result);
            Thrown = true;
            throw new InvalidOperationException("the run died at the notice");
        }
    }

    private sealed class ConflictOnLinkSave : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Thrown { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Thrown || !eventData.Context!.ChangeTracker.Entries<MarketplaceVariantLink>().Any(entry => entry.State == EntityState.Added)) return ValueTask.FromResult(result);
            Thrown = true;
            throw new DbUpdateConcurrencyException("simulated version conflict");
        }
    }

    // --- helpers ---

    // A finished job row the run reports its progress on, so no lease test in this database takes it.
    private async Task<Guid> QueueFinishedJobAsync(Seed seed, string payload)
    {
        var jobId = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = MarketplaceJobTypes.ProductSync, PayloadJson = payload, PayloadHash = "h", JobDedupKey = $"product-sync:{jobId:N}", EffectIdempotencyKey = $"product-sync:{jobId:N}", CorrelationId = "trendyol-import-regression", ResourceType = "products", OperationType = "read", TriggerType = "user", Status = JobStatus.Succeeded, AvailableAt = fixture.Now.ToUniversalTime(), CreatedAt = fixture.Now.ToUniversalTime() });
        await db.SaveChangesAsync();
        return jobId;
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid BrandId, Guid CategoryId)
    {
        public List<MarketplaceVariantLink> VariantLinks(AppDbContext db) =>
            [.. db.MarketplaceVariantLinks.AsNoTracking().Where(row => row.TenantId == TenantId && row.ConnectionId == ConnectionId)];
    }

    private sealed record Card(CatalogCard Product, List<CatalogVariant> Variants);

    private sealed record SiyahEdit(Guid ProductId, string Media);

    private async Task<Seed> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"tyimport-{Guid.NewGuid():N}", DisplayName = "tyimport", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol içe aktarma", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var categoryId = Guid.CreateVersion7();
        var brandId = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Brands.Add(new Brand { Id = brandId, TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        // Fresh reference snapshots, so the import reads no reference from Trendyol (the port is a product port only).
        ReferenceSnapshot Snapshot(string type, string scope) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = type, ScopeExternalId = scope, SourceVersion = type, ContentHash = $"hash-{type}", FetchedAt = now, IsCurrent = true, ItemCount = 1 };
        ReferenceItem Item(Guid snapshotId, string type, string externalId, string name) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshotId, ResourceType = type, ExternalId = externalId, Name = name, NormalizedName = name.ToUpperInvariant(), Path = name, Depth = 0, IsLeaf = true, IsActive = true, PayloadHash = $"payload-{type}-{externalId}" };
        var categories = Snapshot("CATEGORIES", "");
        var brands = Snapshot("BRANDS", "");
        var attributes = Snapshot("CATEGORY_ATTRIBUTES", CategoryExternalId);
        db.ReferenceSnapshots.AddRange(categories, brands, attributes);
        db.ReferenceItems.AddRange(Item(categories.Id, "CATEGORIES", CategoryExternalId, "Bluz"), Item(brands.Id, "BRANDS", BrandExternalId, "Ravencia"));
        db.CategoryMappings.Add(new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = categories.Id, LocalId = categoryId, ExternalId = CategoryExternalId, Status = "VERIFIED", VerifiedAt = now, Version = 1 });
        db.BrandMappings.Add(new BrandMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = brands.Id, LocalId = brandId, ExternalId = BrandExternalId, Status = "VERIFIED", VerifiedAt = now, Version = 1 });
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, brandId, categoryId);
    }

    private async Task<RunStats> RunAsync(Seed seed, TrendyolCatalogPort port, string payload, IReferenceDataPort? references = null, Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? saveInterceptor = null, bool allowImportFailures = false, Guid? jobId = null, TenantQuotas? quotas = null, string? refusedAs = null)
    {
        var counter = new QueryCounter();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!).AddInterceptors(counter);
        if (saveInterceptor is not null) options.AddInterceptors(saveInterceptor);
        await using var db = quotas is null ? TestDb.New(options.Options, fixture.TimeProvider) : TestDb.New(options.Options, fixture.TimeProvider, new TenantQueryScope(TestDb.TenantFilterOn, checks: TestDb.Checks, quotas: quotas));
        var processor = new MarketplaceJobProcessor(db, null!, references ?? new RefusingReferencePort(), port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ProductSync, payload, $"trendyol-import-regression-{Guid.NewGuid():N}", CancellationToken.None, jobId);
        clock.Stop();
        var stats = new RunStats(counter.Commands, counter.AttributeReads, clock.Elapsed);
        Assert.Equal(refusedAs, result.Succeeded ? null : result.ErrorCode ?? result.ErrorSummary);
        Assert.Equal(0, port.WriteAttempts);
        if (!allowImportFailures) Assert.False(await db.OperationalIssues.AnyAsync(row => row.TenantId == seed.TenantId && row.Status == IssueStatus.Open
            && (row.Code == "PRODUCT_IMPORT_FAILED" || row.Code == "PRODUCT_VARIANT_CONFLICT" || row.Code == "PRODUCT_VARIANT_LINK_CONFLICT" || row.Code == "PRODUCT_LINK_CONFLICT" || row.Code == "PRODUCT_BARCODE_CONFLICT")),
            string.Join(" | ", await db.OperationalIssues.AsNoTracking().Where(row => row.TenantId == seed.TenantId).Select(row => row.Code + ": " + row.Summary).ToListAsync()));
        return stats;
    }

    private sealed record RunStats(int Commands, int AttributeReads, TimeSpan Elapsed);

    // Every command a run sends, and those that read the category-context tables (attributes, their values and mappings,
    // reference snapshots and items): a run that builds no category context reads none of them.
    private sealed class QueryCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Commands { get; private set; }
        public int AttributeReads { get; private set; }

        private void Count(System.Data.Common.DbCommand command)
        {
            Commands++;
            var text = command.CommandText;
            if (text.Contains("catalog.attribute_", StringComparison.Ordinal) || text.Contains("reference_items", StringComparison.Ordinal) || text.Contains("reference_snapshots", StringComparison.Ordinal))
                AttributeReads++;
        }

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result)
        {
            Count(command);
            return result;
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count(command);
            return ValueTask.FromResult(result);
        }
    }

    // A reference read from Trendyol (a stale snapshot refreshed) counts here and fails, so a test sees it.
    private sealed class RefusingReferencePort : IReferenceDataPort
    {
        public int Calls { get; private set; }

        public Task<AdapterResult<AdapterPageResult<RemoteReferenceItem>>> ReadAsync(AdapterContext context, ReferenceResource resource, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException($"No Trendyol reference read was expected ({resource}).");
        }
    }

    // The reference snapshots go stale (older than a day): a run that needs one would read it from Trendyol.
    private async Task AgeReferenceSnapshotsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        await db.ReferenceSnapshots.Where(row => row.TenantId == seed.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FetchedAt, DateTimeOffset.UtcNow.AddDays(-30)));
    }

    // Every row of the tables a product pull can write, each as its JSON, by table and id. The variant links are left out
    // here (a page read records when it saw them and their sale state); VariantLinkRowsAsync compares their pairing.
    private async Task<Dictionary<string, Dictionary<Guid, string>>> RowsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var tenant = seed.TenantId;
        var tables = new Dictionary<string, Dictionary<Guid, string>>(StringComparer.Ordinal);
        async Task Add<T>(IQueryable<T> rows, Func<T, Guid> id) where T : class =>
            tables[typeof(T).Name] = (await rows.AsNoTracking().ToListAsync()).ToDictionary(id, row => JsonSerializer.Serialize(row));
        await Add(db.Products.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.ProductModels.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.ProductVariants.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.ProductMedia.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.FileAssets.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.ProductAttributeAssignments.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.ProductOptions.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.ProductOptionValues.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.VariantOptionValues.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.AttributeDefinitions.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.AttributeValues.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.AttributeMappings.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.AttributeValueMappings.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.CategoryMappings.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.BrandMappings.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.Categories.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.Brands.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.ReferenceSnapshots.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.ReferenceItems.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.ChannelOffers.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.ChannelPriceHistory.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.InventoryItems.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.StockLedgerEntries.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.MarketplaceProductLinks.Where(row => row.TenantId == tenant), row => row.Id);
        await Add(db.Set<ChannelListingProfile>().Where(row => row.TenantId == tenant), row => row.Id);
        return tables;
    }

    private static void AssertTablesEqual(Dictionary<string, Dictionary<Guid, string>> before, Dictionary<string, Dictionary<Guid, string>> after, params string[] except)
    {
        foreach (var (table, rows) in before.Where(entry => !except.Contains(entry.Key)))
        {
            Assert.True(rows.Count == after[table].Count, $"{table}: {rows.Count} rows before, {after[table].Count} after");
            foreach (var (id, json) in rows)
                Assert.True(after[table].TryGetValue(id, out var now) && now == json, $"{table} {id} changed:\n{json}\n{now}");
        }
    }

    // The rows that existed before are byte for byte the same; rows may only have been added.
    private static void AssertExistingRowsUnchanged(Dictionary<string, Dictionary<Guid, string>> before, Dictionary<string, Dictionary<Guid, string>> after, params string[] except)
    {
        foreach (var (table, rows) in before.Where(entry => !except.Contains(entry.Key)))
            foreach (var (id, json) in rows)
                Assert.True(after[table].TryGetValue(id, out var now) && now == json, $"{table} {id} changed:\n{json}\n{now}");
    }

    private async Task<string> VariantLinkRowsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var rows = await db.MarketplaceVariantLinks.AsNoTracking().Where(row => row.TenantId == seed.TenantId).OrderBy(row => row.ExternalId)
            .Select(row => row.Id + "|" + row.ExternalId + ">" + row.VariantId + "|" + row.ExternalBarcode + "|" + row.ExternalSku + "|" + row.Version).ToListAsync();
        return string.Join("\n", rows);
    }

    // Prices, stock, stock moves and price history by barcode, as one text two tenants can be compared by.
    private async Task<string> PriceStockAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var variants = await db.ProductVariants.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToDictionaryAsync(row => row.Id, row => row.Barcode);
        var offers = await db.ChannelOffers.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
        var inventory = await db.InventoryItems.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
        var ledger = await db.StockLedgerEntries.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
        var history = await db.ChannelPriceHistory.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
        var lines = new List<string>();
        static string N(decimal? value) => value?.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) ?? "-";
        foreach (var offer in offers.OrderBy(row => variants[row.VariantId]))
            lines.Add($"offer {variants[offer.VariantId]} {N(offer.ListPrice)} {N(offer.SalePrice)} {offer.Currency} {N(offer.VatRate)} {offer.Status} v{offer.PriceVersion} {offer.LastPriceHash}"
                + " | " + string.Join(", ", history.Where(row => row.OfferId == offer.Id).OrderBy(row => row.PriceVersion).Select(row => $"{row.PriceVersion}:{N(row.ListPrice)}/{N(row.SalePrice)}/{row.Reason}")));
        foreach (var item in inventory.OrderBy(row => variants[row.VariantId]))
            lines.Add($"stock {variants[item.VariantId]} {N(item.OnHand)} {N(item.Reserved)} {N(item.Available)} {N(item.ObservedRemoteQuantity)} p{item.ProjectionVersion}"
                + " | " + string.Join(", ", ledger.Where(row => row.InventoryItemId == item.Id).OrderBy(row => row.RecordedAt).ThenBy(row => row.QuantityDelta).Select(row => $"{row.MovementType}:{N(row.QuantityDelta)}:{row.SourceType}")));
        return string.Join("\n", lines);
    }

    // Cards by their Trendyol content id.
    private static async Task<Dictionary<string, Card>> CardsAsync(AppDbContext db, Seed seed)
    {
        var links = await db.MarketplaceProductLinks.AsNoTracking().Where(row => row.TenantId == seed.TenantId && row.ConnectionId == seed.ConnectionId).ToListAsync();
        // The values every reader sees (EffectiveCatalog).
        var products = await EffectiveCatalog.Products(db).Where(row => row.TenantId == seed.TenantId).ToListAsync();
        var variants = await EffectiveCatalog.Variants(db).Where(row => row.TenantId == seed.TenantId).ToListAsync();
        return links.ToDictionary(link => link.ExternalId, link => new Card(products.Single(row => row.Id == link.ProductId), [.. variants.Where(row => row.ProductId == link.ProductId)]));
    }

    private static async Task<string[]> MediaUrlsAsync(AppDbContext db, Guid productId, Guid? variantId) =>
        [.. await (from media in db.ProductMedia.AsNoTracking()
                   join asset in db.FileAssets.AsNoTracking() on media.FileAssetId equals asset.Id
                   where media.ProductId == productId && media.VariantId == variantId && media.Status == "ACTIVE"
                   orderby media.SortOrder
                   select asset.RelativePath).ToListAsync()];

    // Which card and which colour/size every barcode sits on, as one comparable text.
    private async Task<string> PlacementAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var rows = await db.ProductVariants.AsNoTracking().Where(row => row.TenantId == seed.TenantId)
            .OrderBy(row => row.Barcode)
            .Select(row => row.Barcode + "@" + row.ProductId + "#" + row.Id + "|" + row.OptionSignature + "|" + row.ModelCode)
            .ToListAsync();
        var products = await db.Products.CountAsync(row => row.TenantId == seed.TenantId);
        return $"{products} cards\n{string.Join("\n", rows)}";
    }

    private async Task<string> StateAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var media = await MediaRowsAsync(seed);
        var links = await db.MarketplaceVariantLinks.AsNoTracking().Where(row => row.TenantId == seed.TenantId).OrderBy(row => row.ExternalId)
            .Select(row => row.ExternalId + ">" + row.VariantId + ">" + row.ExternalBarcode).ToListAsync();
        var productLinks = await db.MarketplaceProductLinks.CountAsync(row => row.TenantId == seed.TenantId);
        var titles = await EffectiveCatalog.Products(db).Where(row => row.TenantId == seed.TenantId).OrderBy(row => row.Id).Select(row => row.Id + ":" + row.Title + ":" + row.BrandId + ":" + row.CategoryId + ":" + row.VatRate).ToListAsync();
        return $"{await PlacementAsync(seed)}\n{media}\n{string.Join("\n", links)}\n{productLinks}\n{string.Join("\n", titles)}";
    }

    private async Task<string> MediaRowsAsync(Seed seed, Guid? onlyProductId = null, Guid? exceptProductId = null)
    {
        await using var db = fixture.CreateContext();
        var rows = await (from media in db.ProductMedia.AsNoTracking()
                          join asset in db.FileAssets.AsNoTracking() on media.FileAssetId equals asset.Id
                          where media.TenantId == seed.TenantId
                              && (onlyProductId == null || media.ProductId == onlyProductId)
                              && (exceptProductId == null || media.ProductId != exceptProductId)
                          orderby media.ProductId, media.VariantId, media.SortOrder, media.Id
                          select media.Id + "|" + media.ProductId + "|" + media.VariantId + "|" + asset.RelativePath + "|" + media.MediaRole + "|" + media.SortOrder + "|" + media.Status).ToListAsync();
        return string.Join("\n", rows);
    }

    // The owner opens Siyah in the editor and saves: the gallery in another order (ORDERED_ roles), the size M assigned
    // two pictures of its own, the title changed; the card's link is marked dirty and its version bumped.
    private async Task<SiyahEdit> OwnerEditsSiyahAsync(Seed seed)
    {
        Guid productId;
        await using (var db = fixture.CreateContext())
        {
            var card = (await CardsAsync(db, seed))[ContentId("Siyah")];
            productId = card.Product.Id;
            var rows = await db.ProductMedia.Where(row => row.ProductId == productId && row.Status == "ACTIVE").ToListAsync();
            var gallery = rows.Where(row => row.VariantId == null).OrderByDescending(row => row.SortOrder).ToList();
            foreach (var (row, index) in gallery.Select((row, index) => (row, index)))
            {
                row.SortOrder = index * 10;
                row.MediaRole = index == 0 ? "ORDERED_PRIMARY" : "ORDERED_GALLERY";
            }
            foreach (var row in rows.Where(row => row.VariantId != null)) row.MediaRole = row.SortOrder == 0 ? "ORDERED_PRIMARY" : "ORDERED_GALLERY";
            var sizeM = card.Variants.Single(row => row.Barcode == Barcode(ColourIndex("Siyah"), 1));
            foreach (var (row, index) in gallery.Take(2).Select((row, index) => (row, index)))
                db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = productId, VariantId = sizeM.Id, FileAssetId = row.FileAssetId, MediaRole = index == 0 ? "ORDERED_PRIMARY" : "ORDERED_GALLERY", SortOrder = index * 10, Status = "ACTIVE" });
            // KATALOG-14 phase D5b: the owner's edit of this colour alone is its pictures (a name is the model's and would
            // reach every colour).
            var product = await db.Products.SingleAsync(row => row.Id == productId);
            product.Version++;
            await db.SaveChangesAsync();
            await CatalogLocalEdits.MarkLinksDirtyAsync(db, seed.TenantId, [productId], CatalogLocalEdits.ProductField, CancellationToken.None);
            await CatalogLocalEdits.MarkLinksDirtyAsync(db, seed.TenantId, [productId], CatalogLocalEdits.MediaField, CancellationToken.None);
            await db.SaveChangesAsync();
        }
        return new(productId, await MediaRowsAsync(seed, onlyProductId: productId));
    }

    // `changedSinceWatermark`: the contents Trendyol's changed-since window (startDate + VARIANT_MODIFIED_DATE) returns;
    // null returns every content whatever the window.
    private sealed class TrendyolCatalogPort(IReadOnlyList<RemoteCatalogProduct> snapshots, IReadOnlySet<string>? changedSinceWatermark = null) : IProductPort
    {
        public int WriteAttempts { get; private set; }
        public List<ProductReadFilter> Filters { get; } = [];

        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken)
        {
            Filters.Add(filter);
            // A single lookup by model code reads that model's contents only (Trendyol's productMainId filter).
            IReadOnlyList<RemoteCatalogProduct> items = string.IsNullOrWhiteSpace(filter.ProductMainId) ? snapshots : [.. snapshots.Where(row => row.ProductMainId == filter.ProductMainId)];
            if (filter.ModifiedAfter is not null && changedSinceWatermark is not null)
                items = [.. items.Where(row => changedSinceWatermark.Contains(row.ExternalProductId))];
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(items, null, false, items.Count)));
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
            WriteAttempts++;
            throw new InvalidOperationException("A product import never writes to Trendyol.");
        }
    }
}
