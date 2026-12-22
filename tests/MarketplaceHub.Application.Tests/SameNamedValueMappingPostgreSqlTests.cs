using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 22 Dec 2026 (live, N11 Kol Tipi): a marketplace lists one name under two ids. A mapping belongs to the id the user picked, whatever
// its name: it is saved, read back and removed as that id, also where the ids differ only by stray spaces (Hepsiburada).
[Collection("postgres-integration")]
public sealed class SameNamedValueMappingPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData("4258418", "Uzun Kol", "8855331", "Uzun kol")]
    [InlineData("2000008", "Amerikan Samoası", "2000009", "Amerikan Samoası")]
    [InlineData("Pembe", "Pembe", "Pembe       ", "Pembe       ")]
    public async Task TheSecondOfTwoSameNamedValues_IsSavedReadAndRemovedAsItself(string firstId, string firstName, string secondId, string secondName)
    {
        var seed = await SeedAsync((firstId, firstName), (secondId, secondName));
        await using var db = seed.Db;
        var service = new ReferenceDataService(db, fixture.TimeProvider);

        var saved = await service.UpsertMappingAsync(seed.TenantId, "attribute-values", seed.ValueId, null, new(seed.ConnectionId, seed.SnapshotId, secondId, "VERIFIED"), CancellationToken.None);
        Assert.True(saved.Succeeded, saved.Error?.Message);
        Assert.Equal(secondId, saved.Value!.ExternalId);
        db.ChangeTracker.Clear();

        var read = await service.ListMappingsAsync(seed.TenantId, "attribute-values", seed.ConnectionId, Scope, CancellationToken.None);
        Assert.Equal((seed.ValueId, secondId), Assert.Single(read.Value!.Select(x => (x.LocalId, x.ExternalId))));
        var one = await service.GetMappingAsync(seed.TenantId, "attribute-values", seed.ValueId, seed.ConnectionId, Scope, secondId, CancellationToken.None);
        Assert.Equal(secondId, one.Value?.ExternalId);
        Assert.Null((await service.GetMappingAsync(seed.TenantId, "attribute-values", seed.ValueId, seed.ConnectionId, Scope, firstId, CancellationToken.None)).Value);

        var removed = await service.DeleteMappingAsync(seed.TenantId, "attribute-values", seed.ValueId, seed.ConnectionId, Scope, secondId, saved.Value.Version, CancellationToken.None);
        Assert.True(removed.Succeeded, removed.Error?.Message);
        Assert.Equal(0, await db.AttributeValueMappings.CountAsync(x => x.TenantId == seed.TenantId));
        await seed.Transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task WhatTheStoreUsesForAField_IsReadAcrossCategories_AndDecidesBetweenTwins()
    {
        var seed = await SeedAsync(("9", "Uzun kol"), ("10", "Uzun Kol"), ("11", "Kısa Kol"));
        await using var db = seed.Db;
        db.AttributeValueMappings.AddRange(Mapping(seed, "other/6791", "10"), Mapping(seed, "other/16791", "9"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new ReferenceDataService(db, fixture.TimeProvider);

        var used = await service.ListMappingsAsync(seed.TenantId, "attribute-values", seed.ConnectionId, "*/6791", CancellationToken.None);
        Assert.Equal("10", Assert.Single(used.Value!).ExternalId);

        var values = await db.ReferenceItems.AsNoTracking().Where(x => x.SnapshotId == seed.SnapshotId).ToListAsync();
        var byName = await SameNamedReference.ReadAsync(db, seed.TenantId, seed.ConnectionId, "6791", values, name => name.ToUpperInvariant(), CancellationToken.None);
        Assert.Equal("9", byName.Find("UZUN KOL", "Uzun kol")?.ExternalId);
        Assert.Equal("10", byName.Find("UZUN KOL", "UZUN KOL")?.ExternalId);
        Assert.Null(byName.Find("DUBLE KOL", "Duble Kol"));
        await seed.Transaction.RollbackAsync();
    }

    private const string Scope = "1209211/6791";

    private sealed record Seed(AppDbContext Db, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction Transaction, Guid TenantId, Guid ConnectionId, Guid ValueId, Guid SnapshotId);

    private AttributeValueMapping Mapping(Seed seed, string scope, string externalId) => new() { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, SnapshotId = seed.SnapshotId, LocalId = seed.ValueId, ScopeExternalId = scope, ExternalId = externalId, Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 };

    private async Task<Seed> SeedAsync(params (string Id, string Name)[] values)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"same-name-{Guid.NewGuid():N}", DisplayName = "same-name", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "N11", Environment = "PRODUCTION", DisplayName = "N11", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "1", SettingsJson = "{}", Version = 1 };
        var attribute = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Code = "kol-tipi", Name = "Kol Tipi", DataType = AttributeDataType.SingleSelect, IsActive = true, Version = 1 };
        var value = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, AttributeId = attribute.Id, Value = "Uzun Kol", NormalizedValue = "UZUN-KOL", IsActive = true, Version = 1 };
        var snapshot = new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "ATTRIBUTE_VALUES", ScopeExternalId = Scope, SourceVersion = "1", ContentHash = $"hash-{Guid.NewGuid():N}", FetchedAt = now, IsCurrent = true, ItemCount = values.Length };
        var db = fixture.CreateContext();
        var transaction = await db.Database.BeginTransactionAsync();
        db.AddRange(tenant, connection, attribute, value, snapshot);
        db.ReferenceItems.AddRange(values.Select(x => new ReferenceItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshot.Id, ResourceType = "ATTRIBUTE_VALUES", ExternalId = x.Id, ParentExternalId = Scope, Name = x.Name, NormalizedName = x.Name.ToUpperInvariant(), Path = x.Name, IsLeaf = true, IsActive = true, PayloadHash = $"payload-{x.Id}" }));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new(db, transaction, tenant.Id, connection.Id, value.Id, snapshot.Id);
    }
}
