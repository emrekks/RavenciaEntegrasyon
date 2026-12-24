using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Safety net for breaking HepsiburadaProductPublicationComposer.BuildAsync into stages (13 Dec 2026), in the style of
// TrendyolPublicationGoldenPostgreSqlTests. One card of two colours and two sizes with every attribute kind the composer
// sends (a mapped select value, a free-text and a number attribute, an attribute replaced by a variant option, a mapped
// colour option, a free-text size option, a connection list default, a connection free-text default and a product-field
// default), its pictures linked, colour-assigned and stored in the panel (sent as the plain JPEG copy), built whole and
// then once per change that alters the outcome: every refusal BuildAsync reaches, in its order. Each change is undone
// (a savepoint) before the next. Ids are fixed so the panel picture's address and the payload hash stay the same.
[Collection("postgres-integration")]
public sealed class HepsiburadaPublicationGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    internal sealed record Outcome(string Scenario, string? Refusal, string? Draft, IReadOnlyList<string> Skus, string? PayloadHash, string? PayloadJson);

    [PostgreSqlFact]
    public async Task HepsiburadaComposerBuildsThePinnedOutcomes()
    {
        var root = Path.Combine(Path.GetTempPath(), "marketplacehub-hb-publication-golden", Guid.NewGuid().ToString("N"));
        try
        {
            ContractFixture.MatchesGolden("Catalog/hepsiburada-publication.golden.json", await OutcomesAsync(root));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private async Task<List<Outcome>> OutcomesAsync(string root)
    {
        var now = fixture.Now;
        var counter = 0;
        Guid NextId() => Guid.Parse($"4b5e0d13-0000-7000-8000-{++counter:D12}");
        var tenant = new Tenant { Id = NextId(), Code = $"hbgold-{Guid.NewGuid():N}"[..30], DisplayName = "hepsiburada-golden", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = NextId(), TenantId = tenant.Id, PublicId = NextId(), PlatformCode = "HEPSIBURADA", Environment = "PRODUCTION", DisplayName = "Hepsiburada golden", ExternalStoreId = "hb-golden-merchant", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var categoryId = NextId();
        var brandId = NextId();
        var product = new Product { Id = NextId(), TenantId = tenant.Id, Title = "Kadın Triko Bluz", Description = " Yumuşak triko bluz, uzun kollu. ", CategoryId = categoryId, BrandId = brandId, VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 2, WarrantyMonths = 24, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var otherProduct = new Product { Id = NextId(), TenantId = tenant.Id, Title = "Başka Kart", Description = "Başka kart.", CategoryId = categoryId, BrandId = brandId, VatRate = 10m, VatInclusion = "INCLUDED", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Brands.Add(new Brand { Id = brandId, TenantId = tenant.Id, Name = " Ravencia ", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Products.AddRange(product, otherProduct);

        ReferenceSnapshot Snapshot(string type, string scope) => new() { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = type, ScopeExternalId = scope, SourceVersion = type, ContentHash = $"hash-{type}-{scope}", FetchedAt = now, IsCurrent = true, ItemCount = 1 };
        ReferenceItem Item(Guid snapshotId, string type, string externalId, string name) => new() { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshotId, ResourceType = type, ExternalId = externalId, Name = name, NormalizedName = name.ToUpperInvariant(), Path = name, Depth = 0, IsLeaf = true, IsActive = true, PayloadHash = $"payload-{type}-{externalId}" };
        var categories = Snapshot("CATEGORIES", "");
        var attributes = Snapshot("CATEGORY_ATTRIBUTES", "60001234");
        db.ReferenceSnapshots.AddRange(categories, attributes);
        db.ReferenceItems.Add(Item(categories.Id, "CATEGORIES", "60001234", "Bluz"));
        ReferenceItem Remote(string externalId, string name, bool required = false, bool custom = false)
        {
            var item = Item(attributes.Id, "CATEGORY_ATTRIBUTES", externalId, name);
            item.IsRequired = required;
            item.AllowsCustomValue = custom;
            db.ReferenceItems.Add(item);
            return item;
        }
        Remote("kumas_property", "Kumaş", required: true);
        var collarRemote = Remote("yaka_property", "Yaka Tipi", custom: true);
        Remote("yaka2_property", "Yaka Detayı", custom: true);
        Remote("desen_sayisi", "Desen Sayısı", custom: true);
        Remote("renk_variant_property", "Renk", required: true);
        var sizeRemote = Remote("beden_variant_property", "Beden", custom: true);
        Remote("kalip_property", "Kalıp");
        Remote("mensei", "Menşei", custom: true);
        Remote("kombin_id", "Kombin ID", custom: true);
        Remote("Barcode", "Barkod", custom: true);
        var categoryMapping = new CategoryMapping { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = categories.Id, LocalId = categoryId, ExternalId = "60001234", Status = "VERIFIED", VerifiedAt = now, Version = 1 };
        db.CategoryMappings.Add(categoryMapping);

        AttributeDefinition Definition(string name, AttributeDataType type)
        {
            var definition = new AttributeDefinition { Id = NextId(), TenantId = tenant.Id, Code = $"{name.ToUpperInvariant()}-HBGOLD", Name = name, DataType = type, CreatedAt = now, UpdatedAt = now, Version = 1 };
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
            var mapping = new AttributeMapping { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = attributes.Id, LocalId = definition.Id, ScopeExternalId = "60001234", ExternalId = externalId, Status = "VERIFIED", VerifiedAt = now, Version = 1 };
            db.AttributeMappings.Add(mapping);
            return mapping;
        }
        var valueSnapshots = new Dictionary<string, ReferenceSnapshot>(StringComparer.Ordinal);
        ReferenceSnapshot ValueSnapshot(string attributeExternalId)
        {
            var scope = $"60001234/{attributeExternalId}";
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
        var collar = Definition("Yaka Tipi", AttributeDataType.Text);
        var pattern = Definition("Desen Sayısı", AttributeDataType.Number);
        var colour = Definition("Renk", AttributeDataType.SingleSelect);
        var black = Value(colour, "Siyah");
        var white = Value(colour, "Beyaz");
        var size = Definition("Beden", AttributeDataType.SingleSelect);
        var medium = Value(size, "M");
        var fabricMapping = Map(fabric, "kumas_property");
        Map(collar, "yaka_property");
        Map(pattern, "desen_sayisi");
        Map(colour, "renk_variant_property");
        Map(size, "beden_variant_property");
        var cottonMapping = MapValue(cotton, "kumas_property", "kumas-01", "Pamuk");
        var blackMapping = MapValue(black, "renk_variant_property", "renk-01", "Siyah");
        MapValue(white, "renk_variant_property", "renk-02", "Beyaz (White)");
        MapValue(medium, "beden_variant_property", "beden-01", "M");
        db.ReferenceItems.Add(Item(ValueSnapshot("kalip_property").Id, "ATTRIBUTE_VALUES", "kalip-01", "Regular"));
        db.ReferenceItems.Add(Item(ValueSnapshot("kumas_property").Id, "ATTRIBUTE_VALUES", "kumas-02", "Viskon"));
        var fabricAssignment = new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = fabric.Id, ValueId = cotton.Id, SortOrder = 0, Version = 1 };
        db.ProductAttributeAssignments.AddRange(
            fabricAssignment,
            new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = collar.Id, TextValue = " Hakim Yaka ", SortOrder = 1, Version = 1 },
            new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = pattern.Id, NumberValue = 2m, SortOrder = 2, Version = 1 },
            new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = size.Id, ValueId = medium.Id, SortOrder = 3, Version = 1 });
        db.ConnectionAttributeDefaults.AddRange(
            new ConnectionAttributeDefault { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = "mensei", AttributeName = "Menşei", CustomValue = " Türkiye ", UpdatedAt = now },
            new ConnectionAttributeDefault { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = "kalip_property", AttributeName = "Kalıp", ExternalValueId = "kalip-01", UpdatedAt = now },
            new ConnectionAttributeDefault { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = "kombin_id", AttributeName = "Kombin ID", SourceField = ProductFieldSources.ModelCode, UpdatedAt = now });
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
            var variant = new ProductVariant { Id = NextId(), TenantId = tenant.Id, ProductId = card.Id, Sku = $" {code.ToLowerInvariant()} ", SkuNormalized = code, Barcode = $" 8690000{code[^3..]} ", BarcodeNormalized = $"8690000{code[^3..]}", ModelCode = modelCode, OptionSignature = $"Renk: {colourValue.Label} | Beden: {sizeValue.Label.Trim()}", Desi = 1.5m, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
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

        var storage = new PrivateFileStorage(root);
        async Task<FileAsset> StoredAsync(byte[] bytes, string mime, string extension)
        {
            using var content = new MemoryStream(bytes);
            var id = NextId();
            var stored = await storage.SaveAsync(tenant.Id, $"{id:N}.{extension}", mime, content, bytes.Length, CancellationToken.None);
            var asset = new FileAsset { Id = id, TenantId = tenant.Id, Classification = "PRODUCT_MEDIA", RelativePath = stored, OriginalNameSafe = $"gorsel.{extension}", MimeType = mime, SizeBytes = bytes.Length, Sha256 = id.ToString("N") + id.ToString("N"), Status = "ACTIVE", CreatedAt = now };
            db.FileAssets.Add(asset);
            return asset;
        }
        FileAsset Linked(string url)
        {
            var asset = new FileAsset { Id = NextId(), TenantId = tenant.Id, Classification = "PRODUCT_MEDIA_URL", RelativePath = url, MimeType = "image/remote", Sha256 = new string('e', 64), Status = "ACTIVE", CreatedAt = now };
            db.FileAssets.Add(asset);
            return asset;
        }
        void Picture(FileAsset asset, int order, Guid? variantId = null) =>
            db.ProductMedia.Add(new ProductMedia { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, VariantId = variantId, FileAssetId = asset.Id, MediaRole = "GALLERY", SortOrder = order, Status = "ACTIVE" });
        var linked = Linked(" https://cdn.example.com/mz700/1.jpg ");
        Picture(linked, 0);
        var storedJpeg = await StoredAsync(ProductMediaRenditionTests.IccJpeg(300, 450), "image/jpeg", "jpg");
        Picture(storedJpeg, 1);
        Picture(Linked("https://cdn.example.com/mz700/beyaz.jpg"), 2, whiteMedium.Id);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Marketplace:PublicBaseUrl"] = "https://panel.example.test",
            ["Storage:Root"] = root
        }).Build();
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
            var result = await new HepsiburadaProductPublicationComposer(db, configuration).BuildAsync(tenant.Id, productId ?? product.Id, connection.Id, CancellationToken.None, onlyUnsentVariants);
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
        // The warranty and the desi are the model's (product_models): every variant of the card takes them.
        Task Warranty(int? months) => db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog.product_models SET "WarrantyMonths" = {months} WHERE "TenantId" = {tenant.Id}""");
        Task Desi(decimal? desi) => db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog.product_models SET "Desi" = {desi} WHERE "TenantId" = {tenant.Id}""");

        await Build("whole");
        await Build("whole again, the JPEG copy already made");
        await Build("adding send, the first variant already there", () => AddLink(db, NextId(), tenant.Id, connection.Id, blackMedium), onlyUnsentVariants: true);
        await Build("adding send, every variant there", async () =>
        {
            foreach (var variant in new[] { blackMedium, blackLarge, whiteMedium }) await AddLink(db, NextId(), tenant.Id, connection.Id, variant);
        }, onlyUnsentVariants: true);

        // The card and its listing record.
        await Build("unknown card", productId: NextId());
        await Build("archived card", () => db.Products.Where(x => x.Id == product.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.Status, ProductStatus.Archived)));
        await Build("draft card", () => db.Products.Where(x => x.Id == product.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.Status, ProductStatus.Draft)));
        await Build("not a Hepsiburada store", () => db.PlatformConnections.Where(x => x.Id == connection.Id).ExecuteUpdateAsync(x => x.SetProperty(c => c.PlatformCode, "TRENDYOL")));
        await Build("no listing record", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteDeleteAsync());
        await Build("listing record disabled", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.Enabled, false)));

        // Category and attribute mappings.
        await Build("no category mapping", () => db.CategoryMappings.Where(x => x.Id == categoryMapping.Id).ExecuteDeleteAsync());
        await Build("listing category conflicts", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.ExternalCategoryId, "60009999")));
        await Build("listing category agrees", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.ExternalCategoryId, "60001234")));
        await Build("category id not a number", () => db.CategoryMappings.Where(x => x.Id == categoryMapping.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.ExternalId, "6000-12")));
        await Build("attribute snapshot not current", () => db.ReferenceSnapshots.Where(x => x.Id == attributes.Id).ExecuteUpdateAsync(x => x.SetProperty(s => s.IsCurrent, false)));
        // "Two panel attributes on one field" is no scenario any more: the database refuses the second attribute (UX_attribute_mappings_field,
        // AttributeOnSeveralFieldsPostgreSqlTests). Its id is still drawn, so the ids of the scenarios below stay as pinned.
        _ = NextId();
        await Build("a mapping to a field not in the snapshot", () => { Map(Definition("Eski", AttributeDataType.Text), "eski_property"); return Task.CompletedTask; });
        await Build("a mapping to a standard field", () => { Map(Definition("Barkod", AttributeDataType.Text), "Barcode"); return Task.CompletedTask; });
        await Build("a mapping to a field whose key is unusable", () =>
        {
            Remote("bad key", "Bozuk Anahtar", custom: true);
            Map(Definition("Bozuk", AttributeDataType.Text), "bad key");
            return Task.CompletedTask;
        });
        await Build("required field unmapped", () => db.AttributeMappings.Where(x => x.Id == fabricMapping.Id).ExecuteDeleteAsync());
        await Build("required field unmapped, a connection default fills it", async () =>
        {
            await db.AttributeMappings.Where(x => x.Id == fabricMapping.Id).ExecuteDeleteAsync();
            db.ConnectionAttributeDefaults.Add(new ConnectionAttributeDefault { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = "kumas_property", AttributeName = "Kumaş", ExternalValueId = "kumas-02", UpdatedAt = now });
        });
        await Build("required field unmapped, its list default not offered", async () =>
        {
            await db.AttributeMappings.Where(x => x.Id == fabricMapping.Id).ExecuteDeleteAsync();
            db.ConnectionAttributeDefaults.Add(new ConnectionAttributeDefault { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = "kumas_property", AttributeName = "Kumaş", ExternalValueId = "kumas-99", UpdatedAt = now });
        });
        await Build("free-text default on a list field", () =>
        {
            db.ConnectionAttributeDefaults.Add(new ConnectionAttributeDefault { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalAttributeId = "kalip_property", AttributeName = "Kalıp", CustomValue = "Slim", UpdatedAt = now });
            return db.ConnectionAttributeDefaults.Where(x => x.TenantId == tenant.Id && x.ExternalAttributeId == "kalip_property" && x.ExternalValueId != null).ExecuteDeleteAsync();
        });
        await Build("brand inactive", () => db.Brands.Where(x => x.Id == brandId).ExecuteUpdateAsync(x => x.SetProperty(b => b.IsActive, false)));

        // Variants.
        await Build("every variant archived", () => db.ProductVariants.Where(x => x.ProductId == product.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.Status, ProductStatus.Archived)));
        await Build("one variant archived", () => db.ProductVariants.Where(x => x.Id == blackLarge.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.Status, ProductStatus.Archived)));
        await Build("barcode with a space", () => db.ProductVariants.Where(x => x.Id == blackLarge.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.Barcode, "8690000 002")));
        await Build("seller's own barcode", () => db.ProductVariants.Where(x => x.Id == blackLarge.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.Barcode, "RYP004-01")));
        await Build("two variants with one barcode", () => db.ProductVariants.Where(x => x.Id == blackLarge.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.Barcode, "8690000001")));
        await Build("barcode held by another card on this store", () => AddLink(db, NextId(), tenant.Id, connection.Id, otherVariant, "8690000002"));
        await Build("stock code blank", () => db.ProductVariants.Where(x => x.Id == blackLarge.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.Sku, "   ")));
        await Build("two stock codes alike once normalised", () => db.ProductVariants.Where(x => x.Id == blackLarge.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.Sku, "MZ700-001")));
        await Build("stock code with inner spaces", () => db.ProductVariants.Where(x => x.Id == blackLarge.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.Sku, "mz700 b 002")));

        // Prices, stock, title and description.
        await Build("price inactive", () => db.ChannelOffers.Where(x => x.Id == firstOffer.Id).ExecuteUpdateAsync(x => x.SetProperty(o => o.Status, "INACTIVE")));
        await Build("no MAIN stock row", () => db.InventoryItems.Where(x => x.VariantId == blackLarge.Id).ExecuteDeleteAsync());
        await Build("price in another currency", () => db.ChannelOffers.Where(x => x.Id == firstOffer.Id).ExecuteUpdateAsync(x => x.SetProperty(o => o.Currency, "EUR")));
        await Build("vat rate with a fraction", () => db.ProductModels.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.VatRate, 10.5m)));
        await Build("stock under the safety stock", () => db.InventoryItems.Where(x => x.VariantId == blackLarge.Id).ExecuteUpdateAsync(x => x.SetProperty(i => i.Available, 1m).SetProperty(i => i.OnHand, 1m)));
        await Build("title override with the brand in front", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.TitleOverride, " RAVENCİA Özel Bluz ")));
        await Build("title too long", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.TitleOverride, new string('a', 195))));
        await Build("description override blank", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.DescriptionOverride, "  ")));

        // Pictures.
        await Build("no picture", () => db.ProductMedia.Where(x => x.ProductId == product.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.Status, "INACTIVE")));
        await Build("linked picture over http", () => db.FileAssets.Where(x => x.Id == linked.Id).ExecuteUpdateAsync(x => x.SetProperty(a => a.RelativePath, "http://cdn.example.com/mz700/1.jpg")));
        await Build("stored picture not JPEG or PNG", () => db.FileAssets.Where(x => x.Id == storedJpeg.Id).ExecuteUpdateAsync(x => x.SetProperty(a => a.MimeType, "image/gif")));
        await Build("stored picture is not a picture", async () => Picture(await StoredAsync([0xFF, 0xD8, 0xFF, 1, 2, 3], "image/jpeg", "jpg"), 3));
        await Build("stored picture's file is gone", async () =>
        {
            var gone = await StoredAsync(ProductMediaRenditionTests.IccJpeg(300, 450), "image/jpeg", "jpg");
            gone.RelativePath = $"{tenant.Id:N}/gone.jpg";
            Picture(gone, 3);
        });
        await Build("six pictures", () =>
        {
            for (var index = 0; index < 4; index++) Picture(Linked($"https://cdn.example.com/mz700/extra-{index}.jpg"), 4 + index);
            return Task.CompletedTask;
        });

        // Warranty and desi.
        await Build("listing warranty", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.Warranty, " 36 ")));
        await Build("listing warranty not a number", () => db.ChannelListingProfiles.Where(x => x.Id == profile.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.Warranty, "2 yıl")));
        await Build("warranty zero on the card", () => Warranty(0));
        await Build("no warranty anywhere", () => Warranty(null));
        await Build("desi with three decimals", () => Desi(1.555m));
        await Build("no desi", () => Desi(null));

        // Attributes and options per variant.
        await Build("one panel attribute on two fields", () => { Map(collar, "yaka2_property"); return Task.CompletedTask; });
        await Build("two values of one attribute", () =>
        {
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = fabric.Id, ValueId = Value(fabric, "Viskon").Id, SortOrder = 4, Version = 1 });
            return Task.CompletedTask;
        });
        await Build("attribute value without a value mapping", () => db.AttributeValueMappings.Where(x => x.Id == cottonMapping.Id).ExecuteDeleteAsync());
        await Build("attribute value no longer active", () => db.AttributeValues.Where(x => x.Id == cotton.Id).ExecuteUpdateAsync(x => x.SetProperty(v => v.IsActive, false)));
        await Build("free text on a field that takes none", () => db.ReferenceItems.Where(x => x.Id == collarRemote.Id).ExecuteUpdateAsync(x => x.SetProperty(i => i.AllowsCustomValue, false)));
        await Build("option without a mapped panel attribute", () => db.ProductOptions.Where(x => x.Id == colourOption.Id).ExecuteUpdateAsync(x => x.SetProperty(o => o.Label, "Renk Tonu")));
        await Build("option value without a panel value, field takes no free text", () => db.ReferenceItems.Where(x => x.Id == sizeRemote.Id).ExecuteUpdateAsync(x => x.SetProperty(i => i.AllowsCustomValue, false)));
        await Build("option value without a value mapping", () => db.AttributeValueMappings.Where(x => x.Id == blackMapping.Id).ExecuteDeleteAsync());
        await Build("option value mapped to two values", () =>
        {
            var snapshot = valueSnapshots["60001234/renk_variant_property"];
            db.ReferenceItems.Add(Item(snapshot.Id, "ATTRIBUTE_VALUES", "renk-03", "Siyah"));
            db.AttributeValueMappings.Add(new AttributeValueMapping { Id = NextId(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshot.Id, LocalId = black.Id, ScopeExternalId = snapshot.ScopeExternalId, ExternalId = "renk-03", Status = "VERIFIED", VerifiedAt = now, Version = 1 });
            return Task.CompletedTask;
        });
        await Build("required field left empty", () => db.ProductAttributeAssignments.Where(x => x.Id == fabricAssignment.Id).ExecuteDeleteAsync());
        await Build("variant's own attribute value", () =>
        {
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = NextId(), TenantId = tenant.Id, ProductId = product.Id, VariantId = whiteMedium.Id, AttributeId = collar.Id, TextValue = "Bisiklet Yaka", SortOrder = 5, Version = 1 });
            return Task.CompletedTask;
        });
        // Owner, 17 Dec 2026: each field takes the value through its own value mapping (MZ068BT: Kalıp → Kalıp, Kesim Kalıbı).
        await Build("select attribute on two fields, each with its value", () => { Map(fabric, "kalip_property"); MapValue(cotton, "kalip_property", "kalip-02", "Slim"); return Task.CompletedTask; });
        await Build("option on two fields, the second without a value mapping", () => { Map(colour, "kalip_property"); return Task.CompletedTask; });
        await transaction.RollbackAsync();
        return outcomes;
    }

    private static Task AddLink(AppDbContext db, Guid id, Guid tenantId, Guid connectionId, ProductVariant variant, string? barcode = null)
    {
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = id, TenantId = tenantId, ConnectionId = connectionId, VariantId = variant.Id, ExternalId = $"HB{id.ToString("N")[^8..]}", ExternalBarcode = barcode ?? variant.Barcode!.Trim() });
        return Task.CompletedTask;
    }
}
