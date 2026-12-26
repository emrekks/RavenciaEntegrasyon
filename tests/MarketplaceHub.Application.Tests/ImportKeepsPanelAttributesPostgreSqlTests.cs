using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What a marketplace import may not take from the panel's attributes: an observe-only pull (n11, Pazarama) leaves an existing card's
// shared attributes, the category's required-attribute rule and an attribute's name and kind as they are, and no import puts another
// marketplace value beside the one a panel value is mapped to, or takes a size for another one (36 and 36").
[Collection("postgres-integration")]
public sealed class ImportKeepsPanelAttributesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string CategoryExternalId = "700";

    [PostgreSqlTheory]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public async Task AnObservedPull_KeepsTheCardsSharedAttributes(string platform)
    {
        var pulled = await PullOntoAPanelCardAsync(platform);

        await using var check = fixture.CreateContext();
        var shared = await check.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == pulled.Seed.TenantId && x.ProductId == pulled.ProductId).ToListAsync();
        Assert.Equal(2, shared.Count);
        Assert.All(shared, row => Assert.Equal((null, 1L), (row.VariantId, row.Version)));
        Assert.Contains(shared, row => row.Id == pulled.SharedId);
    }

    [PostgreSqlTheory]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public async Task AnObservedPull_KeepsTheCategorysRequiredRule(string platform)
    {
        var pulled = await PullOntoAPanelCardAsync(platform);

        await using var check = fixture.CreateContext();
        var rules = await check.CategoryAttributeRequirements.AsNoTracking().Where(x => x.TenantId == pulled.Seed.TenantId && x.CategoryId == pulled.Seed.CategoryId).ToDictionaryAsync(x => x.Id);
        Assert.Equal((true, true, 1L), (rules[pulled.RequiredId].IsRequired, rules[pulled.RequiredId].IsPanelScoped, rules[pulled.RequiredId].Version));
        Assert.Equal((false, true, 1L), (rules[pulled.OptionalId].IsRequired, rules[pulled.OptionalId].IsPanelScoped, rules[pulled.OptionalId].Version));
        // Yaka is asked for by the panel and mapped, but this listing does not carry it: it is not hidden either.
        Assert.Equal((true, true, 1L), (rules[pulled.UnlistedId].IsRequired, rules[pulled.UnlistedId].IsPanelScoped, rules[pulled.UnlistedId].Version));
        // Materyal is new to the panel: it is there to fill in, but the category does not start asking for it.
        var material = await check.AttributeDefinitions.AsNoTracking().SingleAsync(x => x.TenantId == pulled.Seed.TenantId && x.Name == "Materyal");
        Assert.False(rules.Values.Single(x => x.AttributeId == material.Id).IsRequired);
    }

    // A category the pull itself opens has no rule of the panel's yet: it takes the marketplace's.
    [PostgreSqlFact]
    public async Task ACategoryThePullOpens_TakesTheMarketplacesRequiredFields()
    {
        var seed = await SeedAsync("N11", mapped: false);
        await using (var db = fixture.CreateContext())
        {
            AddField(db, seed, "3", "Materyal", required: true, ("31", "Pamuk"));
            await db.SaveChangesAsync();
        }

        await PullAsync(seed);

        await using var check = fixture.CreateContext();
        var opened = await check.CategoryMappings.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
        Assert.NotEqual(seed.CategoryId, opened.LocalId);
        Assert.True((await check.CategoryAttributeRequirements.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.CategoryId == opened.LocalId)).IsRequired);
    }

    // n11 and Pazarama do not say whether a field takes several values: a multiple choice of the panel stays one, a text attribute stays
    // text (the listing's value is written as text), and neither is renamed as the marketplace writes it.
    [PostgreSqlTheory]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public async Task AnObservedPull_KeepsTheNameAndTheKindOfAPanelAttribute(string platform)
    {
        var seed = await SeedAsync(platform);
        var fit = Attribute(seed, "PANEL_FIT", "KALIP");
        var fabric = Attribute(seed, "PANEL_FABRIC", "KUMAŞ");
        (fit.DataType, fit.SelectionMode, fabric.DataType, fabric.SelectionMode) = (AttributeDataType.MultiSelect, "MULTI", AttributeDataType.Text, null);
        await using (var db = fixture.CreateContext())
        {
            db.AttributeDefinitions.AddRange(fit, fabric);
            AddField(db, seed, "2", "Kalıp", required: false, ("21", "Regular"));
            AddField(db, seed, "3", "Kumaş", required: true, ("31", "Pamuk"));
            await db.SaveChangesAsync();
        }

        await PullAsync(seed, new() { ["Beden"] = "M", ["Kalıp"] = "Regular", ["Kumaş"] = "Pamuk" });

        await using var check = fixture.CreateContext();
        var attributes = await check.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.Id);
        Assert.Equal(("KALIP", AttributeDataType.MultiSelect, "MULTI"), (attributes[fit.Id].Name, attributes[fit.Id].DataType, attributes[fit.Id].SelectionMode));
        Assert.Equal(("KUMAŞ", AttributeDataType.Text, null), (attributes[fabric.Id].Name, attributes[fabric.Id].DataType, attributes[fabric.Id].SelectionMode));
        var written = await check.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.AttributeId);
        Assert.Equal((null, "Pamuk"), (written[fabric.Id].ValueId, written[fabric.Id].TextValue));
        Assert.NotNull(written[fit.Id].ValueId);
    }

    // Trendyol lists "36" and "36"" (inches) for one size field, and the panel's key holds both as one value: the panel's 36 goes as 36,
    // whichever the list names last.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoSizesUnderOneKey_MapThePanelValueToItsOwnSizeAlone(bool inchLast)
    {
        var seed = await SeedAsync("TRENDYOL");
        List<ReferenceItem> listed;
        await using (var db = fixture.CreateContext())
        {
            listed = AddField(db, seed, "5", "Beden", required: true, inchLast ? [("501", "36"), ("502", "36\"")] : [("502", "36\""), ("501", "36")]);
            await db.SaveChangesAsync();
        }

        for (var run = 0; run < 2; run++) await MapAsync(seed, "5", listed);

        await using var check = fixture.CreateContext();
        Assert.Equal("36", (await check.AttributeValues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).Value);
        Assert.Equal("501", (await check.AttributeValueMappings.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).ExternalId);
    }

    // The variant of a listing takes its own size, whichever of the two the list names first.
    [PostgreSqlTheory]
    [InlineData("36", true)]
    [InlineData("36", false)]
    [InlineData("36\"", true)]
    [InlineData("36\"", false)]
    public async Task TwoSizesUnderOneKey_GiveTheVariantTheListingsOwnSize(string size, bool inchLast)
    {
        var seed = await SeedAsync("TRENDYOL");
        await using (var db = fixture.CreateContext())
        {
            AddField(db, seed, "5", "Beden", required: true, inchLast ? [("501", "36"), ("502", "36\"")] : [("502", "36\""), ("501", "36")]);
            await db.SaveChangesAsync();
        }

        await PullAsync(seed, new() { ["Beden"] = size });

        await using var check = fixture.CreateContext();
        var chosen = await check.VariantOptionValues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
        Assert.Equal(size, (await check.ProductOptionValues.AsNoTracking().SingleAsync(x => x.Id == chosen.OptionValueId)).Label);
    }

    // The list holds "90+" alone: the panel's 90 is not renamed and not mapped to it. A mapping the owner made stays.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALargerSize_IsNotTakenForThePanelsOwn(bool mappedByTheOwner)
    {
        var seed = await SeedAsync("TRENDYOL");
        List<ReferenceItem> listed;
        await using (var db = fixture.CreateContext())
        {
            var size = Attribute(seed, "PANEL_SIZE", "Beden");
            var ninety = Value(seed, size.Id, "90");
            db.AttributeDefinitions.Add(size);
            db.AttributeValues.Add(ninety);
            listed = AddField(db, seed, "5", "Beden", required: true, ("590", "90+"));
            if (mappedByTheOwner) db.AttributeValueMappings.Add(Mapping(seed, listed[0], ninety.Id, fixture.Now));
            await db.SaveChangesAsync();
        }

        await MapAsync(seed, "5", listed);

        await using var check = fixture.CreateContext();
        Assert.Equal("90", (await check.AttributeValues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).Value);
        Assert.Equal(mappedByTheOwner ? 1 : 0, await check.AttributeValueMappings.CountAsync(x => x.TenantId == seed.TenantId));
    }

    // The owner mapped the panel's Lacivert to the marketplace's Navy on purpose; the list holds a Lacivert too.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnImport_LeavesTheOwnersValueChoiceTheOneSent(bool namesakeMappedBefore)
    {
        var seed = await SeedAsync("TRENDYOL");
        List<ReferenceItem> listed;
        await using (var db = fixture.CreateContext())
        {
            var pattern = Attribute(seed, "PANEL_PATTERN", "Desen");
            var navy = Value(seed, pattern.Id, "Lacivert");
            db.AttributeDefinitions.Add(pattern);
            db.AttributeValues.Add(navy);
            listed = AddField(db, seed, "6", "Desen", required: false, ("601", "Navy"), ("602", "Lacivert"));
            if (namesakeMappedBefore) db.AttributeValueMappings.Add(Mapping(seed, listed[1], navy.Id, fixture.Now.AddDays(-5)));
            db.AttributeValueMappings.Add(Mapping(seed, listed[0], navy.Id, fixture.Now.AddDays(-3)));
            await db.SaveChangesAsync();
        }

        await MapAsync(seed, "6", listed);

        await using var check = fixture.CreateContext();
        var mappings = await check.AttributeValueMappings.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync();
        Assert.Equal(namesakeMappedBefore ? 2 : 1, mappings.Count);
        Assert.Equal(601, ProductPublicationComposer.ChooseExternalValue(mappings));
    }

    // 25-2: the panel's 36 mapped to 36 and later to 36" too goes as 36; a differently named choice stays the one sent.
    [Theory]
    [InlineData("36", "36", "36\"", 1)]
    [InlineData("36\"", "36\"", "36", 1)]
    [InlineData("36 inç", "36", "36\"", 2)]
    [InlineData("Lacivert", "Lacivert", "Navy", 2)]
    [InlineData("90", "XL", "90+", 2)]
    public void TwoMappingsOfOnePanelValue_SendItsOwnSize_ElseTheNewest(string panel, string older, string newer, long sent)
    {
        static AttributeValueMapping Mapped(string id, int minute) =>
            new() { Id = Guid.CreateVersion7(), ExternalId = id, Status = "VERIFIED", VerifiedAt = new DateTimeOffset(2030, 1, 1, 0, minute, 0, TimeSpan.Zero) };
        var chosen = SizeMarks.OwnSize([Mapped("1", 1), Mapped("2", 2)], mapping => mapping.ExternalId == "1" ? older : newer, panel);
        Assert.Equal(sent, ProductPublicationComposer.ChooseExternalValue(chosen));
    }

    [Theory]
    [InlineData("36", "36\"", false)]
    [InlineData("36", "36''", false)]
    [InlineData("36″", "36\"", true)]
    [InlineData("90", "90+", false)]
    [InlineData("XL+", "XL", false)]
    [InlineData("36½", "36", false)]
    [InlineData("S/M", "S-M", true)]
    [InlineData("%100 Pamuk", "100 Pamuk", true)]
    [InlineData("Pamuk + Keten", "Pamuk Keten", true)]
    [InlineData("65+35 Pamuk", "65/35 Pamuk", true)]
    [InlineData("Düğme + Fermuar", "Düğme - Fermuar", true)]
    [InlineData("Recycle+Organik", "Recycle - Organik", true)]
    public void SizeMarks_TellTwoSizesApart_AndNothingElse(string left, string right, bool same) => Assert.Equal(same, SizeMarks.Same(left, right));

    // 25-2 (26 Dec 2026): a variant's option finds the panel value that differs from it in the inch mark alone, never another size.
    [Theory]
    [InlineData("34", "34\"", "34\"")]
    [InlineData("34\"", "34", "34")]
    [InlineData("34''", "34″", "34″")]
    [InlineData("34", "34\"|34", "34")]
    [InlineData("34", "34\"|34''", null)]
    [InlineData("34", "34/36", null)]
    [InlineData("34", "34\"/36\"", null)]
    [InlineData("34/36", "34\"/36\"", "34\"/36\"")]
    [InlineData("34", "34+", null)]
    [InlineData("34", "34½", null)]
    [InlineData("34", "34 inç", null)]
    [InlineData("m", "M|L", "M")]
    [InlineData("M", "\"M\"", null)]
    public void AnOptionFindsThePanelValueThatDiffersInTheInchMarkAlone(string option, string values, string? found)
    {
        var attributeId = Guid.CreateVersion7();
        List<AttributeValue> panel = [.. values.Split('|').Select(value => new AttributeValue { Id = Guid.CreateVersion7(), AttributeId = attributeId, Value = value, NormalizedValue = value })];
        panel.Add(new AttributeValue { Id = Guid.CreateVersion7(), AttributeId = Guid.CreateVersion7(), Value = option, NormalizedValue = option });
        Assert.Equal(found, SizeMarks.OptionValue(panel, attributeId, option)?.Value);
    }

    [Theory]
    [InlineData("36\"", "36\"")]
    [InlineData(" 36” ", "36”")]
    [InlineData("\"36\"", "36")]
    [InlineData("“Mavi”", "Mavi")]
    [InlineData("Mavi\"", "Mavi")]
    [InlineData(" \" ", "")]
    [InlineData(null, "")]
    public void AListingsValue_LosesTheQuotesAroundIt_AndKeepsItsInchMark(string? listed, string expected) => Assert.Equal(expected, SizeMarks.Unquoted(listed));

    private static AttributeValueMapping Mapping(Seed seed, ReferenceItem remote, Guid valueId, DateTimeOffset verifiedAt) =>
        new() { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, SnapshotId = remote.SnapshotId, LocalId = valueId, ScopeExternalId = remote.ParentExternalId!, ExternalId = remote.ExternalId, Status = "VERIFIED", VerifiedAt = verifiedAt, Version = 1 };

    private async Task MapAsync(Seed seed, string fieldId, IReadOnlyList<ReferenceItem> values)
    {
        await using var db = fixture.CreateContext();
        var category = await db.Categories.SingleAsync(x => x.Id == seed.CategoryId);
        var snapshot = await db.ReferenceSnapshots.AsNoTracking().SingleAsync(x => x.Id == seed.AttributeSnapshotId);
        var remoteCategory = await db.ReferenceItems.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.ResourceType == "CATEGORIES");
        var field = await db.ReferenceItems.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.ResourceType == "CATEGORY_ATTRIBUTES" && x.ExternalId == fieldId);
        await new CatalogAttributeService(db, fixture.TimeProvider, null!, null!).EnsureMappedAttribute(seed.TenantId, seed.ConnectionId, category, remoteCategory, snapshot, field, values,
            new Dictionary<string, AttributeDefinition>(StringComparer.Ordinal), CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private sealed record Pulled(Seed Seed, Guid ProductId, Guid SharedId, Guid RequiredId, Guid OptionalId, Guid UnlistedId);

    private async Task<Pulled> PullOntoAPanelCardAsync(string platform)
    {
        var seed = await SeedAsync(platform);
        var (productId, sharedId, requiredId, optionalId, unlistedId) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await using (var db = fixture.CreateContext())
        {
            var gender = Attribute(seed, "PANEL_GENDER", "Cinsiyet");
            var fit = Attribute(seed, "PANEL_FIT", "Kalıp");
            var woman = Value(seed, gender.Id, "Kadın");
            var regular = Value(seed, fit.Id, "Regular");
            var collar = Attribute(seed, "PANEL_COLLAR", "Yaka");
            db.AttributeDefinitions.AddRange(gender, fit, collar);
            db.AttributeValues.AddRange(woman, regular);
            // The panel asks for Kalıp and not for Cinsiyet; the marketplace says the opposite, and asks for Materyal too.
            db.CategoryAttributeRequirements.AddRange(Requirement(seed, fit.Id, requiredId, required: true), Requirement(seed, gender.Id, optionalId, required: false), Requirement(seed, collar.Id, unlistedId, required: true));
            db.AttributeMappings.Add(new AttributeMapping { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, SnapshotId = seed.AttributeSnapshotId, LocalId = collar.Id, ScopeExternalId = CategoryExternalId, ExternalId = "4", Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 });
            db.Products.Add(new Product { Id = productId, TenantId = seed.TenantId, Title = "Kart", Description = "Panel", CategoryId = seed.CategoryId, VatRate = 10m, VatInclusion = "INCLUDED", Status = ProductStatus.Active, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
            db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = productId, Sku = "KEEP-M", SkuNormalized = "KEEP-M", Barcode = "KEEPB1", BarcodeNormalized = "KEEPB1", OptionSignature = "Beden: M", Status = ProductStatus.Active, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = sharedId, TenantId = seed.TenantId, ProductId = productId, AttributeId = gender.Id, ValueId = woman.Id, Version = 1 });
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = productId, AttributeId = fit.Id, ValueId = regular.Id, Version = 1 });
            AddField(db, seed, "1", "Cinsiyet", required: true, ("11", "Kadın"));
            AddField(db, seed, "2", "Kalıp", required: false, ("21", "Regular"));
            AddField(db, seed, "3", "Materyal", required: true, ("31", "Pamuk"));
            AddField(db, seed, "4", "Yaka", required: false, ("41", "Bisiklet"));
            await db.SaveChangesAsync();
        }

        await PullAsync(seed);

        await using (var db = fixture.CreateContext())
            Assert.True(await db.MarketplaceProductLinks.AnyAsync(x => x.TenantId == seed.TenantId && x.ProductId == productId), "the listing was matched to the card");
        return new(seed, productId, sharedId, requiredId, optionalId, unlistedId);
    }

    // VD3-2 (owner, 24 Dec 2026): an attribute and a value removed in Eşleştirmeler come back only with a pull that has "Mevcut Ürün
    // Bilgilerini Güncelle" ticked; without the tick they stay removed and no second attribute of that name is opened.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", true)]
    [InlineData("TRENDYOL", false)]
    [InlineData("N11", true)]
    [InlineData("N11", false)]
    public async Task ARemovedAttributeAndValue_ComeBackOnlyWithATickedPull(string platform, bool ticked)
    {
        var seed = await SeedAsync(platform);
        await using (var db = fixture.CreateContext())
        {
            var fabric = Attribute(seed, "PANEL_FABRIC", "Kumaş Tipi");
            var fit = Attribute(seed, "PANEL_FIT", "Kalıp");
            var size = Attribute(seed, "PANEL_SIZE", "Beden");
            fabric.IsActive = false;
            AttributeValue[] removed = [Value(seed, fabric.Id, "Pamuk"), Value(seed, fit.Id, "Regular"), Value(seed, size.Id, "M")];
            foreach (var value in removed) value.IsActive = false;
            db.AttributeDefinitions.AddRange(fabric, fit, size);
            db.AttributeValues.AddRange(removed);
            AddField(db, seed, "2", "Kalıp", required: true, ("21", "Regular"));
            AddField(db, seed, "3", "Kumaş Tipi", required: true, ("31", "Pamuk"));
            AddField(db, seed, "5", "Beden", required: true, ("51", "M"));
            await db.SaveChangesAsync();
        }

        await PullAsync(seed, new() { ["Beden"] = "M", ["Kalıp"] = "Regular", ["Kumaş Tipi"] = "Pamuk" },
            $"{{\"full\":true,\"updateExistingProducts\":true,\"rewriteUnchanged\":{(ticked ? "true" : "false")}}}");

        await using var check = fixture.CreateContext();
        var attributes = await check.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync();
        Assert.Equal(["Beden", "Kalıp", "Kumaş Tipi"], attributes.Select(x => x.Name).Order(StringComparer.Ordinal));
        Assert.Equal(ticked, attributes.Single(x => x.Name == "Kumaş Tipi").IsActive);
        var values = await check.AttributeValues.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync();
        Assert.Equal(3, values.Count);
        Assert.All(values, value => Assert.Equal(ticked, value.IsActive));
        // The variant keeps its size either way.
        Assert.Equal("M", (await check.ProductOptionValues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).Label);
    }

    // Reading one product again (Durumu Yenile: no tick) after the owner removed values and Beden: what the card holds for them stays, as
    // the shared assignment, as the size's own, as the size's name, and a removed value is no problem record.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadingACardAgain_KeepsWhatItHoldsForARemovedValue(bool shared)
    {
        var seed = await SeedAsync("TRENDYOL");
        var size = Attribute(seed, "PANEL_SIZE", "Beden");
        await using (var db = fixture.CreateContext())
        {
            var doubleLarge = Value(seed, size.Id, "2XL");
            db.AttributeDefinitions.Add(size);
            db.AttributeValues.Add(doubleLarge);
            AddField(db, seed, "2", "Kalıp", required: true, ("21", "Regular"));
            var sizes = AddField(db, seed, "5", "Beden", required: true, ("51", "XXL"));
            db.AttributeValueMappings.Add(Mapping(seed, sizes[0], doubleLarge.Id, fixture.Now));
            await db.SaveChangesAsync();
        }
        var options = new Dictionary<string, string> { ["Beden"] = "XXL", ["Kalıp"] = "Regular" };
        await PullAsync(seed, options, "{\"full\":true,\"updateExistingProducts\":true,\"rewriteUnchanged\":true}");
        ProductAttributeAssignment held;
        await using (var db = fixture.CreateContext())
        {
            held = await db.ProductAttributeAssignments.SingleAsync(x => x.TenantId == seed.TenantId);
            Assert.Null(held.VariantId);
            if (!shared) held.VariantId = await db.ProductVariants.Where(x => x.TenantId == seed.TenantId).Select(x => x.Id).SingleAsync();
            await db.SaveChangesAsync();
            await db.AttributeValues.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.IsActive, false));
            await db.AttributeDefinitions.Where(x => x.Id == size.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.IsActive, false));
        }

        await PullAsync(seed, options, "{\"full\":true,\"updateExistingProducts\":true,\"rewriteUnchanged\":false}", "Yeni ad");

        await using var check = fixture.CreateContext();
        var kept = await check.ProductAttributeAssignments.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId);
        Assert.Equal((held.Id, held.VariantId, held.ValueId, held.Version), (kept.Id, kept.VariantId, kept.ValueId, kept.Version));
        Assert.False(await check.OperationalIssues.AnyAsync(x => x.TenantId == seed.TenantId && x.Code == "PRODUCT_ATTRIBUTE_VALUE_UNMAPPED"));
        Assert.Equal("2XL", (await check.ProductOptionValues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).Label);
        Assert.False(await check.AttributeValues.AnyAsync(x => x.TenantId == seed.TenantId && x.IsActive));
    }

    private async Task PullAsync(Seed seed, Dictionary<string, string>? options = null, string payload = "{\"full\":true}", string title = "Pazaryeri adı")
    {
        var listing = new RemoteCatalogProduct("L-1", "GRP-1", title, "Açıklama", null, null, CategoryExternalId, "Pantolon", [],
            [new("L-1-M", "KEEP-M", "KEEPB1", null, options ?? new() { ["Beden"] = "M", ["Cinsiyet"] = "Kadın", ["Kalıp"] = "Regular" }, false, 250m, 300m, 10m, 2m, "TRY", "{}")], "{}");

        await using (var db = fixture.CreateContext())
        {
            var processor = new MarketplaceJobProcessor(db, null!, new NoReferencePort(), new CatalogPort(listing), null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ProductSync, payload, $"keep-attributes-{Guid.NewGuid():N}", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid CategoryId, Guid AttributeSnapshotId);

    private async Task<Seed> SeedAsync(string platform, bool mapped = true)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"keepattr-{Guid.NewGuid():N}", DisplayName = "keepattr", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", SettingsJson = "{}", ApiVersion = "v1", Version = 1 };
        var category = new Category { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = mapped ? "Pantolon" : "Başka", NormalizedName = mapped ? "PANTOLON" : "BASKA", Path = "Pantolon", IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var categories = Snapshot(tenant.Id, connection.Id, "CATEGORIES", "");
        var attributes = Snapshot(tenant.Id, connection.Id, "CATEGORY_ATTRIBUTES", CategoryExternalId);
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Categories.Add(category);
        db.ReferenceSnapshots.AddRange(categories, attributes);
        db.ReferenceItems.Add(Item(tenant.Id, connection.Id, categories.Id, "CATEGORIES", null, CategoryExternalId, "Pantolon", false, 0));
        if (mapped) db.CategoryMappings.Add(new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = categories.Id, LocalId = category.Id, ExternalId = CategoryExternalId, Status = "VERIFIED", VerifiedAt = now, Version = 1 });
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, category.Id, attributes.Id);
    }

    // A marketplace field of the category with its value list, in the order given.
    private List<ReferenceItem> AddField(AppDbContext db, Seed seed, string id, string name, bool required, params (string Id, string Name)[] values)
    {
        var scope = $"{CategoryExternalId}/{id}";
        db.ReferenceItems.Add(Item(seed.TenantId, seed.ConnectionId, seed.AttributeSnapshotId, "CATEGORY_ATTRIBUTES", CategoryExternalId, id, name, required, int.Parse(id, System.Globalization.CultureInfo.InvariantCulture)));
        var snapshot = Snapshot(seed.TenantId, seed.ConnectionId, "ATTRIBUTE_VALUES", scope);
        db.ReferenceSnapshots.Add(snapshot);
        var items = values.Select((value, index) => Item(seed.TenantId, seed.ConnectionId, snapshot.Id, "ATTRIBUTE_VALUES", scope, value.Id, value.Name, false, index)).ToList();
        db.ReferenceItems.AddRange(items);
        return items;
    }

    private AttributeDefinition Attribute(Seed seed, string code, string name) =>
        new() { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, Code = code, Name = name, DataType = AttributeDataType.SingleSelect, SelectionMode = "SINGLE", IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };

    private static AttributeValue Value(Seed seed, Guid attributeId, string text) =>
        new() { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, AttributeId = attributeId, Value = text, NormalizedValue = CatalogAttributeService.NormalizeCatalogKey(text, 320), IsActive = true, Version = 1 };

    private static CategoryAttributeRequirement Requirement(Seed seed, Guid attributeId, Guid id, bool required) =>
        new() { Id = id, TenantId = seed.TenantId, CategoryId = seed.CategoryId, AttributeId = attributeId, IsRequired = required, AllowsCustomValue = false, IsPanelScoped = true, Role = "ATTRIBUTE", Version = 1 };

    private ReferenceSnapshot Snapshot(Guid tenantId, Guid connectionId, string type, string scope) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = type, ScopeExternalId = scope, SourceVersion = "test", ContentHash = $"hash-{type}-{scope}", FetchedAt = fixture.Now, IsCurrent = true };

    private static ReferenceItem Item(Guid tenantId, Guid connectionId, Guid snapshotId, string type, string? parent, string id, string name, bool required, int order) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        SnapshotId = snapshotId,
        ResourceType = type,
        ParentExternalId = parent,
        ExternalId = id,
        Name = name,
        NormalizedName = CatalogAttributeService.NormalizeCatalogKey(name, 160),
        Path = name,
        IsLeaf = true,
        IsActive = true,
        IsRequired = required,
        AllowsCustomValue = false,
        AllowsMultipleValues = false,
        PayloadHash = "h",
        SortOrder = order
    };

    // Every reference the pull needs is seeded and fresh; anything else it asks for comes back empty.
    private sealed class NoReferencePort : IReferenceDataPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteReferenceItem>>> ReadAsync(AdapterContext context, ReferenceResource resource, AdapterPageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteReferenceItem>>.Success(new([], null, false, 0)));
    }

    private sealed class CatalogPort(params RemoteCatalogProduct[] listings) : IProductPort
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
