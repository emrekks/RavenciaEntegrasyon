using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Safety net for breaking PazaramaProductPublicationComposer.BuildAsync into stages (13 Dec 2026), in the style of
// TrendyolPublicationGoldenPostgreSqlTests. One card of two colours and two sizes with every attribute kind Pazarama takes
// (a mapped select value, an attribute replaced by a variant option, mapped colour and size options, a connection list
// default), its pictures linked, colour-assigned and stored in the panel, built whole and then once per change that alters
// the outcome: the group code the card joins (its own product link, its model's link) and every refusal BuildAsync
// reaches, in its order. Each change is undone (a savepoint) before the next. Ids are fixed so addresses and hashes stay.
[Collection("postgres-integration")]
public sealed class PazaramaPublicationGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    internal sealed record Outcome(string Scenario, string? Refusal, string? Draft, IReadOnlyList<string> Skus, string? PayloadHash, string? PayloadJson);

    private const string CategoryRef = "0f9b1b51-6a2f-4c55-9d4e-3a2c1e0b7a11";
    private const string BrandRef = "5d0e8c2a-1f3b-4e6d-8a9c-7b1e2d3f4a55";
    private const string FabricRef = "a1000000-0000-4000-8000-000000000001";
    private const string ColourRef = "a1000000-0000-4000-8000-000000000002";
    private const string SizeRef = "a1000000-0000-4000-8000-000000000003";
    private const string OriginRef = "a1000000-0000-4000-8000-000000000004";
    private const string CollarRef = "a1000000-0000-4000-8000-000000000005";
    private const string CollarDetailRef = "a1000000-0000-4000-8000-000000000006";

    private static string ValueRef(int number) => $"b2000000-0000-4000-8000-{number:D12}";

    [PostgreSqlFact]
    public async Task PazaramaComposerBuildsThePinnedOutcomes() =>
        ContractFixture.MatchesGolden("Catalog/pazarama-publication.golden.json", await OutcomesAsync());

    private async Task<List<Outcome>> OutcomesAsync()
    {
        var now = fixture.Now;
        var counter = 0;
        Guid NextId() => Guid.Parse($"5a2a0d13-0000-7000-8000-{++counter:D12}");
        var tenant = new Tenant { Id = NextId(), Code = $"pzgold-{Guid.NewGuid():N}"[..30], DisplayName = "pazarama-golden", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = NextId(), TenantId = tenant.Id, PublicId = NextId(), PlatformCode = "PAZARAMA", Environment = "PRODUCTION", DisplayName = "Pazarama golden", ExternalStoreId = "pz-golden-store", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var categoryId = NextId();
        var brandId = NextId();
        var product = new Product { Id = NextId(), TenantId = tenant.Id, Title = " Kadın Triko Bluz ", Description = " Yumuşak triko bluz, uzun kollu. ", CategoryId = categoryId, BrandId = brandId, VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 2, WarrantyMonths = 24, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var otherProduct = new Product { Id = NextId(), TenantId = tenant.Id, Title = "Başka Kart", Description = "Başka kart.", CategoryId = categoryId, BrandId = brandId, VatRate = 10m, VatInclusion = "INCLUDED", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Brands.Add(new Brand { Id = brandId, TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Products.AddRange(product, otherProduct);

        ReferenceSnapshot Snapshot(string type, string scope) => new() { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = type, ScopeExternalId = scope, SourceVersion = type, ContentHash = $"hash-{type}-{scope}", FetchedAt = now, IsCurrent = true, ItemCount = 1 };
        ReferenceItem Item(Guid snapshotId, string type, string externalId, string name) => new() { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshotId, ResourceType = type, ExternalId = externalId, Name = name, NormalizedName = name.ToUpperInvariant(), Path = name, Depth = 0, IsLeaf = true, IsActive = true, PayloadHash = $"payload-{type}-{externalId}" };
        var categories = Snapshot("CATEGORIES", "");
        var brands = Snapshot("BRANDS", "");
        var attributes = Snapshot("CATEGORY_ATTRIBUTES", CategoryRef);
        db.ReferenceSnapshots.AddRange(categories, brands, attributes);
        var categoryItem = Item(categories.Id, "CATEGORIES", CategoryRef, "Bluz");
        db.ReferenceItems.AddRange(categoryItem, Item(brands.Id, "BRANDS", BrandRef, "Ravencia"));
        ReferenceItem Remote(string externalId, string name, bool required = false)
        {
            var item = Item(attributes.Id, "CATEGORY_ATTRIBUTES", externalId, name);
            item.IsRequired = required;
            db.ReferenceItems.Add(item);
            return item;
        }
        Remote(FabricRef, "Kumaş", required: true);
        Remote(ColourRef, "Renk", required: true);
        Remote(SizeRef, "Beden");
        Remote(OriginRef, "Menşei");
        Remote(CollarRef, "Yaka Tipi");
        Remote(CollarDetailRef, "Yaka Detayı");
        var categoryMapping = new CategoryMapping { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = categories.Id, LocalId = categoryId, ExternalId = CategoryRef, Status = "VERIFIED", VerifiedAt = now, Version = 1 };
        var brandMapping = new BrandMapping { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = brands.Id, LocalId = brandId, ExternalId = BrandRef, Status = "VERIFIED", VerifiedAt = now, Version = 1 };
        db.CategoryMappings.Add(categoryMapping);
        db.BrandMappings.Add(brandMapping);

        AttributeDefinition Definition(string name, AttributeDataType type)
        {
            var definition = new AttributeDefinition { Id = NextId(), TenantId = tenant.Id, Code = $"{name.ToUpperInvariant()}-PZGOLD", Name = name, DataType = type, CreatedAt = now, UpdatedAt = now, Version = 1 };
            db.AttributeDefinitions.Add(definition);
            return definition;
        }
        AttributeValue Value(AttributeDefinition definition, string value)
        {
            var row = new AttributeValue { Id = NextId(), TenantId = tenant.Id, AttributeId = definition.Id, Value = value, NormalizedValue = value.ToUpperInvariant(), Version = 1 };
            db.AttributeValues.Add(row);
            return row;
        }
        AttributeMapping Map(AttributeDefinition definition, string externalId)
        {
            var mapping = new AttributeMapping { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = attributes.Id, LocalId = definition.Id, ScopeExternalId = CategoryRef, ExternalId = externalId, Status = "VERIFIED", VerifiedAt = now, Version = 1 };
            db.AttributeMappings.Add(mapping);
            return mapping;
        }
        var valueSnapshots = new Dictionary<string, ReferenceSnapshot>(StringComparer.Ordinal);
        ReferenceSnapshot ValueSnapshot(string attributeExternalId)
        {
            var scope = $"{CategoryRef}/{attributeExternalId}";
            if (!valueSnapshots.TryGetValue(scope, out var snapshot))
            {
                snapshot = valueSnapshots[scope] = Snapshot("ATTRIBUTE_VALUES", scope);
                db.ReferenceSnapshots.Add(snapshot);
            }
            return snapshot;
        }
        AttributeValueMapping MapValue(AttributeValue value, string attributeExternalId, string valueExternalId, string remoteName)
        {
            var snapshot = ValueSnapshot(attributeExternalId);
            db.ReferenceItems.Add(Item(snapshot.Id, "ATTRIBUTE_VALUES", valueExternalId, remoteName));
            var mapping = new AttributeValueMapping { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshot.Id, LocalId = value.Id, ScopeExternalId = snapshot.ScopeExternalId, ExternalId = valueExternalId, Status = "VERIFIED", VerifiedAt = now, Version = 1 };
            db.AttributeValueMappings.Add(mapping);
            return mapping;
        }

        var fabric = Definition("Kumaş", AttributeDataType.SingleSelect);
        var cotton = Value(fabric, "Pamuk");
        var colour = Definition("Renk", AttributeDataType.SingleSelect);
        var black = Value(colour, "Siyah");
        var white = Value(colour, "Beyaz");
        var size = Definition("Beden", AttributeDataType.SingleSelect);
        var medium = Value(size, "M");
        var large = Value(size, "L");
        var collar = Definition("Yaka Tipi", AttributeDataType.SingleSelect);
        var crew = Value(collar, "Bisiklet");
        var fabricMapping = Map(fabric, FabricRef);
        Map(colour, ColourRef);
        Map(size, SizeRef);
        Map(collar, CollarRef);
        var cottonMapping = MapValue(cotton, FabricRef, ValueRef(1), "Pamuk");
        var blackMapping = MapValue(black, ColourRef, ValueRef(2), "Siyah");
        MapValue(white, ColourRef, ValueRef(3), "Beyaz (White)");
        MapValue(medium, SizeRef, ValueRef(4), "M");
        var largeMapping = MapValue(large, SizeRef, ValueRef(5), "L");
        MapValue(crew, CollarRef, ValueRef(6), "Bisiklet Yaka");
        db.ReferenceItems.Add(Item(ValueSnapshot(OriginRef).Id, "ATTRIBUTE_VALUES", ValueRef(7), "Türkiye"));
        db.ReferenceItems.Add(Item(ValueSnapshot(FabricRef).Id, "ATTRIBUTE_VALUES", ValueRef(8), "Viskon"));
        var fabricAssignment = new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = fabric.Id, ValueId = cotton.Id, SortOrder = 0, Version = 1 };
        var collarAssignment = new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = collar.Id, ValueId = crew.Id, SortOrder = 1, Version = 1 };
        db.ProductAttributeAssignments.AddRange(
            fabricAssignment,
            collarAssignment,
            new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = size.Id, ValueId = medium.Id, SortOrder = 2, Version = 1 });
        db.ConnectionAttributeDefaults.AddRange(
            new ConnectionAttributeDefault { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = OriginRef, AttributeName = "Menşei", ExternalValueId = ValueRef(7), UpdatedAt = now },
            new ConnectionAttributeDefault { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = CollarDetailRef, AttributeName = "Yaka Detayı", CustomValue = "Düz", UpdatedAt = now });
        var profile = new ChannelListingProfile { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "ACTIVE", ActualStatus = "DRAFT", Origin = "tr", Version = 1 };
        db.ChannelListingProfiles.Add(profile);

        var colourOption = new ProductOption { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, Label = "Renk", NormalizedKey = "RENK", SortOrder = 0 };
        var sizeOption = new ProductOption { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, Label = "Beden", NormalizedKey = "BEDEN", SortOrder = 1 };
        var blackOption = new ProductOptionValue { Id = NextId(), TenantId = tenant.Id, OptionId = colourOption.Id, Label = "Siyah", NormalizedKey = "SIYAH", SortOrder = 0 };
        var whiteOption = new ProductOptionValue { Id = NextId(), TenantId = tenant.Id, OptionId = colourOption.Id, Label = "Beyaz", NormalizedKey = "BEYAZ", SortOrder = 1 };
        var mediumOption = new ProductOptionValue { Id = NextId(), TenantId = tenant.Id, OptionId = sizeOption.Id, Label = "M", NormalizedKey = "M", SortOrder = 0 };
        var largeOption = new ProductOptionValue { Id = NextId(), TenantId = tenant.Id, OptionId = sizeOption.Id, Label = " L ", NormalizedKey = "L", SortOrder = 1 };
        db.ProductOptions.AddRange(colourOption, sizeOption);
        db.ProductOptionValues.AddRange(blackOption, whiteOption, mediumOption, largeOption);
        ProductVariant Variant(Product card, string code, ProductOptionValue colourValue, ProductOptionValue sizeValue, string modelCode = "MZ700")
        {
            var variant = new ProductVariant { Id = NextId(), TenantId = tenant.Id, ProductId = card.Id, Sku = $" {code} ", SkuNormalized = code, Barcode = $" 8690000{code[^3..]} ", BarcodeNormalized = $"8690000{code[^3..]}", ModelCode = modelCode, OptionSignature = $"Renk: {colourValue.Label} | Beden: {sizeValue.Label.Trim()}", Desi = 1.2m, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
            db.ProductVariants.Add(variant);
            if (card == product)
                db.VariantOptionValues.AddRange(
                    new VariantOptionValue { Id = NextId(), TenantId = tenant.Id, VariantId = variant.Id, OptionId = colourOption.Id, OptionValueId = colourValue.Id },
                    new VariantOptionValue { Id = NextId(), TenantId = tenant.Id, VariantId = variant.Id, OptionId = sizeOption.Id, OptionValueId = sizeValue.Id });
            db.InventoryItems.Add(new InventoryItem { Id = NextId(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 7m, Available = 7m, ProjectionVersion = 1, Version = 1 });
            return variant;
        }
        var blackMedium = Variant(product, "MZ700-001", blackOption, mediumOption);
        var blackLarge = Variant(product, "MZ700-002", blackOption, largeOption);
        var whiteMedium = Variant(product, "MZ700-003", whiteOption, mediumOption);
        var otherVariant = Variant(otherProduct, "MZ701-009", blackOption, mediumOption, "MZ701");
        ChannelOffer Offer(ProductVariant variant, decimal salePrice, string vatInclusion)
        {
            var offer = new ChannelOffer { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ListPrice = 900m, SalePrice = salePrice, Currency = "TRY", VatRate = 10m, VatInclusion = vatInclusion, RoundingMode = "HALF_EVEN", SafetyStock = 2, Status = "ACTIVE", PriceVersion = 1, Version = 1 };
            db.ChannelOffers.Add(offer);
            return offer;
        }
        var firstOffer = Offer(blackMedium, 630m, "INCLUDED");
        Offer(blackLarge, 630m, "INCLUDED");
        Offer(whiteMedium, 500.1234m, "EXCLUDED");

        FileAsset Asset(string classification, string path, string mime)
        {
            var asset = new FileAsset { Id = NextId(), TenantId = tenant.Id, Classification = classification, RelativePath = path, MimeType = mime, Sha256 = new string('e', 64), Status = "ACTIVE", CreatedAt = now };
            db.FileAssets.Add(asset);
            return asset;
        }
        void Picture(FileAsset asset, int order, Guid? variantId = null) =>
            db.ProductMedia.Add(new ProductMedia { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, VariantId = variantId, FileAssetId = asset.Id, MediaRole = "GALLERY", SortOrder = order, Status = "ACTIVE" });
        var linked = Asset("PRODUCT_MEDIA_URL", " https://cdn.example.com/mz700/1.jpg ", "image/remote");
        Picture(linked, 0);
        Picture(Asset("PRODUCT_MEDIA", $"{tenant.Id:N}/stored.jpg", "image/jpeg"), 1);
        Picture(Asset("PRODUCT_MEDIA_URL", "https://cdn.example.com/mz700/beyaz.jpg", "image/remote"), 2, whiteMedium.Id);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var familyId = (await db.Products.AsNoTracking().SingleAsync(x => x.Id == product.Id)).FamilyId;

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = "https://panel.example.test" }).Build();
        var outcomes = new List<Outcome>();
        var savepoint = 0;
        // One build after change (undone afterwards); each build gets a new composer, as each job does.
        async Task Build(string scenario, Func<Task>? change = null, bool onlyUnsentVariants = false, Guid? productId = null)
        {
            var name = $"s{++savepoint}";
            await transaction.CreateSavepointAsync(name);
            if (change is not null)
            {
                await change();
                await db.SaveChangesAsync();
            }
            db.ChangeTracker.Clear();
            var result = await new PazaramaProductPublicationComposer(db, configuration).BuildAsync(tenant.Id, productId ?? product.Id, connection.Id, CancellationToken.None, onlyUnsentVariants);
            var draft = result.Value;
            var fields = result.Error?.FieldErrors is { } errors ? " " + string.Join(";", errors.Select(entry => $"{entry.Key}=[{string.Join("|", entry.Value)}]")) : "";
            outcomes.Add(new Outcome(
                scenario,
                result.Error is { } error ? $"{error.Code} {error.Status}: {error.Message}{fields}" : null,
                draft is null ? null : $"profile {(draft.ProfileId == profile.Id ? "listing" : draft.ProfileId)}, category {draft.ExternalCategoryId}, brand {draft.ExternalBrandId}",
                draft is null ? [] : [.. draft.Variants.Select(x => $"{x.Sku}/{x.Barcode}")],
                draft?.PayloadHash,
                draft?.PayloadJson));
            await transaction.RollbackToSavepointAsync(name);
            db.ChangeTracker.Clear();
        }
        Task Link(ProductVariant variant, string? barcode = null)
        {
            var id = NextId();
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = id, TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = $"PZ{id.ToString("N")[^8..]}", ExternalBarcode = barcode ?? variant.Barcode!.Trim() });
            return Task.CompletedTask;
        }
        void ProductLink(string externalId) =>
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, ExternalId = externalId });
        Task Model(decimal? desi) => db.ProductModels.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.Desi, desi));

        await Build("whole");
        await Build("adding send, the first variant already there", () => Link(blackMedium), onlyUnsentVariants: true);
        await Build("adding send, the card's product link names its group", async () =>
        {
            await Link(blackMedium);
            ProductLink("group:GRP77");
        }, onlyUnsentVariants: true);
        await Build("adding send, every variant there", async () =>
        {
            foreach (var variant in new[] { blackMedium, blackLarge, whiteMedium }) await Link(variant);
        }, onlyUnsentVariants: true);
        await Build("first send, the card's product link names a group", () => { ProductLink("group:GRP77"); return Task.CompletedTask; });
        await Build("first send, the model's link names a group", async () =>
        {
            await Link(blackMedium);
            db.MarketplaceModelLinks.Add(new MarketplaceModelLink { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ModelId = familyId!.Value, ExternalId = "group:MDL55", CreatedAt = now });
        });
        await Build("first send, the model's link names no group", async () =>
        {
            await Link(blackMedium);
            db.MarketplaceModelLinks.Add(new MarketplaceModelLink { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ModelId = familyId!.Value, ExternalId = "PZ-PRODUCT-55", CreatedAt = now });
        });

        // The card and its listing record.
        await Build("unknown card", productId: NextId());
        await Build("archived card", () => db.Products.Where(x => x.Id == product.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.Status, ProductStatus.Archived)));
        await Build("draft card", () => db.Products.Where(x => x.Id == product.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.Status, ProductStatus.Draft)));
        await Build("not a Pazarama store", () => db.PlatformConnections.Where(x => x.Id == connection.Id).ExecuteUpdateAsync(x => x.SetProperty(c => c.PlatformCode, "TRENDYOL")));
        await Build("no listing record", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteDeleteAsync());
        await Build("listing record disabled", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.Enabled, false)));

        // Category, brand and attribute mappings.
        await Build("no category mapping", () => db.CategoryMappings.Where(x => x.Id == categoryMapping.Id).ExecuteDeleteAsync());
        await Build("category id not a GUID", () => db.CategoryMappings.Where(x => x.Id == categoryMapping.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.ExternalId, "123")));
        await Build("listing category conflicts", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.ExternalCategoryId, "11111111-1111-4111-8111-111111111111")));
        await Build("category not a leaf", () => db.ReferenceItems.Where(x => x.Id == categoryItem.Id).ExecuteUpdateAsync(x => x.SetProperty(i => i.IsLeaf, false)));
        await Build("no brand mapping", () => db.BrandMappings.Where(x => x.Id == brandMapping.Id).ExecuteDeleteAsync());
        await Build("brand id not a GUID", () => db.BrandMappings.Where(x => x.Id == brandMapping.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.ExternalId, "456")));
        await Build("listing brand conflicts", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.ExternalBrandId, "22222222-2222-4222-8222-222222222222")));
        await Build("listing category and brand agree", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.ExternalCategoryId, CategoryRef).SetProperty(p => p.ExternalBrandId, BrandRef)));
        await Build("attribute snapshot not current", () => db.ReferenceSnapshots.Where(x => x.Id == attributes.Id).ExecuteUpdateAsync(x => x.SetProperty(s => s.IsCurrent, false)));
        // "Two panel attributes on one field" is no scenario any more: the database refuses the second attribute (UX_attribute_mappings_field,
        // AttributeOnSeveralFieldsPostgreSqlTests). Its two ids are still drawn, so the ids of the scenarios below stay as pinned.
        _ = (NextId(), NextId());
        await Build("a mapping to a field not in the snapshot", () => { Map(Definition("Eski", AttributeDataType.SingleSelect), "a1000000-0000-4000-8000-000000000099"); return Task.CompletedTask; });
        await Build("a mapping to a field whose id is not a GUID", () =>
        {
            Remote("kumas_property", "Eski Kumaş");
            Map(Definition("Eski", AttributeDataType.SingleSelect), "kumas_property");
            return Task.CompletedTask;
        });
        await Build("required field unmapped", () => db.AttributeMappings.Where(x => x.Id == fabricMapping.Id).ExecuteDeleteAsync());
        await Build("required field unmapped, a connection default fills it", async () =>
        {
            await db.AttributeMappings.Where(x => x.Id == fabricMapping.Id).ExecuteDeleteAsync();
            db.ConnectionAttributeDefaults.Add(new ConnectionAttributeDefault { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = FabricRef, AttributeName = "Kumaş", ExternalValueId = ValueRef(8), UpdatedAt = now });
        });
        await Build("required field unmapped, its default not offered", async () =>
        {
            await db.AttributeMappings.Where(x => x.Id == fabricMapping.Id).ExecuteDeleteAsync();
            db.ConnectionAttributeDefaults.Add(new ConnectionAttributeDefault { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = FabricRef, AttributeName = "Kumaş", ExternalValueId = ValueRef(99), UpdatedAt = now });
        });

        // Variants.
        await Build("every variant archived", () => db.ProductVariants.Where(x => x.ProductId == product.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.Status, ProductStatus.Archived)));
        await Build("one variant archived", () => db.ProductVariants.Where(x => x.Id == blackLarge.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.Status, ProductStatus.Archived)));
        await Build("barcode blank", () => db.ProductVariants.Where(x => x.Id == blackLarge.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.Barcode, "  ")));
        await Build("stock code too long", () => db.ProductVariants.Where(x => x.Id == blackLarge.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.Sku, new string('S', 101))));
        await Build("two variants with one barcode, case aside", () => db.ProductVariants.Where(x => x.Id == blackLarge.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.Barcode, "8690000001")));
        await Build("barcode held by another card on this store", () => Link(otherVariant, "8690000002"));

        // Prices, stock, title and description.
        await Build("price inactive", () => db.ChannelOffers.Where(x => x.Id == firstOffer.Id).ExecuteUpdateAsync(x => x.SetProperty(o => o.Status, "INACTIVE")));
        await Build("no MAIN stock row", () => db.InventoryItems.Where(x => x.VariantId == blackLarge.Id).ExecuteDeleteAsync());
        await Build("title too long", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.TitleOverride, new string('a', 101))));
        await Build("description override blank", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.DescriptionOverride, "  ")));
        await Build("title and description overrides", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.TitleOverride, " Özel Bluz ").SetProperty(p => p.DescriptionOverride, " Özel açıklama. ")));
        await Build("price in another currency", () => db.ChannelOffers.Where(x => x.Id == firstOffer.Id).ExecuteUpdateAsync(x => x.SetProperty(o => o.Currency, "EUR")));
        await Build("vat rate Pazarama does not take", () => db.ProductModels.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.VatRate, 18m)));
        await Build("vat rate with a fraction", () => db.ProductModels.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.VatRate, 10.5m)));
        await Build("stock under the safety stock", () => db.InventoryItems.Where(x => x.VariantId == blackLarge.Id).ExecuteUpdateAsync(x => x.SetProperty(i => i.Available, 1m).SetProperty(i => i.OnHand, 1m)));
        await Build("no desi", () => Model(null));
        await Build("whole desi", () => Model(3m));

        // Pictures.
        await Build("no picture", () => db.ProductMedia.Where(x => x.ProductId == product.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.Status, "INACTIVE")));
        await Build("linked picture over http", () => db.FileAssets.Where(x => x.Id == linked.Id).ExecuteUpdateAsync(x => x.SetProperty(a => a.RelativePath, "http://cdn.example.com/mz700/1.jpg")));
        await Build("linked picture address too long", () => db.FileAssets.Where(x => x.Id == linked.Id).ExecuteUpdateAsync(x => x.SetProperty(a => a.RelativePath, "https://cdn.example.com/" + new string('p', 480) + ".jpg")));
        await Build("only the stored picture", () => db.FileAssets.Where(x => x.TenantId == tenant.Id && x.Classification == "PRODUCT_MEDIA_URL").ExecuteUpdateAsync(x => x.SetProperty(a => a.Status, "ARCHIVED")));
        await Build("nine pictures", () =>
        {
            for (var index = 0; index < 7; index++) Picture(Asset("PRODUCT_MEDIA_URL", $"https://cdn.example.com/mz700/extra-{index}.jpg", "image/remote"), 4 + index);
            return Task.CompletedTask;
        });

        // Attributes and options per variant.
        await Build("one panel attribute on two fields", () => { Map(collar, CollarDetailRef); return Task.CompletedTask; });
        await Build("two values of one attribute", () =>
        {
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = collar.Id, ValueId = Value(collar, "V Yaka").Id, SortOrder = 4, Version = 1 });
            return Task.CompletedTask;
        });
        await Build("free text on an attribute", () => db.ProductAttributeAssignments.Where(x => x.Id == collarAssignment.Id).ExecuteUpdateAsync(x => x.SetProperty(a => a.ValueId, (Guid?)null).SetProperty(a => a.TextValue, "Bisiklet")));
        await Build("attribute value no longer active", () => db.AttributeValues.Where(x => x.Id == cotton.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.IsActive, false)));
        await Build("attribute value without a value mapping", () => db.AttributeValueMappings.Where(x => x.Id == cottonMapping.Id).ExecuteDeleteAsync());
        await Build("attribute value's value snapshot not current", () => db.ReferenceSnapshots.Where(x => x.Id == valueSnapshots[$"{CategoryRef}/{FabricRef}"].Id).ExecuteUpdateAsync(x => x.SetProperty(s => s.IsCurrent, false)));
        await Build("attribute value's mapped value gone from the list", () => db.ReferenceItems.Where(x => x.TenantId == tenant.Id && x.ExternalId == ValueRef(1)).ExecuteUpdateAsync(x => x.SetProperty(i => i.IsActive, false)));
        await Build("attribute value mapped to two values", () =>
        {
            var snapshot = valueSnapshots[$"{CategoryRef}/{FabricRef}"];
            db.AttributeValueMappings.Add(new AttributeValueMapping { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshot.Id, LocalId = cotton.Id, ScopeExternalId = snapshot.ScopeExternalId, ExternalId = ValueRef(8), Status = "VERIFIED", VerifiedAt = now, Version = 1 });
            return db.ReferenceItems.Where(x => x.TenantId == tenant.Id && x.ExternalId == ValueRef(1)).ExecuteUpdateAsync(x => x.SetProperty(i => i.Name, "Pamuklu"));
        });
        await Build("option without a mapped panel attribute", () => db.ProductOptions.Where(x => x.Id == colourOption.Id).ExecuteUpdateAsync(x => x.SetProperty(o => o.Label, "Renk Tonu")));
        await Build("option value without a panel value", () => db.AttributeValues.Where(x => x.Id == large.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.IsActive, false)));
        await Build("option value without a value mapping", () => db.AttributeValueMappings.Where(x => x.Id == blackMapping.Id).ExecuteDeleteAsync());
        await Build("option value mapped to two values", () =>
        {
            var snapshot = valueSnapshots[$"{CategoryRef}/{SizeRef}"];
            db.ReferenceItems.Add(Item(snapshot.Id, "ATTRIBUTE_VALUES", ValueRef(9), "Large"));
            db.AttributeValueMappings.Add(new AttributeValueMapping { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshot.Id, LocalId = large.Id, ScopeExternalId = snapshot.ScopeExternalId, ExternalId = ValueRef(9), Status = "VERIFIED", VerifiedAt = now, Version = 1 });
            return db.ReferenceItems.Where(x => x.TenantId == tenant.Id && x.ExternalId == ValueRef(5)).ExecuteUpdateAsync(x => x.SetProperty(i => i.Name, "Büyük"));
        });
        await Build("option value's mapping not verified", () => db.AttributeValueMappings.Where(x => x.Id == largeMapping.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.Status, "PENDING")));
        await Build("required field left empty", () => db.ProductAttributeAssignments.Where(x => x.Id == fabricAssignment.Id).ExecuteDeleteAsync());
        await Build("variant's own attribute value", () =>
        {
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, VariantId = whiteMedium.Id, AttributeId = collar.Id, ValueId = crew.Id, SortOrder = 5, Version = 1 });
            return Task.CompletedTask;
        });
        await transaction.RollbackAsync();
        return outcomes;
    }
}
