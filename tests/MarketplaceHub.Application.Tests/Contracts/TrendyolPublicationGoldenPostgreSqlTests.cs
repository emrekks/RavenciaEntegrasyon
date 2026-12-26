using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Safety net for breaking ProductPublicationComposer.BuildAsync into stages (13 Dec 2026): the Trendyol paths the model
// goldens do not reach are pinned here byte for byte. One card with every attribute kind the composer sends (a mapped
// select value, a multi-value attribute, a free-text attribute, a panel colour, its Web Color sibling, a mapped size
// option, a connection default and a product-field default), built whole and then under the flags and gaps that change
// the outcome: a manual Web Color, a missing desi (desiRequired), a missing or unusable price (salesDataOptional), an
// unmapped option value, a missing required attribute, and an adding send whose only new variant cannot go. Each
// outcome is kept as plain text (refusal code, status and text, or the payload with its hash and skipped variants).
[Collection("postgres-integration")]
public sealed class TrendyolPublicationGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    internal sealed record Outcome(string Scenario, string? Refusal, string? SalesDataIssue, bool AddsToListing, IReadOnlyList<string> Skipped, IReadOnlyList<string> Skus, string? PayloadHash, string? PayloadJson);

    // throughSharedStore (ARC-010 D4): the same card read with its reference lists in the shared store and no rows of its own: the
    // very same outcomes.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrendyolComposerBuildsThePinnedOutcomes(bool throughSharedStore)
    {
        var now = fixture.Now;
        var prefix = Guid.NewGuid().ToString("N")[..8];
        var counter = 0;
        Guid NextId() => Guid.Parse($"{prefix}-0000-7000-8000-{++counter:D12}");
        var tenant = new Tenant { Id = NextId(), Code = $"tygold-{Guid.NewGuid():N}"[..30], DisplayName = "trendyol-golden", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = NextId(), TenantId = tenant.Id, PublicId = NextId(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol golden", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var categoryId = NextId();
        var brandId = NextId();
        var product = new Product { Id = NextId(), TenantId = tenant.Id, Title = "Kadın Siyah Triko Bluz", Description = "Yumuşak triko bluz, uzun kollu.", CategoryId = categoryId, BrandId = brandId, VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 2, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Brands.Add(new Brand { Id = brandId, TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Products.Add(product);

        ReferenceSnapshot Snapshot(string type, string scope) => new() { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = type, ScopeExternalId = scope, SourceVersion = type, ContentHash = $"hash-{type}-{scope}", FetchedAt = now, IsCurrent = true, ItemCount = 1 };
        ReferenceItem Item(Guid snapshotId, string type, string externalId, string name) => new() { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshotId, ResourceType = type, ExternalId = externalId, Name = name, NormalizedName = name.ToUpperInvariant(), Path = name, Depth = 0, IsLeaf = true, IsActive = true, PayloadHash = $"payload-{type}-{externalId}" };
        var categories = Snapshot("CATEGORIES", "");
        var brands = Snapshot("BRANDS", "");
        var attributes = Snapshot("CATEGORY_ATTRIBUTES", "123");
        db.ReferenceSnapshots.AddRange(categories, brands, attributes);
        db.ReferenceItems.AddRange(Item(categories.Id, "CATEGORIES", "123", "Bluz"), Item(brands.Id, "BRANDS", "456", "Ravencia"));
        ReferenceItem Remote(string externalId, string name, bool required = false, bool custom = false, bool multiple = false)
        {
            var item = Item(attributes.Id, "CATEGORY_ATTRIBUTES", externalId, name);
            item.IsRequired = required;
            item.AllowsCustomValue = custom;
            item.AllowsMultipleValues = multiple;
            return item;
        }
        db.ReferenceItems.AddRange(
            Remote("47", "Kumaş", required: true),
            Remote("48", "Materyal", multiple: true),
            Remote("49", "Yaka Detayı", custom: true),
            Remote("348", "Renk"),
            Remote("50", "Web Color"),
            Remote("338", "Beden"),
            Remote("1192", "Menşei", custom: true),
            Remote("60", "Model Kodu", custom: true));
        db.CategoryMappings.Add(new CategoryMapping { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = categories.Id, LocalId = categoryId, ExternalId = "123", Status = "VERIFIED", VerifiedAt = now, Version = 1 });
        db.BrandMappings.Add(new BrandMapping { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = brands.Id, LocalId = brandId, ExternalId = "456", Status = "VERIFIED", VerifiedAt = now, Version = 1 });

        AttributeDefinition Definition(string name, AttributeDataType type)
        {
            var definition = new AttributeDefinition { Id = NextId(), TenantId = tenant.Id, Code = $"{name.ToUpperInvariant()}-{prefix}", Name = name, DataType = type, CreatedAt = now, UpdatedAt = now, Version = 1 };
            db.AttributeDefinitions.Add(definition);
            return definition;
        }
        AttributeValue Value(AttributeDefinition definition, string value)
        {
            var row = new AttributeValue { Id = NextId(), TenantId = tenant.Id, AttributeId = definition.Id, Value = value, NormalizedValue = value.ToUpperInvariant(), Version = 1 };
            db.AttributeValues.Add(row);
            return row;
        }
        void Map(AttributeDefinition definition, string externalId) =>
            db.AttributeMappings.Add(new AttributeMapping { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = attributes.Id, LocalId = definition.Id, ScopeExternalId = "123", ExternalId = externalId, Status = "VERIFIED", VerifiedAt = now, Version = 1 });
        var valueSnapshots = new Dictionary<string, ReferenceSnapshot>(StringComparer.Ordinal);
        AttributeValueMapping MapValue(AttributeValue value, string attributeExternalId, string valueExternalId)
        {
            var scope = $"123/{attributeExternalId}";
            if (!valueSnapshots.TryGetValue(scope, out var snapshot))
            {
                snapshot = valueSnapshots[scope] = Snapshot("ATTRIBUTE_VALUES", scope);
                db.ReferenceSnapshots.Add(snapshot);
            }
            db.ReferenceItems.Add(Item(snapshot.Id, "ATTRIBUTE_VALUES", valueExternalId, value.Value));
            var mapping = new AttributeValueMapping { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshot.Id, LocalId = value.Id, ScopeExternalId = scope, ExternalId = valueExternalId, Status = "VERIFIED", VerifiedAt = now, Version = 1 };
            db.AttributeValueMappings.Add(mapping);
            return mapping;
        }

        var fabric = Definition("Kumaş", AttributeDataType.SingleSelect);
        var cotton = Value(fabric, "Pamuk");
        var material = Definition("Materyal", AttributeDataType.MultiSelect);
        var viscose = Value(material, "Viskon");
        var elastane = Value(material, "Elastan");
        var collar = Definition("Yaka Detayı", AttributeDataType.Text);
        var colour = Definition("Renk", AttributeDataType.SingleSelect);
        var black = Value(colour, "Siyah");
        var size = Definition("Beden", AttributeDataType.SingleSelect);
        var medium = Value(size, "M");
        var large = Value(size, "L");
        Map(fabric, "47");
        Map(material, "48");
        Map(collar, "49");
        Map(colour, "348");
        Map(colour, "50");
        Map(size, "338");
        MapValue(cotton, "47", "4701");
        MapValue(viscose, "48", "4801");
        MapValue(elastane, "48", "4802");
        MapValue(black, "50", "5001");
        MapValue(medium, "338", "33801");
        var largeMapping = MapValue(large, "338", "33802");
        var fabricAssignment = new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = fabric.Id, ValueId = cotton.Id, SortOrder = 0, Version = 1 };
        db.ProductAttributeAssignments.AddRange(
            fabricAssignment,
            new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = material.Id, ValueId = viscose.Id, SortOrder = 1, Version = 1 },
            new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = material.Id, ValueId = elastane.Id, SortOrder = 2, Version = 1 },
            new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = collar.Id, TextValue = " Hakim Yaka ", SortOrder = 3, Version = 1 });
        db.ConnectionAttributeDefaults.AddRange(
            new ConnectionAttributeDefault { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = "1192", AttributeName = "Menşei", CustomValue = "TR", UpdatedAt = now },
            new ConnectionAttributeDefault { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = "60", AttributeName = "Model Kodu", SourceField = ProductFieldSources.ModelCode, UpdatedAt = now });
        var profile = new ChannelListingProfile { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "ACTIVE", ActualStatus = "DRAFT", Origin = "tr", Version = 1 };
        db.ChannelListingProfiles.Add(profile);

        var colourOption = new ProductOption { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, Label = "Renk", NormalizedKey = "RENK", SortOrder = 0 };
        var sizeOption = new ProductOption { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, Label = "Beden", NormalizedKey = "BEDEN", SortOrder = 1 };
        var blackOption = new ProductOptionValue { Id = NextId(), TenantId = tenant.Id, OptionId = colourOption.Id, Label = "Siyah", NormalizedKey = "SIYAH", SortOrder = 0 };
        var mediumOption = new ProductOptionValue { Id = NextId(), TenantId = tenant.Id, OptionId = sizeOption.Id, Label = "M", NormalizedKey = "M", SortOrder = 0 };
        var largeOption = new ProductOptionValue { Id = NextId(), TenantId = tenant.Id, OptionId = sizeOption.Id, Label = "L", NormalizedKey = "L", SortOrder = 1 };
        db.ProductOptions.AddRange(colourOption, sizeOption);
        db.ProductOptionValues.AddRange(blackOption, mediumOption, largeOption);
        ProductVariant Variant(string code, ProductOptionValue sizeValue)
        {
            var variant = new ProductVariant { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, Sku = $"{code} ", SkuNormalized = code, Barcode = $" 8690000{code[^2..]}", BarcodeNormalized = $"8690000{code[^2..]}", ModelCode = "MZ500", OptionSignature = $"Renk: Siyah | Beden: {sizeValue.Label}", Desi = 1.5m, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
            db.ProductVariants.Add(variant);
            db.VariantOptionValues.AddRange(
                new VariantOptionValue { Id = NextId(), TenantId = tenant.Id, VariantId = variant.Id, OptionId = colourOption.Id, OptionValueId = blackOption.Id },
                new VariantOptionValue { Id = NextId(), TenantId = tenant.Id, VariantId = variant.Id, OptionId = sizeOption.Id, OptionValueId = sizeValue.Id });
            db.InventoryItems.Add(new InventoryItem { Id = NextId(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 7m, Available = 7m, ProjectionVersion = 1, Version = 1 });
            return variant;
        }
        var mediumVariant = Variant("MZ500-01", mediumOption);
        var largeVariant = Variant("MZ500-02", largeOption);
        ChannelOffer Offer(ProductVariant variant)
        {
            var offer = new ChannelOffer { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ListPrice = 900m, SalePrice = 630m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", SafetyStock = 2, Status = "ACTIVE", PriceVersion = 1, Version = 1 };
            db.ChannelOffers.Add(offer);
            return offer;
        }
        Offer(mediumVariant);
        var largeOffer = Offer(largeVariant);
        foreach (var (url, order) in new[] { "https://cdn.example.com/mz500/1.jpg", "https://cdn.example.com/mz500/2.jpg" }.Select((url, order) => (url, order)))
        {
            var asset = new FileAsset { Id = NextId(), TenantId = tenant.Id, Classification = "PRODUCT_MEDIA_URL", RelativePath = url, MimeType = "image/jpeg", Sha256 = $"{order:D2}{new string('b', 62)}", Status = "ACTIVE", CreatedAt = now };
            db.FileAssets.Add(asset);
            db.ProductMedia.Add(new ProductMedia { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, FileAssetId = asset.Id, MediaRole = "GALLERY", SortOrder = order, Status = "ACTIVE" });
        }
        await db.SaveChangesAsync();
        if (throughSharedStore) await SharedReferencePass.MoveToSharedStoreAsync(db, tenant.Id);

        var composer = new ProductPublicationComposer(db, new ConfigurationBuilder().Build());
        var outcomes = new List<Outcome>();
        async Task Build(string scenario, bool onlyUnsentVariants = false, bool contentSplitAllowed = false, bool desiRequired = true, bool salesDataOptional = false)
        {
            var result = await composer.BuildAsync(tenant.Id, product.Id, connection.Id, CancellationToken.None, onlyUnsentVariants, contentSplitAllowed, desiRequired, salesDataOptional);
            var draft = result.Value;
            outcomes.Add(new Outcome(
                scenario,
                result.Error is { } error ? $"{error.Code} {error.Status}: {error.Message}" : null,
                draft?.SalesDataIssue is { } issue ? $"{issue.Code} {issue.Status}: {issue.Message}" : null,
                draft?.AddsToListing ?? false,
                draft is null ? [] : [.. draft.SkippedVariants.Select(x => $"{x.Sku} {x.Code}: {x.Message}")],
                draft is null ? [] : [.. draft.Variants.Select(x => $"{x.Sku}/{x.Barcode}")],
                draft?.PayloadHash,
                draft?.PayloadJson));
        }
        async Task Save()
        {
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        await Build("whole");
        await Build("whole, every flag", contentSplitAllowed: true, desiRequired: false, salesDataOptional: true);

        var card = await db.Products.SingleAsync(x => x.Id == product.Id);
        card.TrendyolWebColorValueId = black.Id;
        await Save();
        await Build("manual web color");
        card = await db.Products.SingleAsync(x => x.Id == product.Id);
        card.TrendyolWebColorValueId = medium.Id;
        await Save();
        await Build("manual web color without a web color mapping");
        card = await db.Products.SingleAsync(x => x.Id == product.Id);
        card.TrendyolWebColorValueId = null;
        await Save();

        // The desi is the model's (product_models.Desi): every variant of the card goes without one.
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog.product_models SET "Desi" = NULL WHERE "TenantId" = {tenant.Id}""");
        await Build("desi missing");
        await Build("desi missing, desi not required", desiRequired: false);
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = mediumVariant.Id, ExternalId = "1445970692", ExternalBarcode = mediumVariant.Barcode!.Trim() });
        await Save();
        await Build("adding send, its only new variant without a desi", onlyUnsentVariants: true);
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog.product_models SET "Desi" = {1.5m} WHERE "TenantId" = {tenant.Id}""");

        // The model's rate is the one sent; the offer's own never stops or changes a send (ProductSendVatRatePostgreSqlTests).
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog.product_models SET "VatRate" = 18 WHERE "TenantId" = {tenant.Id}""");
        await Build("vat rate Trendyol does not take");
        await Build("vat rate Trendyol does not take, sales data optional", salesDataOptional: true);
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog.product_models SET "VatRate" = 10 WHERE "TenantId" = {tenant.Id}""");
        var offer1 = await db.ChannelOffers.SingleAsync(x => x.Id == largeOffer.Id);
        offer1.Status = "INACTIVE";
        await Save();
        await Build("no active price");
        await Build("no active price, sales data optional", salesDataOptional: true);
        offer1 = await db.ChannelOffers.SingleAsync(x => x.Id == largeOffer.Id);
        offer1.Status = "ACTIVE";
        await Save();

        // 25-2: the variant's size 34 goes with the panel value 34" it is stored under; 34/36 is another size and stops as before.
        async Task<ServiceResult<ProductPublicationDraft>> SizedAsync(string option, string value)
        {
            await db.ProductOptionValues.Where(x => x.Id == largeOption.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Label, option));
            await db.AttributeValues.Where(x => x.Id == large.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Value, value));
            return await new ProductPublicationComposer(db, new ConfigurationBuilder().Build()).BuildAsync(tenant.Id, product.Id, connection.Id, CancellationToken.None);
        }
        Assert.Contains("33802", (await SizedAsync("34", "34\"")).Value!.PayloadJson, StringComparison.Ordinal);
        Assert.Equal("OPTION_VALUE_MAPPING_REQUIRED", (await SizedAsync("34", "34/36")).Error?.Code);
        Assert.Contains("33802", (await SizedAsync("L", "L")).Value!.PayloadJson, StringComparison.Ordinal);

        await db.AttributeValueMappings.Where(x => x.Id == largeMapping.Id).ExecuteDeleteAsync();
        await Build("size value without a value mapping");
        var largeValue = await db.AttributeValues.SingleAsync(x => x.Id == large.Id);
        largeValue.IsActive = false;
        await Save();
        await Build("size option without a panel value");
        largeValue = await db.AttributeValues.SingleAsync(x => x.Id == large.Id);
        largeValue.IsActive = true;
        await Save();

        await db.ProductAttributeAssignments.Where(x => x.Id == fabricAssignment.Id).ExecuteDeleteAsync();
        await Build("required attribute without a value");

        ContractFixture.MatchesGolden("Catalog/trendyol-publication-attributes.golden.json", outcomes);
        await transaction.RollbackAsync();
    }
}
