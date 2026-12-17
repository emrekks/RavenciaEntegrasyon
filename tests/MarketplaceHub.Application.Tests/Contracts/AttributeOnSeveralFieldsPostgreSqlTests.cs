using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
            var seed = await N11Seed.LoadAsync(db, seeded.Tenant.Id, connection.Id, card.Id, fixture.Now);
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
        // A variant option (Beden) on one n11 field and on two, each through its own value mapping.
        await Build("option on one field", (db, seed) => { seed.AddSizeOption(db); seed.MapOptionField(db, "3001", withValues: true); });
        await Build("option on two fields", (db, seed) => { seed.AddSizeOption(db); seed.MapOptionField(db, "3001", withValues: true); seed.MapOptionField(db, "3002", withValues: true); });
        await Build("option on two fields, the second without a value mapping", (db, seed) => { seed.AddSizeOption(db); seed.MapOptionField(db, "3001", withValues: true); seed.MapOptionField(db, "3002", withValues: false); });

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
        db.ReferenceItems.AddRange(Item(categories, "12095591", "Tunik"), Item(fields, "00005OH6", "Kalıp"), Item(fields, "kesim_kalibi", "Kesim Kalıbı"),
            Item(fields, "yaka_tipi", "Yaka Tipi"), Item(fields, "yaka_stili", "Yaka Stili"), Item(fields, "desen", "Desen"), Item(fields, "renk", "Renk"));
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

        // A row that holds nothing never blocks a save: an archived attribute on "Yaka Tipi" and a mapping of an older field list
        // on "Yaka Stili" give their field to the attribute the person saves (one attribute per field, UX_attribute_mappings_field).
        var archived = Attribute("Eski Yaka");
        archived.IsActive = false;
        var olderList = Snapshot("CATEGORY_ATTRIBUTES", "12095591");
        olderList.IsCurrent = false;
        db.AttributeDefinitions.Add(archived);
        db.ReferenceSnapshots.Add(olderList);
        db.AttributeMappings.AddRange(
            new AttributeMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = fields.Id, LocalId = archived.Id, ScopeExternalId = "12095591", ExternalId = "yaka_tipi", Status = "VERIFIED", VerifiedAt = now, Version = 1 },
            new AttributeMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = olderList.Id, LocalId = fit.Id, ScopeExternalId = "12095591", ExternalId = "yaka_stili", Status = "VERIFIED", VerifiedAt = now, Version = 1 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        foreach (var ghostField in new[] { "yaka_tipi", "yaka_stili" })
        {
            var saved = await service.UpsertMappingAsync(tenant.Id, "attributes", cut.Id, null, Command(ghostField), CancellationToken.None);
            db.ChangeTracker.Clear();
            Assert.True(saved.Succeeded, saved.Error?.Message);
            Assert.Equal([cut.Id], await db.AttributeMappings.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ExternalId == ghostField).Select(x => x.LocalId).ToListAsync());
        }

        // An attribute on two fields saved for a third with the version it was read at (an If-Match field change): its mapping is
        // the one of (attribute, field), so the third field is added and nothing fails; an attribute with one mapping still moves it.
        var pattern = Attribute("Desen");
        db.AttributeDefinitions.Add(pattern);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var onFit = await db.AttributeMappings.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.LocalId == cut.Id).OrderBy(x => x.ExternalId).FirstAsync();
        var added = await service.UpsertMappingAsync(tenant.Id, "attributes", cut.Id, onFit.Version, Command("renk"), CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.True(added.Succeeded, added.Error?.Message);
        Assert.Equal(4, await db.AttributeMappings.CountAsync(x => x.TenantId == tenant.Id && x.LocalId == cut.Id));
        var patternSaved = await service.UpsertMappingAsync(tenant.Id, "attributes", pattern.Id, null, Command("desen"), CancellationToken.None);
        db.ChangeTracker.Clear();
        var moved = await service.UpsertMappingAsync(tenant.Id, "attributes", pattern.Id, patternSaved.Value!.Version, Command("kesim_kalibi", fit.Id, second.Value!.Version), CancellationToken.None);
        db.ChangeTracker.Clear();
        Assert.True(moved.Succeeded, moved.Error?.Message);
        Assert.Equal(["kesim_kalibi"], await db.AttributeMappings.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.LocalId == pattern.Id).Select(x => x.ExternalId).ToListAsync());

        // Whatever writes it, the database keeps one attribute per field (the last statement of this transaction: it aborts it).
        db.AttributeMappings.Add(new AttributeMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = fields.Id, LocalId = fit.Id, ScopeExternalId = "12095591", ExternalId = "desen", Status = "VERIFIED", VerifiedAt = now, Version = 1 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        db.AttributeMappings.Add(new AttributeMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = fields.Id, LocalId = pattern.Id, ScopeExternalId = "12095591", ExternalId = "desen", Status = "VERIFIED", VerifiedAt = now, Version = 1 });
        var refusedByDatabase = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains("UX_attribute_mappings_field", refusedByDatabase.InnerException?.Message, StringComparison.Ordinal);
        await transaction.RollbackAsync();
    }

    // A catalog import never puts a second panel attribute on a field another one holds: the holder keeps it and a warning
    // names the marketplace, category, field and both attributes. One attribute on several fields still comes in.
    [PostgreSqlFact]
    public async Task CatalogImport_LeavesAFieldWithItsHolder_AndWarns()
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"import-{Guid.NewGuid():N}"[..30], DisplayName = "import", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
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
        var category = new Category { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Tunik", NormalizedName = "TUNIK", Path = "Tunik", Depth = 0, IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var fields = new ReferenceSnapshot
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ResourceType = "CATEGORY_ATTRIBUTES",
            ScopeExternalId = "12095591",
            SourceVersion = "v",
            ContentHash = $"hash-{Guid.NewGuid():N}",
            FetchedAt = now,
            IsCurrent = true,
            ItemCount = 2
        };
        ReferenceItem Item(string type, string externalId, string name) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            SnapshotId = fields.Id,
            ResourceType = type,
            ExternalId = externalId,
            Name = name,
            NormalizedName = name.ToUpperInvariant(),
            Path = name,
            Depth = 1,
            IsLeaf = true,
            IsActive = true,
            PayloadHash = "h"
        };
        // The panel's Kalıp holds Hepsiburada's "Kesim Kalıbı"; "Kesim Kalıbı" from an import lands on a panel attribute of its
        // own name, which may not take that field.
        var fit = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Code = $"KALIP-{Guid.NewGuid():N}"[..20], Name = "Kalıp", DataType = AttributeDataType.Text, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var holder = new AttributeMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = fields.Id, LocalId = fit.Id, ScopeExternalId = "12095591", ExternalId = "kesim_kalibi", Status = "VERIFIED", VerifiedAt = now, Source = MappingSources.Import, Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            seed.Categories.Add(category);
            seed.ReferenceSnapshots.Add(fields);
            seed.AttributeDefinitions.Add(fit);
            seed.AttributeMappings.Add(holder);
            await seed.SaveChangesAsync();
        }
        var remoteCategory = Item("CATEGORIES", "12095591", "Tunik");
        // One import run (its own unit of work, as a job has): "Kesim Kalıbı", then "Kalıp".
        async Task<(Guid Cut, Guid Fit)> ImportAsync()
        {
            await using var db = fixture.CreateContext();
            var service = new CatalogAttributeService(db, fixture.TimeProvider, null!, null!);
            var library = new Dictionary<string, AttributeDefinition>(StringComparer.Ordinal);
            var dbCategory = await db.Categories.SingleAsync(x => x.Id == category.Id);
            var cut = await service.EnsureMappedAttribute(tenant.Id, connection.Id, dbCategory, remoteCategory, fields, Item("CATEGORY_ATTRIBUTES", "kesim_kalibi", "Kesim Kalıbı"), [], library, CancellationToken.None, "HB");
            var fitField = await service.EnsureMappedAttribute(tenant.Id, connection.Id, dbCategory, remoteCategory, fields, Item("CATEGORY_ATTRIBUTES", "00005OH6", "Kalıp"), [], library, CancellationToken.None, "HB");
            await db.SaveChangesAsync();
            return (cut.Definition.Id, fitField.Definition.Id);
        }
        async Task<List<OperationalIssue>> WarningsAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.Code == "ATTRIBUTE_FIELD_TAKEN").ToListAsync();
        }
        async Task UpdateAsync<T>(Func<AppDbContext, IQueryable<T>> rows, Action<T> change) where T : class
        {
            await using var db = fixture.CreateContext();
            foreach (var row in await rows(db).ToListAsync()) change(row);
            await db.SaveChangesAsync();
        }

        // An import's own mapping holds the field: the field stays with it, Kalıp still takes its second field, and the
        // import says so once per field and imported attribute.
        var (cut, fitId) = await ImportAsync();
        Assert.NotEqual(fit.Id, cut);
        Assert.Equal(fit.Id, fitId);
        await using (var check = fixture.CreateContext())
        {
            var mappings = await check.AttributeMappings.AsNoTracking().Where(x => x.TenantId == tenant.Id).OrderBy(x => x.ExternalId).Select(x => new { x.LocalId, x.ExternalId, x.Source }).ToListAsync();
            Assert.Equal([new { LocalId = fit.Id, ExternalId = "00005OH6", Source = MappingSources.Import }, new { LocalId = fit.Id, ExternalId = "kesim_kalibi", Source = MappingSources.Import }], mappings);
        }
        var warning = Assert.Single(await WarningsAsync());
        Assert.Equal($"attribute-field-taken:{connection.Id}:12095591:kesim_kalibi:{cut:N}", warning.DedupeKey);
        Assert.Equal(IssueStatus.Open, warning.Status);
        Assert.Equal("Hepsiburada, Tunik kategorisi: 'Kesim Kalıbı' alanı zaten 'Kalıp' panel özelliğine eşli; içe aktarma 'Kesim Kalıbı' özelliğini bu alana eşlemedi. "
            + "Hangisinin kalacağını kategori alanları penceresinde seçin.", warning.Summary);
        Assert.DoesNotContain(" · ", warning.Summary, StringComparison.Ordinal);

        // The owner closes it (Çözüldü): the next import does not open it again.
        await UpdateAsync(db => db.OperationalIssues.Where(x => x.Id == warning.Id), issue => { issue.Status = IssueStatus.Resolved; issue.ResolutionKind = OperationalIssueKinds.ResolvedUser; issue.ResolvedAt = now; });
        await ImportAsync();
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedUser, 1), Assert.Single(await WarningsAsync()) is var closed ? (closed.Status, closed.ResolutionKind, closed.OccurrenceCount) : default);

        // Opened again by hand, then the holder becomes a person's decision (a template or a manual save): no problem any more,
        // the warning closes by itself and is not recorded again.
        await UpdateAsync(db => db.OperationalIssues.Where(x => x.Id == warning.Id), issue => { issue.Status = IssueStatus.Open; issue.ResolutionKind = null; });
        await UpdateAsync(db => db.AttributeMappings.Where(x => x.Id == holder.Id), mapping => mapping.Source = MappingSources.Template);
        await ImportAsync();
        var settled = Assert.Single(await WarningsAsync());
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (settled.Status, settled.ResolutionKind));

        // An import's holder again and the warning open; then the imported attribute holds the field itself (the person moved
        // it there): the warning closes by itself.
        await UpdateAsync(db => db.AttributeMappings.Where(x => x.Id == holder.Id), mapping => mapping.Source = MappingSources.Import);
        await ImportAsync();
        Assert.Equal(IssueStatus.Open, Assert.Single(await WarningsAsync()).Status);
        await UpdateAsync(db => db.AttributeMappings.Where(x => x.Id == holder.Id), mapping => mapping.LocalId = cut);
        await ImportAsync();
        Assert.Equal(IssueStatus.Resolved, Assert.Single(await WarningsAsync()).Status);
    }

    // Committed rows of one Hepsiburada store with Tunik's current field list ("00005OH6" Kalıp, "kesim_kalibi" Kesim Kalıbı)
    // and the panel attributes Kalıp and Kesim Kalıbı, for tests that use several units of work.
    private sealed record FieldsSeed(Tenant Tenant, PlatformConnection Connection, ReferenceSnapshot Fields, ReferenceItem Category, ReferenceItem Cut, AttributeDefinition Fit, AttributeDefinition CutAttribute);

    private async Task<FieldsSeed> SeedFieldsAsync()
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
        AttributeDefinition Attribute(string name) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Code = $"A-{Guid.NewGuid():N}"[..20], Name = name, DataType = AttributeDataType.SingleSelect, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var (categories, fields) = (Snapshot("CATEGORIES", ""), Snapshot("CATEGORY_ATTRIBUTES", "12095591"));
        var (category, cut) = (Item(categories, "12095591", "Tunik"), Item(fields, "kesim_kalibi", "Kesim Kalıbı"));
        var (fit, cutAttribute) = (Attribute("Kalıp"), Attribute("Kesim Kalıbı"));
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ReferenceSnapshots.AddRange(categories, fields);
        db.ReferenceItems.AddRange(category, cut, Item(fields, "00005OH6", "Kalıp"));
        db.AttributeDefinitions.AddRange(fit, cutAttribute);
        await db.SaveChangesAsync();
        return new(tenant, connection, fields, category, cut, fit, cutAttribute);
    }

    // Two attributes meet at one field held by an import's mapping (A: Kalıp holds "Kesim Kalıbı"; B: Kesim Kalıbı is kept out).
    // In whatever order an import meets them, only B carries a warning; A's turn closes nothing of B's, so B's warning is not
    // reopened (its Görüldü and open count stay). Retention's STALE close reopens it; the owner's USER close holds.
    [PostgreSqlFact]
    public async Task ImportWarning_FollowsTheFieldsHolder_InEitherOrder()
    {
        var seed = await SeedFieldsAsync();
        var holder = new AttributeMapping { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, SnapshotId = seed.Fields.Id, LocalId = seed.Fit.Id, ScopeExternalId = "12095591", ExternalId = "kesim_kalibi", Status = "VERIFIED", VerifiedAt = fixture.Now, Source = MappingSources.Import, Version = 1 };
        await using (var db = fixture.CreateContext())
        {
            db.AttributeMappings.Add(holder);
            await db.SaveChangesAsync();
        }
        async Task RunAsync(params AttributeDefinition[] order)
        {
            await using var db = fixture.CreateContext();
            foreach (var attribute in order)
            {
                var own = await db.AttributeMappings.SingleOrDefaultAsync(x => x.LocalId == attribute.Id && x.ExternalId == "kesim_kalibi");
                var leaves = await AttributeFieldHolders.ImportLeavesFieldAsync(db, fixture.Now, seed.Tenant.Id, seed.Connection.Id, seed.Category, seed.Cut, attribute, own, CancellationToken.None);
                Assert.Equal(attribute == seed.CutAttribute, leaves);
            }
            await db.SaveChangesAsync();
        }
        async Task<OperationalIssue> WarningAsync()
        {
            await using var db = fixture.CreateContext();
            var warnings = await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id && x.Code == AttributeFieldHolders.ImportFieldTakenCode).ToListAsync();
            var warning = Assert.Single(warnings);
            Assert.EndsWith(seed.CutAttribute.Id.ToString("N"), warning.DedupeKey, StringComparison.Ordinal);
            return warning;
        }
        async Task SetAsync(Action<OperationalIssue> change)
        {
            await using var db = fixture.CreateContext();
            change(await db.OperationalIssues.SingleAsync(x => x.TenantId == seed.Tenant.Id && x.Code == AttributeFieldHolders.ImportFieldTakenCode));
            await db.SaveChangesAsync();
        }

        await RunAsync(seed.Fit, seed.CutAttribute);
        var first = await WarningAsync();
        Assert.Equal(IssueStatus.Open, first.Status);
        await SetAsync(issue => issue.AcknowledgedAt = fixture.Now);
        await RunAsync(seed.CutAttribute, seed.Fit);
        await RunAsync(seed.Fit, seed.CutAttribute);
        var steady = await WarningAsync();
        // Still seen (Görüldü kept), never reopened (open count as at first), counted once per run.
        Assert.Equal((IssueStatus.Open, first.OpenCount, true, 3), (steady.Status, steady.OpenCount, steady.AcknowledgedAt is not null, steady.OccurrenceCount));

        // Closed by retention (STALE): the field is still kept from B, so the next import opens it again.
        await SetAsync(issue => { issue.Status = IssueStatus.Resolved; issue.ResolutionKind = OperationalIssueKinds.ResolvedStale; issue.ResolvedAt = fixture.Now; });
        await RunAsync(seed.CutAttribute, seed.Fit);
        Assert.Equal(IssueStatus.Open, (await WarningAsync()).Status);

        // Closed by the owner (USER): it stays closed whatever the order.
        await SetAsync(issue => { issue.Status = IssueStatus.Resolved; issue.ResolutionKind = OperationalIssueKinds.ResolvedUser; issue.ResolvedAt = fixture.Now; });
        await RunAsync(seed.Fit, seed.CutAttribute);
        await RunAsync(seed.CutAttribute, seed.Fit);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedUser), (await WarningAsync()) is var held ? (held.Status, held.ResolutionKind) : default);
    }

    // A save that loses its field to a writer coming between its checks and its write is a named 409, not a 500: another
    // attribute took the field (the field and that attribute named), or the same attribute's mapping of it was saved meanwhile.
    [PostgreSqlFact]
    public async Task MappingSave_LostRace_IsANamed409()
    {
        var seed = await SeedFieldsAsync();
        AttributeMapping Row(Guid localId, string field) => new() { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, SnapshotId = seed.Fields.Id, LocalId = localId, ScopeExternalId = "12095591", ExternalId = field, Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 };
        async Task<ServiceResult<CatalogMappingView>> SaveWhileAnotherWritesAsync(Guid localId, string field, AttributeMapping raced)
        {
            var race = new WriteBeforeSave(async () =>
            {
                await using var other = fixture.CreateContext();
                other.AttributeMappings.Add(raced);
                await other.SaveChangesAsync();
            });
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).AddInterceptors(race).Options);
            return await new ReferenceDataService(db, fixture.TimeProvider).UpsertMappingAsync(seed.Tenant.Id, "attributes", localId, null, new(seed.Connection.Id, seed.Fields.Id, field, "VERIFIED"), CancellationToken.None);
        }

        var taken = await SaveWhileAnotherWritesAsync(seed.CutAttribute.Id, "00005OH6", Row(seed.Fit.Id, "00005OH6"));
        Assert.Equal((409, "ATTRIBUTE_MAPPING_AMBIGUOUS"), (taken.Error!.Status, taken.Error.Code));
        Assert.Equal("Hepsiburada, Tunik kategorisi: 'Kalıp' alanı zaten 'Kalıp' panel özelliğine eşli. Önce o eşlemeyi kaldırın.", taken.Error.Message);
        Assert.Equal(["00005OH6"], taken.Error.FieldErrors![AttributeFieldConflict.ExternalAttributeKey]);

        var meanwhile = await SaveWhileAnotherWritesAsync(seed.CutAttribute.Id, "kesim_kalibi", Row(seed.CutAttribute.Id, "kesim_kalibi"));
        Assert.Equal((409, "CONCURRENCY_CONFLICT"), (meanwhile.Error!.Status, meanwhile.Error.Code));
    }

    // Writes a row through another unit of work right before this unit of work's first save.
    private sealed class WriteBeforeSave(Func<Task> write) : SaveChangesInterceptor
    {
        private bool _written;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_written)
            {
                _written = true;
                await write();
            }
            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    // The n11 connection's Kumaş (from the model golden's seed) and the rows a scenario adds.
    private sealed class N11Seed
    {
        private Guid _tenantId, _connectionId, _productId, _fabricId, _cottonId, _fieldsSnapshotId, _sizeId;
        private List<(Guid Id, string Sku)> _variants = [];
        private readonly Dictionary<string, Guid> _sizeValues = new(StringComparer.Ordinal);
        private DateTimeOffset _now;
        private int _counter;

        public static async Task<N11Seed> LoadAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid productId, DateTimeOffset now)
        {
            var fabric = await db.AttributeDefinitions.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Code == "KUMAS");
            var variants = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == productId).OrderBy(x => x.SortOrder).Select(x => new { x.Id, x.Sku }).ToListAsync();
            return new N11Seed
            {
                _tenantId = tenantId,
                _connectionId = connectionId,
                _productId = productId,
                _variants = [.. variants.Select(x => (x.Id, x.Sku))],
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

        // The card's variants get a Beden option (M, L) and the panel a Beden attribute with the same values.
        public void AddSizeOption(AppDbContext db)
        {
            var option = new ProductOption { Id = NextId(), TenantId = _tenantId, ProductId = _productId, Label = "Beden", NormalizedKey = "BEDEN", SortOrder = 0 };
            db.ProductOptions.Add(option);
            _sizeId = NextId();
            db.AttributeDefinitions.Add(new AttributeDefinition { Id = _sizeId, TenantId = _tenantId, Code = "BEDEN-N11", Name = "Beden", DataType = AttributeDataType.SingleSelect, CreatedAt = _now, UpdatedAt = _now, Version = 1 });
            foreach (var (variantId, sku, index) in _variants.Select((variant, index) => (variant.Id, variant.Sku, index)))
            {
                var label = sku.EndsWith('M') ? "M" : "L";
                var optionValue = new ProductOptionValue { Id = NextId(), TenantId = _tenantId, OptionId = option.Id, Label = label, NormalizedKey = label, SortOrder = index };
                db.ProductOptionValues.Add(optionValue);
                db.VariantOptionValues.Add(new VariantOptionValue { Id = NextId(), TenantId = _tenantId, VariantId = variantId, OptionId = option.Id, OptionValueId = optionValue.Id });
                var value = new AttributeValue { Id = NextId(), TenantId = _tenantId, AttributeId = _sizeId, Value = label, NormalizedValue = label, Version = 1 };
                db.AttributeValues.Add(value);
                _sizeValues[label] = value.Id;
            }
        }

        // Beden mapped to the n11 field (3001 "Beden", 3002 "Beden Tipi"); M and L to the field's values when asked.
        public void MapOptionField(AppDbContext db, string field, bool withValues)
        {
            db.ReferenceItems.Add(Item(_fieldsSnapshotId, "CATEGORY_ATTRIBUTES", field, field == "3001" ? "Beden" : "Beden Tipi"));
            db.AttributeMappings.Add(new AttributeMapping { Id = NextId(), TenantId = _tenantId, ConnectionId = _connectionId, SnapshotId = _fieldsSnapshotId, LocalId = _sizeId, ScopeExternalId = "123", ExternalId = field, Status = "VERIFIED", VerifiedAt = _now, Version = 1 });
            var values = ValueSnapshot(db, field);
            foreach (var (label, suffix) in new[] { ("M", "1"), ("L", "2") })
            {
                db.ReferenceItems.Add(Item(values.Id, "ATTRIBUTE_VALUES", field + suffix, label));
                if (withValues)
                    db.AttributeValueMappings.Add(new AttributeValueMapping { Id = NextId(), TenantId = _tenantId, ConnectionId = _connectionId, SnapshotId = values.Id, LocalId = _sizeValues[label], ScopeExternalId = values.ScopeExternalId, ExternalId = field + suffix, Status = "VERIFIED", VerifiedAt = _now, Version = 1 });
            }
        }

        private ReferenceSnapshot ValueSnapshot(AppDbContext db, string field)
        {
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
                ItemCount = 2
            };
            db.ReferenceSnapshots.Add(values);
            return values;
        }
    }
}
