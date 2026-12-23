using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Owner, 23 Dec 2026: an empty required category attribute (Menşei) stops only the marketplace request that needs it. A change that
// goes on its own (a description, a delivery time) goes; the whole-product request and the attribute list stay behind, and the
// answer names the attribute. A first publication still never goes without it. Nothing here calls a marketplace.
[Collection("postgres-integration")]
public sealed class RequiredAttributeGapUpdatePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly IConfiguration Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["FeatureFlags:ExternalWrites"] = "true",
        ["Hepsiburada:AuthenticationMode"] = "BASIC"
    }).Build();

    // mapped: Menşei is a panel attribute mapped to the marketplace's field and empty on the card; otherwise nothing is mapped to it.
    private async Task<(Guid Tenant, Guid Card, Guid Connection)> SeedAsync(string platform, bool mapped = true, bool approved = true)
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var (tenantId, connectionId) = (seeded.Tenant.Id, seeded.Connections.Single(x => x.PlatformCode == platform).Id);
        await using var db = fixture.CreateContext();
        await db.PlatformConnections.Where(x => x.Id == connectionId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson,
            """{"N11ShipmentTemplate":"Standart","ExternalWritesEnabled":true}"""));
        if (platform == "PTTAVM")
        {
            // Its update writes the state of every listing the card has there.
            foreach (var variantId in await db.ProductVariants.Where(x => x.TenantId == tenantId).Select(x => x.Id).ToListAsync())
                db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, VariantId = variantId, DesiredStatus = "LIVE", ActualStatus = "LIVE", Version = 1 });
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = MarketplaceExternalWritePolicies.Manual, Enabled = true, UserDefined = true });
        }
        // Pazarama's field ids are GUIDs, the others' plain numbers.
        var fieldId = platform == "PAZARAMA" ? "7c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f" : "1192";
        var fields = await db.ReferenceSnapshots.SingleAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORY_ATTRIBUTES");
        db.ReferenceItems.Add(new ReferenceItem
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            SnapshotId = fields.Id,
            ResourceType = "CATEGORY_ATTRIBUTES",
            ExternalId = fieldId,
            Name = "Menşei",
            NormalizedName = "MENŞEİ",
            Path = "Menşei",
            IsLeaf = true,
            IsActive = true,
            IsRequired = true,
            PayloadHash = "payload-origin"
        });
        if (mapped)
        {
            var origin = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenantId, Code = "MENSEI", Name = "Menşei", DataType = AttributeDataType.SingleSelect, CreatedAt = seeded.Now, UpdatedAt = seeded.Now, Version = 1 };
            db.AttributeDefinitions.Add(origin);
            db.AttributeMappings.Add(new AttributeMapping
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                SnapshotId = fields.Id,
                ScopeExternalId = fields.ScopeExternalId,
                LocalId = origin.Id,
                ExternalId = fieldId,
                Status = "VERIFIED",
                VerifiedAt = seeded.Now,
                Version = 1
            });
        }
        if (approved)
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ProductId = seeded.Cards[0].Id, ExternalId = "998877" });
        await db.SaveChangesAsync();
        return (tenantId, seeded.Cards[0].Id, connectionId);
    }

    private static CatalogService Catalog(AppDbContext db) => CatalogServiceGraph.Create(db, null!, Configuration, new FrozenClock(JobGolden.Start), new MemoryCache(new MemoryCacheOptions()));

    private Task<(ServiceResult<ProductUpdateQueued> Answer, List<string> Payloads)> UpdateAsync((Guid Tenant, Guid Card, Guid Connection) seeded, params string[] fields) =>
        SendAsync(seeded, bulk: false, fields);

    private async Task<(ServiceResult<ProductUpdateQueued> Answer, List<string> Payloads)> SendAsync((Guid Tenant, Guid Card, Guid Connection) seeded, bool bulk, string[] fields)
    {
        await using var db = fixture.CreateContext(new FrozenClock(JobGolden.Start));
        var answer = await Catalog(db).EnqueueProductUpdateWithNoticesAsync(seeded.Tenant, seeded.Card, seeded.Connection, "gap", "gap", CancellationToken.None, fields, bulk: bulk);
        await using var read = fixture.CreateContext();
        return (answer, await read.IntegrationJobs.Where(x => x.TenantId == seeded.Tenant).Select(x => x.PayloadJson).ToListAsync());
    }

    [PostgreSqlTheory]
    [InlineData("TRENDYOL", true, "DESCRIPTION")]
    [InlineData("TRENDYOL", false, "DESCRIPTION")]
    [InlineData("TRENDYOL", true, "TITLE", "IMAGES", "DESI", "VAT_RATE", "DELIVERY")]
    [InlineData("HEPSIBURADA", true, "DELIVERY")]
    [InlineData("HEPSIBURADA", false, "DELIVERY")]
    [InlineData("HEPSIBURADA", true, "IMAGES")]
    [InlineData("HEPSIBURADA", true, "TITLE")]
    [InlineData("HEPSIBURADA", true, "DESCRIPTION")]
    [InlineData("HEPSIBURADA", false, "TITLE", "DESCRIPTION")]
    [InlineData("HEPSIBURADA", true, "TITLE", "DESCRIPTION", "IMAGES")]
    [InlineData("N11", true, "DESCRIPTION")]
    [InlineData("PAZARAMA", true, "VAT_RATE")]
    [InlineData("PTTAVM", true, "DESCRIPTION")]
    public async Task AChangeThatGoesOnItsOwn_GoesWithoutTheRequiredAttribute(string platform, bool mapped, params string[] fields)
    {
        var (answer, payloads) = await UpdateAsync(await SeedAsync(platform, mapped), fields);
        Assert.True(answer.Succeeded, answer.Error?.Message);
        Assert.Null(answer.Value!.Held);
        Assert.DoesNotContain("attributes", Assert.Single(payloads), StringComparison.Ordinal);
    }

    [PostgreSqlTheory]
    [InlineData("TRENDYOL", true, true, "Trendyol kategori özelliklerini yalnız tam listeyle alır; Menşei zorunlu ve boş olduğu için gönderilmedi.", "ATTRIBUTES")]
    [InlineData("TRENDYOL", true, false, "Trendyol bu değişikliği ürünün bütün bilgileriyle alır; Menşei zorunlu ve boş olduğu için gönderilmedi.", "DESCRIPTION")]
    [InlineData("TRENDYOL", false, false, "Trendyol bu değişikliği ürünün bütün bilgileriyle alır; Menşei zorunlu ve eşlenmemiş olduğu için gönderilmedi.", "DESCRIPTION")]
    [InlineData("HEPSIBURADA", true, true, "Hepsiburada bu değişikliği ürünün bütün bilgileriyle alır; Menşei zorunlu ve boş olduğu için gönderilmedi.", "DESCRIPTION", "WARRANTY")]
    [InlineData("N11", true, true, "N11 kategori özelliklerini yalnız tam listeyle alır; Menşei zorunlu ve boş olduğu için gönderilmedi.", "ATTRIBUTES")]
    public async Task AChangeThatNeedsTheAttribute_IsRefusedByName_AndQueuesNothing(string platform, bool mapped, bool approved, string reason, params string[] fields)
    {
        var (answer, payloads) = await UpdateAsync(await SeedAsync(platform, mapped, approved), fields);
        Assert.False(answer.Succeeded);
        Assert.Equal(mapped ? "REQUIRED_ATTRIBUTE_MISSING" : "REQUIRED_ATTRIBUTE_MAPPING_REQUIRED", answer.Error!.Code);
        Assert.StartsWith(reason, answer.Error.Message, StringComparison.Ordinal);
        Assert.Empty(payloads);
    }

    // The same pick from the Ürünler list (many products at once) keeps the whole package until the owner's trial on one product is seen:
    // it stops, names the attribute and says where the fields go on their own. The pictures alone go from there too. The summary agrees.
    [PostgreSqlTheory]
    [InlineData("TITLE")]
    [InlineData("DESCRIPTION")]
    [InlineData("TITLE", "DESCRIPTION", "IMAGES")]
    public async Task FromTheList_HepsiburadasNameAndDescriptionStillStop_AndSayWhy(params string[] fields)
    {
        var seeded = await SeedAsync("HEPSIBURADA");
        var (answer, payloads) = await SendAsync(seeded, bulk: true, fields);
        Assert.Equal("REQUIRED_ATTRIBUTE_MISSING", answer.Error?.Code);
        Assert.Equal("Ürünler listesinden güncellemede ürün bilgileri Hepsiburada'ya tek pakette gider; Menşei zorunlu ve boş olduğu için gönderilmedi. Ürünün Kategori Özellikleri'nde doldurun. "
            + "Ürün Adı ve Açıklama, ürünün düzenleme ekranındaki Hızlı Güncelle ile tek başına gider.", answer.Error!.Message);
        Assert.Empty(payloads);

        await using var db = fixture.CreateContext();
        async Task<ProductUpdatePreviewConnection> SummaryAsync(bool bulk) => Assert.Single((await new ProductUpdatePreviewService(db, Configuration, new MarketplaceKnownListingValuesReader(db))
            .PreviewAsync(seeded.Tenant, new ProductUpdatePreviewRequest([new(seeded.Connection, [seeded.Card])], fields, bulk), CancellationToken.None)).Value!.Connections);
        Assert.Equal(answer.Error.Message, Assert.Single((await SummaryAsync(bulk: true)).Problems).Message);
        var editor = await SummaryAsync(bulk: false);
        Assert.Empty(editor.Problems);
        Assert.Equal(fields.Where(field => field != "IMAGES"), editor.Models.SelectMany(model => model.Fields).Select(field => field.Field));
    }

    [PostgreSqlFact]
    public async Task FromTheList_HepsiburadasPicturesAloneStillGo()
    {
        var (answer, payloads) = await SendAsync(await SeedAsync("HEPSIBURADA"), bulk: true, ["IMAGES"]);
        Assert.True(answer.Succeeded, answer.Error?.Message);
        Assert.Single(payloads);
    }

    // The narrow request passes the same gate: with the store's write switch off nothing is queued.
    [PostgreSqlTheory]
    [InlineData("TITLE")]
    [InlineData("DESCRIPTION")]
    public async Task WithTheWriteSwitchOff_TheNarrowRequestDoesNotGo(string field)
    {
        var seeded = await SeedAsync("HEPSIBURADA");
        await using (var db = fixture.CreateContext())
            await db.PlatformConnections.Where(x => x.Id == seeded.Connection).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, """{"ExternalWritesEnabled":false}"""));
        var (answer, payloads) = await UpdateAsync(seeded, field);
        Assert.Equal("EXTERNAL_WRITES_DISABLED", answer.Error?.Code);
        Assert.Empty(payloads);
    }

    [PostgreSqlTheory]
    [InlineData("TRENDYOL", "Kategori Özellikleri gönderilmedi, Menşei zorunlu ve boş", "ATTRIBUTES")]
    [InlineData("N11", "Kategori Özellikleri gönderilmedi, Menşei zorunlu ve boş", "ATTRIBUTES")]
    [InlineData("HEPSIBURADA", "Ürün bilgileri gönderilmedi, tek pakette gidiyor ve Menşei zorunlu ve boş", "DESCRIPTION")]
    public async Task APickOfBoth_SendsTheRest_AndNamesWhatStayedBehind(string platform, string reason, string heldField)
    {
        var (answer, payloads) = await UpdateAsync(await SeedAsync(platform), "DESCRIPTION", "ATTRIBUTES", "DELIVERY");
        Assert.True(answer.Succeeded, answer.Error?.Message);
        Assert.StartsWith(reason, answer.Value!.Held?.Message, StringComparison.Ordinal);
        Assert.Contains(heldField, answer.Value.Held!.Fields);
        Assert.DoesNotContain("DELIVERY", answer.Value.Held.Fields);
        var payload = Assert.Single(payloads);
        Assert.DoesNotContain("attributes", payload, StringComparison.Ordinal);
        Assert.Equal(platform != "HEPSIBURADA", payload.Contains("Yumu", StringComparison.Ordinal));
    }

    // The delivery time picked beside it is empty too: both are named, under the attribute's code (the price and stock then still go).
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", "ATTRIBUTES")]
    [InlineData("HEPSIBURADA", "DESCRIPTION")]
    public async Task AnEmptyDeliveryTimeBesideIt_NamesBothReasons(string platform, string field)
    {
        var seeded = await SeedAsync(platform);
        await using (var db = fixture.CreateContext())
            await db.ProductModels.Where(x => x.TenantId == seeded.Tenant).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DeliveryDays, (int?)null));
        var (answer, payloads) = await UpdateAsync(seeded, field, "DELIVERY");
        Assert.Equal("REQUIRED_ATTRIBUTE_MISSING", answer.Error?.Code);
        Assert.Contains("Menşei zorunlu ve boş olduğu için gönderilmedi.", answer.Error!.Message, StringComparison.Ordinal);
        Assert.EndsWith(RequiredAttributeGaps.DeliveryEmptyMessage, answer.Error.Message, StringComparison.Ordinal);
        Assert.Empty(payloads);
    }

    // The store's own default (Menşei = Türkiye) fills it: nothing is missing, the attributes go with it.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", "ATTRIBUTES")]
    [InlineData("HEPSIBURADA", "ATTRIBUTES")]
    [InlineData("N11", "ATTRIBUTES")]
    public async Task AStoreDefault_FillsTheEmptyAttribute(string platform, string field)
    {
        var seeded = await SeedAsync(platform);
        await AddDefaultAsync(seeded);
        var (answer, payloads) = await UpdateAsync(seeded, field);
        Assert.True(answer.Succeeded, answer.Error?.Message);
        Assert.Null(answer.Value!.Held);
        Assert.Contains(platform == "HEPSIBURADA" ? "rkiye" : "9001", Assert.Single(payloads), StringComparison.Ordinal);
    }

    private async Task AddDefaultAsync((Guid Tenant, Guid Card, Guid Connection) seeded)
    {
        await using var db = fixture.CreateContext();
        var fields = await db.ReferenceSnapshots.SingleAsync(x => x.TenantId == seeded.Tenant && x.ConnectionId == seeded.Connection && x.ResourceType == "CATEGORY_ATTRIBUTES");
        var field = await db.ReferenceItems.SingleAsync(x => x.SnapshotId == fields.Id && x.Name == "Menşei");
        var value = Guid.TryParse(field.ExternalId, out _) ? "1b2c3d4e-5f60-4718-8293-a4b5c6d7e8f9" : "9001";
        var values = new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant, ConnectionId = seeded.Connection, ResourceType = "ATTRIBUTE_VALUES", ScopeExternalId = $"{fields.ScopeExternalId}/{field.ExternalId}", SourceVersion = "V", ContentHash = "hash-origin-values", FetchedAt = fields.FetchedAt, IsCurrent = true };
        db.ReferenceSnapshots.Add(values);
        db.ReferenceItems.Add(new ReferenceItem { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant, ConnectionId = seeded.Connection, SnapshotId = values.Id, ResourceType = "ATTRIBUTE_VALUES", ExternalId = value, Name = "Türkiye", NormalizedName = "TÜRKİYE", Path = "Türkiye", IsLeaf = true, IsActive = true, PayloadHash = "payload-turkiye" });
        db.ConnectionAttributeDefaults.Add(new ConnectionAttributeDefault { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant, ConnectionId = seeded.Connection, ExternalAttributeId = field.ExternalId, AttributeName = "Menşei", ExternalValueId = value, ValueName = "Türkiye", UpdatedAt = fields.FetchedAt });
        await db.SaveChangesAsync();
    }

    // A size added to a card already on the marketplace, published with Yayınla: a new variant is a new listing, so it stops for the
    // empty attribute where the marketplace asks for it, and goes with the store's default. Shopify and PTT AVM have no such field.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", true)]
    [InlineData("HEPSIBURADA", true)]
    [InlineData("N11", true)]
    [InlineData("PAZARAMA", true)]
    [InlineData("PTTAVM", false)]
    [InlineData("SHOPIFY", false)]
    public async Task ANewSizeOfAPublishedCard_IsPublishedOnlyWhereTheAttributeIsNotAsked(string platform, bool asked)
    {
        var seeded = await SeedAsync(platform);
        await AddSizeAsync(seeded);
        var bare = await PublishAsync(seeded, platform);
        if (!asked)
        {
            Assert.True(bare.Succeeded, bare.Error?.Message);
            Assert.Contains(bare.Value!.Variants, variant => variant.Sku == "MZ300-0XL");
            return;
        }
        Assert.Equal("REQUIRED_ATTRIBUTE_MISSING", bare.Error?.Code);
        Assert.Contains("Menşei", bare.Error!.Message, StringComparison.Ordinal);
        await AddDefaultAsync(seeded);
        var filled = await PublishAsync(seeded, platform);
        Assert.True(filled.Succeeded, filled.Error?.Message);
        Assert.Contains(filled.Value!.Variants, variant => variant.Sku == "MZ300-0XL");
        // n11 takes the whole card again (its own rule); the others only the new size.
        Assert.Equal(platform == "N11" ? 3 : 1, filled.Value.Variants.Count);
    }

    private async Task<ServiceResult<ProductPublicationDraft>> PublishAsync((Guid Tenant, Guid Card, Guid Connection) seeded, string platform)
    {
        await using var db = fixture.CreateContext();
        return platform == "SHOPIFY"
            ? await new ShopifyProductPublicationComposer(db, Configuration).BuildAsync(seeded.Tenant, seeded.Card, seeded.Connection, CancellationToken.None)
            : await new ProductPublicationComposer(db, Configuration).BuildAsync(seeded.Tenant, seeded.Card, seeded.Connection, CancellationToken.None, onlyUnsentVariants: true);
    }

    private async Task AddSizeAsync((Guid Tenant, Guid Card, Guid Connection) seeded)
    {
        await using var db = fixture.CreateContext();
        var id = Guid.CreateVersion7();
        db.ProductVariants.Add(new ProductVariant
        {
            Id = id,
            TenantId = seeded.Tenant,
            ProductId = seeded.Card,
            SortOrder = 2,
            Sku = "MZ300-0XL",
            SkuNormalized = "MZ300-0XL",
            Barcode = "869000000211",
            BarcodeNormalized = "869000000211",
            ModelCode = "MZ300",
            OptionSignature = "Renk: Siyah | Beden: XL",
            Desi = 1m,
            CostPrice = 100m,
            DefaultListPrice = 900m,
            DefaultSalePrice = 630m,
            Status = ProductStatus.Active,
            CreatedAt = JobGolden.Start,
            UpdatedAt = JobGolden.Start,
            Version = 1
        });
        db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant, ConnectionId = seeded.Connection, VariantId = id, ListPrice = 900m, SalePrice = 630m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", PriceVersion = 1, Version = 1 });
        db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant, VariantId = id, LocationCode = "MAIN", OnHand = 5m, Available = 5m, ProjectionVersion = 1, Version = 1 });
        await db.SaveChangesAsync();
    }

    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public async Task AFirstPublication_StillNeverGoesWithoutIt(string platform)
    {
        var (tenantId, cardId, connectionId) = await SeedAsync(platform, approved: false);
        await using var db = fixture.CreateContext();
        var built = await new ProductPublicationComposer(db, Configuration).BuildAsync(tenantId, cardId, connectionId, CancellationToken.None);
        Assert.Equal("REQUIRED_ATTRIBUTE_MISSING", built.Error?.Code);
        Assert.Contains("Menşei", built.Error!.Message, StringComparison.Ordinal);
    }

    // The summary before Gönder says the same: the description is compared, the attribute list is named as staying behind.
    [PostgreSqlFact]
    public async Task TheSummary_NamesWhatStaysBehind()
    {
        var (tenantId, cardId, connectionId) = await SeedAsync("TRENDYOL");
        await using var db = fixture.CreateContext();
        var preview = await new ProductUpdatePreviewService(db, Configuration, new MarketplaceKnownListingValuesReader(db))
            .PreviewAsync(tenantId, new ProductUpdatePreviewRequest([new(connectionId, [cardId])], ["DESCRIPTION", "ATTRIBUTES"]), CancellationToken.None);
        var store = Assert.Single(preview.Value!.Connections);
        Assert.Equal(ProductUpdatePreviewService.HeldCode, Assert.Single(store.Problems).Code);
        Assert.Contains(store.Models.SelectMany(model => model.Fields), field => field.Field == "DESCRIPTION");
        Assert.DoesNotContain("ATTRIBUTES", store.UnknownFields);
    }
}
