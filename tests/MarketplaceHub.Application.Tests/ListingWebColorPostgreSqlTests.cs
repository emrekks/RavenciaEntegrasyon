using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A send whose colour has no Web Color match gives Trendyol the Web Color it itself showed for the colour (TrendyolOwnWebColors), so the
// attribute list does not delete it; nothing of it is stored in the panel. A choice on the card and a match of the colour come first.
// A variant that is live on the marketplace is not warned of (owner, 30 Dec 2026): its Web Color is there, whatever the panel lacks.
[Collection("postgres-integration")]
public sealed class ListingWebColorPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string CategoryExternalId = "700";
    private const string WebColorScope = "700/348";
    private const string Purple = "9001";
    private const string Red = "9002";
    private const string WebColorRefusal = "Web Color: Violet";

    [PostgreSqlFact]
    public async Task AnUpdateSendsTheWebColorTrendyolShows_AsItIsThereNow()
    {
        var seed = await SeedAsync();
        await PullAsync(seed, Listing("1001", "Violet", "Mor", "S", "M"), Listing("1002", "Violet", "Kırmızı", "S"));
        await using var db = fixture.CreateContext();

        Assert.Equal([Purple, Purple], (await UpdateAsync(db, seed, "1001")).WebColors);
        Assert.Equal([Red], (await UpdateAsync(db, seed, "1002")).WebColors);
        Assert.Equal(["Violet"], await OwnWebColorsAsync(db, seed, "1001"));
        // Nothing is written in the panel: no choice on the card, no match of the colour, no panel colour named after a Web Color.
        Assert.Null((await CardAsync(db, seed, "1001")).TrendyolWebColorValueId);
        var colours = await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync();
        Assert.DoesNotContain(colours, x => x.Value is "Mor" or "Kırmızı");
        var violet = colours.Single(x => x.Value == "Violet").Id;
        Assert.False(await db.AttributeValueMappings.AnyAsync(x => x.TenantId == seed.TenantId && x.LocalId == violet && x.ScopeExternalId == WebColorScope));

        // The Web Color, then the colour itself, changed on Trendyol: the next read says so and the update follows.
        await PullAsync(seed, Listing("1001", "Violet", "Kırmızı", "S", "M"));
        Assert.Equal([Red, Red], (await UpdateAsync(db, seed, "1001")).WebColors);
        await PullAsync(seed, Listing("1001", "Lila", "Mor", "S", "M"));
        await db.ProductOptionValues.Where(x => x.TenantId == seed.TenantId && x.Label == "Violet").ExecuteUpdateAsync(set => set.SetProperty(x => x.Label, "Lila"));
        Assert.Equal([Purple, Purple], (await UpdateAsync(db, seed, "1001")).WebColors);
    }

    [PostgreSqlFact]
    public async Task TheCardsChoice_ThenTheColoursMatch_ComeBeforeTheRead()
    {
        var seed = await SeedAsync();
        await PullAsync(seed, Listing("1001", "Violet", "Mor", "S"), Listing("1002", "Lila", "Mor", "S"));
        await using var db = fixture.CreateContext();
        var lilac = await db.AttributeValues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.Value == "Lila");
        db.AttributeValueMappings.Add(new AttributeValueMapping { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, SnapshotId = seed.WebColorSnapshotId, LocalId = lilac.Id, ScopeExternalId = WebColorScope, ExternalId = Red, Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
        await db.SaveChangesAsync();

        Assert.Equal([Red], (await UpdateAsync(db, seed, "1002")).WebColors);
        Assert.Equal([Purple], (await UpdateAsync(db, seed, "1001")).WebColors);
        await ChooseAsync(db, seed, "1001", lilac.Id);
        Assert.Equal([Red], (await UpdateAsync(db, seed, "1001")).WebColors);
    }

    // A card whose Renk is an attribute of the card, not an option of its variants: the same order, and a match is never called missing.
    [PostgreSqlFact]
    public async Task AColourGivenOnTheCard_GoesByItsMatch_ThenByTheRead()
    {
        var seed = await SeedAsync();
        await PullAsync(seed, Listing("1001", "Violet", "Mor", "S", "M"));
        await using var db = fixture.CreateContext();
        var card = await CardAsync(db, seed, "1001");
        var violet = await db.AttributeValues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.Value == "Violet");
        var colourOption = db.ProductOptionValues.Where(x => x.TenantId == seed.TenantId && x.Label == "Violet");
        await db.VariantOptionValues.Where(x => x.TenantId == seed.TenantId && colourOption.Any(value => value.Id == x.OptionValueId)).ExecuteDeleteAsync();
        await colourOption.ExecuteDeleteAsync();
        await db.ProductAttributeAssignments.Where(x => x.TenantId == seed.TenantId && x.AttributeId == violet.AttributeId).ExecuteDeleteAsync();
        db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = card.Id, AttributeId = violet.AttributeId, ValueId = violet.Id });
        await db.SaveChangesAsync();
        Assert.Equal([Purple, Purple], (await UpdateAsync(db, seed, "1001")).WebColors);

        db.AttributeValueMappings.Add(new AttributeValueMapping { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, SnapshotId = seed.WebColorSnapshotId, LocalId = violet.Id, ScopeExternalId = WebColorScope, ExternalId = Red, Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
        await db.SaveChangesAsync();
        Assert.Equal([Red, Red], (await UpdateAsync(db, seed, "1001")).WebColors);

        // A read kept before the colours were noted, the field held there: the match still goes and nothing is left out.
        await db.ChannelListingProfiles.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.RemoteAttributesJson, CardAttributeReads.ToJson([new("47", null), new("348", Purple)])));
        var matched = await UpdateAsync(db, seed, "1001");
        Assert.Null(matched.Refusal);
        Assert.Equal([Red, Red], matched.WebColors);
        Assert.Empty(matched.LeftOut);

        // Without the match it is missing, and Trendyol holds one: the list stops.
        await db.AttributeValueMappings.Where(x => x.TenantId == seed.TenantId && x.LocalId == violet.Id && x.ScopeExternalId == WebColorScope).ExecuteDeleteAsync();
        Assert.Contains(WebColorRefusal, (await UpdateAsync(db, seed, "1001")).Refusal, StringComparison.Ordinal);
    }

    // What is not certain is not sent: today's refusal stays, on the publish card too.
    [PostgreSqlTheory]
    [InlineData("old read")]
    [InlineData("other category")]
    [InlineData("two contents that differ")]
    [InlineData("one content without")]
    [InlineData("value no longer listed")]
    [InlineData("kept before the colour was noted")]
    [InlineData("colour changed in the panel")]
    [InlineData("another store's read")]
    [InlineData("another value sent since")]
    public async Task AReadThatIsNotCertain_IsNotSent(string why)
    {
        var seed = await SeedAsync();
        await PullAsync(seed, Listing("1001", "Violet", "Mor", "S"));
        await using var db = fixture.CreateContext();
        var card = await CardAsync(db, seed, "1001");
        var profiles = db.ChannelListingProfiles.Where(x => x.TenantId == seed.TenantId && x.ProductId == card.Id);
        CardAttribute Renk(string? webColor, string category = CategoryExternalId) => new("47", null) { Colour = "Violet", WebColor = webColor, Category = category };
        Task ShowAsync(params CardAttribute[] read) => profiles.ExecuteUpdateAsync(set => set.SetProperty(x => x.RemoteAttributesJson, CardAttributeReads.ToJson([.. read, new("348", Purple)])));
        await ShowAsync(Renk(Purple));
        Assert.Equal([Purple], (await UpdateAsync(db, seed, "1001")).WebColors);

        switch (why)
        {
            case "old read": await profiles.ExecuteUpdateAsync(set => set.SetProperty(x => x.RemoteAttributesReadAt, fixture.Now.AddDays(-8))); break;
            case "other category": await ShowAsync(Renk(Purple, "701")); break;
            case "two contents that differ": await ShowAsync(Renk(Purple), Renk(Red)); break;
            case "one content without": await ShowAsync(Renk(Purple), Renk(null)); break;
            case "value no longer listed": await db.ReferenceItems.Where(x => x.TenantId == seed.TenantId && x.SnapshotId == seed.WebColorSnapshotId && x.ExternalId == Purple).ExecuteUpdateAsync(set => set.SetProperty(x => x.IsActive, false)); break;
            case "kept before the colour was noted": await ShowAsync(new CardAttribute("47", null)); break;
            case "colour changed in the panel": await db.ProductOptionValues.Where(x => x.TenantId == seed.TenantId && x.Label == "Violet").ExecuteUpdateAsync(set => set.SetProperty(x => x.Label, "Lila")); break;
            case "another store's read":
                var other = Store(seed.TenantId);
                db.PlatformConnections.Add(other);
                db.ChannelListingProfiles.Add(new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = other.Id, ProductId = card.Id, Enabled = true, DesiredStatus = "ACTIVE", ActualStatus = "UNKNOWN", RemoteAttributesJson = CardAttributeReads.ToJson([Renk(Purple)]), RemoteAttributesReadAt = fixture.Now, Version = 1 });
                await db.SaveChangesAsync();
                await profiles.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteUpdateAsync(set => set.SetProperty(x => x.RemoteAttributesJson, (string?)null));
                break;
            default: await SentAsync(db, seed, card.Id, Purple); Assert.Equal([Purple], (await UpdateAsync(db, seed, "1001")).WebColors); await SentAsync(db, seed, card.Id, Red); break;
        }

        var (sent, refusal, _) = await UpdateAsync(db, seed, "1001");
        Assert.Empty(sent);
        Assert.Contains(why == "colour changed in the panel" ? "Web Color: Lila" : WebColorRefusal, refusal, StringComparison.Ordinal);
        if (why != "colour changed in the panel") Assert.Empty(await OwnWebColorsAsync(db, seed, "1001"));
    }

    // A card of two colours, each a content of its own on Trendyol: every variant goes with its colour's.
    [PostgreSqlFact]
    public async Task ACardOfTwoColours_SendsEachItsOwn()
    {
        var seed = await SeedAsync();
        var listing = Listing("1001", "Violet", "Mor", "S", "M");
        await PullAsync(seed, listing with { Variants = [listing.Variants[0], Listing("1001", "Lila", "Mor", "S", "M").Variants[1]] });
        await using var db = fixture.CreateContext();
        Task ShowAsync(params CardAttribute[] read) => db.ChannelListingProfiles.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.RemoteAttributesJson, CardAttributeReads.ToJson(read)));
        CardAttribute Renk(string? colour, string? webColor) => new("47", null) { Colour = colour, WebColor = webColor, Category = CategoryExternalId };

        await ShowAsync(Renk("Violet", Purple), Renk("Lila", Red));
        Assert.Equal([Purple, Red], (await UpdateAsync(db, seed, "1001")).WebColors.Order());
        Assert.Equal(["Lila", "Violet"], await OwnWebColorsAsync(db, seed, "1001"));
        // One colour's is unknown: the card stops for it. A content whose colour is not known leaves both open.
        await ShowAsync(Renk("Violet", Purple), Renk("Lila", null));
        Assert.Contains("Web Color: Lila", (await UpdateAsync(db, seed, "1001")).Refusal, StringComparison.Ordinal);
        await ShowAsync(Renk("Violet", Purple), Renk("Lila", Red), Renk(null, null));
        Assert.Contains("Web Color", (await UpdateAsync(db, seed, "1001")).Refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRead_NotesAContentsColourWithItsWebColor()
    {
        static CardAttribute Renk(string rawJson) => Assert.Single(CardAttributeReads.FromRawJson(rawJson, "700")!, field => field.Id == "47");
        const string colour = """{"attributeId":47,"attributeName":"Renk","attributeValue":"Violet"}""";
        const string purple = """{"attributeId":348,"attributeName":"Web Color","attributeValueId":9001,"attributeValue":"Mor"}""";
        Assert.Equal(new CardAttribute("47", null) { Colour = "Violet", WebColor = "9001", Category = "700" }, Renk($$"""{"attributes":[{{colour}},{{purple}}]}"""));
        Assert.Equal("9001", Renk($$"""{"attributes":[{{colour}},{"attributeId":348,"attributeName":"Web Color","attributeValues":[{"attributeValueId":9001,"attributeValue":"Mor"}]}]}""").WebColor);
        Assert.Equal(("Violet", null), (Renk($$"""{"attributes":[{{colour}}]}""").Colour, Renk($$"""{"attributes":[{{colour}}]}""").WebColor));
        // Sizes that name another colour of their own: whose value it is cannot be told.
        Assert.Null(Renk($$"""{"attributes":[{{colour}},{{purple}}],"variants":[{"attributes":[{"attributeId":47,"attributeName":"Renk","attributeValue":"Lila"}]}]}""").Colour);
        Assert.Equal("""[{"id":"338","valueId":"1"}]""", CardAttributeReads.ToJson([new("338", "1")]));
    }

    // The panel's colour value was removed and the category does not ask for a Web Color: the list went without it and deleted Trendyol's.
    [PostgreSqlFact]
    public async Task AColourThePanelNoLongerHolds_NeverDeletesTrendyolsWebColor()
    {
        var seed = await SeedAsync();
        await PullAsync(seed, Listing("1001", "Violet", "Mor", "S"), Listing("1002", "Violet", null, "S"));
        await using var db = fixture.CreateContext();
        await db.AttributeValues.Where(x => x.TenantId == seed.TenantId && x.Value == "Violet").ExecuteUpdateAsync(set => set.SetProperty(x => x.IsActive, false));

        Assert.Equal([Purple], (await UpdateAsync(db, seed, "1001")).WebColors);
        // Trendyol shows none: nothing is deleted, the update goes and says what it goes without.
        var none = await UpdateAsync(db, seed, "1002");
        Assert.Equal((0, null, "Web Color: Violet"), (none.WebColors.Count, none.Refusal, Assert.Single(none.LeftOut)));

        // No fresh read, a card that came from Trendyol: it may hold one, so the list stops; the pictures alone go.
        await db.ChannelListingProfiles.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.RemoteAttributesReadAt, fixture.Now.AddDays(-8)));
        var (_, refusal, _) = await UpdateAsync(db, seed, "1001");
        Assert.StartsWith(PublicationValueRefusal.Code, refusal, StringComparison.Ordinal);
        Assert.Contains(WebColorRefusal, refusal, StringComparison.Ordinal);
        Assert.Null((await UpdateAsync(db, seed, "1001", pictures: true)).Refusal);

        // A first send deletes nothing: it goes, with the value named as left out.
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
        await db.ChannelListingVariants.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
        var first = await Composer(db).BuildAsync(seed.TenantId, (await CardAsync(db, seed, "1001")).Id, seed.ConnectionId, CancellationToken.None, onlyUnsentVariants: true);
        Assert.True(first.Succeeded, first.Error?.Message);
        Assert.Equal(["Web Color: Violet"], first.Value!.LeftOutValues.Select(PublicationValueRefusal.LeftOutLabel));
    }

    // A size added to a live card, and a size whose link broke: the publish card's check and the send say the same.
    [PostgreSqlFact]
    public async Task AVariantThatIsNotThere_GoesWithTrendyolsWebColor_OrIsNamedOnThePublishCard()
    {
        var seed = await SeedAsync();
        await PullAsync(seed, Listing("1001", "Violet", "Mor", "S", "M"));
        await using var db = fixture.CreateContext();
        var card = await CardAsync(db, seed, "1001");
        var gone = await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId && x.ExternalId == "1001-M").Select(x => x.VariantId).SingleAsync();
        await SetHealthAsync(db, gone, MarketplaceVariantLinkHealth.NotFound);

        var adding = await Composer(db).BuildAsync(seed.TenantId, card.Id, seed.ConnectionId, CancellationToken.None, onlyUnsentVariants: true);
        Assert.True(adding.Succeeded, adding.Error?.Message);
        Assert.True(adding.Value!.AddsToListing);
        Assert.Equal([Purple], WebColorsOf(adding.Value.PayloadJson));
        Assert.DoesNotContain(await PublishGapsAsync(db, seed, card.Id), gap => gap.Contains("Web Color", StringComparison.Ordinal));

        // No Web Color known for it: the card names the missing match, whatever became of the import's warning.
        await db.ChannelListingProfiles.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.RemoteAttributesReadAt, fixture.Now.AddDays(-8)));
        Assert.Empty(await OpenWarningsAsync(db, seed));
        Assert.Contains(await PublishGapsAsync(db, seed, card.Id), gap => gap.Contains(WebColorRefusal, StringComparison.Ordinal));
        adding = await Composer(db).BuildAsync(seed.TenantId, card.Id, seed.ConnectionId, CancellationToken.None, onlyUnsentVariants: true);
        Assert.Contains(WebColorRefusal, adding.Error!.Message, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task OnlyTheVariantThatIsNotLive_IsWarnedOf_UntilItIsLiveAgain()
    {
        var seed = await SeedAsync(webColorRequired: true);
        RemoteCatalogProduct Read(string title) => Listing("1001", "Violet", null, [.. Enumerable.Range(1, 24).Select(size => $"B{size}")]) with { Title = title };
        await PullAsync(seed, Read("Bluz"));
        await using var db = fixture.CreateContext();
        Assert.Empty(await OpenWarningsAsync(db, seed));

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

    // On the unapproved list nothing is live, whatever the state is called. The daily pass knows it by the stored state: one the panel does
    // not know is stored nowhere, and its warning closes there before the approval.
    [PostgreSqlTheory]
    [InlineData("PENDING_APPROVAL", 2)]
    [InlineData("REJECTED", 2)]
    [InlineData("BIR_YENI_DURUM", 0)]
    public async Task AListingNotApproved_IsWarnedOf_UntilTrendyolApprovesIt(string status, int openAfterTheDailyPass)
    {
        var seed = await SeedAsync(webColorRequired: true);
        var listing = Listing("1001", "Violet", null, "S", "M");
        await PullAsync(seed, listing with { IsPendingApproval = true, ApprovalStatus = status });
        await using var db = fixture.CreateContext();
        Assert.Equal(2, (await OpenWarningsAsync(db, seed)).Count);
        await CloseDailyAsync(seed);
        Assert.Equal(openAfterTheDailyPass, (await OpenWarningsAsync(db, seed)).Count);

        await PullAsync(seed, listing with { Title = "Bluz onaylı" });
        await CloseDailyAsync(seed);
        Assert.Empty(await OpenWarningsAsync(db, seed));
    }

    // Live on one Trendyol store and gone from the other: the first store's pull opens nothing and closes nothing of the other's, so the
    // warning does not come and go with every round; it closes once the variant is live on both.
    [PostgreSqlFact]
    public async Task TwoStores_DoNotOpenAndCloseTheWarningInTurn()
    {
        var seed = await SeedAsync(webColorRequired: true);
        var second = await SeedStoreAsync(seed.TenantId, webColorRequired: true);
        RemoteCatalogProduct Read(string title) => Listing("1001", "Violet", null, "S") with { Title = title };
        await PullAsync(seed, Read("Bluz"));
        await using var db = fixture.CreateContext();
        var card = await CardAsync(db, seed, "1001");
        // The same card on the second store.
        db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = second.ConnectionId, ProductId = card.Id, ExternalId = "1001", Version = 1 });
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = second.ConnectionId, VariantId = await db.ProductVariants.Where(x => x.ProductId == card.Id).Select(x => x.Id).SingleAsync(), ExternalId = "1001-S", Version = 1 });
        await db.SaveChangesAsync();
        await PullAsync(second, Read("Bluz"));
        Assert.Equal(1, await db.Products.CountAsync(x => x.TenantId == seed.TenantId));
        Task CutAsync(string? health) => db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId && x.ConnectionId == second.ConnectionId).ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, health));
        for (var round = 1; round <= 3; round++)
        {
            await CutAsync(MarketplaceVariantLinkHealth.Unlinked);
            await PullAsync(second, Read($"Bluz {round}"));
            Assert.Single(await OpenWarningsAsync(db, seed));
            await PullAsync(seed, Read($"Bluz {round}"));
            Assert.Single(await OpenWarningsAsync(db, seed));
            await CloseDailyAsync(seed);
            Assert.Single(await OpenWarningsAsync(db, seed));
        }
        Assert.Equal(1, await db.OperationalIssues.CountAsync(x => x.TenantId == seed.TenantId && WebColorIssues.Codes.Contains(x.Code)));

        await CutAsync(null);
        await PullAsync(seed, Read("Bluz son"));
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

    private static async Task<Product> CardAsync(AppDbContext db, Seed seed, string listingId)
    {
        var productId = await db.MarketplaceProductLinks.Where(x => x.TenantId == seed.TenantId && x.ConnectionId == seed.ConnectionId && x.ExternalId == listingId).Select(x => x.ProductId).SingleAsync();
        return await db.Products.SingleAsync(x => x.TenantId == seed.TenantId && x.Id == productId);
    }

    private static async Task ChooseAsync(AppDbContext db, Seed seed, string listingId, Guid valueId)
    {
        var card = await CardAsync(db, seed, listingId);
        card.TrendyolWebColorValueId = valueId;
        card.BumpVersion();
        await db.SaveChangesAsync();
    }

    // The colours the publish card is told the send takes from Trendyol.
    private async Task<IReadOnlyList<string>> OwnWebColorsAsync(AppDbContext db, Seed seed, string listingId)
    {
        var status = await new CatalogPublicationService(db, Configuration, fixture.TimeProvider).GetPublicationStatusAsync(seed.TenantId, (await CardAsync(db, seed, listingId)).Id, seed.ConnectionId, CancellationToken.None);
        return status.Value!.AttributeHistory!.OwnWebColors ?? [];
    }

    private async Task<List<string>> PublishGapsAsync(AppDbContext db, Seed seed, Guid productId)
    {
        var read = await new PublicationReadinessService(db, new CatalogPublicationService(db, Configuration, fixture.TimeProvider)).ReadAsync(seed.TenantId, new([productId], [seed.ConnectionId]), CancellationToken.None);
        Assert.True(read.Succeeded, read.Error?.Message);
        return [.. Assert.Single(read.Value!.Items).Gaps.Select(gap => gap.Message)];
    }

    // An update of the card that went out after the read, giving Violet this Web Color.
    private async Task SentAsync(AppDbContext db, Seed seed, Guid productId, string webColor)
    {
        var id = Guid.CreateVersion7();
        var content = JsonSerializer.Serialize(new { items = new[] { new { barcode = "b", attributes = new object[] { new { attributeId = 47, customAttributeValue = "Violet" }, new { attributeId = 348, attributeValueId = long.Parse(webColor, System.Globalization.CultureInfo.InvariantCulture) } } } } });
        MarketplaceHub.Infrastructure.Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ProductUpdate,
            JsonSerializer.Serialize(new { ProductId = productId, Mode = "APPROVED", ApprovedContentPayloadJson = content }), $"product-update:{seed.ConnectionId:N}:{productId:N}:{id:N}", "test", fixture.Now)
        { Id = id, TriggerType = "user" });
        await db.SaveChangesAsync();
        await db.IntegrationJobs.Where(x => x.Id == id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded).SetProperty(x => x.CompletedAt, fixture.Now));
    }

    private static readonly IConfiguration Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();

    private ProductPublicationComposer Composer(AppDbContext db) => new(db, Configuration, timeProvider: fixture.TimeProvider);

    private static async Task<List<string>> OpenWarningsAsync(AppDbContext db, Seed seed) =>
        await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.Status != IssueStatus.Resolved && WebColorIssues.Codes.Contains(x.Code)).Select(x => x.DedupeKey).ToListAsync();

    // The Web Color of each variant in the attribute update ("Özellikler") of the live card, or why it is refused. pictures: "Görseller" instead.
    private async Task<(List<string> WebColors, string? Refusal, List<string> LeftOut)> UpdateAsync(AppDbContext db, Seed seed, string listingId, bool pictures = false)
    {
        var card = await CardAsync(db, seed, listingId);
        db.ChangeTracker.Clear();
        var draft = await new ProductUpdateComposer(db, Configuration, fixture.TimeProvider).BuildAsync(seed.TenantId, card.Id, seed.ConnectionId, CancellationToken.None,
            new ProductUpdateSections(true, false, false, Hepsiburada: false, ContentParts: new(false, false, Images: pictures, Attributes: !pictures)));
        return draft.Succeeded ? (WebColorsOf(draft.Value!.Publication.ApprovedContentPayloadJson), null, [.. (draft.Value.LeftOutValues ?? []).Select(PublicationValueRefusal.LeftOutLabel)])
            : ([], $"{draft.Error!.Code}: {draft.Error.Message}", []);
    }

    private static List<string> WebColorsOf(string payloadJson) => [.. PublicationLeftOutHistory.AttributesOfItems(payloadJson).SelectMany(attributes => attributes.EnumerateArray())
        .Where(attribute => attribute.GetProperty("attributeId").GetInt64() == 348).Select(attribute => attribute.GetProperty("attributeValueId").GetRawText())];

    private static RemoteCatalogProduct Listing(string id, string colour, string? webColor, params string[] sizes)
    {
        var attributes = new List<object> { new { attributeId = 47, attributeName = "Renk", attributeValue = colour } };
        if (webColor is not null) attributes.Add(new { attributeId = 348, attributeName = "Web Color", attributeValueId = webColor == "Mor" ? 9001 : 9002, attributeValue = webColor });
        return new(id, $"MDL{id}", "Bluz", "Açıklama", "456", "Marka", CategoryExternalId, "Bluz", [$"https://cdn.example.com/{id}.jpg"],
            [.. sizes.Select(size =>
            {
                var options = new Dictionary<string, string> { ["Renk"] = colour, ["Beden"] = size };
                if (webColor is not null) options["Web Color"] = webColor;
                return new RemoteCatalogVariant($"{id}-{size}", $"SKU-{id}-{size}", $"869{id}{size}", $"MDL{id}", options, false, 250m, 300m, 10m, 2m, "TRY", "{}", Desi: 1m);
            })], JsonSerializer.Serialize(new { attributes }));
    }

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
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
        }
        return await SeedStoreAsync(tenant.Id, webColorRequired);
    }

    private static PlatformConnection Store(Guid tenantId) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenantId, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.Trendyol, Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", SettingsJson = """{"ExternalWritesEnabled":true}""", ApiVersion = "v1", Version = 1 };

    private async Task<Seed> SeedStoreAsync(Guid tenantId, bool webColorRequired)
    {
        var (now, connection) = (fixture.Now, Store(tenantId));
        await using var db = fixture.CreateContext();
        db.PlatformConnections.Add(connection);
        ReferenceSnapshot List(string type, string scope, bool custom, params (string Id, string Name)[] items)
        {
            var snapshot = new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, ResourceType = type, ScopeExternalId = scope, SourceVersion = "test", ContentHash = $"hash-{type}-{scope}", FetchedAt = now, IsCurrent = true, ItemCount = items.Length };
            db.ReferenceSnapshots.Add(snapshot);
            db.ReferenceItems.AddRange(items.Select((item, index) => new ReferenceItem
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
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
        return new(tenantId, connection.Id, webColors.Id);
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
