using System.Text.Json;
using System.Xml.Linq;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Eşleştirmeyi Dene" on a product a marketplace lists no link for (owner, 25 Dec 2026), from the press to the job's answer: one model is
// asked for by its own codes, what Ürün Eşleme would link is linked, and nothing else of the panel or the marketplace changes.
[Collection("postgres-integration")]
public sealed class ModelMatchPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Model = "MZ048";
    private static readonly Guid Owner = Guid.CreateVersion7();

    // Card: S linked and healthy, M and L without a link, XL cut by the owner. Draft: a draft colour card of the model, one size.
    private sealed record Store(Guid TenantId, Guid ConnectionId, string Platform, Guid Card, Dictionary<string, ProductVariant> Of)
    {
        public Guid[] All => [.. Of.Values.Select(variant => variant.Id)];
        public Guid Id(string size) => Of[size].Id;
    }

    private async Task<Store> SeedAsync(string platform, bool linkedSize = true, string status = "ACTIVE")
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"match-{Guid.NewGuid():N}"[..30], DisplayName = "match", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"{Guid.NewGuid():N}", Status = status, ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}" };
        Product Card(string title, ProductStatus cardStatus) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = title, Description = "panel", VatRate = 10m, VatInclusion = "INCLUDED", Status = cardStatus, CreatedAt = now, UpdatedAt = now };
        var (card, draft) = (Card("Siyah Elbise", ProductStatus.Active), Card("Kırmızı Elbise", ProductStatus.Draft));
        ProductVariant Variant(Product of, string colour, string size, string code) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ProductId = of.Id,
            Sku = $"{Model}-{code}",
            SkuNormalized = $"{Model}-{code}",
            Barcode = $"8690048{code}",
            BarcodeNormalized = $"8690048{code}",
            ModelCode = Model,
            OptionSignature = $"Renk: {colour} | Beden: {size}",
            DefaultSalePrice = 450m,
            DefaultListPrice = 500m,
            CreatedAt = now,
            UpdatedAt = now
        };
        var variants = new Dictionary<string, ProductVariant>
        {
            ["S"] = Variant(card, "Siyah", "S", "01"),
            ["M"] = Variant(card, "Siyah", "M", "02"),
            ["L"] = Variant(card, "Siyah", "L", "03"),
            ["XL"] = Variant(card, "Siyah", "XL", "04"),
            ["Draft"] = Variant(draft, "Kırmızı", "M", "05"),
        };
        await using var db = fixture.CreateContext();
        db.AddRange(tenant, connection, card, draft);
        db.AddRange(variants.Values);
        foreach (var variant in variants.Values) db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 5m, Available = 5m });
        MarketplaceVariantLink Link(ProductVariant variant, string? health) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = variant.Sku, ExternalBarcode = variant.Barcode, ExternalSku = variant.Sku, HealthStatus = health, Version = 7 };
        if (linkedSize) db.Add(Link(variants["S"], null));
        db.Add(Link(variants["XL"], MarketplaceVariantLinkHealth.Unlinked));
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, platform, card.Id, variants);
    }

    private static RemoteCatalogVariant Row(ProductVariant variant, string? barcode = null, string? sku = null, bool archived = false, Dictionary<string, string>? options = null) =>
        new(sku ?? variant.Sku, sku ?? variant.Sku, barcode ?? variant.Barcode, Model, options ?? variant.OptionSignature.Split(" | ").Select(part => part.Split(": ")).ToDictionary(part => part[0], part => part[1]), archived, 399m, 480m, 10m, 3m, "TRY", "{}");

    private static RemoteCatalogProduct Listing(string id, string? mainId, params RemoteCatalogVariant[] rows) => new(id, mainId, "Pazaryeri Başlığı", "", null, null, null, null, [], rows, "{}");

    // How each marketplace shows the model: Hepsiburada every size as a product of its own, the others one product.
    private static RemoteCatalogProduct[] Listed(Store store, params string[] sizes) => store.Platform == PlatformCodes.Hepsiburada
        ? [.. sizes.Select(size => Listing(store.Of[size].Sku, null, Row(store.Of[size])))]
        // Trendyol keeps every colour as a product.
        : store.Platform == PlatformCodes.Trendyol && sizes.Contains("Draft") ? [.. Listed(store, [.. sizes.Where(size => size != "Draft")]), Listing("900049", Model, Row(store.Of["Draft"]))]
        : [Listing("900048", store.Platform is PlatformCodes.Pazarama or PlatformCodes.Shopify ? null : Model, [.. sizes.Select(size => Row(store.Of[size]))])];

    private async Task<PriceStockLostLinksLookupView> PressAsync(Store store, params Guid[] variantIds)
    {
        await using var db = fixture.CreateContext();
        var answer = await new LostLinkLookupService(db, fixture.TimeProvider).RequestMatchAsync(store.TenantId, Owner, store.ConnectionId, variantIds.Length == 0 ? store.All : variantIds, "press", CancellationToken.None);
        Assert.True(answer.Succeeded, answer.Error?.Message);
        return answer.Value!;
    }

    private async Task<JobExecutionResult> RunAsync(Store store, Guid jobId, Market market)
    {
        await using var db = fixture.CreateContext();
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
        var result = await new MarketplaceJobProcessor(db, null!, new ProductImportGoldenPostgreSqlTests.RefusingReferences(), market, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider)
            .ProcessAsync(store.TenantId, store.ConnectionId, job.JobType, job.PayloadJson, job.CorrelationId, CancellationToken.None, jobId);
        var status = result.Kind == JobCompletionKind.Succeeded ? JobStatus.Succeeded : JobStatus.Dead;
        await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, status).SetProperty(x => x.CompletedAt, fixture.TimeProvider.GetUtcNow()));
        return result;
    }

    // The press and its job; the job's own sentence.
    private async Task<string> TryAsync(Store store, Market market)
    {
        var view = await PressAsync(store);
        var result = await RunAsync(store, view.JobId!.Value, market);
        Assert.True(result.Kind == JobCompletionKind.Succeeded, $"{result.Kind} {result.ErrorCode} {result.ErrorSummary}");
        return result.ErrorSummary!;
    }

    private async Task<Dictionary<Guid, MarketplaceVariantLink>> LinksAsync(Store store)
    {
        await using var db = fixture.CreateContext();
        return await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == store.TenantId).ToDictionaryAsync(x => x.VariantId);
    }

    // Everything the button must never touch: products, variants, stock, stock movements; and no warning, no job beside its own.
    private async Task<string> PanelAsync(Store store)
    {
        await using var db = fixture.CreateContext();
        return JsonSerializer.Serialize(new
        {
            Cards = await db.Products.AsNoTracking().Where(x => x.TenantId == store.TenantId).OrderBy(x => x.Id).Select(x => new { x.Id, x.Title, x.Status, x.Version }).ToListAsync(),
            Models = await db.ProductModels.AsNoTracking().Where(x => x.TenantId == store.TenantId).OrderBy(x => x.Id).ToListAsync(),
            Variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == store.TenantId).OrderBy(x => x.Id).Select(x => new { x.Id, x.Sku, x.Barcode, x.DefaultSalePrice, x.DefaultListPrice, x.OptionSignature, x.Version }).ToListAsync(),
            Stock = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == store.TenantId).OrderBy(x => x.Id).Select(x => new { x.VariantId, x.OnHand, x.Available, x.ProjectionVersion }).ToListAsync(),
            Issues = await db.OperationalIssues.AsNoTracking().CountAsync(x => x.TenantId == store.TenantId),
            OtherJobs = await db.IntegrationJobs.AsNoTracking().CountAsync(x => x.TenantId == store.TenantId && x.JobType != MarketplaceJobTypes.ListingLookup)
        });
    }

    [PostgreSqlTheory]
    [InlineData(PlatformCodes.Trendyol, "Trendyol'da")]
    [InlineData(PlatformCodes.Hepsiburada, "Hepsiburada'da")]
    [InlineData(PlatformCodes.N11, "N11'de")]
    [InlineData(PlatformCodes.Pazarama, "Pazarama'da")]
    [InlineData(PlatformCodes.PttAvm, "PttAVM'de")]
    [InlineData(PlatformCodes.Shopify, "Shopify'da")]
    public async Task OnlyTheUnmatchedVariantsAreLinked_AndNothingElseChanges(string platform, string there)
    {
        var store = await SeedAsync(platform);
        var (panel, before) = (await PanelAsync(store), await LinksAsync(store));
        // Listed there: everything but L.
        var market = new Market(platform, Listed(store, "S", "M", "XL", "Draft"));

        var view = await PressAsync(store);
        Assert.Equal((2, 0, 3), (view.Asked, view.AskedRecently, view.NotAskable));
        var result = await RunAsync(store, view.JobId!.Value, market);

        Assert.Equal((JobCompletionKind.Succeeded, $"Eşleştirme denendi: 1 varyant bağlandı, 1 varyant {there} {(platform == PlatformCodes.Hepsiburada ? "bu stok koduyla " : "")}bulunamadı."), (result.Kind, result.ErrorSummary));
        // The variant linked here has its offer, S (linked before, without one) stays as it was.
        await using (var offers = fixture.CreateContext()) Assert.Equal([store.Id("M")], await offers.ChannelOffers.Where(x => x.TenantId == store.TenantId).Select(x => x.VariantId).ToListAsync());
        var links = await LinksAsync(store);
        Assert.Equal(new HashSet<Guid> { store.Id("S"), store.Id("M"), store.Id("XL") }, links.Keys.ToHashSet());
        Assert.Equal(JsonSerializer.Serialize(before[store.Id("S")]), JsonSerializer.Serialize(links[store.Id("S")]));
        Assert.Equal(JsonSerializer.Serialize(before[store.Id("XL")]), JsonSerializer.Serialize(links[store.Id("XL")]));
        Assert.Equal(store.Of["M"].Sku, links[store.Id("M")].ExternalId);
        Assert.Equal(panel, await PanelAsync(store));
        // Never the whole catalog.
        Assert.DoesNotContain(market.Filters, filter => filter is { Barcode: null, Sku: null, ProductMainId: null, Barcodes: null });

        // Pressed again at once: L waits its quarter of an hour, M has its link.
        var again = await PressAsync(store);
        Assert.Equal((null, 0, 1, 4), (again.JobId, again.Asked, again.AskedRecently, again.NotAskable));
        Assert.True(again.NextAt > fixture.TimeProvider.GetUtcNow());
    }

    [PostgreSqlTheory]
    [InlineData(PlatformCodes.Trendyol, "Trendyol'da")]
    [InlineData(PlatformCodes.Hepsiburada, "Hepsiburada'da")]
    [InlineData(PlatformCodes.N11, "N11'de")]
    [InlineData(PlatformCodes.Pazarama, "Pazarama'da")]
    [InlineData(PlatformCodes.PttAvm, "PttAVM'de")]
    [InlineData(PlatformCodes.Shopify, "Shopify'da")]
    public async Task AModelTheMarketplaceDoesNotHold_SaysSo(string platform, string there)
    {
        var store = await SeedAsync(platform);
        var panel = await PanelAsync(store);
        Assert.Equal($"Eşleştirme denendi: {there} bu ürün {(platform == PlatformCodes.Hepsiburada ? "stok koduyla " : "")}bulunamadı.", await TryAsync(store, new Market(platform, [])));
        Assert.Equal((2, panel), ((await LinksAsync(store)).Count, await PanelAsync(store)));
    }

    // One code on two panel variants names neither (n11, Pazarama and PTT AVM: a barcode that is another variant's stock code; Shopify: the
    // model code as a stock code).
    [PostgreSqlTheory]
    [InlineData(PlatformCodes.N11)]
    [InlineData(PlatformCodes.Pazarama)]
    [InlineData(PlatformCodes.PttAvm)]
    [InlineData(PlatformCodes.Shopify)]
    public async Task ACodeTwoVariantsHold_IsUnclear(string platform)
    {
        var store = await SeedAsync(platform);
        await using (var db = fixture.CreateContext())
            await db.ProductVariants.Where(x => x.Id == store.Id("L")).ExecuteUpdateAsync(set => set.SetProperty(x => x.Sku, store.Of["M"].Barcode).SetProperty(x => x.SkuNormalized, store.Of["M"].Barcode));
        var row = platform == PlatformCodes.Shopify ? Row(store.Of["M"], "", Model) : Row(store.Of["M"], sku: store.Of["M"].Barcode);
        var answer = await TryAsync(store, new Market(platform, [Listing("900048", platform is PlatformCodes.Pazarama or PlatformCodes.Shopify ? null : Model, row)]));

        Assert.StartsWith("Eşleştirme denendi: 0 varyant bağlandı, 2 varyant bağlanmadı. Nedeni: ", answer, StringComparison.Ordinal);
        Assert.Equal(2, (await LinksAsync(store)).Count);
    }

    // A model Trendyol lists with a size the panel has not under another barcode: said, never guessed.
    [PostgreSqlFact]
    public async Task ASizeThatDoesNotFit_IsUnclear()
    {
        var store = await SeedAsync(PlatformCodes.Trendyol);
        var answer = await TryAsync(store, new Market(store.Platform, [Listing("900048", Model, Row(store.Of["M"], "8690000001", "BASKA-KOD", options: new() { ["Renk"] = "Siyah", ["Beden"] = "5XL" }))]));
        Assert.Equal("Eşleştirme denendi: 0 varyant bağlandı, 2 varyant bağlanmadı. Nedeni: MZ048-02, MZ048-03: model pazaryerinde var, rengi ya da bedeni eşleşmedi.", answer);
    }

    // Owner, 25 Dec 2026 ("Evet, açsın"): the link comes with its offer, as "Eksik Teklifleri Aç" opens it: the panel price, counted as sent.
    // Nothing is queued and nothing is due until the stock changes; then the usual build carries it.
    [PostgreSqlTheory]
    [InlineData(PlatformCodes.Trendyol)]
    [InlineData(PlatformCodes.Hepsiburada)]
    [InlineData(PlatformCodes.Shopify)]
    public async Task ALinkedVariant_GetsItsOffer_CountedAsSent_AndGoesWithTheNextStockChange(string platform)
    {
        var store = await SeedAsync(platform);
        // Hepsiburada gives each listing its own hbSku, which its price and stock write names.
        var listed = Listed(store, "M", "L");
        if (platform == PlatformCodes.Hepsiburada) listed = [.. listed.Select(item => item with { Variants = [.. item.Variants.Select(row => row with { ExternalVariantId = $"HBCV0000{row.Barcode}" })] })];
        await TryAsync(store, new Market(platform, listed));

        await using var db = fixture.CreateContext();
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == store.TenantId).ToListAsync();
        Assert.Equal(new HashSet<Guid> { store.Id("M"), store.Id("L") }, offers.Select(x => x.VariantId).ToHashSet());
        Assert.All(offers, offer => Assert.Equal(("ACTIVE", true, 450m, PriceInventoryComposer.CurrentPriceHash(platform, offer), null), (offer.Status, offer.FollowsPanelPrice, offer.SalePrice, offer.LastPriceHash, offer.LastSentCode)));
        Assert.Equal(Owner, (await db.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == store.TenantId && x.Action == PanelPriceOffers.AuditAction)).ActorUserId);
        Assert.Equal(0, await db.IntegrationJobs.CountAsync(x => x.TenantId == store.TenantId && x.JobType != MarketplaceJobTypes.ListingLookup));
        var build = await new PriceInventoryComposer(db).BuildAsync(store.TenantId, store.ConnectionId, new() { Automatic = true, HoldFirstPrices = true }, CancellationToken.None);
        Assert.False(build.Succeeded && build.Value!.Lines.Count > 0);

        await db.InventoryItems.Where(x => x.VariantId == store.Id("M")).ExecuteUpdateAsync(set => set.SetProperty(x => x.Available, 4m).SetProperty(x => x.OnHand, 4m).SetProperty(x => x.ProjectionVersion, x => x.ProjectionVersion + 1));
        build = await new PriceInventoryComposer(db).BuildAsync(store.TenantId, store.ConnectionId, new() { Automatic = true }, CancellationToken.None);
        Assert.True(build.Succeeded, build.Error?.Message);
        var line = Assert.Single(build.Value!.Lines);
        Assert.Equal((store.Id("M"), 4m, 450m), (line.VariantId, line.Quantity, line.SalePrice));
    }

    // An offer that is there (Özel Fiyat among them) stays as it is.
    [PostgreSqlFact]
    public async Task AnOfferThatIsThere_IsLeftAsItIs()
    {
        var store = await SeedAsync(PlatformCodes.Trendyol);
        await using (var db = fixture.CreateContext())
        {
            db.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = store.ConnectionId, VariantId = store.Id("M"), ListPrice = 333m, SalePrice = 299m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", FollowsPanelPrice = false, PriceVersion = 3, Version = 7 });
            await db.SaveChangesAsync();
        }
        async Task<string> OfferAsync() { await using var db = fixture.CreateContext(); return JsonSerializer.Serialize(await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.VariantId == store.Id("M"))); }
        var before = await OfferAsync();
        Assert.Equal("Eşleştirme denendi: 2 varyant bağlandı.", await TryAsync(store, new Market(store.Platform, Listed(store, "M", "L"))));
        Assert.Equal(before, await OfferAsync());
    }

    // Without a panel price, or without the model's VAT, the link stays and the answer names the variant and why.
    [PostgreSqlTheory]
    [InlineData(PlatformCodes.Trendyol, false, "MZ048-02: panelde satış fiyatı yok")]
    [InlineData(PlatformCodes.Hepsiburada, true, "MZ048-02: KDV oranı boş")]
    [InlineData(PlatformCodes.Shopify, false, "MZ048-02: panelde satış fiyatı yok")]
    public async Task AVariantWhoseOfferCannotOpen_IsLinked_AndSaid(string platform, bool vat, string reason)
    {
        var store = await SeedAsync(platform);
        await using (var db = fixture.CreateContext())
        {
            if (vat) await db.ProductModels.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.VatRate, (decimal?)null));
            else await db.ProductVariants.Where(x => x.Id == store.Id("M")).ExecuteUpdateAsync(set => set.SetProperty(x => x.DefaultSalePrice, (decimal?)null));
        }
        var answer = await TryAsync(store, new Market(platform, Listed(store, "M")));
        Assert.EndsWith($" 1 varyantın teklifi açılamadı, stok ve fiyat gitmez: {reason}. Düzeltip Entegrasyonlar'da Otomatik Dış Yazmalar altındaki Eksik Teklifleri Aç'a bas.", answer, StringComparison.Ordinal);
        Assert.Contains(store.Id("M"), (await LinksAsync(store)).Keys);
        await using var check = fixture.CreateContext();
        Assert.Equal(0, await check.ChannelOffers.CountAsync(x => x.TenantId == store.TenantId));
    }

    // Hepsiburada lists every size as a product (owner's report, 25 Dec 2026: 751 of 940 linked cards have no product link): every size is
    // linked by its own code, with the read's productId shared, given apart or missing, and beside a product link of another id.
    [PostgreSqlTheory]
    [InlineData("shared", false)]
    [InlineData("apart", false)]
    [InlineData("missing", false)]
    [InlineData("shared", true)]
    [InlineData("missing", true)]
    public async Task Hepsiburada_EverySizeOfACard_IsLinkedByItsOwnCode(string productId, bool productLink)
    {
        var store = await SeedAsync(PlatformCodes.Hepsiburada);
        var sizes = new List<ProductVariant> { store.Of["M"], store.Of["L"] };
        await using (var db = fixture.CreateContext())
        {
            for (var size = 6; size <= 11; size++)
                sizes.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ProductId = store.Card, Sku = $"{Model}-{size:00}", SkuNormalized = $"{Model}-{size:00}", Barcode = $"8690048{size:00}", BarcodeNormalized = $"8690048{size:00}", ModelCode = Model, OptionSignature = $"Renk: Siyah | Beden: {size}", DefaultSalePrice = 450m, CreatedAt = fixture.Now, UpdatedAt = fixture.Now });
            db.AddRange(sizes.Skip(2));
            if (productLink) db.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = store.ConnectionId, ProductId = store.Card, ExternalId = "ESKI-URUN", SyncStatus = "SYNCED", Version = 5 });
            await db.SaveChangesAsync();
        }
        RemoteCatalogProduct[] listed = [.. sizes.Select(size => Listing(productId switch { "shared" => "P-1", "apart" => $"P-{size.Sku}", _ => size.Sku }, productId == "missing" ? null : "P-1",
            Row(size, barcode: "") with { ExternalVariantId = $"HBCV{size.Sku}", ModelCode = size.Sku }))];
        var view = await PressAsync(store, [.. sizes.Select(size => size.Id)]);
        var result = await RunAsync(store, view.JobId!.Value, new Market(store.Platform, listed));

        Assert.Equal("Eşleştirme denendi: 8 varyant bağlandı.", result.ErrorSummary);
        var links = await LinksAsync(store);
        Assert.All(sizes, size => Assert.Equal($"HBCV{size.Sku}", links[size.Id].ExternalId));
        await using var check = fixture.CreateContext();
        var products = await check.MarketplaceProductLinks.AsNoTracking().Where(x => x.TenantId == store.TenantId).Select(x => new { x.ExternalId, x.Version }).ToListAsync();
        Assert.Equal(productLink ? ["ESKI-URUN 5"] : Array.Empty<string>(), products.Select(x => $"{x.ExternalId} {x.Version}"));
    }

    // Under a shared productId another card's size comes with the answer: only the asked variant is linked, and never by colour and size.
    [PostgreSqlFact]
    public async Task Hepsiburada_AListingWithAnotherCode_IsNotTakenByColourAndSize()
    {
        var store = await SeedAsync(PlatformCodes.Hepsiburada);
        // M's stock code comes with a row of the same product that is L by colour and size but carries a code the panel has not.
        var market = new Market(store.Platform, [Listing("P-1", "P-1", Row(store.Of["M"]), Row(store.Of["L"], "8690000009", "BASKA-KOD"))]);
        Assert.Equal("Eşleştirme denendi: 1 varyant bağlandı, 1 varyant Hepsiburada'da bu stok koduyla bulunamadı.", await TryAsync(store, market));
        Assert.DoesNotContain(store.Id("L"), (await LinksAsync(store)).Keys);
    }

    // Trendyol keeps copies of a size under other barcodes, some archived, even under one variant id (live, 9 Dec 2026).
    [PostgreSqlTheory]
    [InlineData(PlatformCodes.Trendyol)]
    [InlineData(PlatformCodes.N11)]
    [InlineData(PlatformCodes.Pazarama)]
    [InlineData(PlatformCodes.Shopify)]
    [InlineData(PlatformCodes.Hepsiburada)]
    public async Task AnArchivedListing_IsNotLinked_AndIsSaid(string platform)
    {
        var store = await SeedAsync(platform);
        var own = Row(store.Of["M"], archived: true);
        var copy = Row(store.Of["M"], "8690000077", "KOPYA-01", archived: true);
        var market = new Market(platform, [Listing("900048", platform == PlatformCodes.Trendyol || platform == PlatformCodes.N11 ? Model : null, copy, own)]);
        Assert.Equal("Eşleştirme denendi: 0 varyant bağlandı, 1 varyant " + NoticeTurkish.Locative(ListingVerificationPolicy.PlatformName(platform)) + (platform == PlatformCodes.Hepsiburada ? " bu stok koduyla" : "") + " bulunamadı, 1 varyant bağlanmadı. Nedeni: MZ048-02: pazaryerindeki ilanı arşivde, kapalı, onayda ya da taslak.", await TryAsync(store, market));
        Assert.Equal(2, (await LinksAsync(store)).Count);
    }

    [PostgreSqlFact]
    public async Task ADraftListing_IsNotLinked()
    {
        var store = await SeedAsync(PlatformCodes.Shopify);
        var answer = await TryAsync(store, new Market(store.Platform, [Listing("900048", null, Row(store.Of["M"])) with { IsDraft = true }]));
        Assert.Contains("arşivde, kapalı, onayda ya da taslak", answer, StringComparison.Ordinal);
        Assert.Equal(2, (await LinksAsync(store)).Count);
    }

    // The own barcode wins whatever comes first: in one listing, under one variant id, and in a listing of another model code read later.
    [PostgreSqlTheory]
    [InlineData("listing")]
    [InlineData("variant id")]
    [InlineData("later")]
    public async Task TheVariantsOwnBarcode_WinsOverACopyOfItsColourAndSize(string shape)
    {
        var store = await SeedAsync(PlatformCodes.Trendyol);
        var own = Row(store.Of["M"]) with { ExternalVariantId = "OWN" };
        var copy = Row(store.Of["M"], "8690000077", "KOPYA-01") with { ExternalVariantId = shape == "variant id" ? "OWN" : "COPY" };
        RemoteCatalogProduct[] listed = shape switch
        {
            "variant id" => [Listing("900048", Model, own, copy)],
            "listing" => [Listing("900048", Model, copy, own)],
            _ => [Listing("900048", Model, copy), Listing("900077", "ESKI", own with { ModelCode = "ESKI" })]
        };
        await TryAsync(store, new Market(store.Platform, listed));
        var link = (await LinksAsync(store))[store.Id("M")];
        Assert.Equal(("OWN", store.Of["M"].Barcode), (link.ExternalId, link.ExternalBarcode));
    }

    // An attempt that saved some links and then failed: the next one tells them too.
    [PostgreSqlFact]
    public async Task ARepeatedAttempt_CountsWhatTheFirstLinked()
    {
        var store = await SeedAsync(PlatformCodes.N11);
        var view = await PressAsync(store);
        await using (var db = fixture.CreateContext())
        {
            db.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = store.ConnectionId, VariantId = store.Id("L"), ExternalId = store.Of["L"].Sku, Version = 1 });
            await db.SaveChangesAsync();
        }
        var result = await RunAsync(store, view.JobId!.Value, new Market(store.Platform, Listed(store, "M")));
        Assert.StartsWith("Eşleştirme denendi: 2 varyant bağlandı.", result.ErrorSummary, StringComparison.Ordinal);
    }

    // Linked by another path while the job waited: its offer is not this job's to open, and the answer says so.
    [PostgreSqlFact]
    public async Task AVariantLinkedMeanwhile_IsToldAsSuch()
    {
        var store = await SeedAsync(PlatformCodes.Trendyol);
        var view = await PressAsync(store);
        await using (var db = fixture.CreateContext())
        {
            db.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = store.ConnectionId, VariantId = store.Id("L"), ExternalId = store.Of["L"].Sku, Version = 1 });
            await db.SaveChangesAsync();
        }
        var result = await RunAsync(store, view.JobId!.Value, new Market(store.Platform, Listed(store, "M")));
        Assert.StartsWith("Eşleştirme denendi: 2 varyant bağlandı. 1 varyantın teklifi açılamadı, stok ve fiyat gitmez: MZ048-03: bu sırada başka bir işlemle bağlandı.", result.ErrorSummary, StringComparison.Ordinal);
    }

    // The list names a second product under the barcode, but asking for that product answers nothing.
    [PostgreSqlFact]
    public async Task PttAvm_ASecondProductThatDoesNotAnswer_StillMakesTheBarcodeUnclear()
    {
        var store = await SeedAsync(PlatformCodes.PttAvm);
        var market = new Market(store.Platform, Listed(store, "M")) { HeldElsewhere = store.Of["M"].Barcode };
        Assert.Contains("PttAVM'de birden çok seçenekte var", await TryAsync(store, market), StringComparison.Ordinal);
        Assert.Equal(2, (await LinksAsync(store)).Count);
    }

    // The productMainId question is not in n11's documents: an answer it did not narrow is not taken, the stock codes are asked instead.
    [PostgreSqlFact]
    public async Task N11_AnswerToTheModelQuestionThatIsNotTheModel_IsLeft()
    {
        var store = await SeedAsync(PlatformCodes.N11);
        var market = new Market(store.Platform, [Listing("OTHER", "BASKA", Row(store.Of["M"], "8690000000", "BASKA-01") with { ModelCode = "BASKA" }), .. Listed(store, "M")]) { IgnoresTheModel = true };
        Assert.Equal("Eşleştirme denendi: 1 varyant bağlandı, 1 varyant N11'de bulunamadı.", await TryAsync(store, market));
        Assert.Contains(market.Filters, filter => filter.Barcode == store.Of["M"].Sku || filter.Barcode == store.Of["M"].Barcode);
        Assert.Equal(store.Of["M"].Sku, (await LinksAsync(store))[store.Id("M")].ExternalId);
    }

    // Pazarama answers one barcode a read: whether the group is one panel card is decided over the group's linked sizes too.
    [PostgreSqlFact]
    public async Task Pazarama_AGroupOverTwoCards_IsLinkedWithoutAProductLink()
    {
        var store = await SeedAsync(PlatformCodes.Pazarama);
        await using (var db = fixture.CreateContext())
        {
            var other = new Product { Id = Guid.CreateVersion7(), TenantId = store.TenantId, Title = "Mavi Elbise", Description = "panel", VatRate = 10m, VatInclusion = "INCLUDED", Status = ProductStatus.Active, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
            db.Add(other);
            await db.SaveChangesAsync();
            await db.ProductVariants.Where(x => x.Id == store.Id("L")).ExecuteUpdateAsync(set => set.SetProperty(x => x.ProductId, other.Id));
        }
        var market = new Market(store.Platform, Listed(store, "M", "L"));
        // Only M is asked for; L (without a link) belongs to another card of the same group.
        var view = await PressAsync(store, store.Id("M"));
        await RunAsync(store, view.JobId!.Value, market);

        await using var check = fixture.CreateContext();
        Assert.False(await check.MarketplaceProductLinks.AnyAsync(x => x.TenantId == store.TenantId));
        Assert.Equal(new HashSet<Guid> { store.Id("S"), store.Id("M"), store.Id("XL") }, (await LinksAsync(store)).Keys.ToHashSet());
    }

    // PTT AVM: its own colour name kept on the link, the offer opened unsent, a product closed there opened paused and said so.
    [PostgreSqlTheory]
    [InlineData(false, "ACTIVE", "")]
    [InlineData(true, "INACTIVE", " 1 varyantın teklifi kapalı; stok ve fiyatı kendiliğinden gönderilmez.")]
    public async Task PttAvm_TheMappingsOwnRulesHold(bool closed, string offerStatus, string told)
    {
        var store = await SeedAsync(PlatformCodes.PttAvm);
        var market = new Market(store.Platform, [Listing("900048", Model, Row(store.Of["M"], archived: closed, options: new() { ["Varyant"] = "Kara / M" }))]);
        Assert.Equal($"Eşleştirme denendi: 1 varyant bağlandı, 1 varyant PttAVM'de bulunamadı.{told}", await TryAsync(store, market));

        Assert.Equal("Renk: Kara | Beden: M", (await LinksAsync(store))[store.Id("M")].ExternalOptionSignature);
        await using var db = fixture.CreateContext();
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == store.TenantId);
        Assert.Equal((offerStatus, 450m, (string?)null, (long?)null), (offer.Status, offer.SalePrice, offer.LastPriceHash, offer.LastStockProjectionVersion));
    }

    // A barcode PTT AVM also lists under another product names no single variant, though the model's own read cannot show it.
    [PostgreSqlFact]
    public async Task PttAvm_ABarcodeListedUnderTwoProducts_IsNotLinked()
    {
        var store = await SeedAsync(PlatformCodes.PttAvm);
        var market = new Market(store.Platform, [Listing("900048", Model, Row(store.Of["M"])), Listing("900099", "ESKI-MODEL", Row(store.Of["M"]) with { ModelCode = "ESKI-MODEL" })]);
        var answer = await TryAsync(store, market);
        Assert.Contains("1 varyant bağlanmadı", answer, StringComparison.Ordinal);
        Assert.Contains("PttAVM'de birden çok seçenekte var", answer, StringComparison.Ordinal);
        Assert.Equal(2, (await LinksAsync(store)).Count);
    }

    // A read that fails links nothing, says nothing was found or missing, and lets the owner press again at once.
    [PostgreSqlTheory]
    [InlineData(PlatformCodes.PttAvm)]
    [InlineData(PlatformCodes.N11)]
    public async Task AFailedRead_LinksNothing_AndHoldsNobodyBack(string platform)
    {
        var store = await SeedAsync(platform);
        var first = await PressAsync(store);
        var result = await RunAsync(store, first.JobId!.Value, new Market(platform, Listed(store, "M")) { Error = new(AdapterErrorClass.Validation, "REFUSED", "okunamadı", 400, null, null) });
        Assert.NotEqual(JobCompletionKind.Succeeded, result.Kind);
        Assert.Equal(2, (await LinksAsync(store)).Count);
        var second = await PressAsync(store);
        Assert.Equal((2, 0), (second.Asked, second.AskedRecently));
        Assert.NotEqual(first.JobId, second.JobId);
        // While it is open, a repeat answers with the same job.
        Assert.Equal(second.JobId, (await PressAsync(store)).JobId);
    }

    [PostgreSqlFact]
    public async Task ADraftCard_AndAClosedConnection_AskNothing()
    {
        var store = await SeedAsync(PlatformCodes.N11);
        var draft = await PressAsync(store, store.Id("Draft"));
        Assert.Equal((null, 0, 1), (draft.JobId, draft.Asked, draft.NotAskable));
        var closed = await SeedAsync(PlatformCodes.N11, status: "DRAFT");
        await using var db = fixture.CreateContext();
        var answer = await new LostLinkLookupService(db, fixture.TimeProvider).RequestMatchAsync(closed.TenantId, Owner, closed.ConnectionId, closed.All, "press", CancellationToken.None);
        Assert.Equal(("ACTIVE_CONNECTION_REQUIRED", 409), (answer.Error!.Code, answer.Error.Status));
    }

    [Fact]
    public void AStockCodeAlone_IsOneQuestion()
    {
        var filter = new ProductReadFilter(null, Sku: " MZ048-02 ");
        Assert.Equal(new string?[] { "merchantSkuList=MZ048-02" }, HepsiburadaListingWalk.Lookup(filter).Queries);
        Assert.Equal(3, HepsiburadaListingWalk.Lookup(new(null, Barcode: "MZ048-02")).Queries.Length);
        Assert.Equal(new string?[] { null }, HepsiburadaListingWalk.Lookup(new(null)).Queries);
        Assert.False(HepsiburadaListingWalk.Covers(filter));
        Assert.True(ShopifyHttpClient.TryBuildProductQuery(null!, filter, out var query, out _));
        Assert.Equal("sku:MZ048-02", query);
    }

    [Fact]
    public void ThePttAvmProductsThatHoldABarcode_AreNamedByTheVariantList()
    {
        static XElement Variant(string barcode) => new("Variant", new XElement("Variant1Deger", "Siyah"), new XElement("VariantBarkod", barcode));
        var list = new Dictionary<string, IReadOnlyList<XElement>> { ["MZ048"] = [Variant("869004802"), Variant("869004803")], ["ESKI"] = [Variant("869004802")], ["MZ050"] = [Variant("869005001")] };
        Assert.Equal(["MZ048", "ESKI"], PttAvmProductMapper.ProductsHolding(list, ["869004802"])["869004802"]);
        Assert.Empty(PttAvmProductMapper.ProductsHolding(list, ["869009999"])["869009999"]);
    }

    // A marketplace that answers a question by a code from its listings, as each adapter does, and refuses every write and any read of
    // the whole catalog.
    private sealed class Market(string platform, IReadOnlyList<RemoteCatalogProduct> listed) : IProductPort, IListingCodeCheckPort
    {
        public List<ProductReadFilter> Filters { get; } = [];
        public bool IgnoresTheModel { get; init; }
        public AdapterError? Error { get; init; }
        // A barcode the variant list also names under a product that does not answer.
        public string? HeldElsewhere { get; init; }

        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken)
        {
            Filters.Add(filter);
            if (Error is not null) return Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Failure(Error));
            static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.Ordinal);
            IEnumerable<RemoteCatalogProduct> items = filter switch
            {
                { ProductMainId: { } model } => listed.Where(item => IgnoresTheModel && item.ExternalProductId == "OTHER" || !IgnoresTheModel && Same(item.ProductMainId, model)),
                { Barcodes: { } codes } => listed.Where(item => item.Variants.Any(variant => codes.Contains(variant.Barcode))),
                { Sku: { } sku } => listed.Where(item => item.Variants.Any(variant => Same(variant.Sku, sku))),
                // Pazarama answers the one variant asked for; n11 by the stock code; PTT AVM by the product's own barcode.
                { Barcode: { } code } when platform == PlatformCodes.Pazarama => listed.Where(item => item.Variants.Any(variant => Same(variant.Barcode, code))).Select(item => item with { Variants = [.. item.Variants.Where(variant => Same(variant.Barcode, code))] }),
                { Barcode: { } code } when platform == PlatformCodes.N11 => listed.Where(item => item.Variants.Any(variant => Same(variant.Sku, code))),
                { Barcode: { } code } when platform == PlatformCodes.PttAvm => listed.Where(item => Same(item.ProductMainId, code)),
                { Barcode: { } code } => listed.Where(item => item.Variants.Any(variant => Same(variant.Barcode, code))),
                _ => throw new InvalidOperationException("The whole catalog is never read for one product.")
            };
            var found = items.ToList();
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(found, null, false, found.Count)));
        }

        public Task<AdapterResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>> ProductsHoldingAsync(AdapterContext context, IReadOnlyList<string> barcodes, CancellationToken cancellationToken) =>
            Task.FromResult(Error is not null ? AdapterResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>.Failure(Error)
                : AdapterResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>.Success(barcodes.ToDictionary(code => code, IReadOnlyList<string> (code) =>
                    [.. listed.Where(item => item.Variants.Any(variant => variant.Barcode == code)).Select(item => item.ProductMainId!), .. code == HeldElsewhere ? ["KAYIP"] : Array.Empty<string>()])));

        public Task<AdapterResult<bool?>> HoldsCodeAsync(AdapterContext context, string code, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
