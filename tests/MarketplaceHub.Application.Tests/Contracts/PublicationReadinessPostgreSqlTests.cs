using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The publish window's readiness read against Yayınla itself, on every marketplace (owner, 22 Dec 2026: Pazarama was selectable while
// the send refused its brand). Each platform's card is ready first, then loses one thing at a time: what the send then answers is
// exactly what the read said, in the same words, and the card is ready again once it is put right. The read writes nothing.
[Collection("postgres-integration")]
public sealed class PublicationReadinessPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    private static IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["FeatureFlags:ExternalWrites"] = "true",
        ["Hepsiburada:AuthenticationMode"] = "BASIC"
    }).Build();

    internal sealed record Store(Guid TenantId, IReadOnlyList<Guid> CardIds, Guid BrandId, PlatformConnection Connection);

    // A store that can take a first publication: writes on with their evidence, no link and no listing of the cards there.
    private async Task<Store> ReadyStoreAsync(string platform)
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var connection = seeded.Connections.Single(x => x.PlatformCode == platform);
        await using var db = fixture.CreateContext();
        await db.PlatformConnections.Where(x => x.Id == connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson,
            platform == "N11" ? """{"N11ShipmentTemplate":"Standart","ExternalWritesEnabled":true}""" : """{"ExternalWritesEnabled":true}"""));
        if (platform == "PTTAVM")
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant.Id, ConnectionId = connection.Id, ResourceType = MarketplaceExternalWritePolicies.Manual, Enabled = true, UserDefined = true });
        string[] evidence = platform switch
        {
            "HEPSIBURADA" => [MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite],
            "SHOPIFY" => [MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite],
            _ => []
        };
        foreach (var code in evidence)
            db.PlatformCapabilities.Add(new PlatformCapability
            {
                Id = Guid.CreateVersion7(),
                TenantId = seeded.Tenant.Id,
                ConnectionId = connection.Id,
                Code = code,
                SupportLevel = CapabilitySupportLevel.Supported,
                ApiVersion = connection.ApiVersion,
                Environment = connection.Environment,
                StoreScope = connection.ExternalStoreId,
                SourceUrl = $"https://{CapabilityEvidencePolicy.OfficialDocumentationHost(platform)}/docs",
                SourceVersion = "V1",
                VerifiedAt = Start.AddDays(-1),
                Version = 1
            });
        await db.SaveChangesAsync();
        await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == connection.Id).ExecuteDeleteAsync();
        await db.ChannelListingVariants.Where(x => db.ChannelListingProfiles.Any(profile => profile.Id == x.ProfileId && profile.ConnectionId == connection.Id)).ExecuteDeleteAsync();
        var brandId = await db.BrandMappings.Where(x => x.ConnectionId == connection.Id).Select(x => x.LocalId).SingleAsync();
        return new(seeded.Tenant.Id, [.. seeded.Cards.Select(x => x.Id)], brandId, connection);
    }

    private async Task<PublicationReadinessItem> ReadAsync(Store store, bool pricesFromCard = false)
    {
        await using var db = fixture.CreateContext();
        var service = new PublicationReadinessService(db, new CatalogPublicationService(db, Configuration(), new FrozenClock(Start)));
        var read = await service.ReadAsync(store.TenantId, new([store.CardIds[0]], [store.Connection.Id], pricesFromCard), CancellationToken.None);
        Assert.True(read.Succeeded, read.Error?.Message);
        return Assert.Single(read.Value!.Items);
    }

    private async Task<ServiceResult<Guid>> PublishAsync(Store store)
    {
        await using var db = fixture.CreateContext();
        var catalog = CatalogServiceGraph.Create(db, null!, Configuration(), new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()));
        return await catalog.EnqueuePublicationAsync(store.TenantId, store.CardIds[0], store.Connection.Id, "readiness", "corr", CancellationToken.None);
    }

    private async Task WriteAsync(Func<AppDbContext, Task> change)
    {
        await using var db = fixture.CreateContext();
        await change(db);
    }

    public static TheoryData<string> Platforms => new() { "TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY" };

    [PostgreSqlTheory]
    [MemberData(nameof(Platforms))]
    public async Task TheReadAndTheSendAnswerTheSame(string platform)
    {
        var store = await ReadyStoreAsync(platform);
        var ready = await ReadAsync(store);
        Assert.True(ready.State == PublicationReadinessStates.Ready, $"{platform}: {JsonSerializer.Serialize(ready)}");

        // Each loss: what is taken away and how it is put back.
        var cards = store.CardIds;
        var losses = new List<(string Name, Func<AppDbContext, Task> Take, Func<AppDbContext, Task> Restore)>
        {
            ("category", db => db.CategoryMappings.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "PENDING")),
                db => db.CategoryMappings.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "VERIFIED"))),
            ("brand", db => db.BrandMappings.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "PENDING")),
                db => db.BrandMappings.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "VERIFIED"))),
            ("pictures", db => db.ProductMedia.Where(x => cards.Contains(x.ProductId)).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "REMOVED")),
                db => db.ProductMedia.Where(x => cards.Contains(x.ProductId)).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "ACTIVE"))),
            ("price", db => db.ChannelOffers.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.SalePrice, 0m)),
                db => db.ChannelOffers.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.SalePrice, 630m))),
            ("vat", db => db.ChannelOffers.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.VatRate, 8.5m)),
                db => db.ChannelOffers.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.VatRate, 10m))),
            ("stock row", db => db.InventoryItems.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(s => s.SetProperty(x => x.LocationCode, "OTHER")),
                db => db.InventoryItems.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(s => s.SetProperty(x => x.LocationCode, "MAIN"))),
            ("desi", db => db.ProductModels.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Desi, (decimal?)null)),
                db => db.ProductModels.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Desi, 1m))),
            ("writes", db => db.PlatformConnections.Where(x => x.Id == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.SettingsJson, x => x.SettingsJson.Replace("Enabled\":true", "Enabled\":false"))),
                db => db.PlatformConnections.Where(x => x.Id == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.SettingsJson, x => x.SettingsJson.Replace("Enabled\":false", "Enabled\":true"))))
        };
        var blocked = new List<string>();
        foreach (var (name, take, restore) in losses)
        {
            await WriteAsync(take);
            var read = await ReadAsync(store);
            if (read.State == PublicationReadinessStates.Blocked)
            {
                blocked.Add(name);
                var sent = await PublishAsync(store);
                Assert.False(sent.Succeeded, $"{platform}, {name}: the read blocks a card the send takes: {JsonSerializer.Serialize(read)}");
                // The send stops on the first thing the read lists, in the same words.
                Assert.Equal((read.Gaps[0].Code, read.Gaps[0].Message), (sent.Error!.Code, sent.Error.Message));
                Assert.All(read.Gaps, gap => Assert.True(gap.Title.Length > 0 && gap.Message.Length > 0));
            }
            await WriteAsync(restore);
        }
        // What the platform does not ask for (N11 no desi, Hepsiburada no brand id) stays ready: the send takes it below.
        string[] always = ["category", "pictures", "price", "vat", "stock row", "writes"];
        // Shopify takes any KDV; PTT AVM sends the panel's price whatever the store's row holds (PttAvmPriceInForce).
        Assert.All(always.Where(name => (platform, name) is not ("SHOPIFY", "vat") and not ("PTTAVM", "price")), name => Assert.Contains(name, blocked));
        Assert.Equal(platform is "TRENDYOL" or "PAZARAMA", blocked.Contains("brand"));
        Assert.Equal(platform is "TRENDYOL" or "PAZARAMA" or "PTTAVM", blocked.Contains("desi"));

        Assert.Equal(PublicationReadinessStates.Ready, (await ReadAsync(store)).State);
        Assert.True((await PublishAsync(store)).Succeeded);
        // The queued send holds the card: it is on its way, not refused.
        Assert.Equal(PublicationReadinessStates.InProgress, (await ReadAsync(store)).State);
    }

    // The things a platform does not refuse are taken by the send too: the read never says ready where the send says no.
    [PostgreSqlTheory]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PTTAVM")]
    [InlineData("SHOPIFY")]
    public async Task ABrandWithoutAMappingGoesWhereNoBrandIdIsAsked(string platform)
    {
        var store = await ReadyStoreAsync(platform);
        await WriteAsync(db => db.BrandMappings.Where(x => x.ConnectionId == store.Connection.Id).ExecuteDeleteAsync());
        Assert.Equal(PublicationReadinessStates.Ready, (await ReadAsync(store)).State);
        Assert.True((await PublishAsync(store)).Succeeded);
    }

    // The reported case: no brand mapping on Pazarama. The window says so before the store can be chosen, beside every other
    // reason it finds, and the refused send answers the same sentence.
    [PostgreSqlFact]
    public async Task PazaramaNamesTheUnmappedBrandWithEveryOtherReason()
    {
        var store = await ReadyStoreAsync("PAZARAMA");
        await WriteAsync(db => db.BrandMappings.Where(x => x.ConnectionId == store.Connection.Id).ExecuteDeleteAsync());
        await WriteAsync(db => db.ProductModels.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Desi, (decimal?)null)));
        await WriteAsync(db => db.ChannelListingProfiles.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.TitleOverride, new string('a', 130))));

        var read = await ReadAsync(store);
        Assert.Equal(PublicationReadinessStates.Blocked, read.State);
        Assert.Equal(["BRAND_MAPPING_REQUIRED", "DESI_REQUIRED", "PRODUCT_TITLE_INVALID"], read.Gaps.Select(x => x.Code).Order(StringComparer.Ordinal));
        var brand = read.Gaps.Single(x => x.Code == "BRAND_MAPPING_REQUIRED");
        Assert.Equal(("Marka Eşlemesi", PublicationGapFixes.BrandMapping, store.BrandId), (brand.Title, brand.Fix, brand.BrandId!.Value));
        Assert.Equal("Pazarama markası eşlenmemiş: Eşleştirmeler › Marka Eşleme'de Pazarama bağlantısında 'Ravencia' markasını eşleyin; marka listesi boşsa önce listeyi yenileyin.", brand.Message);
        Assert.Equal(brand.Message, (await PublishAsync(store)).Error!.Message);

        // The bulk publication answers the same gap object.
        await using var db = fixture.CreateContext();
        var catalog = CatalogServiceGraph.Create(db, null!, Configuration(), new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()));
        var bulk = await catalog.EnqueueBulkPublicationAsync(store.TenantId, Guid.NewGuid(), new([store.CardIds[0]], [store.Connection.Id]), "bulk", "corr", CancellationToken.None);
        Assert.Equal(brand, Assert.Single(bulk.Value!.Failed).Gap);
    }

    // A card never sent there has no price row and no listing profile: Yayınla writes both just before it sends, so the read plans
    // them instead of calling them missing, and leaves nothing behind.
    [PostgreSqlTheory]
    [MemberData(nameof(Platforms))]
    public async Task ACardNeverSentThereIsReadWithThePricesYayinlaWouldWrite(string platform)
    {
        var store = await ReadyStoreAsync(platform);
        await WriteAsync(db => db.ChannelPriceHistory.Where(x => x.TenantId == store.TenantId).ExecuteDeleteAsync());
        await WriteAsync(db => db.ChannelOffers.Where(x => x.ConnectionId == store.Connection.Id).ExecuteDeleteAsync());
        await WriteAsync(db => db.ChannelListingProfiles.Where(x => x.ConnectionId == store.Connection.Id).ExecuteDeleteAsync());
        Assert.Equal(PublicationReadinessStates.Ready, (await ReadAsync(store)).State);
        Assert.Equal(PublicationReadinessStates.Ready, (await ReadAsync(store, pricesFromCard: true)).State);
        await WriteAsync(async db =>
        {
            Assert.False(await db.ChannelOffers.AnyAsync(x => x.ConnectionId == store.Connection.Id));
            Assert.False(await db.ChannelListingProfiles.AnyAsync(x => x.ConnectionId == store.Connection.Id));
            Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == store.TenantId));
        });
        // No KDV anywhere is one reason, not also a missing price.
        await WriteAsync(db => db.ChannelOffers.Where(x => x.TenantId == store.TenantId).ExecuteDeleteAsync());
        await WriteAsync(db => db.ProductModels.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(s => s.SetProperty(x => x.VatRate, (decimal?)null)));
        Assert.Equal("VAT_RATE_REQUIRED", Assert.Single((await ReadAsync(store)).Gaps).Code);
    }

    // The editor writes the card's KDV over the store's row before it sends: the read of its windows sees the row that write leaves.
    [PostgreSqlFact]
    public async Task ThePublishPopupReadsThePricesItsSaveWrites()
    {
        var store = await ReadyStoreAsync("PAZARAMA");
        await WriteAsync(db => db.ChannelOffers.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.VatRate, 8m)));
        Assert.Equal("VAT_RATE_INVALID", Assert.Single((await ReadAsync(store)).Gaps).Code);
        Assert.Equal(PublicationReadinessStates.Ready, (await ReadAsync(store, pricesFromCard: true)).State);
    }

    // A product not saved yet has no card to build: its brand and the store are read by the same rules.
    [PostgreSqlFact]
    public async Task ANewProductIsReadByItsBrand()
    {
        var store = await ReadyStoreAsync("PAZARAMA");
        async Task<PublicationReadinessItem> NewAsync(Guid? brandId)
        {
            await using var db = fixture.CreateContext();
            var service = new PublicationReadinessService(db, new CatalogPublicationService(db, Configuration(), new FrozenClock(Start)));
            return Assert.Single((await service.ReadAsync(store.TenantId, new(null, [store.Connection.Id], BrandId: brandId), CancellationToken.None)).Value!.Items);
        }
        Assert.Equal(PublicationReadinessStates.Ready, (await NewAsync(store.BrandId)).State);
        Assert.Equal(PublicationReadinessStates.Ready, (await NewAsync(null)).State);
        await WriteAsync(db => db.BrandMappings.Where(x => x.ConnectionId == store.Connection.Id).ExecuteDeleteAsync());
        Assert.Equal("BRAND_MAPPING_REQUIRED", Assert.Single((await NewAsync(store.BrandId)).Gaps).Code);
    }

    // Another tenant's store or card answers nothing.
    [PostgreSqlFact]
    public async Task AnotherTenantReadsNothing()
    {
        var store = await ReadyStoreAsync("N11");
        await using var db = fixture.CreateContext();
        var service = new PublicationReadinessService(db, new CatalogPublicationService(db, Configuration(), new FrozenClock(Start)));
        Assert.Empty((await service.ReadAsync(Guid.NewGuid(), new([store.CardIds[0]], [store.Connection.Id]), CancellationToken.None)).Value!.Items);
        Assert.Equal("VALIDATION_FAILED", (await service.ReadAsync(store.TenantId, new([store.CardIds[0]], []), CancellationToken.None)).Error!.Code);
    }
}
