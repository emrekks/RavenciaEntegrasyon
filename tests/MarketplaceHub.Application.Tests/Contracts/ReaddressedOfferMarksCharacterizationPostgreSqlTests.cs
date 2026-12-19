using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// ARC-002 (big job 7, phase F5a, 19 Dec 2026): K-3 moved from a SaveChanges step to the writer. A writer that re-addresses a variant
// link calls ChannelOfferSendMarks.SettleAsync right before its save; the save's ReaddressedOfferMarksCheck only checks that it did
// and, until phase F5b, settles a link no writer did exactly as the old step did. This pins that the move changes nothing:
//   - the same unit of work saved with the writer's call and without it (the old step's own code, now the fallback) leaves the same
//     offers, every mark and version, for every shape of K-3;
//   - a link changed again after its writer settled it, or in a later unit of the same context, is settled by the save as before;
//   - the writers moved in this phase (the Hepsiburada re-key, a full product import) save through the call, never the fallback.
[Collection("postgres-integration")]
public sealed class ReaddressedOfferMarksCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset SentAt = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    // Everything K-3 touches on an offer, and its version.
    private sealed record Marks(string? LastPriceHash, long? LastStockProjectionVersion, string? LastSentCode, decimal? LastSentQuantity,
        decimal? LastSentSalePrice, decimal? LastSentListPrice, DateTimeOffset? LastSentAt, long Version);

    // One variant per shape of K-3, each with one Hepsiburada link (movedTo has none) and one sent offer.
    private static readonly string[] Roles =
    [
        "rekeyed",        // another marketplace id: unsent
        "moved",          // the link moves to movedTo: both offers unsent
        "movedTo",
        "barcodeChanged", // a held barcode changes: unsent
        "skuChanged",     // a held stock code changes: unsent
        "healthOnly",     // only its seen time: kept
        "placeholder",    // a "listing:" placeholder takes the marketplace's id: kept
        "firstCode",      // a barcode recorded for the first time: kept
        "seeded",         // re-keyed, and the same unit writes other marks: its own marks kept
        "seededSame",     // re-keyed, and the same unit writes the stored marks again (no change for the tracker): unsent
        "deleted",        // the link is removed (second unit): unsent
        "untouched",      // nothing: kept
    ];

    private sealed record World(Tenant Tenant, PlatformConnection Connection, Dictionary<string, Guid> Variants);

    private async Task<World> SeedAsync(string label)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"f5-{label}-{Guid.NewGuid():N}"[..30], DisplayName = $"f5 {label}", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.Hepsiburada, Environment = "PRODUCTION", DisplayName = $"f5 {label}", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"F5 {label}", Description = "f5", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variants = Roles.Select((role, index) => new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ProductId = product.Id,
            Sku = $"F5-{index:D2}",
            SkuNormalized = $"F5-{index:D2}",
            Barcode = $"86900077{index:D5}",
            BarcodeNormalized = $"86900077{index:D5}",
            ModelCode = "F5-MODEL",
            OptionSignature = $"F5-{index:D2}",
            CreatedAt = now,
            UpdatedAt = now
        }).ToArray();
        var byRole = Roles.Select((role, index) => (role, variants[index].Id)).ToDictionary(x => x.role, x => x.Id, StringComparer.Ordinal);
        MarketplaceVariantLink Link(string role, string externalId, string? barcode = null, string? sku = null) =>
            new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = byRole[role], ExternalId = externalId, ExternalBarcode = barcode, ExternalSku = sku, Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Products.Add(product);
        db.ProductVariants.AddRange(variants);
        db.MarketplaceVariantLinks.AddRange(
            Link("rekeyed", "HBCV00F5REKEY"), Link("moved", "HBCV00F5MOVED"), Link("barcodeChanged", "HBCV00F5BARC", barcode: "8690007799001"),
            Link("skuChanged", "HBCV00F5SKU", sku: "F5-MERCHANT"), Link("healthOnly", "HBCV00F5HEALTH", barcode: "8690007799002"),
            Link("placeholder", MarketplaceVariantLinkHealth.ListingPlaceholderPrefix + "F5-06"), Link("firstCode", "HBCV00F5FIRST"),
            Link("seeded", "HBCV00F5SEED"), Link("seededSame", "HBCV00F5SAME"), Link("deleted", "HBCV00F5DEL"), Link("untouched", "HBCV00F5KEEP"));
        db.ChannelOffers.AddRange(variants.Select(variant => new ChannelOffer
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            VariantId = variant.Id,
            ListPrice = 150m,
            SalePrice = 120m,
            Currency = "TRY",
            VatRate = 20m,
            VatInclusion = "INCLUDED",
            RoundingMode = "HALF_EVEN",
            Status = "ACTIVE",
            LastPriceHash = "SENT",
            LastStockProjectionVersion = 4,
            LastSentCode = $"sent-{variant.Sku}",
            LastSentQuantity = 3m,
            LastSentSalePrice = 120m,
            LastSentListPrice = 150m,
            LastSentAt = SentAt,
            Version = 1
        }));
        await db.SaveChangesAsync();
        return new World(tenant, connection, byRole);
    }

    private async Task<Dictionary<string, Marks>> MarksAsync(World world)
    {
        await using var db = fixture.CreateContext();
        var rows = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id).ToDictionaryAsync(x => x.VariantId);
        return world.Variants.ToDictionary(x => x.Key, x =>
        {
            var o = rows[x.Value];
            return new Marks(o.LastPriceHash, o.LastStockProjectionVersion, o.LastSentCode, o.LastSentQuantity, o.LastSentSalePrice, o.LastSentListPrice, o.LastSentAt, o.Version);
        }, StringComparer.Ordinal);
    }

    // The unit of work of every shape, then the removal in a second one; settle: the writer's call right before each save (phase
    // F5a), else the save's fallback (the old step's code). Returns the saves that fell back.
    private async Task<int> RunAsync(World world, bool settle)
    {
        var fallbacks = 0;
        await using (var db = fixture.CreateContext())
        {
            var links = await db.MarketplaceVariantLinks.Where(x => x.TenantId == world.Tenant.Id).ToDictionaryAsync(x => x.VariantId);
            MarketplaceVariantLink Link(string role) => links[world.Variants[role]];
            Link("rekeyed").ExternalId = "HBCV00F5REKEY2";
            Link("moved").VariantId = world.Variants["movedTo"];
            Link("barcodeChanged").ExternalBarcode = "8690007799009";
            Link("skuChanged").ExternalSku = "F5-MERCHANT-2";
            Link("healthOnly").LastSeenAt = fixture.Now;
            Link("placeholder").ExternalId = "HBCV00F5PLACE";
            Link("firstCode").ExternalBarcode = "8690007799010";
            Link("seeded").ExternalId = "HBCV00F5SEED2";
            Link("seededSame").ExternalId = "HBCV00F5SAME2";
            var seeded = await db.ChannelOffers.SingleAsync(x => x.TenantId == world.Tenant.Id && x.VariantId == world.Variants["seeded"]);
            seeded.LastPriceHash = "SEEDED";
            seeded.LastStockProjectionVersion = 5;
            var seededSame = await db.ChannelOffers.SingleAsync(x => x.TenantId == world.Tenant.Id && x.VariantId == world.Variants["seededSame"]);
            seededSame.LastPriceHash = "SENT";
            seededSame.LastStockProjectionVersion = 4;
            if (settle) await ChannelOfferSendMarks.SettleAsync(db, CancellationToken.None);
            await db.SaveChangesAsync();
            fallbacks += db.ReaddressedOfferMarksFallbacks;
        }
        await using (var db = fixture.CreateContext())
        {
            db.MarketplaceVariantLinks.Remove(await db.MarketplaceVariantLinks.SingleAsync(x => x.TenantId == world.Tenant.Id && x.VariantId == world.Variants["deleted"]));
            if (settle) await ChannelOfferSendMarks.SettleAsync(db, CancellationToken.None);
            await db.SaveChangesAsync();
            fallbacks += db.ReaddressedOfferMarksFallbacks;
        }
        return fallbacks;
    }

    [PostgreSqlFact]
    public async Task TheWritersCallRightBeforeTheSave_EndsExactlyAsTheOldSaveStep()
    {
        var settledWorld = await SeedAsync("settled");
        var oldWorld = await SeedAsync("oldstep");
        var before = await MarksAsync(settledWorld);

        Assert.Equal(0, await RunAsync(settledWorld, settle: true));
        Assert.Equal(2, await RunAsync(oldWorld, settle: false));

        var settled = await MarksAsync(settledWorld);
        var old = await MarksAsync(oldWorld);
        // Golden: every mark of every shape is what the old step left (the old step's world is the reference).
        foreach (var role in Roles) Assert.True(old[role] == settled[role], $"{role}: old step {old[role]}, writer's call {settled[role]}");

        // And what that is (K-3): the re-addressed shapes are unsent and their version moved once; the others keep everything.
        var unsent = new Marks(null, null, null, null, null, null, null, before["rekeyed"].Version + 1);
        foreach (var role in new[] { "rekeyed", "moved", "movedTo", "barcodeChanged", "skuChanged", "seededSame", "deleted" })
            Assert.Equal(unsent, settled[role]);
        foreach (var role in new[] { "healthOnly", "placeholder", "firstCode", "untouched" })
            Assert.Equal(before[role], settled[role]);
        // Marks the same unit wrote itself are its own; the rest of its sent record stays.
        Assert.Equal(before["seeded"] with { LastPriceHash = "SEEDED", LastStockProjectionVersion = 5 }, settled["seeded"]);
    }

    // The writer settled, then changed a link again (or another one) before the save: the save settles them as the old step did.
    [PostgreSqlFact]
    public async Task ALinkChangedAfterTheWritersCall_IsSettledByTheSave_AsBefore()
    {
        var world = await SeedAsync("again");
        var before = await MarksAsync(world);
        await using (var db = fixture.CreateContext())
        {
            var links = await db.MarketplaceVariantLinks.Where(x => x.TenantId == world.Tenant.Id).ToDictionaryAsync(x => x.VariantId);
            links[world.Variants["rekeyed"]].ExternalId = "HBCV00F5REKEY2";
            await ChannelOfferSendMarks.SettleAsync(db, CancellationToken.None);
            links[world.Variants["rekeyed"]].ExternalId = "HBCV00F5REKEY3";
            links[world.Variants["barcodeChanged"]].ExternalBarcode = "8690007799009";
            await db.SaveChangesAsync();
            Assert.Equal(1, db.ReaddressedOfferMarksFallbacks);
        }

        var after = await MarksAsync(world);
        var unsent = new Marks(null, null, null, null, null, null, null, before["rekeyed"].Version + 1);
        Assert.Equal(unsent, after["rekeyed"]);
        Assert.Equal(unsent, after["barcodeChanged"]);
        Assert.Equal(before["untouched"], after["untouched"]);
    }

    // A link settled and saved, sent again, then re-addressed in a later unit of the same context without the call: the earlier note
    // never covers the new address, so the save settles it (the old step's result) instead of leaving the new marks.
    [PostgreSqlFact]
    public async Task AnEarlierSavesNote_NeverCoversALaterChangeOfTheSameLink()
    {
        var world = await SeedAsync("later");
        await using var db = fixture.CreateContext();
        var link = await db.MarketplaceVariantLinks.SingleAsync(x => x.TenantId == world.Tenant.Id && x.VariantId == world.Variants["rekeyed"]);
        link.ExternalId = "HBCV00F5REKEY2";
        await ChannelOfferSendMarks.SettleAsync(db, CancellationToken.None);
        await db.SaveChangesAsync();
        Assert.Equal(0, db.ReaddressedOfferMarksFallbacks);

        // A send to the new address marks the offer again.
        var offer = await db.ChannelOffers.SingleAsync(x => x.TenantId == world.Tenant.Id && x.VariantId == world.Variants["rekeyed"]);
        Assert.Null(offer.LastPriceHash);
        offer.LastPriceHash = "SENT-2";
        offer.LastStockProjectionVersion = 6;
        await db.SaveChangesAsync();

        link.ExternalId = "HBCV00F5REKEY3";
        await db.SaveChangesAsync();
        Assert.Equal(1, db.ReaddressedOfferMarksFallbacks);
        await using var check = fixture.CreateContext();
        var marks = await check.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == offer.Id);
        Assert.Null(marks.LastPriceHash);
        Assert.Null(marks.LastStockProjectionVersion);
    }

    // Hepsiburada's re-key (links keyed by the merchant SKU move to the hbSku) settles before its own save: the offers are unsent as the
    // old step left them, and the save never fell back.
    [PostgreSqlFact]
    public async Task TheHepsiburadaReKey_SettlesBeforeItsSave()
    {
        var world = await SeedAsync("rekey");
        var before = await MarksAsync(world);
        await using (var setup = fixture.CreateContext())
        {
            var link = await setup.MarketplaceVariantLinks.SingleAsync(x => x.TenantId == world.Tenant.Id && x.VariantId == world.Variants["untouched"]);
            link.ExternalId = "F5-MERCHANT-KEY";
            link.ExternalSku = "F5-MERCHANT-KEY";
            link.ExternalBarcode = "8690007799011";
            await ChannelOfferSendMarks.SettleAsync(setup, CancellationToken.None);
            await setup.SaveChangesAsync();
            // The setup itself re-addressed the link: its offer is unsent here. Mark it sent again, as a later send would.
            await setup.ChannelOffers.Where(x => x.TenantId == world.Tenant.Id && x.VariantId == world.Variants["untouched"])
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.LastPriceHash, "SENT").SetProperty(x => x.LastStockProjectionVersion, 4L));
        }
        var remote = new RemoteCatalogVariant("HBCV00F5HBSKU", "F5-MERCHANT-KEY", "8690007799011", "F5-MODEL", new Dictionary<string, string>(), false, 120m, 150m, 20m, 3m, "TRY", "{}");
        var snapshot = new RemoteCatalogProduct("F5-HB-PRODUCT", "F5-MODEL", "F5", "", null, null, null, null, [], [remote], "{}");

        await using (var db = fixture.CreateContext())
        {
            var bookkeeping = new VariantLinkBookkeeping(db, fixture.TimeProvider, new ListingVerificationRules(db));
            await bookkeeping.RekeyHepsiburadaVariantLinks(world.Tenant.Id, world.Connection.Id, [snapshot], CancellationToken.None);
            Assert.Equal(0, db.ReaddressedOfferMarksFallbacks);
        }

        await using var check = fixture.CreateContext();
        var rekeyed = await check.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id && x.VariantId == world.Variants["untouched"]);
        Assert.Equal("HBCV00F5HBSKU", rekeyed.ExternalId);
        var marks = (await MarksAsync(world))["untouched"];
        Assert.Null(marks.LastPriceHash);
        Assert.Null(marks.LastStockProjectionVersion);
        Assert.Null(marks.LastSentCode);
        Assert.Equal(before["healthOnly"], (await MarksAsync(world))["healthOnly"]);
    }

    // A full Trendyol product import over links whose barcodes the panel holds differently: RecordVariantLinkCodes re-addresses them
    // and the model's save (SaveImportedModel) settles them through the writer's call; no save of the import falls back.
    [PostgreSqlFact]
    public async Task AProductImport_SettlesTheLinksItReaddresses_ThroughTheWritersCall()
    {
        var products = TrendyolJsonMapper.CatalogProducts(ContractFixture.Read("Trendyol/products-approved.json")).Items;
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"f5-import-{Guid.NewGuid():N}"[..30], DisplayName = "f5 import", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.Trendyol, Environment = "PRODUCTION", DisplayName = "f5 import", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            await seed.SaveChangesAsync();
        }
        async Task<int> ImportAsync()
        {
            await using var db = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(db, null!, new ProductImportGoldenPostgreSqlTests.RefusingReferences(), new CatalogPage(products), null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ProductSync, """{"full":true,"includeArchived":true,"includeDrafts":true}""", $"f5-import-{Guid.NewGuid():N}", CancellationToken.None);
            Assert.True(result.Kind is JobCompletionKind.Succeeded or JobCompletionKind.ManualReview, $"{result.Kind} {result.ErrorCode} {result.ErrorSummary}");
            return db.ReaddressedOfferMarksFallbacks;
        }
        Assert.Equal(0, await ImportAsync());

        // The panel now holds other barcodes for every linked variant, and every offer reads as sent.
        Guid[] readdressed;
        await using (var db = fixture.CreateContext())
        {
            readdressed = await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenant.Id && x.ExternalBarcode != null).Select(x => x.VariantId).ToArrayAsync();
            Assert.NotEmpty(readdressed);
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenant.Id && x.ExternalBarcode != null)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ExternalBarcode, x => "F5-OLD-" + x.ExternalBarcode));
            await db.ChannelOffers.Where(x => x.TenantId == tenant.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.LastPriceHash, "F5-SENT-BEFORE").SetProperty(x => x.LastStockProjectionVersion, 99L));
        }

        Assert.Equal(0, await ImportAsync());

        await using var check = fixture.CreateContext();
        // The import read the barcodes again (so it re-addressed the links), and the offers of those links no longer carry the old address's marks.
        Assert.DoesNotContain(await check.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.ExternalBarcode).ToListAsync(),
            barcode => barcode != null && barcode.StartsWith("F5-OLD-", StringComparison.Ordinal));
        var offers = await check.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenant.Id && readdressed.Contains(x.VariantId)).ToListAsync();
        Assert.NotEmpty(offers);
        // Unsent by K-3, or carrying marks the import wrote itself (a repriced offer's hash): never both old marks left as they were.
        Assert.All(offers, offer => Assert.False(offer.LastPriceHash == "F5-SENT-BEFORE" && offer.LastStockProjectionVersion == 99, $"offer {offer.Id} kept the old address's marks"));
    }

    // F5b prep: the variant upsert (CatalogImportService.ProductImportVariants) moves a link that points at another card's variant back to the
    // variant the listing names; the model's save settles both addresses (the old variant's offer and the new one's) through the writer's
    // call, never the fallback.
    [PostgreSqlFact]
    public async Task AnImportThatMovesALinkBackToItsVariant_SettlesBothOffers_ThroughTheWritersCall()
    {
        var products = TrendyolJsonMapper.CatalogProducts(ContractFixture.Read("Trendyol/products-approved.json")).Items;
        var (tenant, connection) = await StoreAsync("f5-move", PlatformCodes.Trendyol);
        Assert.Equal(0, await ImportAsync(tenant, connection, products));

        // A stale link: it points at a variant of another card. Both that variant's offer and the right variant's read as sent.
        Guid linkId, rightVariant;
        var strayVariant = Guid.CreateVersion7();
        await using (var db = fixture.CreateContext())
        {
            var link = await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenant.Id).OrderBy(x => x.ExternalId).FirstAsync();
            (linkId, rightVariant) = (link.Id, link.VariantId);
            var now = fixture.Now;
            var stray = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "F5 Stray", Description = "f5", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
            db.Products.Add(stray);
            db.ProductVariants.Add(new ProductVariant { Id = strayVariant, TenantId = tenant.Id, ProductId = stray.Id, Sku = "F5-STRAY-1", SkuNormalized = "F5-STRAY-1", Barcode = "8690007798001", BarcodeNormalized = "8690007798001", ModelCode = "F5-STRAY", OptionSignature = "F5-STRAY-1", CreatedAt = now, UpdatedAt = now });
            db.ChannelOffers.Add(SentOffer(tenant.Id, connection.Id, strayVariant));
            await db.SaveChangesAsync();
            await db.MarketplaceVariantLinks.Where(x => x.Id == linkId).ExecuteUpdateAsync(set => set.SetProperty(x => x.VariantId, strayVariant));
            // The listing reads as changed, so the import walks its variants instead of skipping an unchanged payload.
            await db.MarketplaceProductLinks.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastImportedPayloadHash, "F5-STALE"));
            await db.ChannelOffers.Where(x => x.TenantId == tenant.Id && x.VariantId == rightVariant)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.LastPriceHash, "F5-SENT").SetProperty(x => x.LastStockProjectionVersion, 98L));
        }

        Assert.Equal(0, await ImportAsync(tenant, connection, products));

        await using var check = fixture.CreateContext();
        Assert.Equal(rightVariant, (await check.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.Id == linkId)).VariantId);
        var strayOffer = await check.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.VariantId == strayVariant);
        Assert.Null(strayOffer.LastPriceHash);
        Assert.Null(strayOffer.LastStockProjectionVersion);
        Assert.Null(strayOffer.LastSentCode);
        // Unsent, or carrying marks the import wrote itself: never both old marks left as they were.
        var rightOffer = await check.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.VariantId == rightVariant);
        Assert.False(rightOffer.LastPriceHash == "F5-SENT" && rightOffer.LastStockProjectionVersion == 98, "the right variant's offer kept the stale address's marks");
    }

    // F5b prep: PTT AVM's model mapping (CatalogImportService.ProductImportMapping, MapPttAvmProduct) re-keys an old option-id link to the
    // variant's stock code and removes the link of a size PTT AVM does not list (StockPricePostgreSqlTests.PttAvmModelMapping_… pins the
    // links); through the import job the model's save settles both, never the fallback.
    [PostgreSqlFact]
    public async Task APttAvmMappingRun_SettlesTheLinksItReKeysAndRemoves_ThroughTheWritersCall()
    {
        var (tenant, connection) = await StoreAsync("f5-ptt", PlatformCodes.PttAvm);
        var now = fixture.Now;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Mini Etek", Description = "f5", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        ProductVariant Size(string size, string barcode) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ProductId = product.Id,
            Sku = $"M1-{size}",
            SkuNormalized = $"M1-{size}",
            Barcode = barcode,
            BarcodeNormalized = barcode,
            ModelCode = "MODEL-1",
            OptionSignature = $"Renk: Lacivert | Beden: {size}",
            CreatedAt = now,
            UpdatedAt = now
        };
        var (small, medium, large) = (Size("S", "8690007797001"), Size("M", "8690007797002"), Size("L", "8690007797003"));
        await using (var seed = fixture.CreateContext())
        {
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(small, medium, large);
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = medium.Id, ExternalId = "MODEL-1/7102", Version = 1 },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = large.Id, ExternalId = "MODEL-1/7103", Version = 1 });
            seed.ChannelOffers.AddRange(SentOffer(tenant.Id, connection.Id, medium.Id), SentOffer(tenant.Id, connection.Id, large.Id));
            await seed.SaveChangesAsync();
        }
        RemoteCatalogVariant Option(string id, string value) => new($"MODEL-1/{id}", $"MODEL-1-{value}", null, "MODEL-1", new Dictionary<string, string> { ["Varyant"] = value }, false, 100m, null, 20m, 1m, "TRY", "{}");
        var snapshot = new RemoteCatalogProduct("900001", "MODEL-1", "Mini Etek", "", null, null, null, null, [], [Option("7100", "Lacivert"), Option("7101", "S"), Option("7102", "M")], "{}");

        Assert.Equal(0, await ImportAsync(tenant, connection, [snapshot], """{"mappingOnly":true}"""));

        await using var check = fixture.CreateContext();
        var links = await check.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ConnectionId == connection.Id).ToDictionaryAsync(x => x.VariantId);
        Assert.Equal("M1-M", links[medium.Id].ExternalId);
        Assert.False(links.ContainsKey(large.Id));
        var offers = await check.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ConnectionId == connection.Id).ToDictionaryAsync(x => x.VariantId);
        Assert.Null(offers[large.Id].LastPriceHash);
        Assert.Null(offers[large.Id].LastStockProjectionVersion);
        // The re-keyed size: unsent, or carrying marks the mapping seeded itself; never the old address's marks left as they were.
        Assert.False(offers[medium.Id].LastPriceHash == "SENT" && offers[medium.Id].LastStockProjectionVersion == 4, "the re-keyed size kept the old address's marks");
    }

    private async Task<(Tenant Tenant, PlatformConnection Connection)> StoreAsync(string code, string platformCode)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..30], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platformCode, Environment = "PRODUCTION", DisplayName = code, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        return (tenant, connection);
    }

    // One product sync job over the page; returns the saves of the job that fell back on settling a re-addressed link themselves.
    private async Task<int> ImportAsync(Tenant tenant, PlatformConnection connection, IReadOnlyList<RemoteCatalogProduct> products, string payload = """{"full":true,"includeArchived":true,"includeDrafts":true}""")
    {
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, new ProductImportGoldenPostgreSqlTests.RefusingReferences(), new CatalogPage(products), null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ProductSync, payload, $"f5-import-{Guid.NewGuid():N}", CancellationToken.None);
        Assert.True(result.Kind is JobCompletionKind.Succeeded or JobCompletionKind.ManualReview, $"{result.Kind} {result.ErrorCode} {result.ErrorSummary}");
        return db.ReaddressedOfferMarksFallbacks;
    }

    private static ChannelOffer SentOffer(Guid tenantId, Guid connectionId, Guid variantId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        VariantId = variantId,
        ListPrice = 150m,
        SalePrice = 120m,
        Currency = "TRY",
        VatRate = 20m,
        VatInclusion = "INCLUDED",
        RoundingMode = "HALF_EVEN",
        Status = "ACTIVE",
        LastPriceHash = "SENT",
        LastStockProjectionVersion = 4,
        LastSentCode = "sent"
    };

    // One page holding every product of the fixture; nothing is written (as ProductImportGoldenPostgreSqlTests reads it).
    private sealed class CatalogPage(IReadOnlyList<RemoteCatalogProduct> products) : IProductPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(products, null, false, products.Count)));

        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
