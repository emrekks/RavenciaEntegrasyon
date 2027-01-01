using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Class split plan, slice K5 (12 Dec 2026): the product editor's marketplace codes pinned before they move out of
// CatalogService. StockPricePostgreSqlTests already pins the listing (Hepsiburada and Shopify only), a save that hands a
// code over, refuses a held code and clears one, the known listing values of a re-addressed variant, and the offer marks
// of a changed or first code; CatalogKeyNormalizerTests pins the code's own parsing. This class pins what that leaves open:
// every row a save reaches, read by the ids taken before it (links removed, kept, relinked and added, offers' marks, known
// values), another tenant holding the same code, the transaction (a failure in the second write leaves everything as it
// was), the refusals (they write nothing), and that a save queues nothing whether the connection's external writes are open
// or closed.
[Collection("postgres-integration")]
public sealed partial class ProductMarketplaceCodesCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    private static CatalogService Catalog(AppDbContext db) =>
        CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()));

    private sealed record Seeded(Tenant Tenant, PlatformConnection Hepsiburada, PlatformConnection Shopify, PlatformConnection Passive, Product Product, ProductVariant[] Variants, Dictionary<string, Guid> Links, Dictionary<string, Guid> Offers, Dictionary<string, Guid> Known);

    // One card of three variants. Hepsiburada (external writes closed): v1 linked to HB-OLD-1, v2's link HB-OLD-2 removed by
    // the owner (UNLINKED), v3 without a link. Shopify (external writes open): v1 and v3 linked. A passive Hepsiburada
    // connection links v3 as well. Every variant has a sent offer on both active connections and a known listing value on
    // each of them. The codes carry the tenant's own suffix, so another tenant can hold the very same codes.
    private async Task<Seeded> SeedAsync(string suffix)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"k5-{Guid.NewGuid():N}"[..30], DisplayName = "k5 codes", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Start, UpdatedAt = Start, Version = 1 };
        PlatformConnection Connection(string platform, string status, bool writes) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = $"{platform} k5 {status}",
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            Status = status,
            ApiVersion = "V1",
            SettingsJson = writes ? "{\"ExternalWritesEnabled\":true}" : "{}"
        };
        var hepsiburada = Connection(PlatformCodes.Hepsiburada, "ACTIVE", writes: false);
        var shopify = Connection(PlatformCodes.Shopify, "VERIFIED", writes: true);
        var passive = Connection(PlatformCodes.Hepsiburada, "PASSIVE", writes: true);
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"K5 kart {suffix}", Description = "k5", Status = ProductStatus.Active, CreatedAt = Start, UpdatedAt = Start };
        var modelCode = $"K5-{Guid.NewGuid():N}"[..20];
        var variants = Enumerable.Range(1, 3).Select(index => new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ProductId = product.Id,
            Sku = $"K5-{suffix}-{index}",
            SkuNormalized = $"K5-{suffix}-{index}".ToUpperInvariant(),
            Barcode = $"869{suffix}{index}",
            BarcodeNormalized = $"869{suffix}{index}",
            ModelCode = modelCode,
            OptionSignature = $"k5-{index}",
            SortOrder = index,
            CreatedAt = Start,
            UpdatedAt = Start
        }).ToArray();
        var links = new Dictionary<string, MarketplaceVariantLink>
        {
            ["hb-v1"] = new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = hepsiburada.Id, VariantId = variants[0].Id, ExternalId = $"HB-OLD-1-{suffix}", ExternalSku = "OLD-SKU-1", ExternalBarcode = "OLD-BARCODE-1", Version = 1 },
            ["hb-v2"] = new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = hepsiburada.Id, VariantId = variants[1].Id, ExternalId = $"HB-OLD-2-{suffix}", HealthStatus = MarketplaceVariantLinkHealth.Unlinked, HealthReason = "owner removed it", HealthChangedAt = Start.AddDays(-1), Version = 1 },
            ["shopify-v1"] = new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, VariantId = variants[0].Id, ExternalId = $"4479100000{suffix}1", Version = 1 },
            ["shopify-v3"] = new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, VariantId = variants[2].Id, ExternalId = $"4479100000{suffix}3", Version = 1 },
            ["passive-v3"] = new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = passive.Id, VariantId = variants[2].Id, ExternalId = $"HB-PASSIVE-{suffix}", Version = 1 },
        };
        var offers = new Dictionary<string, ChannelOffer>();
        var known = new Dictionary<string, MarketplaceKnownListingValue>();
        foreach (var (connection, name) in new[] { (hepsiburada, "hb"), (shopify, "shopify") })
            foreach (var (variant, index) in variants.Select((variant, index) => (variant, index + 1)))
            {
                offers[$"{name}-v{index}"] = new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", LastPriceHash = "SENT", LastStockProjectionVersion = 7, LastSentCode = $"sent-{name}-{index}" };
                known[$"{name}-v{index}"] = new MarketplaceKnownListingValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, Title = $"ilan {name} {index}", TitleSource = "IMPORT", TitleReadAt = Start };
            }
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.AddRange(hepsiburada, shopify, passive);
            db.Products.Add(product);
            db.ProductVariants.AddRange(variants);
            db.MarketplaceVariantLinks.AddRange(links.Values);
            db.ChannelOffers.AddRange(offers.Values);
            db.MarketplaceKnownListingValues.AddRange(known.Values);
            await db.SaveChangesAsync();
        }
        return new(tenant, hepsiburada, shopify, passive, product, variants,
            links.ToDictionary(x => x.Key, x => x.Value.Id), offers.ToDictionary(x => x.Key, x => x.Value.Id), known.ToDictionary(x => x.Key, x => x.Value.Id));
    }

    private sealed record LinkRow(Guid Id, Guid ConnectionId, Guid VariantId, string ExternalId, string? ExternalSku, string? ExternalBarcode, string? HealthStatus, string? HealthReason, DateTimeOffset? HealthChangedAt, long Version);
    private sealed record OfferMarks(string? LastPriceHash, long? LastStockProjectionVersion, string? LastSentCode);

    private async Task<Dictionary<Guid, LinkRow>> LinksAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId)
            .Select(x => new LinkRow(x.Id, x.ConnectionId, x.VariantId, x.ExternalId, x.ExternalSku, x.ExternalBarcode, x.HealthStatus, x.HealthReason, x.HealthChangedAt, x.Version))
            .ToDictionaryAsync(x => x.Id);
    }

    private async Task<Dictionary<Guid, OfferMarks>> OfferMarksAsync(IEnumerable<Guid> offerIds)
    {
        var ids = offerIds.ToArray();
        await using var db = fixture.CreateContext();
        return await db.ChannelOffers.AsNoTracking().Where(x => ids.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => new OfferMarks(x.LastPriceHash, x.LastStockProjectionVersion, x.LastSentCode));
    }

    private async Task<Guid[]> KnownLeftAsync(IEnumerable<Guid> knownIds)
    {
        var ids = knownIds.ToArray();
        await using var db = fixture.CreateContext();
        return await db.MarketplaceKnownListingValues.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => x.Id).OrderBy(x => x).ToArrayAsync();
    }

    private async Task<(int Jobs, int Events)> QueuedAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return (await db.IntegrationJobs.CountAsync(x => x.TenantId == tenantId), await db.IntegrationOutboxEvents.CountAsync(x => x.TenantId == tenantId));
    }

    // A save that changes v1's Hepsiburada code, types v2's removed code again, gives v3 its first code and clears v1's
    // Shopify code: the changed and cleared links are deleted and the changed and first codes are new rows (unverified, no
    // marketplace barcode or stock code, version 1); the relinked code keeps its row, unverified again; the untouched and
    // the passive connection's links stay as they were. The marks of the re-addressed offers go and their known values go;
    // everything else, and the other tenant holding the very same codes, stays. Nothing is queued on either connection.
    [PostgreSqlFact]
    public async Task ASave_RewritesOnlyTheReaddressedRows_AndLeavesAnotherTenantHoldingTheSameCodes()
    {
        var seeded = await SeedAsync("01");
        var other = await SeedAsync("01");
        var tenantId = seeded.Tenant.Id;
        var (v1, v2, v3) = (seeded.Variants[0], seeded.Variants[1], seeded.Variants[2]);
        var linksBefore = await LinksAsync(tenantId);
        var otherLinksBefore = await LinksAsync(other.Tenant.Id);
        var offersBefore = await OfferMarksAsync(seeded.Offers.Values);
        var otherOffersBefore = await OfferMarksAsync(other.Offers.Values);
        Assert.Equal(5, linksBefore.Count);
        Assert.All(offersBefore.Values, marks => Assert.Equal("SENT", marks.LastPriceHash));
        var queuedBefore = await QueuedAsync(tenantId);

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var saved = await Catalog(db).UpdateProductMarketplaceCodesAsync(tenantId, seeded.Product.Id, new([
                new(v1.Id, seeded.Hepsiburada.Id, "HB-NEW-1-01"),
                new(v2.Id, seeded.Hepsiburada.Id, "HB-OLD-2-01"),
                new(v3.Id, seeded.Hepsiburada.Id, " HB-NEW-3-01 "),
                new(v1.Id, seeded.Shopify.Id, "")]), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
            // The answer is the editor's list read again: the two active connections (Hepsiburada, then Shopify), never the passive one.
            Assert.Equal([seeded.Hepsiburada.Id, seeded.Shopify.Id], saved.Value!.Connections.Select(x => x.ConnectionId));
            Assert.Equal([v1.Id, v2.Id, v3.Id], saved.Value.Variants.Select(x => x.VariantId));
            Assert.Equal(["HB-NEW-1-01"], saved.Value.Variants[0].Codes.Select(x => x.ExternalId));
            Assert.Equal(["HB-OLD-2-01"], saved.Value.Variants[1].Codes.Select(x => x.ExternalId));
            Assert.Equal(["HB-NEW-3-01", "4479100000013"], saved.Value.Variants[2].Codes.OrderBy(x => x.ExternalId, StringComparer.Ordinal).Select(x => x.ExternalId).Reverse());
            // ARC-002 F5a: the service settled the links it removed itself (ChannelOfferSendMarks.SettleAsync); its saves fell back on nothing.
            Assert.Equal(0, db.ReaddressedOfferMarksFallbacks);
        }

        var linksAfter = await LinksAsync(tenantId);
        Assert.False(linksAfter.ContainsKey(seeded.Links["hb-v1"]));
        Assert.False(linksAfter.ContainsKey(seeded.Links["shopify-v1"]));
        Assert.Equal(linksBefore[seeded.Links["shopify-v3"]], linksAfter[seeded.Links["shopify-v3"]]);
        Assert.Equal(linksBefore[seeded.Links["passive-v3"]], linksAfter[seeded.Links["passive-v3"]]);
        Assert.Equal(linksBefore[seeded.Links["hb-v2"]] with { HealthStatus = MarketplaceVariantLinkHealth.Unverified, HealthReason = null, HealthChangedAt = Start, Version = 2 },
            linksAfter[seeded.Links["hb-v2"]]);
        var added = linksAfter.Values.Where(x => !linksBefore.ContainsKey(x.Id)).OrderBy(x => x.ExternalId, StringComparer.Ordinal).ToList();
        Assert.Equal(2, added.Count);
        Assert.Equal(new LinkRow(added[0].Id, seeded.Hepsiburada.Id, v1.Id, "HB-NEW-1-01", null, null, MarketplaceVariantLinkHealth.Unverified, null, Start, 1), added[0]);
        Assert.Equal(new LinkRow(added[1].Id, seeded.Hepsiburada.Id, v3.Id, "HB-NEW-3-01", null, null, MarketplaceVariantLinkHealth.Unverified, null, Start, 1), added[1]);
        Assert.Equal(5, linksAfter.Count);

        // Re-addressed: Hepsiburada v1 (changed) and v3 (first code), Shopify v1 (cleared). Their marks go, the rest stay.
        var offersAfter = await OfferMarksAsync(seeded.Offers.Values);
        var unsent = new OfferMarks(null, null, null);
        foreach (var (name, offerId) in seeded.Offers)
            Assert.Equal(name is "hb-v1" or "hb-v3" or "shopify-v1" ? unsent : offersBefore[offerId], offersAfter[offerId]);
        Assert.Equal(seeded.Known.Where(x => x.Key is not ("hb-v1" or "hb-v3" or "shopify-v1")).Select(x => x.Value).OrderBy(x => x), await KnownLeftAsync(seeded.Known.Values));

        Assert.Equal(otherLinksBefore, await LinksAsync(other.Tenant.Id));
        Assert.Equal(otherOffersBefore, await OfferMarksAsync(other.Offers.Values));
        Assert.Equal(other.Known.Values.OrderBy(x => x), await KnownLeftAsync(other.Known.Values));
        // Nothing is queued and nothing announced: a code save is local until the next import or send.
        Assert.Equal(queuedBefore, await QueuedAsync(tenantId));
    }

    // The relinked code (the owner's UNLINKED link typed again) is not re-addressed: its offer keeps the marks it had before the
    // owner removed the link, so the next send skips it while its price and stock stay what was last sent.
    [PostgreSqlFact]
    [Trait("Finding", "K5-relinked-code-keeps-send-marks")]
    public async Task ARelinkedCode_KeepsTheOffersSendMarks()
    {
        var seeded = await SeedAsync("02");
        var offerId = seeded.Offers["hb-v2"];
        var before = await OfferMarksAsync([offerId]);

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var saved = await Catalog(db).UpdateProductMarketplaceCodesAsync(seeded.Tenant.Id, seeded.Product.Id, new([new(seeded.Variants[1].Id, seeded.Hepsiburada.Id, "HB-OLD-2-02")]), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
        }

        Assert.Equal(new OfferMarks("SENT", 7, "sent-hb-2"), (await OfferMarksAsync([offerId]))[offerId]);
        Assert.Equal(before, await OfferMarksAsync([offerId]));
        Assert.Contains(seeded.Known["hb-v2"], await KnownLeftAsync([seeded.Known["hb-v2"]]));
    }

    // A failure in the second write (here a trigger refusing the new link's insert, after the first write removed the old
    // link and cleared the marks) undoes the whole save: the answer is the "changed meanwhile" conflict and every link, mark
    // and known value is as it was.
    [PostgreSqlFact]
    public async Task AFailureInTheSecondWrite_LeavesEverythingAsItWas()
    {
        var seeded = await SeedAsync("03");
        var tenantId = seeded.Tenant.Id;
        var linksBefore = await LinksAsync(tenantId);
        var offersBefore = await OfferMarksAsync(seeded.Offers.Values);
        var refused = $"HB-REFUSED-{Guid.NewGuid():N}".ToUpperInvariant();
        var function = $"k5_refuse_{Guid.NewGuid():N}";
        // Names and the code are generated by the test itself (no input), so the statements are built as text.
        var create = $$"""
            CREATE FUNCTION catalog.{{function}}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF NEW."ExternalId" = '{{refused}}' THEN RAISE EXCEPTION 'k5 refuses the code'; END IF; RETURN NEW; END $$;
            CREATE TRIGGER {{function}} BEFORE INSERT ON catalog.marketplace_variant_links FOR EACH ROW EXECUTE FUNCTION catalog.{{function}}();
            """;
        var drop = $"DROP TRIGGER IF EXISTS {function} ON catalog.marketplace_variant_links; DROP FUNCTION IF EXISTS catalog.{function}();";
        await using (var db = fixture.CreateContext())
            await db.Database.ExecuteSqlRawAsync(create);
        try
        {
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            {
                var result = await Catalog(db).UpdateProductMarketplaceCodesAsync(tenantId, seeded.Product.Id, new([
                    new(seeded.Variants[0].Id, seeded.Hepsiburada.Id, refused),
                    new(seeded.Variants[0].Id, seeded.Shopify.Id, "")]), CancellationToken.None);
                Assert.False(result.Succeeded);
                Assert.Equal(("MARKETPLACE_CODES_CHANGED", 409), (result.Error!.Code, result.Error.Status));
                Assert.Equal("Kodlar bu sırada başka bir işlemde (örneğin ürün çekimi) değişti; pencereyi yenileyip yeniden kaydedin.", result.Error.Message);
                Assert.Empty(db.ChangeTracker.Entries());
            }

            Assert.Equal(linksBefore, await LinksAsync(tenantId));
            Assert.Equal(offersBefore, await OfferMarksAsync(seeded.Offers.Values));
            Assert.Equal(seeded.Known.Values.OrderBy(x => x), await KnownLeftAsync(seeded.Known.Values));
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await db.Database.ExecuteSqlRawAsync(drop);
        }
    }

    // The refusals: another tenant's card is not found; a variant or connection that is not the card's (another tenant's
    // connection, the passive one), no code, a code twice for one variant, one code on two variants, a Shopify id that is no
    // number and a code held by another card each name their field and message, and none of them writes anything.
    [PostgreSqlFact]
    public async Task EveryRefusal_NamesItsFieldAndWritesNothing()
    {
        var seeded = await SeedAsync("04");
        var other = await SeedAsync("05");
        var tenantId = seeded.Tenant.Id;
        var (v1, v2) = (seeded.Variants[0], seeded.Variants[1]);
        var hb = seeded.Hepsiburada.Id;
        var linksBefore = await LinksAsync(tenantId);
        var offersBefore = await OfferMarksAsync(seeded.Offers.Values);
        // A code another card of the tenant holds.
        var holder = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = "K5 başka kart", Description = "k5", Status = ProductStatus.Active, CreatedAt = Start, UpdatedAt = Start };
        var holderVariant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = holder.Id, Sku = "K5-HOLDER", SkuNormalized = "K5-HOLDER", Barcode = "869K5HOLDER", BarcodeNormalized = "869K5HOLDER", OptionSignature = "k5-holder", CreatedAt = Start, UpdatedAt = Start };
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            db.Products.Add(holder);
            db.ProductVariants.Add(holderVariant);
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = hb, VariantId = holderVariant.Id, ExternalId = "HB-HELD-04", Version = 1 });
            await db.SaveChangesAsync();
        }
        var holderLinks = (await LinksAsync(tenantId)).Where(x => !linksBefore.ContainsKey(x.Key)).ToDictionary();
        linksBefore = await LinksAsync(tenantId);
        string Field(Guid variantId, Guid connectionId) => $"{variantId:D}:{connectionId:D}";

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var catalog = Catalog(db);
            Assert.Equal(("RESOURCE_NOT_FOUND", 404), Error(await catalog.GetProductMarketplaceCodesAsync(tenantId, other.Product.Id, CancellationToken.None)));
            Assert.Equal(("RESOURCE_NOT_FOUND", 404), Error(await catalog.UpdateProductMarketplaceCodesAsync(tenantId, other.Product.Id, new([new(other.Variants[0].Id, other.Hepsiburada.Id, "HB-X")]), CancellationToken.None)));

            async Task Refused(UpdateMarketplaceCodesCommand command, string code, int status, string field, string message)
            {
                var result = await catalog.UpdateProductMarketplaceCodesAsync(tenantId, seeded.Product.Id, command, CancellationToken.None);
                Assert.Equal((code, status, message), (result.Error!.Code, result.Error.Status, result.Error.Message));
                Assert.Equal([field], result.Error.FieldErrors!.Keys);
                Assert.Equal([message], result.Error.FieldErrors[field]);
            }

            await Refused(new([]), "VALIDATION_FAILED", 422, "codes", "Kaydedilecek kod yok.");
            await Refused(new(null), "VALIDATION_FAILED", 422, "codes", "Kaydedilecek kod yok.");
            await Refused(new([.. Enumerable.Range(0, 1001).Select(_ => new MarketplaceCodeChange(v1.Id, hb, "HB-X"))]), "VALIDATION_FAILED", 422, "codes", "Tek seferde en fazla 1000 kod kaydedilebilir.");
            const string notOurs = "Varyant veya bağlantı bu ürüne ait değil; pencereyi yenileyin.";
            await Refused(new([new(v1.Id, other.Hepsiburada.Id, "HB-X")]), "VALIDATION_FAILED", 422, Field(v1.Id, other.Hepsiburada.Id), notOurs);
            await Refused(new([new(other.Variants[0].Id, hb, "HB-X")]), "VALIDATION_FAILED", 422, Field(other.Variants[0].Id, hb), notOurs);
            await Refused(new([new(v1.Id, seeded.Passive.Id, "HB-X")]), "VALIDATION_FAILED", 422, Field(v1.Id, seeded.Passive.Id), notOurs);
            await Refused(new([new(v1.Id, hb, "HB-A"), new(v1.Id, hb, "HB-B")]), "VALIDATION_FAILED", 422, Field(v1.Id, hb), "Aynı varyantın kodu iki kez gönderildi.");
            await Refused(new([new(v1.Id, hb, "HB-SAME"), new(v2.Id, hb, "HB-SAME")]), "VALIDATION_FAILED", 422, Field(v2.Id, hb), "'HB-SAME' kodu birden fazla varyanta yazıldı.");
            await Refused(new([new(v1.Id, seeded.Shopify.Id, "SKU-1")]), "VALIDATION_FAILED", 422, Field(v1.Id, seeded.Shopify.Id), "Shopify Variant ID yalnız rakamlardan oluşur (örneğin 44026663600212).");
            await Refused(new([new(v1.Id, hb, "HB WITH SPACE")]), "VALIDATION_FAILED", 422, Field(v1.Id, hb), "Kod boşluk içeremez ve en fazla 160 karakter olabilir.");
            await Refused(new([new(v1.Id, hb, "HB-HELD-04")]), "MARKETPLACE_CODE_IN_USE", 409, Field(v1.Id, hb), "'HB-HELD-04' kodu K5-HOLDER stok kodlu varyanta bağlı.");
        }

        Assert.Equal(linksBefore, await LinksAsync(tenantId));
        Assert.Equal(offersBefore, await OfferMarksAsync(seeded.Offers.Values));
        Assert.Equal(seeded.Known.Values.OrderBy(x => x), await KnownLeftAsync(seeded.Known.Values));
        Assert.Single(holderLinks);
    }

    private static (string Code, int Status) Error<T>(ServiceResult<T> result) => (result.Error!.Code, result.Error.Status);
}
