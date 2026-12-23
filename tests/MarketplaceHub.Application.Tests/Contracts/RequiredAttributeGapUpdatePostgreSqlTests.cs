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
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = MarketplaceExternalWritePolicies.Manual, Enabled = true, UserDefined = true });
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

    private async Task<(ServiceResult<ProductUpdateQueued> Answer, List<string> Payloads)> UpdateAsync((Guid Tenant, Guid Card, Guid Connection) seeded, params string[] fields)
    {
        await using var db = fixture.CreateContext(new FrozenClock(JobGolden.Start));
        var answer = await Catalog(db).EnqueueProductUpdateWithNoticesAsync(seeded.Tenant, seeded.Card, seeded.Connection, "gap", "gap", CancellationToken.None, fields);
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
    [InlineData("N11", true, "DESCRIPTION")]
    [InlineData("PAZARAMA", true, "VAT_RATE")]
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
    [InlineData("HEPSIBURADA", true, true, "Hepsiburada bu değişikliği ürünün bütün bilgileriyle alır; Menşei zorunlu ve boş olduğu için gönderilmedi.", "DESCRIPTION")]
    [InlineData("N11", true, true, "N11 kategori özelliklerini yalnız tam listeyle alır; Menşei zorunlu ve boş olduğu için gönderilmedi.", "ATTRIBUTES")]
    public async Task AChangeThatNeedsTheAttribute_IsRefusedByName_AndQueuesNothing(string platform, bool mapped, bool approved, string reason, params string[] fields)
    {
        var (answer, payloads) = await UpdateAsync(await SeedAsync(platform, mapped, approved), fields);
        Assert.False(answer.Succeeded);
        Assert.Equal(mapped ? "REQUIRED_ATTRIBUTE_MISSING" : "REQUIRED_ATTRIBUTE_MAPPING_REQUIRED", answer.Error!.Code);
        Assert.StartsWith(reason, answer.Error.Message, StringComparison.Ordinal);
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
