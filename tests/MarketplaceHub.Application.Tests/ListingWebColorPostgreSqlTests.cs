using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A colour without a Web Color match takes the Web Color its own Trendyol listing states, on the card (ListingWebColor): the colour's
// name alone does not say it, one colour name can carry two Web Colors. A match, and a choice made on the card, are never touched.
// A variant that is live on the marketplace is never warned of (owner, 30 Dec 2026): its Web Color is there, whatever the panel lacks.
[Collection("postgres-integration")]
public sealed class ListingWebColorPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string CategoryExternalId = "700";
    private const string WebColorScope = "700/348";
    private const string Purple = "9001";
    private const string Red = "9002";

    [PostgreSqlFact]
    public async Task AListingsOwnWebColor_FillsTheCard_AndIsWhatAnUpdateSends()
    {
        var seed = await SeedAsync();

        await PullAsync(seed, Listing("1001", "Violet", "Mor", "S", "M"), Listing("1002", "Violet", "Kırmızı", "S"));

        await using var db = fixture.CreateContext();
        Assert.Equal("Mor", await CardWebColorAsync(db, seed, "1001"));
        Assert.Equal("Kırmızı", await CardWebColorAsync(db, seed, "1002"));
        Assert.Empty(await OpenWarningsAsync(db, seed));
        // The colour itself is matched to nothing: a third "Violet" may be another Web Color again.
        var violet = await db.AttributeValues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.Value == "Violet");
        Assert.False(await db.AttributeValueMappings.AnyAsync(x => x.TenantId == seed.TenantId && x.LocalId == violet.Id && x.ScopeExternalId == WebColorScope));
        Assert.All(await db.MarketplaceProductLinks.AsNoTracking().Where(x => x.TenantId == seed.TenantId).Join(db.Products, x => x.ProductId, x => x.Id, (link, card) => new { link, card }).ToListAsync(),
            row => Assert.Equal(row.card.Version, row.link.LastImportedProductVersion));

        var (filled, refusal) = await UpdateAsync(db, seed, "1001");
        Assert.Null(refusal);
        Assert.Equal([Purple, Purple], filled);
        Assert.Equal([Red], (await UpdateAsync(db, seed, "1002")).WebColors);

        // Without it the attributes of a live card cannot go: the send is refused, not sent without the Web Color.
        await db.Products.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.TrendyolWebColorValueId, (Guid?)null));
        (_, refusal) = await UpdateAsync(db, seed, "1001");
        Assert.NotNull(refusal);
        Assert.Contains("Web Color", refusal, StringComparison.Ordinal);
    }

    // The colour value was removed from the panel: Renk goes as text and says no Web Color, the card's own still goes.
    [PostgreSqlFact]
    public async Task AFilledCard_SendsItsWebColor_AlsoWithoutThePanelsColourValue()
    {
        var seed = await SeedAsync();
        await PullAsync(seed, Listing("1001", "Violet", "Mor", "S"));
        await using var db = fixture.CreateContext();
        await db.AttributeValues.Where(x => x.TenantId == seed.TenantId && x.Value == "Violet").ExecuteUpdateAsync(set => set.SetProperty(x => x.IsActive, false));

        Assert.Equal([Purple], (await UpdateAsync(db, seed, "1001")).WebColors);
    }

    [PostgreSqlFact]
    public async Task AMatchedColour_AndAChoiceMadeOnTheCard_StayAsTheyAre()
    {
        var seed = await SeedAsync();
        await PullAsync(seed, Listing("1001", "Lila", null, "S"), Listing("1002", "Violet", null, "S"), Listing("1003", "Mor", "Kırmızı", "S"));
        Guid chosen;
        await using (var db = fixture.CreateContext())
        {
            var lilac = await db.AttributeValues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.Value == "Lila");
            db.AttributeValueMappings.Add(new AttributeValueMapping { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, SnapshotId = seed.WebColorSnapshotId, LocalId = lilac.Id, ScopeExternalId = WebColorScope, ExternalId = Red, Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
            chosen = lilac.Id;
            var card = await CardAsync(db, seed, "1002");
            card.TrendyolWebColorValueId = chosen;
            card.BumpVersion();
            await db.SaveChangesAsync();
        }

        await PullAsync(seed, Listing("1001", "Lila", "Mor", "S"), Listing("1002", "Violet", "Mor", "S"), Listing("1003", "Mor", "Kırmızı", "S"));

        await using var check = fixture.CreateContext();
        Assert.Null(await CardWebColorAsync(check, seed, "1001"));
        Assert.Equal(chosen, (await CardAsync(check, seed, "1002")).TrendyolWebColorValueId);
        // A colour named as a Web Color is that one: today's exact match stays.
        Assert.Null(await CardWebColorAsync(check, seed, "1003"));
    }

    // Nothing certain is said: no Web Color, a name the list lacks, sizes that differ, a card holding another colour as well. The listing
    // still waits for Trendyol's approval, so its variants are warned of.
    [PostgreSqlTheory]
    [InlineData(null, null)]
    [InlineData("Eflatun", "Eflatun")]
    [InlineData("Mor", "Kırmızı")]
    [InlineData("Mor", null)]
    public async Task AListingThatDoesNotSayOneWebColor_KeepsTheWarning(string? first, string? second)
    {
        // Asked for by the category, so the field is known although the listing leaves it out.
        var seed = await SeedAsync(webColorRequired: true);
        var listing = Listing("1001", "Violet", first, "S", "M");
        listing = listing with { Variants = [listing.Variants[0], Listing("1001", "Violet", second, "S", "M").Variants[1]] };

        await PullAsync(seed, Waiting(listing));

        await using var db = fixture.CreateContext();
        Assert.Null(await CardWebColorAsync(db, seed, "1001"));
        Assert.Equal(2, (await OpenWarningsAsync(db, seed)).Count);
    }

    [PostgreSqlFact]
    public async Task ACardHoldingAnotherColourToo_IsNotFilled()
    {
        var seed = await SeedAsync();
        await PullAsync(seed, Waiting(Listing("1001", "Violet", null, "S")));
        await using (var db = fixture.CreateContext())
        {
            db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = (await CardAsync(db, seed, "1001")).Id, Sku = "OTHER", SkuNormalized = "OTHER", ModelCode = "MDL1001", OptionSignature = "Renk: Lila | Beden: S", Status = ProductStatus.Active, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
            await db.SaveChangesAsync();
        }

        await PullAsync(seed, Waiting(Listing("1001", "Violet", "Mor", "S")));

        await using var check = fixture.CreateContext();
        Assert.Null(await CardWebColorAsync(check, seed, "1001"));
        Assert.Single(await OpenWarningsAsync(check, seed));
    }

    // The card was pulled when nothing read the listing's Web Color: the listing has not changed since, and is not written again. The
    // daily pass may have closed the warning meanwhile (the variant is live); the card is filled all the same.
    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AnUnchangedListing_FillsTheWarnedCard_Once(bool editedInThePanel, bool closedByTheDailyPass)
    {
        var seed = await SeedAsync();
        var listing = Listing("1001", "Violet", "Mor", "S", "M");
        await PullAsync(seed, listing);
        Guid productId;
        await using (var db = fixture.CreateContext())
        {
            var card = await CardAsync(db, seed, "1001");
            productId = card.Id;
            card.TrendyolWebColorValueId = null;
            if (editedInThePanel) card.BumpVersion();
            var violet = await db.AttributeValues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.Value == "Violet");
            foreach (var variant in await db.ProductVariants.Where(x => x.ProductId == card.Id).ToListAsync()) Warn(db, seed, card.Id, variant.Id, violet.Id);
            await db.SaveChangesAsync();
        }
        if (closedByTheDailyPass)
        {
            await CloseDailyAsync(seed);
            await using var db = fixture.CreateContext();
            Assert.Empty(await OpenWarningsAsync(db, seed));
        }

        await PullAsync(seed, listing);

        long version;
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal("Mor", await CardWebColorAsync(db, seed, "1001"));
            Assert.Empty(await OpenWarningsAsync(db, seed));
            var link = await db.MarketplaceProductLinks.AsNoTracking().SingleAsync(x => x.ProductId == productId);
            version = (await CardAsync(db, seed, "1001")).Version;
            // The fill is no panel edit, and does not hide one either.
            Assert.Equal(editedInThePanel, link.LastImportedProductVersion != version);
        }

        await PullAsync(seed, listing);

        await using var check = fixture.CreateContext();
        Assert.Equal(version, (await CardAsync(check, seed, "1001")).Version);
    }

    [PostgreSqlFact]
    public async Task OnlyTheVariantThatIsNotLive_IsWarnedOf_UntilItIsLiveAgain()
    {
        var seed = await SeedAsync(webColorRequired: true);
        RemoteCatalogProduct Read(string title) => Listing("1001", "Violet", null, [.. Enumerable.Range(1, 24).Select(size => $"B{size}")]) with { Title = title };
        await PullAsync(seed, Read("Bluz"));
        await using var db = fixture.CreateContext();
        Assert.Empty(await OpenWarningsAsync(db, seed));
        Assert.Null(await CardWebColorAsync(db, seed, "1001"));

        var cut = await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId && x.ExternalId == "1001-B7").Select(x => x.VariantId).SingleAsync();
        for (var round = 1; round <= 2; round++)
        {
            await SetHealthAsync(db, cut, MarketplaceVariantLinkHealth.Unlinked);
            await PullAsync(seed, Read($"Bluz {round}"));
            Assert.Contains($":{cut}:", Assert.Single(await OpenWarningsAsync(db, seed)), StringComparison.Ordinal);

            await SetHealthAsync(db, cut, null);
            await PullAsync(seed, Read($"Bluz {round} yine"));
            Assert.Empty(await OpenWarningsAsync(db, seed));
            Assert.EndsWith("— varyant pazaryerinde yayında.", await db.OperationalIssues.Where(x => x.TenantId == seed.TenantId && x.Code == WebColorIssues.MappingRequiredCode).Select(x => x.Summary).SingleAsync(), StringComparison.Ordinal);
        }
    }

    [PostgreSqlFact]
    public async Task ARefusedListing_IsWarnedOf_UntilTrendyolApprovesIt()
    {
        var seed = await SeedAsync(webColorRequired: true);
        var listing = Listing("1001", "Violet", null, "S", "M");
        await PullAsync(seed, listing with { IsPendingApproval = true, ApprovalStatus = "REJECTED" });
        await using var db = fixture.CreateContext();
        Assert.Equal(2, (await OpenWarningsAsync(db, seed)).Count);

        await PullAsync(seed, listing with { Title = "Bluz onaylı" });
        Assert.Empty(await OpenWarningsAsync(db, seed));
    }

    // The warnings written before the rule: the daily pass closes a live variant's, of either kind, and says why.
    [PostgreSqlFact]
    public async Task TheDailyPass_ClosesTheWarningsOfLiveVariantsAlone()
    {
        var seed = await SeedAsync(webColorRequired: true);
        await PullAsync(seed, Listing("1001", "Violet", null, "LIVE", "GONE", "CUT", "HELD", "ELSEWHERE"));
        await using var db = fixture.CreateContext();
        var card = await CardAsync(db, seed, "1001");
        var violet = await db.AttributeValues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.Value == "Violet");
        var variants = await db.ProductVariants.Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.Sku.Split('-')[^1], x => x.Id);
        foreach (var variantId in variants.Values) Warn(db, seed, card.Id, variantId, violet.Id);
        // Another marketplace that lists no Web Color lost the variant: it is not where the warning comes from.
        var n11 = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.N11, Environment = "PRODUCTION", DisplayName = "n11", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", SettingsJson = "{}", ApiVersion = "v1", Version = 1 };
        db.PlatformConnections.Add(n11);
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = n11.Id, VariantId = variants["ELSEWHERE"], ExternalId = "N-1", HealthStatus = MarketplaceVariantLinkHealth.NotFound, Version = 1 });
        var profile = await db.ChannelListingProfiles.FirstOrDefaultAsync(x => x.TenantId == seed.TenantId && x.ConnectionId == seed.ConnectionId);
        if (profile is null) db.ChannelListingProfiles.Add(profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, ProductId = card.Id, Enabled = true, DesiredStatus = "ACTIVE", ActualStatus = "UNKNOWN", Version = 1 });
        await db.SaveChangesAsync();
        await db.ChannelListingVariants.Where(x => x.VariantId == variants["HELD"]).ExecuteDeleteAsync();
        db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProfileId = profile.Id, VariantId = variants["HELD"], DesiredStatus = "ACTIVE", ActualStatus = ImportedApprovalStates.Rejected });
        await db.SaveChangesAsync();
        await SetHealthAsync(db, variants["GONE"], MarketplaceVariantLinkHealth.NotFound);
        await SetHealthAsync(db, variants["CUT"], MarketplaceVariantLinkHealth.Unlinked);

        await CloseDailyAsync(seed);

        var issues = await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.TenantId && WebColorIssues.Codes.Contains(x.Code)).ToListAsync();
        foreach (var (name, variantId) in variants)
        {
            var own = issues.Where(x => x.DedupeKey.Contains($":{variantId}:", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, own.Count);
            Assert.All(own, issue => Assert.True((issue.Status == IssueStatus.Resolved) == (name is "LIVE" or "ELSEWHERE"), name));
        }
        Assert.All(issues.Where(x => x.Status == IssueStatus.Resolved), issue => Assert.Equal("x · Otomatik kapatıldı (sistem, günlük bakım): koşul artık geçerli değil — varyant pazaryerinde yayında.", issue.Summary));
    }

    // Both kinds of warning, as an earlier import wrote them.
    private void Warn(AppDbContext db, Seed seed, Guid productId, Guid variantId, Guid colourId)
    {
        foreach (var (key, code) in new[] { ($"{WebColorIssues.MappingPrefix}{productId}:{variantId}:{colourId}", WebColorIssues.MappingRequiredCode), ($"{WebColorIssues.ValuePrefix}{productId}:{variantId}:YOK", WebColorIssues.ValueUnmappedCode) })
            db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, DedupeKey = key, Code = code, Summary = "x", Status = IssueStatus.Open, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now, OccurrenceCount = 1 });
    }

    private async Task CloseDailyAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        await OrphanedOperationalIssues.ResolveAsync(db, seed.TenantId, fixture.Now, 500, 5, OrphanedOperationalIssues.MaintenanceActor, CancellationToken.None);
    }

    private static Task<int> SetHealthAsync(AppDbContext db, Guid variantId, string? health) =>
        db.MarketplaceVariantLinks.Where(x => x.VariantId == variantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, health));

    private static RemoteCatalogProduct Waiting(RemoteCatalogProduct listing) => listing with { IsPendingApproval = true, ApprovalStatus = "PENDING_APPROVAL" };

    private static async Task<Product> CardAsync(AppDbContext db, Seed seed, string listingId)
    {
        var productId = await db.MarketplaceProductLinks.Where(x => x.TenantId == seed.TenantId && x.ConnectionId == seed.ConnectionId && x.ExternalId == listingId).Select(x => x.ProductId).SingleAsync();
        return await db.Products.SingleAsync(x => x.TenantId == seed.TenantId && x.Id == productId);
    }

    private static async Task<string?> CardWebColorAsync(AppDbContext db, Seed seed, string listingId)
    {
        var valueId = (await CardAsync(db, seed, listingId)).TrendyolWebColorValueId;
        return valueId is null ? null : (await db.AttributeValues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.Id == valueId)).Value;
    }

    private static async Task<List<string>> OpenWarningsAsync(AppDbContext db, Seed seed) =>
        await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.Status != IssueStatus.Resolved && WebColorIssues.Codes.Contains(x.Code)).Select(x => x.DedupeKey).ToListAsync();

    // The Web Color of each variant in the attribute update ("Özellikler") of the live card, or why it is refused.
    private static async Task<(List<string> WebColors, string? Refusal)> UpdateAsync(AppDbContext db, Seed seed, string listingId)
    {
        var card = await CardAsync(db, seed, listingId);
        db.ChangeTracker.Clear();
        var draft = await new ProductUpdateComposer(db, new ConfigurationBuilder().Build()).BuildAsync(seed.TenantId, card.Id, seed.ConnectionId, CancellationToken.None,
            new ProductUpdateSections(true, false, false, Hepsiburada: false, ContentParts: new(false, false, false, Attributes: true)));
        if (!draft.Succeeded) return ([], $"{draft.Error!.Code}: {draft.Error.Message}");
        using var payload = JsonDocument.Parse(draft.Value!.Publication.ApprovedContentPayloadJson);
        return ([.. payload.RootElement.GetProperty("items").EnumerateArray().SelectMany(item => item.GetProperty("attributes").EnumerateArray())
            .Where(attribute => attribute.GetProperty("attributeId").GetInt64() == 348).Select(attribute => attribute.GetProperty("attributeValueId").GetRawText())], null);
    }

    private static RemoteCatalogProduct Listing(string id, string colour, string? webColor, params string[] sizes) =>
        new(id, $"MDL{id}", "Bluz", "Açıklama", "456", "Marka", CategoryExternalId, "Bluz", [$"https://cdn.example.com/{id}.jpg"],
            [.. sizes.Select(size =>
            {
                var options = new Dictionary<string, string> { ["Renk"] = colour, ["Beden"] = size };
                if (webColor is not null) options["Web Color"] = webColor;
                return new RemoteCatalogVariant($"{id}-{size}", $"SKU-{id}-{size}", $"869{id}{size}", $"MDL{id}", options, false, 250m, 300m, 10m, 2m, "TRY", "{}", Desi: 1m);
            })], "{}");

    private async Task PullAsync(Seed seed, params RemoteCatalogProduct[] listings)
    {
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, new NoReferencePort(), new CatalogPort(listings), null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ProductSync, "{\"full\":true,\"updateExistingProducts\":true,\"includePendingApproval\":true}", $"web-color-{Guid.NewGuid():N}", CancellationToken.None);
        Assert.True(result.Succeeded, result.ErrorSummary);
        Assert.Empty(await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.Code == "PRODUCT_IMPORT_FAILED").Select(x => x.Summary).ToListAsync());
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid WebColorSnapshotId);

    private async Task<Seed> SeedAsync(bool webColorRequired = false)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"listwc-{Guid.NewGuid():N}", DisplayName = "listwc", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.Trendyol, Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", SettingsJson = "{}", ApiVersion = "v1", Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        ReferenceSnapshot List(string type, string scope, bool custom, params (string Id, string Name)[] items)
        {
            var snapshot = new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = type, ScopeExternalId = scope, SourceVersion = "test", ContentHash = $"hash-{type}-{scope}", FetchedAt = now, IsCurrent = true, ItemCount = items.Length };
            db.ReferenceSnapshots.Add(snapshot);
            db.ReferenceItems.AddRange(items.Select((item, index) => new ReferenceItem
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                SnapshotId = snapshot.Id,
                ResourceType = type,
                ParentExternalId = scope.Length == 0 ? null : scope,
                ExternalId = item.Id,
                Name = item.Name,
                NormalizedName = CatalogKeyNormalizer.Key(item.Name),
                Path = item.Name,
                IsLeaf = true,
                IsActive = true,
                IsRequired = webColorRequired && item.Name == "Web Color",
                AllowsCustomValue = custom && item.Name == "Renk",
                AllowsMultipleValues = false,
                PayloadHash = "h",
                SortOrder = index
            }));
            return snapshot;
        }
        List("CATEGORIES", "", false, (CategoryExternalId, "Bluz"));
        List("BRANDS", "", false, ("456", "Marka"));
        List("CATEGORY_ATTRIBUTES", CategoryExternalId, true, ("47", "Renk"), ("348", "Web Color"), ("338", "Beden"));
        List("ATTRIBUTE_VALUES", $"{CategoryExternalId}/47", false);
        List("ATTRIBUTE_VALUES", $"{CategoryExternalId}/338", false, ("3381", "S"), ("3382", "M"));
        var webColors = List("ATTRIBUTE_VALUES", WebColorScope, false, (Purple, "Mor"), (Red, "Kırmızı"));
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, webColors.Id);
    }

    // Every reference the pull needs is seeded and fresh; anything else it asks for comes back empty.
    private sealed class NoReferencePort : IReferenceDataPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteReferenceItem>>> ReadAsync(AdapterContext context, ReferenceResource resource, AdapterPageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteReferenceItem>>.Success(new([], null, false, 0)));
    }

    private sealed class CatalogPort(RemoteCatalogProduct[] listings) : IProductPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(listings, null, false, listings.Length)));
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
