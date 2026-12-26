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

    internal static IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["FeatureFlags:ExternalWrites"] = "true",
        ["Hepsiburada:AuthenticationMode"] = "BASIC"
    }).Build();

    internal sealed record Store(Guid TenantId, IReadOnlyList<Guid> CardIds, Guid BrandId, PlatformConnection Connection);

    // A store that can take a first publication: writes on with their evidence, no link and no listing of the cards there.
    internal async Task<Store> ReadyStoreAsync(string platform)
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

    private async Task<PublicationReadinessItem> ReadAsync(Store store, bool pricesFromCard = false, bool bulk = false)
    {
        await using var db = fixture.CreateContext();
        var service = new PublicationReadinessService(db, new CatalogPublicationService(db, Configuration(), new FrozenClock(Start)));
        var read = await service.ReadAsync(store.TenantId, new([store.CardIds[0]], [store.Connection.Id], pricesFromCard, Bulk: bulk), CancellationToken.None);
        Assert.True(read.Succeeded, read.Error?.Message);
        return Assert.Single(read.Value!.Items);
    }

    // Several cards in one read, in the order asked: card index → its answer.
    private async Task<Dictionary<int, PublicationReadinessItem>> ReadCardsAsync(Store store, params int[] cards)
    {
        await using var db = fixture.CreateContext();
        var service = new PublicationReadinessService(db, new CatalogPublicationService(db, Configuration(), new FrozenClock(Start)));
        var read = await service.ReadAsync(store.TenantId, new([.. cards.Select(index => store.CardIds[index])], [store.Connection.Id]), CancellationToken.None);
        Assert.True(read.Succeeded, read.Error?.Message);
        Assert.Equal(cards.Length, read.Value!.Items.Count);
        return cards.ToDictionary(index => index, index => read.Value.Items.Single(item => item.ProductId == store.CardIds[index]));
    }

    private async Task<ServiceResult<Guid>> PublishAsync(Store store, int card = 0)
    {
        await using var db = fixture.CreateContext();
        var catalog = CatalogServiceGraph.Create(db, null!, Configuration(), new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()));
        return await catalog.EnqueuePublicationAsync(store.TenantId, store.CardIds[card], store.Connection.Id, $"readiness-{card}", "corr", CancellationToken.None);
    }

    // The read's answer about each card is the send's own: ready goes, blocked is refused in the same words.
    private async Task SendsAsReadAsync(Store store, Dictionary<int, PublicationReadinessItem> read)
    {
        foreach (var (card, item) in read.OrderBy(x => x.Value.State == PublicationReadinessStates.Ready))
        {
            var sent = await PublishAsync(store, card);
            if (item.State == PublicationReadinessStates.Ready) { Assert.True(sent.Succeeded, sent.Error?.Message); continue; }
            Assert.Equal((PublicationReadinessStates.Blocked, item.Gaps[0].Code, item.Gaps[0].Message), (item.State, sent.Error!.Code, sent.Error.Message));
        }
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

        // Each loss: what is taken away and how it is put back (from the store the loop holds at the time).
        var losses = new List<(string Name, Func<AppDbContext, Task> Take, Func<AppDbContext, Task> Restore)>
        {
            ("category", db => db.CategoryMappings.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "PENDING")),
                db => db.CategoryMappings.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "VERIFIED"))),
            ("brand", db => db.BrandMappings.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "PENDING")),
                db => db.BrandMappings.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "VERIFIED"))),
            ("pictures", db => db.ProductMedia.Where(x => store.CardIds.Contains(x.ProductId)).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "REMOVED")),
                db => db.ProductMedia.Where(x => store.CardIds.Contains(x.ProductId)).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "ACTIVE"))),
            ("price", db => db.ChannelOffers.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.SalePrice, 0m)),
                db => db.ChannelOffers.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.SalePrice, 630m))),
            // The rate is the model's, for the read and the send alike.
            ("vat", db => db.ProductModels.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(s => s.SetProperty(x => x.VatRate, 8.5m)),
                db => db.ProductModels.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(s => s.SetProperty(x => x.VatRate, 10m))),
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
                await WriteAsync(restore);
                continue;
            }
            // What the platform does not ask for is taken by the send as well; the queued send holds that card, so the next
            // loss is tried on a store of its own.
            Assert.True(read.State == PublicationReadinessStates.Ready, $"{platform}, {name}: {JsonSerializer.Serialize(read)}");
            var taken = await PublishAsync(store);
            Assert.True(taken.Succeeded, $"{platform}, {name}: the read says ready where the send says {taken.Error?.Code}: {taken.Error?.Message}");
            store = await ReadyStoreAsync(platform);
        }
        // What the platform does not ask for (N11 no desi, Hepsiburada no brand id) stayed ready, and the send took it above.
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
        Assert.Equal("Pazarama markası eşlenmemiş: 'Ravencia' markasını yayın kartındaki Marka Eşle penceresinde ya da Eşleştirmeler › Marka Eşleme'de eşleyin.", brand.Message);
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
        // No KDV on the model is one reason, not also a missing price.
        await WriteAsync(db => db.ChannelOffers.Where(x => x.TenantId == store.TenantId).ExecuteDeleteAsync());
        await WriteAsync(db => db.ProductModels.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(s => s.SetProperty(x => x.VatRate, (decimal?)null)));
        Assert.Equal("VAT_RATE_REQUIRED", Assert.Single((await ReadAsync(store)).Gaps).Code);
    }

    // The editor writes the card's prices over the store's row before it sends: the read of its windows sees the row that write
    // leaves. The KDV left on that row stops neither read: the model's is sent.
    [PostgreSqlFact]
    public async Task ThePublishPopupReadsThePricesItsSaveWrites()
    {
        var store = await ReadyStoreAsync("PAZARAMA");
        await WriteAsync(db => db.ChannelOffers.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.VatRate, 8m)));
        Assert.Equal(PublicationReadinessStates.Ready, (await ReadAsync(store)).State);
        await WriteAsync(db => db.ChannelOffers.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.SalePrice, 0m).SetProperty(x => x.FollowsPanelPrice, true)));
        await WriteAsync(db => db.ProductVariants.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(s => s.SetProperty(x => x.DefaultSalePrice, 500m).SetProperty(x => x.DefaultListPrice, 500m)));
        Assert.Equal("CHANNEL_OFFER_INVALID", Assert.Single((await ReadAsync(store)).Gaps).Code);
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

    // PTT AVM and Shopify send a model family as one product, but a card's own state is its own (review of 22 Dec 2026): a draft or an
    // archived colour is refused by itself, whichever card is asked first, and the active ones go without it: its missing price and
    // KDV hold nobody else back.
    [PostgreSqlTheory]
    [InlineData("PTTAVM", ProductStatus.Draft, true)]
    [InlineData("PTTAVM", ProductStatus.Draft, false)]
    [InlineData("SHOPIFY", ProductStatus.Draft, true)]
    [InlineData("SHOPIFY", ProductStatus.Draft, false)]
    [InlineData("PTTAVM", ProductStatus.Archived, true)]
    [InlineData("SHOPIFY", ProductStatus.Archived, true)]
    public async Task ACardOfAFamilyThatIsNotSentAnswersForItselfOnly(string platform, ProductStatus status, bool askedFirst)
    {
        var store = await ReadyStoreAsync(platform);
        var left = store.CardIds[1];
        await WriteAsync(db => db.Products.Where(x => x.Id == left).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status)));
        await WriteAsync(db => db.ChannelPriceHistory.Where(x => x.TenantId == store.TenantId).ExecuteDeleteAsync());
        await WriteAsync(db => db.ChannelOffers.Where(x => db.ProductVariants.Any(v => v.Id == x.VariantId && v.ProductId == left)).ExecuteDeleteAsync());
        await WriteAsync(db => db.ProductVariants.Where(x => x.ProductId == left).ExecuteUpdateAsync(s => s.SetProperty(x => x.DefaultSalePrice, (decimal?)null).SetProperty(x => x.DefaultListPrice, (decimal?)null)));
        await WriteAsync(db => db.Products.Where(x => x.Id == left).ExecuteUpdateAsync(s => s.SetProperty(x => x.DefaultSalePrice, (decimal?)null).SetProperty(x => x.DefaultListPrice, (decimal?)null)));

        var read = askedFirst ? await ReadCardsAsync(store, 1, 0, 2) : await ReadCardsAsync(store, 0, 1, 2);
        Assert.True(read[0].State == PublicationReadinessStates.Ready && read[2].State == PublicationReadinessStates.Ready, $"{platform}: {JsonSerializer.Serialize(read)}");
        Assert.Equal(PublicationReadinessStates.Blocked, read[1].State);
        Assert.Equal(status == ProductStatus.Draft ? ProductDraftPolicy.SendBlockedCode : "PRODUCT_ARCHIVED", Assert.Single(read[1].Gaps).Code);
        await SendsAsReadAsync(store, read);
    }

    // The other things that are a card's own: a listing record that names another category (PTT AVM), a match with a product the panel
    // did not open (Shopify), its own category, and being there already.
    [PostgreSqlTheory]
    [InlineData("PTTAVM", true)]
    [InlineData("PTTAVM", false)]
    [InlineData("SHOPIFY", true)]
    [InlineData("SHOPIFY", false)]
    public async Task ACardsOwnRecordNeverAnswersForItsFamily(string platform, bool askedFirst)
    {
        var store = await ReadyStoreAsync(platform);
        int[] order = askedFirst ? [1, 0] : [0, 1];
        var own = store.CardIds[1];
        if (platform == "PTTAVM")
            await WriteAsync(db => db.ChannelListingProfiles.Where(x => x.ConnectionId == store.Connection.Id && x.ProductId == own).ExecuteUpdateAsync(s => s.SetProperty(x => x.ExternalCategoryId, "999")));
        else
            await WriteAsync(async db =>
            {
                var variant = await db.ProductVariants.Where(x => x.ProductId == own).OrderBy(x => x.Id).FirstAsync();
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = store.Connection.Id, VariantId = variant.Id, ExternalId = "gid://shopify/ProductVariant/1", Version = 1 });
                await db.SaveChangesAsync();
            });
        var read = await ReadCardsAsync(store, order);
        Assert.True(read[0].State == PublicationReadinessStates.Ready, $"{platform}: {JsonSerializer.Serialize(read)}");
        Assert.Equal(platform == "PTTAVM" ? "LISTING_MAPPING_CONFLICT" : "SHOPIFY_PRODUCT_NOT_PANEL_OWNED", Assert.Single(read[1].Gaps).Code);
        // 21-2: the refusal names the category the card was sent with and where to put it right.
        if (platform == "PTTAVM") Assert.Contains("'999' kategorisiyle gönderilmişti", read[1].Gaps[0].Message, StringComparison.Ordinal);
        if (platform == "PTTAVM") Assert.Contains("Eşleştirmeler › Kategori Eşleme › PttAVM", read[1].Gaps[0].Message, StringComparison.Ordinal);

        await WriteAsync(db => db.MarketplaceVariantLinks.Where(x => x.ConnectionId == store.Connection.Id).ExecuteDeleteAsync());
        await WriteAsync(db => db.ChannelListingProfiles.Where(x => x.ConnectionId == store.Connection.Id && x.ProductId == own)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExternalCategoryId, (string?)null).SetProperty(x => x.ActualStatus, "LIVE")));
        read = await ReadCardsAsync(store, order);
        Assert.Equal((PublicationReadinessStates.Ready, PublicationReadinessStates.AlreadyThere), (read[0].State, read[1].State));
        // What the family's one product lacks is every card's: here the brand's own cards all lose their stock row.
        await WriteAsync(db => db.InventoryItems.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(s => s.SetProperty(x => x.LocationCode, "OTHER")));
        read = await ReadCardsAsync(store, 0, 2);
        Assert.All(read.Values, item => Assert.Equal("INVENTORY_REQUIRED", Assert.Single(item.Gaps).Code));
        Assert.Equal(read[0].Gaps[0].Message, read[2].Gaps[0].Message);
        await SendsAsReadAsync(store, read);
    }

    // A card on Trendyol's unapproved list goes as an update of what Trendyol holds: its check lists every reason too.
    [PostgreSqlFact]
    public async Task ACardTrendyolHoldsUnapprovedListsEveryReason()
    {
        var store = await ReadyStoreAsync("TRENDYOL");
        await WriteAsync(async db =>
        {
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = store.Connection.Id, ProductId = store.CardIds[0], ExternalId = "MZ300", Version = 1 });
            await db.SaveChangesAsync();
        });
        await WriteAsync(db => db.ChannelListingProfiles.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Source, ChannelListingProfileSource.MarketplaceImport)));
        Assert.Equal(PublicationReadinessStates.Ready, (await ReadAsync(store)).State);
        await WriteAsync(db => db.BrandMappings.Where(x => x.ConnectionId == store.Connection.Id).ExecuteDeleteAsync());
        await WriteAsync(db => db.ChannelListingProfiles.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.TitleOverride, new string('a', 130))));
        var read = await ReadAsync(store);
        Assert.Equal(["BRAND_MAPPING_REQUIRED", "PRODUCT_TITLE_INVALID"], read.Gaps.Select(x => x.Code).Order(StringComparer.Ordinal));
        await SendsAsReadAsync(store, new() { [0] = read });
    }

    // A card on Trendyol with two new sizes, MZ300-3XL and MZ300-4XL, that nothing keeps back yet: Yayınla adds them to it.
    internal async Task<(Store Store, Guid First, Guid Second)> AddingStoreAsync()
    {
        var store = await ReadyStoreAsync("TRENDYOL");
        await using var db = fixture.CreateContext();
        var added = store.CardIds[0];
        var template = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == added).OrderBy(x => x.Id).FirstAsync();
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.VariantId == template.Id && x.ConnectionId == store.Connection.Id);
        foreach (var size in new[] { "3XL", "4XL" })
        {
            var variant = (ProductVariant)db.Entry(template).CurrentValues.ToObject();
            variant.Id = Guid.CreateVersion7();
            (variant.Sku, variant.SkuNormalized, variant.Barcode, variant.BarcodeNormalized, variant.OptionSignature) = ($"MZ300-{size}", $"MZ300-{size}", $"8699{size}", $"8699{size}", $"Renk: Bordo | Beden: {size}");
            db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = store.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 5m, Available = 5m, ProjectionVersion = 1, Version = 1 });
            var price = (ChannelOffer)db.Entry(offer).CurrentValues.ToObject();
            (price.Id, price.VariantId) = (Guid.CreateVersion7(), variant.Id);
            db.ProductVariants.Add(variant);
            db.ChannelOffers.Add(price);
        }
        foreach (var id in await db.ProductVariants.Where(x => x.ProductId == added).Select(x => x.Id).ToListAsync())
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = store.TenantId, ConnectionId = store.Connection.Id, VariantId = id, ExternalId = id.ToString("N"), Version = 1 });
        await db.SaveChangesAsync();
        var ids = await db.ProductVariants.Where(x => x.ProductId == added && x.Sku.EndsWith("XL")).OrderBy(x => x.Sku).Select(x => x.Id).ToListAsync();
        return (store, ids[0], ids[1]);
    }

    // Yayınla adding to a card already there leaves out only the variant that cannot go: the check says ready when another can, and lists
    // every reason of every variant when none can.
    [PostgreSqlFact]
    public async Task AnAddingSendIsBlockedOnlyWhenNoVariantCanGo()
    {
        var (store, first, _) = await AddingStoreAsync();
        await using var db = fixture.CreateContext();
        await db.ChannelOffers.Where(x => x.VariantId == first).ExecuteUpdateAsync(s => s.SetProperty(x => x.SalePrice, 0m));
        var read = await ReadAsync(store);
        Assert.True(read.State == PublicationReadinessStates.Ready, JsonSerializer.Serialize(read));
        // Ready, and it says which variant stays behind and why (PublicationLeftOutVariantsPostgreSqlTests: every reason).
        var warning = Assert.Single(read.Gaps);
        Assert.Equal((PublicationGapSeverities.Warn, "MZ300-3XL", "CHANNEL_OFFER_INVALID", PublicationGapFixes.ProductField), (warning.Severity, warning.VariantSku, warning.Code, warning.Fix));
        Assert.Contains("'MZ300-3XL' için TRY para birimi", warning.Message, StringComparison.Ordinal);

        // Neither can go: the first for its price, both for the desi of the model.
        await db.ProductModels.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Desi, (decimal?)null));
        read = await ReadAsync(store);
        Assert.Equal(["CHANNEL_OFFER_INVALID", "DESI_REQUIRED"], read.Gaps.Select(x => x.Code).Order(StringComparer.Ordinal));
        Assert.All(read.Gaps, gap => Assert.Equal((PublicationGapSeverities.Block, null), (gap.Severity, gap.VariantSku)));
        Assert.Equal(read.Gaps[0].Code, (await PublishAsync(store)).Error!.Code);
    }

    // Toplu Yayınla leaves a card that is there as it is, new variants or not, where Yayınla of the card adds them: each window reads its own
    // send's answer. links: how the card's older variants stand; status: the card's listing there.
    [PostgreSqlTheory]
    [InlineData(MarketplaceVariantLinkHealth.Unlinked, null, PublicationReadinessStates.AlreadyThere)]
    [InlineData(null, null, PublicationReadinessStates.AlreadyThere)]
    [InlineData(null, "LIVE", PublicationReadinessStates.AlreadyThere)]
    [InlineData(null, "APPROVAL_PENDING", PublicationReadinessStates.InProgress)]
    [InlineData(MarketplaceVariantLinkHealth.NotFound, "LIVE", PublicationReadinessStates.Ready)]
    [InlineData(null, "REJECTED", PublicationReadinessStates.Ready)]
    public async Task TheBulkCheckPassesOverTheCardsTheBulkSendDoes(string? links, string? status, string state)
    {
        var (store, _, _) = await AddingStoreAsync();
        await WriteAsync(async db =>
        {
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.HealthStatus, links).SetProperty(x => x.LastSeenAt, Start));
            if (status is not null) await db.ChannelListingProfiles.Where(x => x.ConnectionId == store.Connection.Id && x.ProductId == store.CardIds[0]).ExecuteUpdateAsync(s => s.SetProperty(x => x.ActualStatus, status));
        });
        Assert.Equal(PublicationReadinessStates.Ready, (await ReadAsync(store)).State);
        var read = await ReadAsync(store, bulk: true);
        Assert.Equal((state, 0), (read.State, read.Gaps.Count));

        await using var db = fixture.CreateContext();
        var catalog = CatalogServiceGraph.Create(db, null!, Configuration(), new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()));
        var sent = (await catalog.EnqueueBulkPublicationAsync(store.TenantId, Guid.CreateVersion7(), new([store.CardIds[0]], [store.Connection.Id]), "bulk-skip", "corr", CancellationToken.None)).Value!;
        Assert.True((sent.Queued, sent.Skipped) == (state == PublicationReadinessStates.Ready ? (1, 0) : (0, 1)), JsonSerializer.Serialize(sent));
    }

    // Closed writes are one sentence, whether the card is published or updated.
    [PostgreSqlTheory]
    [MemberData(nameof(Platforms))]
    public async Task YayinlaAndGuncelleNameClosedWritesInTheSameWords(string platform)
    {
        var store = await ReadyStoreAsync(platform);
        await WriteAsync(db => db.PlatformConnections.Where(x => x.Id == store.Connection.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.SettingsJson, x => x.SettingsJson.Replace("Enabled\":true", "Enabled\":false"))));
        await using var db = fixture.CreateContext();
        var catalog = CatalogServiceGraph.Create(db, null!, Configuration(), new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()));
        var updated = await catalog.EnqueueProductUpdateWithNoticesAsync(store.TenantId, store.CardIds[0], store.Connection.Id, "update", "corr", CancellationToken.None);
        var published = await PublishAsync(store);
        Assert.Equal("EXTERNAL_WRITES_DISABLED", updated.Error!.Code);
        Assert.Equal((published.Error!.Code, published.Error.Message), (updated.Error.Code, updated.Error.Message));
    }

    // The refusal is the answer; a database that fails the gap's own read never turns it into a server error.
    [Fact]
    public async Task ARefusalSurvivesAFailedGapRead()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Database=x;Username=x;Timeout=1").Options);
        var service = new PublicationReadinessService(db, new CatalogPublicationService(db, Configuration(), new FrozenClock(Start)));
        Assert.Null(await service.GapOfAsync(Guid.NewGuid(), Guid.NewGuid(), new("DESI_REQUIRED", "Desi girilmemiş.", 422), CancellationToken.None));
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
