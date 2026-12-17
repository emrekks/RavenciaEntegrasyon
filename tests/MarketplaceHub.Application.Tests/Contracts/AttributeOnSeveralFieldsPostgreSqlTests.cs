using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Owner, 17 Dec 2026 (MZ068BT): one panel attribute mapped to several fields of a marketplace category is allowed; each
// field takes the value through its own value mapping (Hepsiburada and Pazarama: their publication goldens). Two panel
// attributes on one field stay a conflict, refused with the field, the attributes and the category named, and a mapping
// save that would cause it is refused unless it takes the field from the attribute holding it.
[Collection("postgres-integration")]
public sealed class AttributeOnSeveralFieldsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // n11 has no publication golden of its own: the model golden's seed, with Kumaş mapped on the n11 connection. The
    // "one field" outcome was written by the composer before the change, so it pins that a single mapping sends what it
    // always sent.
    [PostgreSqlFact]
    public async Task N11_SendsThePanelValueToEveryMappedField()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var connection = seeded.Connections.Single(x => x.PlatformCode == "N11");
        var card = seeded.Cards[0];
        var outcomes = new List<string>();
        async Task Build(string scenario, Action<AppDbContext, N11Seed> change)
        {
            await using var db = fixture.CreateContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var seed = await N11Seed.LoadAsync(db, seeded.Tenant.Id, connection.Id, fixture.Now);
            change(db, seed);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var result = await new N11ProductPublicationComposer(db, new ConfigurationBuilder().Build()).BuildAsync(seeded.Tenant.Id, card.Id, connection.Id, CancellationToken.None);
            outcomes.Add($"{scenario}: {JsonSerializer.Serialize(result)}");
            await transaction.RollbackAsync();
        }

        await Build("one field", (db, seed) => seed.MapField(db, "2001", "98001"));
        await Build("one field taking free text, value unmapped", (db, seed) => seed.MapField(db, "2001", null, custom: true));
        await Build("two fields", (db, seed) => { seed.MapField(db, "2001", "98001"); seed.MapField(db, "2002", "98101"); });
        await Build("two fields, the second without a value mapping", (db, seed) => { seed.MapField(db, "2001", "98001"); seed.MapField(db, "2002", null); });
        await Build("two panel attributes on one field", (db, seed) => { seed.MapField(db, "2001", "98001"); seed.MapOther(db, "2001"); });

        ContractFixture.MatchesGolden("Catalog/n11-publication-attribute-fields.golden.json", ModelComposerGoldenPostgreSqlTests.Normalize(outcomes, seeded));
    }

    [PostgreSqlFact]
    public async Task MappingSave_AllowsOneAttributeOnSeveralFields_AndRefusesTwoAttributesOnOneField()
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"fields-{Guid.NewGuid():N}"[..30], DisplayName = "fields", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "HEPSIBURADA",
            Environment = "PRODUCTION",
            DisplayName = "Hepsiburada",
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}",
            Version = 1
        };
        ReferenceSnapshot Snapshot(string type, string scope) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ResourceType = type,
            ScopeExternalId = scope,
            SourceVersion = type,
            ContentHash = $"hash-{Guid.NewGuid():N}",
            FetchedAt = now,
            IsCurrent = true,
            ItemCount = 2
        };
        ReferenceItem Item(ReferenceSnapshot snapshot, string externalId, string name) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            SnapshotId = snapshot.Id,
            ResourceType = snapshot.ResourceType,
            ExternalId = externalId,
            Name = name,
            NormalizedName = name.ToUpperInvariant(),
            Path = name,
            Depth = 0,
            IsLeaf = true,
            IsActive = true,
            PayloadHash = $"payload-{externalId}"
        };
        AttributeDefinition Attribute(string name) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Code = $"{name}-{Guid.NewGuid():N}"[..20], Name = name, DataType = AttributeDataType.SingleSelect, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var categories = Snapshot("CATEGORIES", "");
        var fields = Snapshot("CATEGORY_ATTRIBUTES", "12095591");
        var fit = Attribute("Kalıp");
        var cut = Attribute("Kesim");

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ReferenceSnapshots.AddRange(categories, fields);
        db.ReferenceItems.AddRange(Item(categories, "12095591", "Tunik"), Item(fields, "00005OH6", "Kalıp"), Item(fields, "kesim_kalibi", "Kesim Kalıbı"));
        db.AttributeDefinitions.AddRange(fit, cut);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new ReferenceDataService(db, fixture.TimeProvider);
        UpsertCatalogMappingCommand Command(string field, Guid? replaces = null, long? version = null) => new(connection.Id, fields.Id, field, "VERIFIED", ReplacesLocalId: replaces, ReplacesVersion: version);

        // Kalıp on both fields of Tunik: allowed.
        var first = await service.UpsertMappingAsync(tenant.Id, "attributes", fit.Id, null, Command("00005OH6"), CancellationToken.None);
        db.ChangeTracker.Clear();
        var second = await service.UpsertMappingAsync(tenant.Id, "attributes", fit.Id, null, Command("kesim_kalibi"), CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.True(first.Succeeded, first.Error?.Message);
        Assert.True(second.Succeeded, second.Error?.Message);

        // Kesim on the field Kalıp holds: refused, the field and its holder named.
        var refused = await service.UpsertMappingAsync(tenant.Id, "attributes", cut.Id, null, Command("00005OH6"), CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.False(refused.Succeeded);
        Assert.Equal(409, refused.Error!.Status);
        Assert.Equal("ATTRIBUTE_MAPPING_AMBIGUOUS", refused.Error.Code);
        Assert.Equal("Hepsiburada, Tunik kategorisi: 'Kalıp' alanı zaten 'Kalıp' panel özelliğine eşli. Önce o eşlemeyi kaldırın.", refused.Error.Message);
        Assert.Equal(["00005OH6"], refused.Error.FieldErrors!["externalAttributeId"]);
        Assert.Equal(["12095591"], refused.Error.FieldErrors["categoryExternalId"]);
        Assert.DoesNotContain(" · ", refused.Error.Message, StringComparison.Ordinal);

        // Taking the field from Kalıp at an older version: refused, nothing changed.
        var stale = await service.UpsertMappingAsync(tenant.Id, "attributes", cut.Id, null, Command("00005OH6", fit.Id, first.Value!.Version + 5), CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.Equal(412, stale.Error?.Status);

        // Taking it at the version shown: Kesim holds the field, Kalıp keeps its other field, and the removal is remembered.
        var taken = await service.UpsertMappingAsync(tenant.Id, "attributes", cut.Id, null, Command("00005OH6", fit.Id, first.Value.Version), CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.True(taken.Succeeded, taken.Error?.Message);
        var mappings = await db.AttributeMappings.AsNoTracking().Where(x => x.TenantId == tenant.Id).OrderBy(x => x.ExternalId).Select(x => new { x.LocalId, x.ExternalId }).ToListAsync();
        Assert.Equal([new { LocalId = cut.Id, ExternalId = "00005OH6" }, new { LocalId = fit.Id, ExternalId = "kesim_kalibi" }], mappings);
        Assert.True(await db.MappingTemplateDismissals.AnyAsync(x => x.TenantId == tenant.Id && x.ScopeExternalId == "12095591" && x.LocalId == fit.Id));
        await transaction.RollbackAsync();
    }

    // The n11 connection's Kumaş (from the model golden's seed) and the rows a scenario adds.
    private sealed class N11Seed
    {
        private Guid _tenantId, _connectionId, _fabricId, _cottonId, _fieldsSnapshotId;
        private DateTimeOffset _now;
        private int _counter;

        public static async Task<N11Seed> LoadAsync(AppDbContext db, Guid tenantId, Guid connectionId, DateTimeOffset now)
        {
            var fabric = await db.AttributeDefinitions.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Code == "KUMAS");
            return new N11Seed
            {
                _tenantId = tenantId,
                _connectionId = connectionId,
                _fabricId = fabric.Id,
                _cottonId = await db.AttributeValues.AsNoTracking().Where(x => x.AttributeId == fabric.Id).Select(x => x.Id).SingleAsync(),
                _fieldsSnapshotId = await db.ReferenceSnapshots.AsNoTracking().Where(x => x.ConnectionId == connectionId && x.ResourceType == "CATEGORY_ATTRIBUTES").Select(x => x.Id).SingleAsync(),
                _now = now
            };
        }

        // Ids that sort after the seed's and stay the same on every run, so the payload never depends on them.
        private Guid NextId() => Guid.Parse($"ffffffff-0000-7000-8000-{++_counter:D12}");

        private ReferenceItem Item(Guid snapshotId, string type, string externalId, string name, bool custom = false) => new()
        {
            Id = NextId(),
            TenantId = _tenantId,
            ConnectionId = _connectionId,
            SnapshotId = snapshotId,
            ResourceType = type,
            ExternalId = externalId,
            Name = name,
            NormalizedName = name.ToUpperInvariant(),
            Path = name,
            Depth = 0,
            IsLeaf = true,
            IsActive = true,
            PayloadHash = $"payload-{externalId}",
            AllowsCustomValue = custom
        };

        // Kumaş mapped to the n11 field (2001 "Kumaş", 2002 "Kumaş Tipi"), and Pamuk to the field's value when one is given.
        public void MapField(AppDbContext db, string field, string? value, bool custom = false)
        {
            db.ReferenceItems.Add(Item(_fieldsSnapshotId, "CATEGORY_ATTRIBUTES", field, field == "2001" ? "Kumaş" : "Kumaş Tipi", custom));
            db.AttributeMappings.Add(new AttributeMapping { Id = NextId(), TenantId = _tenantId, ConnectionId = _connectionId, SnapshotId = _fieldsSnapshotId, LocalId = _fabricId, ScopeExternalId = "123", ExternalId = field, Status = "VERIFIED", VerifiedAt = _now, Version = 1 });
            var values = new ReferenceSnapshot
            {
                Id = NextId(),
                TenantId = _tenantId,
                ConnectionId = _connectionId,
                ResourceType = "ATTRIBUTE_VALUES",
                ScopeExternalId = $"123/{field}",
                SourceVersion = "values",
                ContentHash = $"hash-{field}",
                FetchedAt = _now,
                IsCurrent = true,
                ItemCount = 1
            };
            db.ReferenceSnapshots.Add(values);
            db.ReferenceItems.Add(Item(values.Id, "ATTRIBUTE_VALUES", value ?? $"{field}99", value is null ? "Keten" : "Pamuk"));
            if (value is not null)
                db.AttributeValueMappings.Add(new AttributeValueMapping { Id = NextId(), TenantId = _tenantId, ConnectionId = _connectionId, SnapshotId = values.Id, LocalId = _cottonId, ScopeExternalId = values.ScopeExternalId, ExternalId = value, Status = "VERIFIED", VerifiedAt = _now, Version = 1 });
        }

        // A second panel attribute ("Materyal") mapped to a field Kumaş already holds.
        public void MapOther(AppDbContext db, string field)
        {
            var other = new AttributeDefinition { Id = NextId(), TenantId = _tenantId, Code = "MATERYAL", Name = "Materyal", DataType = AttributeDataType.SingleSelect, CreatedAt = _now, UpdatedAt = _now, Version = 1 };
            db.AttributeDefinitions.Add(other);
            db.AttributeMappings.Add(new AttributeMapping { Id = NextId(), TenantId = _tenantId, ConnectionId = _connectionId, SnapshotId = _fieldsSnapshotId, LocalId = other.Id, ScopeExternalId = "123", ExternalId = field, Status = "VERIFIED", VerifiedAt = _now, Version = 1 });
        }
    }
}
