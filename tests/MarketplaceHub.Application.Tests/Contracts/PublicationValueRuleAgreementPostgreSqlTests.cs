using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The composers' half of one rule for a panel attribute value (owner, 18 Dec 2026: "kırmızı hata yoktu ama gönderemedi"):
// the web's publish check runs the same cases (src/MarketplaceHub.Web/src/features/catalog/publication-value-rule.test.ts)
// from the same file, so what the card lets through is what Trendyol and Hepsiburada are sent, and what it blocks is what
// the composer refuses. A value the store cannot take (no mapping, or one on an older value list) is refused when its field
// is required, naming the field and the value; on an optional field too, except where the case leaves it out (LeftOutOn:
// Trendyol since 19 Dec 2026), where the card goes without that value. A field the product leaves empty is refused only when
// it is required, and an optional one simply goes without it.
[Collection("postgres-integration")]
public sealed class PublicationValueRuleAgreementPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private sealed record Platform(string Code, string Name);
    private sealed record Case(string Name, bool Required, string Value, bool Blocks, List<string>? LeftOutOn = null);
    private sealed record Rule(string Attribute, string Value, List<Platform> Platforms, List<Case> Cases);

    private static Rule ReadRule()
    {
        var path = Path.Combine(TestRepository.Root(), "src", "MarketplaceHub.Web", "src", "features", "catalog", "publication-value-rule.cases.json");
        return JsonSerializer.Deserialize<Rule>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    [PostgreSqlFact]
    public async Task TrendyolComposerFollowsTheRule() => await RunAsync("TRENDYOL");

    [PostgreSqlFact]
    public async Task HepsiburadaComposerFollowsTheRule() => await RunAsync("HEPSIBURADA");

    private async Task RunAsync(string platformCode)
    {
        var rule = ReadRule();
        var platform = rule.Platforms.Single(x => x.Code == platformCode);
        Assert.Equal(8, rule.Cases.Count);
        var trendyol = platformCode == "TRENDYOL";
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"vrule-{Guid.NewGuid():N}"[..30], DisplayName = "value-rule", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platformCode, Environment = "PRODUCTION", DisplayName = platform.Name, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var categoryId = Guid.CreateVersion7();
        var brandId = Guid.CreateVersion7();
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Kadın Tunik Gömlek", Description = "Uzun kollu tunik gömlek.", CategoryId = categoryId, BrandId = brandId, VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 2, WarrantyMonths = 24, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
        // The marketplace's ids as each one writes them: Trendyol's are numbers.
        var (categoryExternalId, fieldExternalId, valueExternalId) = trendyol ? ("1001", "635", "4701") : ("60001234", "00000V2", "hb-value-1");

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Categories.Add(new Category { Id = categoryId, TenantId = tenant.Id, Name = "Tunik", NormalizedName = "TUNIK", Path = "Tunik", IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Brands.Add(new Brand { Id = brandId, TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Products.Add(product);

        ReferenceSnapshot Snapshot(string type, string scope, bool current = true) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = type, ScopeExternalId = scope, SourceVersion = type, ContentHash = $"hash-{type}-{scope}-{current}", FetchedAt = current ? now : now.AddDays(-7), IsCurrent = current, ItemCount = 1 };
        ReferenceItem Item(Guid snapshotId, string type, string externalId, string name) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshotId, ResourceType = type, ExternalId = externalId, Name = name, NormalizedName = name.ToUpperInvariant(), Path = name, Depth = 0, IsLeaf = true, IsActive = true, PayloadHash = $"payload-{type}-{externalId}-{snapshotId:N}" };
        var categories = Snapshot("CATEGORIES", "");
        var brands = Snapshot("BRANDS", "");
        var fields = Snapshot("CATEGORY_ATTRIBUTES", categoryExternalId);
        var valueScope = $"{categoryExternalId}/{fieldExternalId}";
        var values = Snapshot("ATTRIBUTE_VALUES", valueScope);
        var olderValues = Snapshot("ATTRIBUTE_VALUES", valueScope, current: false);
        db.ReferenceSnapshots.AddRange(categories, brands, fields, values, olderValues);
        var field = Item(fields.Id, "CATEGORY_ATTRIBUTES", fieldExternalId, rule.Attribute);
        field.AllowsCustomValue = false;
        db.ReferenceItems.AddRange(
            Item(categories.Id, "CATEGORIES", categoryExternalId, "Tunik"),
            Item(brands.Id, "BRANDS", "456", "Ravencia"),
            field,
            Item(values.Id, "ATTRIBUTE_VALUES", valueExternalId, rule.Value),
            Item(olderValues.Id, "ATTRIBUTE_VALUES", valueExternalId, rule.Value));
        db.CategoryMappings.Add(new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = categories.Id, LocalId = categoryId, ExternalId = categoryExternalId, Status = "VERIFIED", VerifiedAt = now, Version = 1 });
        if (trendyol) db.BrandMappings.Add(new BrandMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = brands.Id, LocalId = brandId, ExternalId = "456", Status = "VERIFIED", VerifiedAt = now, Version = 1 });

        var definition = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Code = $"URUN-DETAYI-{tenant.Id:N}"[..30], Name = rule.Attribute, DataType = AttributeDataType.SingleSelect, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var panelValue = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, AttributeId = definition.Id, Value = rule.Value, NormalizedValue = rule.Value.ToUpperInvariant(), Version = 1 };
        db.AttributeDefinitions.Add(definition);
        db.AttributeValues.Add(panelValue);
        db.AttributeMappings.Add(new AttributeMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = fields.Id, LocalId = definition.Id, ScopeExternalId = categoryExternalId, ExternalId = fieldExternalId, Status = "VERIFIED", VerifiedAt = now, Version = 1 });
        db.ChannelListingProfiles.Add(new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "ACTIVE", ActualStatus = "DRAFT", Version = 1 });

        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = "RULE-01", SkuNormalized = "RULE-01", Barcode = "8690000901", BarcodeNormalized = "8690000901", ModelCode = "MZ900", OptionSignature = "-", Desi = 1.5m, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
        db.ProductVariants.Add(variant);
        db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 7m, Available = 7m, ProjectionVersion = 1, Version = 1 });
        db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ListPrice = 900m, SalePrice = 630m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", SafetyStock = 0, Status = "ACTIVE", PriceVersion = 1, Version = 1 });
        var picture = new FileAsset { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Classification = "PRODUCT_MEDIA_URL", RelativePath = "https://cdn.example.com/rule/1.jpg", MimeType = "image/remote", Sha256 = new string('c', 64), Status = "ACTIVE", CreatedAt = now };
        db.FileAssets.Add(picture);
        db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, FileAssetId = picture.Id, MediaRole = "GALLERY", SortOrder = 0, Status = "ACTIVE" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var configuration = new ConfigurationBuilder().Build();
        // A create of the card the panel sent and Trendyol took, with the items it carried.
        IntegrationJob Sent(string itemsJson) => new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            JobType = MarketplaceJobTypes.ProductCreate,
            PayloadJson = JsonSerializer.Serialize(new ProductPublicationJobPayload(Guid.NewGuid(), product.Id, Guid.NewGuid(), "SUBMIT", "h", itemsJson, null, null)),
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = $"product-create:{connection.Id:N}:{product.Id:N}:{Guid.NewGuid():N}",
            EffectIdempotencyKey = $"vrule:{Guid.NewGuid():N}",
            Status = JobStatus.Succeeded,
            AvailableAt = now,
            CorrelationId = $"vrule-{Guid.NewGuid():N}",
            CreatedAt = now,
            CompletedAt = now,
            Version = 1
        }.Stamped();
        var savepoint = 0;
        foreach (var item in rule.Cases)
        {
            var name = $"case{++savepoint}";
            await transaction.CreateSavepointAsync(name);
            await db.ReferenceItems.Where(x => x.Id == field.Id).ExecuteUpdateAsync(x => x.SetProperty(i => i.IsRequired, item.Required));
            if (item.Value is "mapped" or "stale")
                db.AttributeValueMappings.Add(new AttributeValueMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = item.Value == "mapped" ? values.Id : olderValues.Id, LocalId = panelValue.Id, ScopeExternalId = valueScope, ExternalId = valueExternalId, Status = "VERIFIED", VerifiedAt = now, Version = 1 });
            if (item.Value != "empty")
                db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, AttributeId = definition.Id, ValueId = panelValue.Id, SortOrder = 0, Version = 1 });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var result = trendyol
                ? await new ProductPublicationComposer(db, configuration).BuildAsync(tenant.Id, product.Id, connection.Id, CancellationToken.None)
                : await new HepsiburadaProductPublicationComposer(db, configuration).BuildAsync(tenant.Id, product.Id, connection.Id, CancellationToken.None);
            var scenario = $"{platform.Name}: {item.Name}";
            if (item.LeftOutOn?.Contains(platformCode) == true)
            {
                // The card goes, without the field: the value the store cannot take is left out, nothing else changes.
                Assert.True(result.Succeeded, $"{scenario} should go without the value: {result.Error?.Code} {result.Error?.Message}");
                Assert.False(SendsTheField(result.Value!.PayloadJson, trendyol, fieldExternalId), $"{scenario} must not send the field.");
                // An update sends the attribute list whole and Trendyol replaces its own with it (the card is unapproved here, so its
                // update sends the whole card). With no send of the panel known, Trendyol may hold the value: the update stops.
                async Task<ServiceResult<ProductUpdateDraft>> Update() => await new ProductUpdateComposer(db, configuration).BuildAsync(tenant.Id, product.Id, connection.Id, CancellationToken.None);
                var update = await Update();
                Assert.False(update.Succeeded, $"{scenario}: the update must stop while no send is known.");
                Assert.Equal(PublicationValueRefusal.Code, update.Error!.Code);
                Assert.Contains(rule.Value, update.Error.Message, StringComparison.Ordinal);
                // The panel put the card up without the value (live MZ048, 19 Dec 2026): Trendyol never got it, the update deletes
                // nothing and goes, still without it.
                var firstSend = Sent(result.Value!.PayloadJson);
                db.IntegrationJobs.Add(firstSend);
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
                var afterFirstSend = await Update();
                Assert.True(afterFirstSend.Succeeded, $"{scenario}: the update must go once the first send is known without the field: {afterFirstSend.Error?.Message}");
                Assert.False(SendsTheField(afterFirstSend.Value!.Publication.UnapprovedPayloadJson, true, fieldExternalId), $"{scenario}: the update must not send the field.");
                // It goes with a warning naming what it went without (yellow, never "Gönderilmedi").
                Assert.Equal($"{rule.Attribute}: {rule.Value}", PublicationValueRefusal.LeftOutLabel(Assert.Single(afterFirstSend.Value.LeftOutValues!)));
                // A card read from Trendyol (an imported profile): what Trendyol holds is not known, the update stops.
                await db.ChannelListingProfiles.Where(x => x.ProductId == product.Id).ExecuteUpdateAsync(x => x.SetProperty(profile => profile.Source, ChannelListingProfileSource.MarketplaceImport));
                Assert.False((await Update()).Succeeded, $"{scenario}: an imported card must stop.");
                await db.ChannelListingProfiles.Where(x => x.ProductId == product.Id).ExecuteUpdateAsync(x => x.SetProperty(profile => profile.Source, (string?)null));
                // A size added to the card already on Trendyol joins its live content: that send stops too (review of 19 Dec 2026).
                var added = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = "RULE-02", SkuNormalized = "RULE-02", Barcode = "8690000902", BarcodeNormalized = "8690000902", ModelCode = "MZ900", OptionSignature = "-2", Desi = 1.5m, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
                db.ProductVariants.Add(added);
                db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = added.Id, LocationCode = "MAIN", OnHand = 3m, Available = 3m, ProjectionVersion = 1, Version = 1 });
                db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = added.Id, ListPrice = 900m, SalePrice = 630m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", SafetyStock = 0, Status = "ACTIVE", PriceVersion = 1, Version = 1 });
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = variant.Barcode!, ExternalBarcode = variant.Barcode, ExternalSku = variant.Sku, Version = 1 });
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
                var adding = await new ProductPublicationComposer(db, configuration).BuildAsync(tenant.Id, product.Id, connection.Id, CancellationToken.None, onlyUnsentVariants: true);
                Assert.True(adding.Succeeded, $"{scenario}: {adding.Error?.Code} {adding.Error?.Message}");
                Assert.True(adding.Value!.AddsToListing);
                Assert.NotEmpty(adding.Value.LeftOutValues);
                // Its content never got the value from the panel: the added size goes without it, as on a new card.
                Assert.Empty(await PublicationLeftOutHistory.MayHoldAsync(db, tenant.Id, connection.Id, product.Id, adding.Value.LeftOutValues, CancellationToken.None));
                // A send of the panel carried the field before (its mapping went since): Trendyol may hold it, both stop.
                db.IntegrationJobs.Add(Sent($"{{\"items\":[{{\"barcode\":\"8690000901\",\"attributes\":[{{\"attributeId\":{fieldExternalId},\"attributeValueId\":{valueExternalId}}}]}}]}}"));
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
                Assert.Equal(update.Error.Message, PublicationValueRefusal.WouldDelete("Trendyol", await PublicationLeftOutHistory.MayHoldAsync(db, tenant.Id, connection.Id, product.Id, adding.Value.LeftOutValues, CancellationToken.None)));
                Assert.False((await Update()).Succeeded, $"{scenario}: a field sent before must stop the update.");
                // Approved, with Görseller alone picked: the content request carries no attribute list, nothing is deleted, it goes.
                db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, ExternalId = "987654", SyncStatus = "SYNCED", Version = 1 });
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
                var pictures = await new ProductUpdateComposer(db, configuration).BuildAsync(tenant.Id, product.Id, connection.Id, CancellationToken.None,
                    new ProductUpdateSections(Content: true, Variants: false, Delivery: false, ContentParts: new ProductContentParts(false, false, true, false)));
                Assert.True(pictures.Succeeded, $"{scenario}: a pictures-only update of an approved product must go: {pictures.Error?.Message}");
                Assert.Null(pictures.Value!.LeftOutValues);
                Assert.False((await Update()).Succeeded, $"{scenario}: the whole approved update sends the list and must still stop.");
            }
            else if (item.Blocks)
            {
                Assert.False(result.Succeeded, $"{scenario} should be refused, as the publish check blocks it.");
                var message = result.Error!.Message;
                // Named in plain words: the field, and the value when the product has one.
                Assert.Contains(rule.Attribute, message, StringComparison.Ordinal);
                if (item.Value != "empty") Assert.Contains(rule.Value, message, StringComparison.Ordinal);
                Assert.DoesNotContain("snapshot", message, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(" · ", message, StringComparison.Ordinal);
            }
            else
            {
                Assert.True(result.Succeeded, $"{scenario} should go, as the publish check lets it through: {result.Error?.Code} {result.Error?.Message}");
                Assert.Equal(item.Value == "mapped", SendsTheValue(result.Value!.PayloadJson, trendyol, fieldExternalId, valueExternalId, rule.Value));
            }
            await transaction.RollbackToSavepointAsync(name);
            db.ChangeTracker.Clear();
        }
        await transaction.RollbackAsync();
    }

    // Whether the send carries the field at all, with any value.
    private static bool SendsTheField(string payloadJson, bool trendyol, string fieldExternalId)
    {
        using var payload = JsonDocument.Parse(payloadJson);
        if (!trendyol) return payload.RootElement[0].GetProperty("attributes").TryGetProperty(fieldExternalId, out _);
        return payload.RootElement.GetProperty("items")[0].GetProperty("attributes").EnumerateArray()
            .Any(x => x.GetProperty("attributeId").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture) == fieldExternalId);
    }

    // Whether the send carries the field with the mapped value: Trendyol by ids, Hepsiburada by the value's name.
    private static bool SendsTheValue(string payloadJson, bool trendyol, string fieldExternalId, string valueExternalId, string valueName)
    {
        using var payload = JsonDocument.Parse(payloadJson);
        if (trendyol)
        {
            var attributes = payload.RootElement.GetProperty("items")[0].GetProperty("attributes").EnumerateArray().ToList();
            var sent = attributes.Where(x => x.GetProperty("attributeId").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture) == fieldExternalId).ToList();
            return sent.Count == 1 && sent[0].TryGetProperty("attributeValueId", out var id) && id.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture) == valueExternalId;
        }
        var row = payload.RootElement[0].GetProperty("attributes");
        return row.TryGetProperty(fieldExternalId, out var value) && value.GetString() == valueName;
    }
}
