using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Characterisation of CatalogAttributeService.EnsureMappedAttribute, recorded from the code before it was broken into
// stages: the panel attribute a marketplace field lands on (by name, by code, by option axis or new), the legacy Web Color
// attributes it retires, the category requirement, the attribute mapping, and the values with their value mappings. Two
// runs over one category: the first opens most rows, the second updates them. Every row the runs leave is pinned.
[Collection("postgres-integration")]
public sealed class CatalogMappedAttributeGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task Golden_two_runs_map_attributes_requirements_values_and_value_mappings_as_before()
    {
        var now = new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"attr-golden-{Guid.NewGuid():N}", DisplayName = "attr", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "attr", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var category = new Category { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Elbise", NormalizedName = CatalogAttributeService.NormalizeCatalogKey("Elbise", 160), Path = "Elbise", Depth = 0, IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var attributeSnapshot = Snapshot(tenant.Id, connection.Id, "CATEGORY_ATTRIBUTES", "500", now);
        var sizeValueSnapshot = Snapshot(tenant.Id, connection.Id, "ATTRIBUTE_VALUES", "500/2", now);
        var webColorValueSnapshot = Snapshot(tenant.Id, connection.Id, "ATTRIBUTE_VALUES", "500/3", now);
        // An older "Size" attribute (found by its option axis), a legacy Web Color attribute, a stored "M" and a "Small" value
        // whose mapping already carries the marketplace's S value.
        var size = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Code = "OLD_SIZE", Name = "Size", DataType = AttributeDataType.SingleSelect, SelectionMode = "SINGLE", IsActive = true, CreatedAt = now.AddDays(-2), UpdatedAt = now.AddDays(-2), Version = 1 };
        var legacyWebColor = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Code = "OLD_WEB", Name = "Web Color", DataType = AttributeDataType.SingleSelect, SelectionMode = "SINGLE", IsActive = true, CreatedAt = now.AddDays(-1), UpdatedAt = now.AddDays(-1), Version = 1 };
        var medium = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, AttributeId = size.Id, Value = "M", NormalizedValue = CatalogAttributeService.NormalizeCatalogKey("M", 320), SortOrder = 9, IsActive = false, Version = 1 };
        var small = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, AttributeId = size.Id, Value = "Small", NormalizedValue = CatalogAttributeService.NormalizeCatalogKey("Small", 320), SortOrder = 1, IsActive = true, Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            seed.Categories.Add(category);
            seed.ReferenceSnapshots.AddRange(attributeSnapshot, sizeValueSnapshot, webColorValueSnapshot);
            seed.AttributeDefinitions.AddRange(size, legacyWebColor);
            seed.AttributeValues.AddRange(medium, small);
            seed.AttributeValueMappings.Add(new AttributeValueMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = sizeValueSnapshot.Id, LocalId = small.Id, ScopeExternalId = "500/2", ExternalId = "v-S", Status = "PENDING", Version = 1 });
            await seed.SaveChangesAsync();
        }
        var remoteCategory = Item(tenant.Id, connection.Id, attributeSnapshot.Id, "CATEGORIES", "500", "Elbise");
        var material = Item(tenant.Id, connection.Id, attributeSnapshot.Id, "CATEGORY_ATTRIBUTES", "1", "Materyal", required: true, sortOrder: 4);
        var sizeField = Item(tenant.Id, connection.Id, attributeSnapshot.Id, "CATEGORY_ATTRIBUTES", "2", "Beden", required: true, sortOrder: 1);
        var webColor = Item(tenant.Id, connection.Id, attributeSnapshot.Id, "CATEGORY_ATTRIBUTES", "3", "Web Color", sortOrder: 3);
        var colour = Item(tenant.Id, connection.Id, attributeSnapshot.Id, "CATEGORY_ATTRIBUTES", "4", "Renk", required: true, custom: true, sortOrder: 2);
        ReferenceItem Value(string id, string name, int order) => Item(tenant.Id, connection.Id, sizeValueSnapshot.Id, "ATTRIBUTE_VALUES", id, name, sortOrder: order);

        var answers = new List<string>();
        async Task RunAsync(params (ReferenceItem Field, IReadOnlyList<ReferenceItem> Values)[] fields)
        {
            await using var db = fixture.CreateContext();
            var service = new CatalogAttributeService(db, TimeProvider.System, null!, null!);
            var library = new Dictionary<string, AttributeDefinition>(StringComparer.Ordinal);
            var dbCategory = await db.Categories.SingleAsync(x => x.Id == category.Id);
            foreach (var (field, values) in fields)
            {
                var mapped = await service.EnsureMappedAttribute(tenant.Id, connection.Id, dbCategory, remoteCategory, attributeSnapshot, field, values, library, CancellationToken.None);
                answers.Add($"{field.Name}->{mapped.Definition.Name}|{mapped.Definition.Code}|{mapped.Role}|{mapped.Values.Count}|{ReferenceEquals(mapped.Remote, field)}");
            }
            await db.SaveChangesAsync();
        }

        await RunAsync(
            (material, []),
            (sizeField, [Value("v-S", "S", 1), Value("v-M", "M", 2), Value("v-L", "L", 3)]),
            (webColor, [Value("v-W", "Mürdüm", 1)]),
            (colour, [Value("v-K", "Kırmızı", 1)]));
        await RunAsync(
            (sizeField, [Value("v-S", "S", 5), Value("v-M", "M", 6)]),
            (material, []),
            (colour, []));

        await using var check = fixture.CreateContext();
        var definitions = await check.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
        var names = definitions.ToDictionary(x => x.Id, x => x.Code);
        var values = await check.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
        var valueNames = values.ToDictionary(x => x.Id, x => $"{names[x.AttributeId]}:{x.Value}");
        var actual = new List<string>();
        actual.AddRange(answers.Select(x => $"answer|{x}"));
        actual.AddRange(definitions.Select(x => $"definition|{x.Code}|{x.Name}|{x.DataType}|{x.SelectionMode}|{x.IsActive}|{x.Version}").Order(StringComparer.Ordinal));
        actual.AddRange(values.Select(x => $"value|{names[x.AttributeId]}|{x.Value}|{x.NormalizedValue}|{x.SortOrder}|{x.IsActive}|{x.Version}").Order(StringComparer.Ordinal));
        actual.AddRange((await check.CategoryAttributeRequirements.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync())
            .Select(x => $"requirement|{names[x.AttributeId]}|{x.CategoryId == category.Id}|{x.IsRequired}|{x.AllowsCustomValue}|{x.IsPanelScoped}|{x.Role}|{x.DisplayOrder}|{x.Version}").Order(StringComparer.Ordinal));
        actual.AddRange((await check.AttributeMappings.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync())
            .Select(x => $"mapping|{names[x.LocalId]}|{x.ScopeExternalId}|{x.ExternalId}|{x.Status}|{x.SnapshotId == attributeSnapshot.Id}|{x.VerifiedAt is not null}|{x.Source}|{x.Version}").Order(StringComparer.Ordinal));
        actual.AddRange((await check.AttributeValueMappings.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync())
            .Select(x => $"value-mapping|{valueNames[x.LocalId]}|{x.ScopeExternalId}|{x.ExternalId}|{x.Status}|{x.SnapshotId == sizeValueSnapshot.Id}|{x.VerifiedAt is not null}|{x.Source}|{x.Version}").Order(StringComparer.Ordinal));
        var expected = """"
            answer|Materyal->Materyal|TRD_500_1|ATTRIBUTE|0|True
            answer|Beden->Beden|OLD_SIZE|OPTION|3|True
            answer|Web Color->Renk|TRD_500_3|ATTRIBUTE|1|True
            answer|Renk->Renk|TRD_500_3|OPTION|1|True
            answer|Beden->Beden|OLD_SIZE|OPTION|2|True
            answer|Materyal->Materyal|TRD_500_1|ATTRIBUTE|0|True
            answer|Renk->Renk|TRD_500_3|OPTION|0|True
            definition|OLD_SIZE|Beden|SingleSelect|SINGLE|True|3
            definition|OLD_WEB|Web Color|SingleSelect|SINGLE|False|2
            definition|TRD_500_1|Materyal|Text||True|2
            definition|TRD_500_3|Renk|SingleSelect|SINGLE|True|3
            value|OLD_SIZE|L|L|3|True|1
            value|OLD_SIZE|M|M|6|True|3
            value|OLD_SIZE|Small|SMALL|1|True|1
            value|OLD_SIZE|S|S|5|True|2
            value|TRD_500_3|Kırmızı|KIRMIZI|1|True|1
            requirement|OLD_SIZE|True|True|False|True|OPTION|1|2
            requirement|TRD_500_1|True|True|False|True|ATTRIBUTE|4|2
            requirement|TRD_500_3|True|True|True|True|OPTION|2|3
            mapping|OLD_SIZE|500|2|VERIFIED|True|True|IMPORT|2
            mapping|TRD_500_1|500|1|VERIFIED|True|True|IMPORT|2
            mapping|TRD_500_3|500|3|VERIFIED|True|True|IMPORT|1
            mapping|TRD_500_3|500|4|VERIFIED|True|True|IMPORT|2
            value-mapping|OLD_SIZE:L|500/2|v-L|VERIFIED|True|True|MANUAL|1
            value-mapping|OLD_SIZE:M|500/2|v-M|VERIFIED|True|True|MANUAL|2
            value-mapping|OLD_SIZE:Small|500/2|v-S|VERIFIED|True|True|MANUAL|3
            """".Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        Assert.Equal(expected, actual);
    }

    // A number attribute's text value is read by RemoteNumberText: "1,5" was stored as 15.
    [PostgreSqlTheory]
    [InlineData("1.5", 1.5, null)]
    [InlineData("1,5", null, "1,5")]
    public async Task A_custom_number_with_a_comma_is_never_read_as_thousands(string text, double? number, string? kept)
    {
        await using var db = fixture.CreateContext();
        var tenantId = Guid.CreateVersion7();
        var definition = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenantId, Code = "BOY", Name = "Boy", DataType = AttributeDataType.Number, IsActive = true, Version = 1 };
        var mapped = new CatalogAttributeService.LocalCategoryAttribute(definition, Item(tenantId, Guid.NewGuid(), Guid.NewGuid(), "CATEGORY_ATTRIBUTES", "9", "Boy", custom: true), [], "ATTRIBUTE");
        var context = new CatalogAttributeService.CategoryAttributeContext(new Category { Id = Guid.CreateVersion7(), TenantId = tenantId, Name = "Elbise", NormalizedName = "ELBISE", Path = "Elbise" }, "500",
            new Dictionary<string, CatalogAttributeService.LocalCategoryAttribute> { [CatalogAttributeService.NormalizeCatalogKey("Boy", 320)] = mapped });
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = "x", Description = "x" };

        await new CatalogAttributeService(db, TimeProvider.System, null!, null!).UpsertProductAttributeAssignments(tenantId, Guid.NewGuid(), product,
            new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = product.Id, Sku = "x", SkuNormalized = "X", OptionSignature = "x" }, new Dictionary<string, string> { ["Boy"] = text }, context, CancellationToken.None);

        var assignment = Assert.Single(db.ProductAttributeAssignments.Local);
        Assert.Equal(((decimal?)number, kept), (assignment.NumberValue, assignment.TextValue));
    }

    private static ReferenceSnapshot Snapshot(Guid tenantId, Guid connectionId, string resourceType, string scope, DateTimeOffset at) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = resourceType, ScopeExternalId = scope, SourceVersion = "test", ContentHash = "test", FetchedAt = at, IsCurrent = true };

    private static ReferenceItem Item(Guid tenantId, Guid connectionId, Guid snapshotId, string resourceType, string id, string name, bool required = false, bool custom = false, int? sortOrder = null) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        SnapshotId = snapshotId,
        ResourceType = resourceType,
        ExternalId = id,
        Name = name,
        NormalizedName = CatalogAttributeService.NormalizeCatalogKey(name, 160),
        Path = name,
        Depth = 1,
        IsLeaf = true,
        IsActive = true,
        IsRequired = required,
        AllowsCustomValue = custom,
        AllowsMultipleValues = false,
        PayloadHash = "h",
        SortOrder = sortOrder
    };
}
