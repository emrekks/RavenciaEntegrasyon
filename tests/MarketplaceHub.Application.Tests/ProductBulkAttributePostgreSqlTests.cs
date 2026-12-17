using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// One category attribute on whole models (POST /products/bulk-attribute, owner 17 Dec 2026), under the tenant filter shadow:
// it reaches every colour card of the named models and leaves the same rows, model set, link marks and outbox events as the
// product editor's save of that attribute; it writes nothing else, repeats as nothing, and leaves a model it may not write
// with its reason while the others go through.
[Collection("postgres-integration")]
public sealed class ProductBulkAttributePostgreSqlTests(PostgreSqlTenantIsolationShadowFixture fixture) : IClassFixture<PostgreSqlTenantIsolationShadowFixture>
{
    private static readonly DateTimeOffset Seeded = DateTimeOffset.UtcNow.AddHours(-2);

    private sealed record Attribute(Guid Id, Guid[] ValueIds);
    private sealed record World(Guid TenantId, Guid ConnectionId, Guid BrandId, Guid Blouse, Guid Dress, Attribute Material, Attribute Cut, Attribute Season, Attribute Colour, Guid Note, Guid Length, Guid Lined);
    private sealed record Model(string Code, Guid[] Cards);

    // Two categories: Bluz has Materyal (required), Kalıp, Sezon (multiple choice), Not (text), Boy (number), Astarlı (yes/no)
    // and Renk (the option); Elbise has Kalıp only.
    private async Task<World> WorldAsync(string code)
    {
        await using var db = fixture.CreateContext();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..32], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Seeded, UpdatedAt = Seeded, Version = 1 };
        db.Tenants.Add(tenant);
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.Hepsiburada, Environment = "PRODUCTION", DisplayName = "HB", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = ConnectionStatus.Active, ApiVersion = "v1", SettingsJson = "{\"externalWritesEnabled\":true}", Version = 1 };
        db.PlatformConnections.Add(connection);
        var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = Seeded, UpdatedAt = Seeded, Version = 1 };
        db.Brands.Add(brand);
        Guid Category(string name)
        {
            var category = new Category { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = name, NormalizedName = name.ToUpperInvariant(), Path = name, IsLeaf = true, IsActive = true, CreatedAt = Seeded, UpdatedAt = Seeded, Version = 1 };
            db.Categories.Add(category);
            return category.Id;
        }
        var (blouse, dress) = (Category("Bluz"), Category("Elbise"));
        Attribute Define(string name, AttributeDataType type, string role, Guid[] categories, params string[] values)
        {
            var definition = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Code = $"{name}-{Guid.NewGuid():N}"[..24], Name = name, DataType = type, CreatedAt = Seeded, UpdatedAt = Seeded };
            db.AttributeDefinitions.Add(definition);
            var rows = values.Select((value, index) => new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, AttributeId = definition.Id, Value = value, NormalizedValue = value.ToUpperInvariant(), SortOrder = index }).ToArray();
            db.AttributeValues.AddRange(rows);
            foreach (var category in categories)
                db.CategoryAttributeRequirements.Add(new CategoryAttributeRequirement { Id = Guid.CreateVersion7(), TenantId = tenant.Id, CategoryId = category, AttributeId = definition.Id, IsRequired = name == "Materyal", AllowsCustomValue = true, IsPanelScoped = true, Role = role });
            return new(definition.Id, [.. rows.Select(x => x.Id)]);
        }
        var world = new World(tenant.Id, connection.Id, brand.Id, blouse, dress,
            Define("Materyal", AttributeDataType.SingleSelect, "ATTRIBUTE", [blouse], "Pamuk", "Keten"),
            Define("Kalıp", AttributeDataType.SingleSelect, "ATTRIBUTE", [blouse, dress], "Dar", "Bol"),
            Define("Sezon", AttributeDataType.MultiSelect, "ATTRIBUTE", [blouse], "Yaz", "Kış"),
            Define("Renk", AttributeDataType.SingleSelect, "OPTION", [blouse], "Siyah", "Beyaz"),
            Define("Not", AttributeDataType.Text, "ATTRIBUTE", [blouse]).Id,
            Define("Boy", AttributeDataType.Number, "ATTRIBUTE", [blouse]).Id,
            Define("Astarlı", AttributeDataType.Boolean, "ATTRIBUTE", [blouse]).Id);
        await db.SaveChangesAsync();
        return world;
    }

    // A model of the given colours, each card with Kalıp = Dar, its own Renk and a synced marketplace link.
    private async Task<Model> ModelAsync(World world, string code, Guid categoryId, params string[] colours)
    {
        await using var db = fixture.CreateContext();
        var cards = new List<Guid>();
        foreach (var (colour, index) in colours.Select((colour, index) => (colour, index)))
        {
            var at = Seeded.AddMinutes(index);
            var card = new Product { Id = Guid.CreateVersion7(), TenantId = world.TenantId, Title = $"{code} {colour}", Description = "Açıklama", BrandId = world.BrandId, CategoryId = categoryId, VatRate = 10m, VatInclusion = "INCLUDED", Status = ProductStatus.Active, DefaultListPrice = 120m, DefaultSalePrice = 100m, CreatedAt = at, UpdatedAt = at, Version = 3 };
            db.Products.Add(card);
            var sku = $"{code}-{index}-{Guid.NewGuid():N}"[..28].ToUpperInvariant();
            db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = world.TenantId, ProductId = card.Id, Sku = sku, SkuNormalized = sku, Barcode = sku, ModelCode = code, Desi = 1m, OptionSignature = $"Renk: {colour}", Status = ProductStatus.Active, CreatedAt = at, UpdatedAt = at, Version = 1 });
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = world.TenantId, ProductId = card.Id, AttributeId = world.Cut.Id, ValueId = world.Cut.ValueIds[0], SortOrder = 4 });
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = world.TenantId, ProductId = card.Id, AttributeId = world.Colour.Id, ValueId = world.Colour.ValueIds[index % 2], SortOrder = 5 });
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = world.TenantId, ConnectionId = world.ConnectionId, ProductId = card.Id, ExternalId = $"remote-{Guid.NewGuid():N}", SyncStatus = "SYNCED", Version = 1 });
            cards.Add(card.Id);
        }
        await db.SaveChangesAsync();
        return new(code, [.. cards]);
    }

    private static BulkProductAttributeItem Item(IEnumerable<Guid> products, params BulkProductAttributeValue[] values) => new([.. products], values);
    private static BulkProductAttributeValue Value(Guid id) => new(ValueId: id);

    private async Task<ServiceResult<BulkProductAttributeResult>> SetAsync(World world, Guid attributeId, params BulkProductAttributeItem[] items)
    {
        await using var db = fixture.CreateContext();
        return await new ProductBulkAttributeService(db, TimeProvider.System).SetAsync(world.TenantId, new(attributeId, items), CancellationToken.None, correlationId: "bulk-attribute-test");
    }

    private static async Task<BulkProductAttributeResult> Ok(Task<ServiceResult<BulkProductAttributeResult>> call)
    {
        var result = await call;
        Assert.True(result.Succeeded, result.Error?.Message);
        return result.Value!;
    }

    private sealed record CardState(string Attributes, long Version, DateTimeOffset UpdatedAt, string Link, long LinkVersion);

    private static async Task<CardState> CardAsync(AppDbContext db, Guid card)
    {
        var rows = await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.ProductId == card && x.VariantId == null).ToListAsync();
        var names = await db.AttributeDefinitions.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name);
        var values = await db.AttributeValues.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Value);
        var product = await db.Products.AsNoTracking().SingleAsync(x => x.Id == card);
        var link = await db.MarketplaceProductLinks.AsNoTracking().SingleAsync(x => x.ProductId == card);
        var text = rows.Select(x => $"{names[x.AttributeId]}={(x.ValueId is { } id ? values[id] : x.TextValue ?? x.NumberValue?.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) ?? x.BooleanValue?.ToString())}");
        return new(string.Join("; ", text.Order(StringComparer.Ordinal)), product.Version, product.UpdatedAt, $"{link.SyncStatus} {link.DirtyFieldsJson}", link.Version);
    }

    private async Task<string> ModelSetAsync(Guid card)
    {
        await using var db = fixture.CreateContext();
        var family = await db.Products.AsNoTracking().Where(x => x.Id == card).Select(x => x.FamilyId).SingleAsync();
        var names = await db.AttributeDefinitions.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name);
        var values = await db.AttributeValues.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Value);
        return string.Join("; ", (await db.ProductModelAttributes.AsNoTracking().Where(x => x.ModelId == family).ToListAsync()).Select(x => $"{names[x.AttributeId]}={(x.ValueId is { } id ? values[id] : x.TextValue)}").Order(StringComparer.Ordinal));
    }

    private async Task<CardState[]> CardsAsync(params Guid[] cards)
    {
        await using var db = fixture.CreateContext();
        var states = new List<CardState>();
        foreach (var card in cards) states.Add(await CardAsync(db, card));
        return [.. states];
    }

    [PostgreSqlFact]
    public async Task OneColourCardStandsForItsModel_EveryColourTakesTheValue_AndARepeatWritesNothing()
    {
        var world = await WorldAsync("attr-model");
        var model = await ModelAsync(world, "MAT01", world.Blouse, "Siyah", "Beyaz", "Mavi");
        var other = await ModelAsync(world, "MAT02", world.Blouse, "Siyah");
        var otherBefore = await CardsAsync(other.Cards);

        var first = await Ok(SetAsync(world, world.Material.Id, Item([model.Cards[1]], Value(world.Material.ValueIds[0]))));
        Assert.Equal((3, 0, 1), (first.UpdatedCount, first.UnchangedCount, first.ModelCount));
        Assert.Empty(first.Failures);
        var after = await CardsAsync(model.Cards);
        // Only Materyal joined each card's set; its Kalıp and its own Renk stay.
        Assert.Equal(["Kalıp=Dar; Materyal=Pamuk; Renk=Siyah", "Kalıp=Dar; Materyal=Pamuk; Renk=Beyaz", "Kalıp=Dar; Materyal=Pamuk; Renk=Siyah"], after.Select(x => x.Attributes));
        Assert.All(after, card => { Assert.Equal(4, card.Version); Assert.True(card.UpdatedAt > Seeded.AddHours(1)); Assert.Equal("LOCAL_CHANGES_PENDING [\"product\"]", card.Link); });
        Assert.Equal("Kalıp=Dar; Materyal=Pamuk", await ModelSetAsync(model.Cards[0]));
        Assert.Equal(otherBefore, await CardsAsync(other.Cards));
        await using (var db = fixture.CreateContext())
        {
            var audits = await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == world.TenantId).ToListAsync();
            Assert.Equal(3, audits.Count);
            Assert.All(audits, audit => { Assert.Equal(ProductBulkAttributeService.AuditAction, audit.Action); Assert.Equal("Kategori Özelliği: Materyal = Pamuk", audit.Reason); Assert.Equal("bulk-attribute-test", audit.CorrelationId); });
            // Nothing is queued for the marketplace, whose external writes are on.
            Assert.False(await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == world.TenantId));
        }

        var again = await Ok(SetAsync(world, world.Material.Id, Item([model.Cards[1]], Value(world.Material.ValueIds[0]))));
        Assert.Equal((0, 3, 1), (again.UpdatedCount, again.UnchangedCount, again.ModelCount));
        Assert.Equal(after, await CardsAsync(model.Cards));
        await using (var db = fixture.CreateContext()) Assert.Equal(3, await db.AuditLogs.AsNoTracking().CountAsync(x => x.TenantId == world.TenantId));
    }

    // The same attribute filled through the product editor's save on a twin model: the cards' rows, the model's set, the link
    // marks and the outbox events are the same.
    [PostgreSqlFact]
    public async Task LeavesWhatTheEditorsSaveOfThatAttributeLeaves()
    {
        var world = await WorldAsync("attr-editor");
        var api = await ModelAsync(world, "TWN01", world.Blouse, "Siyah", "Beyaz");
        var editor = await ModelAsync(world, "TWN02", world.Blouse, "Siyah", "Beyaz");
        async Task<List<string>> EventsAsync(Guid[] cards)
        {
            await using var db = fixture.CreateContext();
            return (await db.IntegrationOutboxEvents.AsNoTracking().Where(x => x.TenantId == world.TenantId && x.AggregateId != null && cards.Contains(x.AggregateId.Value)).ToListAsync()).Select(x => $"{x.ResourceType} {x.AggregateType} {Array.IndexOf(cards, x.AggregateId!.Value)}").Order(StringComparer.Ordinal).ToList();
        }
        var seededEvents = (Api: (await EventsAsync(api.Cards)).Count, Editor: (await EventsAsync(editor.Cards)).Count);
        Assert.Equal(seededEvents.Api, seededEvents.Editor);

        await Ok(SetAsync(world, world.Material.Id, Item([api.Cards[0]], Value(world.Material.ValueIds[0]))));
        await using (var db = fixture.CreateContext())
        {
            var catalog = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), TimeProvider.System, new MemoryCache(new MemoryCacheOptions()));
            var saved = await catalog.UpdateProductAsync(world.TenantId, editor.Cards[0], 3, new UpdateProductCommand("TWN02 Siyah", "Açıklama", world.BrandId, world.Blouse,
                [new(world.Cut.Id, world.Cut.ValueIds[0], null, null, null, 0), new(world.Material.Id, world.Material.ValueIds[0], null, null, null, 100), new(world.Colour.Id, world.Colour.ValueIds[0], null, null, null, 200)],
                Status: "ACTIVE", WarrantyMonths: 0, DeliveryDays: 1, VatRate: 10m, VatInclusion: "INCLUDED", FamilySharedFields: [.. ProductFamilySharedFields.All]), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
        }
        var (apiCards, editorCards) = (await CardsAsync(api.Cards), await CardsAsync(editor.Cards));
        Assert.Equal(editorCards.Select(x => (x.Attributes, x.Version, x.Link, x.LinkVersion)), apiCards.Select(x => (x.Attributes, x.Version, x.Link, x.LinkVersion)));
        Assert.Equal(await ModelSetAsync(editor.Cards[0]), await ModelSetAsync(api.Cards[0]));
        Assert.Equal("Kalıp=Dar; Materyal=Pamuk", await ModelSetAsync(api.Cards[0]));
        Assert.Equal(await EventsAsync(editor.Cards), await EventsAsync(api.Cards));
        await using var jobs = fixture.CreateContext();
        Assert.False(await jobs.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == world.TenantId));
    }

    [PostgreSqlFact]
    public async Task AValuePerModelInOneRequest_AModelItMayNotWriteIsNamedAndTheOthersGoThrough()
    {
        var world = await WorldAsync("attr-each");
        var cotton = await ModelAsync(world, "EAC01", world.Blouse, "Siyah", "Beyaz");
        var linen = await ModelAsync(world, "EAC02", world.Blouse, "Siyah");
        var dress = await ModelAsync(world, "EAC03", world.Dress, "Siyah");
        var torn = await ModelAsync(world, "EAC04", world.Blouse, "Siyah", "Beyaz");
        var before = await CardsAsync([.. dress.Cards, .. torn.Cards]);

        // One model's two colours named with two values: a category attribute is one for the model.
        var result = await Ok(SetAsync(world, world.Material.Id,
            Item([cotton.Cards[0], dress.Cards[0], torn.Cards[0]], Value(world.Material.ValueIds[0])),
            Item([linen.Cards[0], torn.Cards[1]], Value(world.Material.ValueIds[1]))));
        Assert.Equal((3, 0, 2), (result.UpdatedCount, result.UnchangedCount, result.ModelCount));
        Assert.All(await CardsAsync(cotton.Cards), card => Assert.Contains("Materyal=Pamuk", card.Attributes));
        Assert.All(await CardsAsync(linen.Cards), card => Assert.Contains("Materyal=Keten", card.Attributes));
        Assert.Equal([("EAC03", "CATEGORY_MISMATCH"), ("EAC04", "VALUES_DIFFER")], result.Failures.OrderBy(x => x.Model).Select(x => (x.Model, x.Code)));
        Assert.Equal("Modelin kategorisinde Materyal özelliği yok; yazılmadı.", result.Failures.Single(x => x.Model == "EAC03").Message);
        Assert.Equal(torn.Cards.Order(), result.Failures.Single(x => x.Model == "EAC04").ProductIds.Order());
        Assert.Equal(before, await CardsAsync([.. dress.Cards, .. torn.Cards]));
    }

    // "Eksikleri Gider" fills one field for the models of several categories together, from one category's value list.
    [PostgreSqlFact]
    public async Task ModelsOfTwoCategoriesTakeOneRequest_BothFormsOfferTheAttributesOwnValues()
    {
        var world = await WorldAsync("attr-two-cat");
        var blouse = await ModelAsync(world, "TWC01", world.Blouse, "Siyah", "Beyaz");
        var dress = await ModelAsync(world, "TWC02", world.Dress, "Siyah");
        await using (var db = fixture.CreateContext())
        {
            // The write fills empty fields only, so the cards start without the Kalıp ModelAsync gives them.
            await db.ProductAttributeAssignments.Where(x => x.AttributeId == world.Cut.Id).ExecuteDeleteAsync();
            var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), TimeProvider.System, new MemoryCache(new MemoryCacheOptions()));
            async Task<Guid[]> ValuesAsync(Guid categoryId) => [.. (await service.GetRequirementsAsync(world.TenantId, categoryId, CancellationToken.None)).Value!.Single(x => x.AttributeId == world.Cut.Id).Attribute.Values.Select(x => x.Id)];
            Assert.Equal(world.Cut.ValueIds, await ValuesAsync(world.Blouse));
            Assert.Equal(world.Cut.ValueIds, await ValuesAsync(world.Dress));
        }

        var result = await Ok(SetAsync(world, world.Cut.Id, Item([blouse.Cards[0], dress.Cards[0]], Value(world.Cut.ValueIds[1]))));
        Assert.Empty(result.Failures);
        Assert.Equal((3, 0, 2), (result.UpdatedCount, result.UnchangedCount, result.ModelCount));
        Assert.All(await CardsAsync([.. blouse.Cards, .. dress.Cards]), card => Assert.Contains("Kalıp=Bol", card.Attributes));
    }

    [PostgreSqlFact]
    public async Task RefusesWhatTheEditorRefusesAndAnotherWorkspace_AndWritesNothing()
    {
        var world = await WorldAsync("attr-refuse");
        var foreign = await WorldAsync("attr-foreign");
        var model = await ModelAsync(world, "REF01", world.Blouse, "Siyah");
        var theirs = await ModelAsync(foreign, "REF01", foreign.Blouse, "Siyah");
        var before = (await CardsAsync(model.Cards), await CardsAsync(theirs.Cards));
        async Task<(string?, int?)> Error(Guid attributeId, params BulkProductAttributeItem[] items) { var error = (await SetAsync(world, attributeId, items)).Error; return (error?.Code, error?.Status); }
        var cotton = Value(world.Material.ValueIds[0]);

        // Another workspace's card (alone or beside one of ours), attribute or value.
        Assert.Equal(("BULK_PRODUCT_NOT_FOUND", 404), await Error(world.Material.Id, Item(theirs.Cards, cotton)));
        Assert.Equal(("BULK_PRODUCT_NOT_FOUND", 404), await Error(world.Material.Id, Item([.. model.Cards, .. theirs.Cards], cotton)));
        Assert.Equal(("ATTRIBUTE_INVALID", 422), await Error(foreign.Material.Id, Item(model.Cards, Value(foreign.Material.ValueIds[0]))));
        Assert.Equal(("ATTRIBUTE_VALUE_INVALID", 422), await Error(world.Material.Id, Item(model.Cards, Value(foreign.Material.ValueIds[0]))));
        // A value of another attribute, two values of a single choice, the wrong type, no type, the same value twice.
        Assert.Equal(("ATTRIBUTE_VALUE_INVALID", 422), await Error(world.Material.Id, Item(model.Cards, Value(world.Cut.ValueIds[0]))));
        Assert.Equal(("ATTRIBUTE_ASSIGNMENT_AMBIGUOUS", 422), await Error(world.Material.Id, Item(model.Cards, cotton, Value(world.Material.ValueIds[1]))));
        Assert.Equal(("ATTRIBUTE_TYPE_MISMATCH", 422), await Error(world.Material.Id, Item(model.Cards, new BulkProductAttributeValue(TextValue: "Pamuk"))));
        Assert.Equal(("ATTRIBUTE_TYPED_VALUE_REQUIRED", 422), await Error(world.Note, Item(model.Cards, new BulkProductAttributeValue(TextValue: " "))));
        Assert.Equal(("ATTRIBUTE_VALUE_DUPLICATE", 422), await Error(world.Season.Id, Item(model.Cards, Value(world.Season.ValueIds[0]), Value(world.Season.ValueIds[0]))));
        Assert.Equal(("VALIDATION_FAILED", 422), await Error(world.Length, Item(model.Cards, new BulkProductAttributeValue(NumberValue: 1_000_000_000_000_000m))));
        // A value, then the attribute itself, switched off in Eşleştirmeler.
        await using (var db = fixture.CreateContext()) await db.AttributeValues.Where(x => x.Id == world.Cut.ValueIds[1]).ExecuteUpdateAsync(set => set.SetProperty(x => x.IsActive, false));
        Assert.Equal(("ATTRIBUTE_VALUE_INVALID", 422), await Error(world.Cut.Id, Item(model.Cards, Value(world.Cut.ValueIds[1]))));
        await using (var db = fixture.CreateContext()) await db.AttributeDefinitions.Where(x => x.Id == world.Cut.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.IsActive, false));
        Assert.Equal(("ATTRIBUTE_INVALID", 422), await Error(world.Cut.Id, Item(model.Cards, Value(world.Cut.ValueIds[0]))));
        // Renk is the variants' own.
        Assert.Equal(("ATTRIBUTE_OPTION_NOT_SUPPORTED", 422), await Error(world.Colour.Id, Item(model.Cards, Value(world.Colour.ValueIds[1]))));
        // The request itself.
        Assert.Equal(("BULK_PRODUCT_LIMIT", 422), await Error(world.Material.Id));
        Assert.Equal(("BULK_PRODUCT_LIMIT", 422), await Error(world.Material.Id, Item(Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()), cotton)));
        Assert.Equal(("VALIDATION_FAILED", 422), await Error(world.Material.Id, Item([], cotton)));
        Assert.Equal(("VALIDATION_FAILED", 422), await Error(world.Material.Id, Item(model.Cards)));
        Assert.Equal(("VALIDATION_FAILED", 422), await Error(world.Material.Id, Item(model.Cards, cotton), Item(model.Cards, Value(world.Material.ValueIds[1]))));
        var after = (await CardsAsync(model.Cards), await CardsAsync(theirs.Cards));
        Assert.Equal(before.Item1, after.Item1);
        Assert.Equal(before.Item2, after.Item2);
    }

    [PostgreSqlFact]
    public async Task WritesEveryKindOfValueTheEditorTakes()
    {
        var world = await WorldAsync("attr-kinds");
        var model = await ModelAsync(world, "KND01", world.Blouse, "Siyah", "Beyaz");
        await Ok(SetAsync(world, world.Season.Id, Item(model.Cards, Value(world.Season.ValueIds[0]), Value(world.Season.ValueIds[1]))));
        await Ok(SetAsync(world, world.Note, Item(model.Cards, new BulkProductAttributeValue(TextValue: " El yapımı "))));
        await Ok(SetAsync(world, world.Length, Item(model.Cards, new BulkProductAttributeValue(NumberValue: 62.5m))));
        await Ok(SetAsync(world, world.Lined, Item(model.Cards, new BulkProductAttributeValue(BooleanValue: false))));
        Assert.All(await CardsAsync(model.Cards), card => Assert.StartsWith("Astarlı=False; Boy=62.5; Kalıp=Dar; Not=El yapımı; Renk=", card.Attributes));
        Assert.All(await CardsAsync(model.Cards), card => Assert.EndsWith("Sezon=Kış; Sezon=Yaz", card.Attributes));
        // 62,5000 from the database is the same number.
        Assert.Equal(0, (await Ok(SetAsync(world, world.Length, Item(model.Cards, new BulkProductAttributeValue(NumberValue: 62.5m))))).UpdatedCount);
    }

    // Another save lands on one colour card between this write's read and its save: that model is left whole, and named.
    [PostgreSqlFact]
    public async Task AModelChangedMeanwhileIsLeftWholeWithItsReason()
    {
        var world = await WorldAsync("attr-race");
        var raced = await ModelAsync(world, "RAC01", world.Blouse, "Siyah", "Beyaz");
        var calm = await ModelAsync(world, "RAC02", world.Blouse, "Siyah");
        var hook = new DuringFirstSave(async () =>
        {
            await using var other = fixture.CreateContext();
            await other.Products.Where(x => x.Id == raced.Cards[1]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Version, x => x.Version + 1));
        });
        await using (var db = fixture.CreateContextWith(hook))
        {
            var result = await Ok(new ProductBulkAttributeService(db, TimeProvider.System).SetAsync(world.TenantId, new(world.Material.Id, [Item([raced.Cards[0], calm.Cards[0]], Value(world.Material.ValueIds[0]))]), CancellationToken.None));
            Assert.Equal((1, 1), (result.UpdatedCount, result.ModelCount));
            Assert.Equal(("RAC01", "CHANGED_MEANWHILE"), Assert.Single(result.Failures.Select(x => (x.Model, x.Code))));
        }
        Assert.All(await CardsAsync(raced.Cards), card => Assert.DoesNotContain("Materyal", card.Attributes));
        Assert.All(await CardsAsync(calm.Cards), card => Assert.Contains("Materyal=Pamuk", card.Attributes));
        await using var audits = fixture.CreateContext();
        Assert.Equal(calm.Cards[0].ToString("D"), (await audits.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == world.TenantId)).TargetId);
    }

    // The window asks for a field it was shown empty. A value another save gave the model since, or one colour's own that the
    // window did not show, is never replaced: the model is left whole and the answer names the value it holds. That same value
    // then fills the colours without one. A variant's own row of the attribute is no card's value: it neither stops the write nor goes.
    [PostgreSqlFact]
    public async Task AModelThatHoldsAnotherValueByNowIsLeftWithThatValueNamed()
    {
        var world = await WorldAsync("attr-held");
        var filled = await ModelAsync(world, "HLD01", world.Blouse, "Siyah", "Beyaz");
        var mixed = await ModelAsync(world, "HLD02", world.Blouse, "Siyah", "Beyaz");
        var empty = await ModelAsync(world, "HLD03", world.Blouse, "Siyah");
        var (cotton, linen) = (Value(world.Material.ValueIds[0]), Value(world.Material.ValueIds[1]));
        await Ok(SetAsync(world, world.Material.Id, Item([filled.Cards[0]], linen)));
        await using (var db = fixture.CreateContext())
        {
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = world.TenantId, ProductId = mixed.Cards[1], AttributeId = world.Material.Id, ValueId = world.Material.ValueIds[1], SortOrder = 9 });
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = world.TenantId, ProductId = empty.Cards[0], VariantId = await db.ProductVariants.Where(x => x.ProductId == empty.Cards[0]).Select(x => x.Id).SingleAsync(), AttributeId = world.Material.Id, ValueId = world.Material.ValueIds[1], SortOrder = 0 });
            await db.SaveChangesAsync();
        }
        var before = await CardsAsync([.. filled.Cards, .. mixed.Cards]);

        var result = await Ok(SetAsync(world, world.Material.Id, Item([filled.Cards[0], mixed.Cards[0], empty.Cards[0]], cotton)));
        Assert.Equal((1, 0, 1), (result.UpdatedCount, result.UnchangedCount, result.ModelCount));
        Assert.Equal([("HLD01", "ALREADY_FILLED"), ("HLD02", "ALREADY_FILLED")], result.Failures.OrderBy(x => x.Model).Select(x => (x.Model, x.Code)));
        Assert.All(result.Failures, failure => Assert.Equal("Modelde Materyal zaten dolu (Keten); yazılmadı. Aynı değeri seçin ya da ürünün formundan değiştirin.", failure.Message));
        Assert.Equal(before, await CardsAsync([.. filled.Cards, .. mixed.Cards]));

        Assert.Contains("Materyal=Pamuk", (await CardsAsync(empty.Cards))[0].Attributes);
        await using (var db = fixture.CreateContext())
            Assert.Equal(world.Material.ValueIds[1], (await db.ProductAttributeAssignments.AsNoTracking().SingleAsync(x => x.ProductId == empty.Cards[0] && x.VariantId != null)).ValueId);

        var same = await Ok(SetAsync(world, world.Material.Id, Item([mixed.Cards[0]], linen)));
        Assert.Equal((1, 1, 1), (same.UpdatedCount, same.UnchangedCount, same.ModelCount));
        Assert.All(await CardsAsync(mixed.Cards), card => Assert.Contains("Materyal=Keten", card.Attributes));
    }

    // A long request reaches its last model after others saved: one moved to a category without the attribute, or deleted, while
    // the request ran is judged as it is then.
    [PostgreSqlFact]
    public async Task AModelMovedToAnotherCategoryOrDeletedWhileTheRequestRunsIsLeft()
    {
        var world = await WorldAsync("attr-late");
        var first = await ModelAsync(world, "LTE01", world.Blouse, "Siyah");
        var moved = await ModelAsync(world, "LTE02", world.Blouse, "Siyah");
        var gone = await ModelAsync(world, "LTE03", world.Blouse, "Siyah");
        var hook = new DuringFirstSave(async () =>
        {
            await using var other = fixture.CreateContext();
            var catalog = CatalogServiceGraph.Create(other, null!, new ConfigurationBuilder().Build(), TimeProvider.System, new MemoryCache(new MemoryCacheOptions()));
            Assert.Equal(1, (await catalog.BulkSetFieldAsync(world.TenantId, new BulkProductFieldCommand(moved.Cards, "categoryId", world.Dress.ToString("D"), Overwrite: true), CancellationToken.None)).Value?.UpdatedCount);
            await other.MarketplaceProductLinks.Where(x => x.ProductId == gone.Cards[0]).ExecuteDeleteAsync();
            await other.ProductAttributeAssignments.Where(x => x.ProductId == gone.Cards[0]).ExecuteDeleteAsync();
            await other.ProductVariants.Where(x => x.ProductId == gone.Cards[0]).ExecuteDeleteAsync();
            await other.Products.Where(x => x.Id == gone.Cards[0]).ExecuteDeleteAsync();
        });
        await using (var db = fixture.CreateContextWith(hook))
        {
            var result = await Ok(new ProductBulkAttributeService(db, TimeProvider.System).SetAsync(world.TenantId, new(world.Material.Id, [Item([first.Cards[0], moved.Cards[0], gone.Cards[0]], Value(world.Material.ValueIds[0]))]), CancellationToken.None));
            Assert.Equal((1, 0, 1), (result.UpdatedCount, result.UnchangedCount, result.ModelCount));
            Assert.Equal([("LTE02", "CATEGORY_MISMATCH"), ("LTE03", "CHANGED_MEANWHILE")], result.Failures.OrderBy(x => x.Model).Select(x => (x.Model, x.Code)));
        }
        Assert.DoesNotContain("Materyal", (await CardsAsync(moved.Cards))[0].Attributes);
    }

    // An attribute that is an option of the category, or one its form does not show, whatever its name: the variants' or no one's.
    [PostgreSqlFact]
    public async Task AnAttributeTheCategorysFormDoesNotShowAsAnAttributeIsNotWritten()
    {
        var world = await WorldAsync("attr-role");
        var model = await ModelAsync(world, "ROL01", world.Blouse, "Siyah");
        foreach (var (role, panel) in new[] { ("OPTION", true), ("ATTRIBUTE", false) })
        {
            await using (var db = fixture.CreateContext())
                await db.CategoryAttributeRequirements.Where(x => x.TenantId == world.TenantId && x.AttributeId == world.Material.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Role, role).SetProperty(x => x.IsPanelScoped, panel));
            var result = await Ok(SetAsync(world, world.Material.Id, Item(model.Cards, Value(world.Material.ValueIds[0]))));
            Assert.Equal("CATEGORY_MISMATCH", Assert.Single(result.Failures).Code);
        }
        Assert.DoesNotContain("Materyal", (await CardsAsync(model.Cards))[0].Attributes);
    }

    private sealed class DuringFirstSave(Func<Task> change) : SaveChangesInterceptor
    {
        private bool done;
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!done) { done = true; await change(); }
            return result;
        }
    }
}
