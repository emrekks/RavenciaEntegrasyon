using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// A publication's payload hash is its job's key: the same card built twice must give the same one, whatever order the database
// returns the store's default values in, or the same request is queued a second time.
[Collection("postgres-integration")]
public sealed class PublicationPayloadOrderPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Pazarama's ids are GUIDs and it takes listed values alone; the others take the default as free text.
    [PostgreSqlTheory]
    [InlineData("HEPSIBURADA", "kalip_property", "kol_property", "yaka_property")]
    [InlineData("TRENDYOL", "901", "902", "903")]
    [InlineData("N11", "901", "902", "903")]
    [InlineData("PAZARAMA", "1a9b1b51-6a2f-4c55-9d4e-3a2c1e0b7a11", "2a9b1b51-6a2f-4c55-9d4e-3a2c1e0b7a11", "3a9b1b51-6a2f-4c55-9d4e-3a2c1e0b7a11")]
    public async Task TheSameCardBuildsTheSamePayload_WhateverOrderTheDefaultsAreStoredIn(string platform, params string[] keys)
    {
        const string listedValue = "4a9b1b51-6a2f-4c55-9d4e-3a2c1e0b7a11";
        var listed = platform == "PAZARAMA";
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var (tenantId, store) = (seeded.Tenant.Id, seeded.Connections.Single(x => x.PlatformCode == platform));
        await using var db = fixture.CreateContext();
        // Not on the store yet: a variant linked there would stop the publication.
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        var fields = await db.ReferenceSnapshots.SingleAsync(x => x.ConnectionId == store.Id && x.ResourceType == "CATEGORY_ATTRIBUTES");
        ReferenceItem Item(Guid snapshotId, string type, string externalId) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = store.Id, SnapshotId = snapshotId, ResourceType = type, ExternalId = externalId, Name = externalId, NormalizedName = externalId, Path = externalId, PayloadHash = "h", IsActive = true, AllowsCustomValue = !listed };
        foreach (var key in keys)
        {
            db.ReferenceItems.Add(Item(fields.Id, "CATEGORY_ATTRIBUTES", key));
            if (!listed) continue;
            var values = new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = store.Id, ResourceType = "ATTRIBUTE_VALUES", ScopeExternalId = $"{fields.ScopeExternalId}/{key}", SourceVersion = "v1", ContentHash = "h", FetchedAt = seeded.Now, IsCurrent = true, ItemCount = 1 };
            db.ReferenceSnapshots.Add(values);
            db.ReferenceItems.Add(Item(values.Id, "ATTRIBUTE_VALUES", listedValue));
        }
        await db.SaveChangesAsync();
        // The rows come back as they lie in the table, not by an index.
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("SET enable_indexscan = off; SET enable_bitmapscan = off; SET enable_indexonlyscan = off");

        async Task<(string Hash, string Payload)> BuildAsync(IEnumerable<string> stored)
        {
            await db.ConnectionAttributeDefaults.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            foreach (var key in stored)
            {
                db.ConnectionAttributeDefaults.Add(new ConnectionAttributeDefault { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = store.Id, ExternalAttributeId = key, AttributeName = key, ExternalValueId = listed ? listedValue : null, CustomValue = listed ? null : $"değer {key}", UpdatedAt = seeded.Now });
                await db.SaveChangesAsync();
            }
            var built = await new ProductPublicationComposer(db, new ConfigurationBuilder().Build()).BuildAsync(tenantId, seeded.Cards[0].Id, store.Id, CancellationToken.None);
            Assert.True(built.Succeeded, built.Error?.Message);
            return (built.Value!.PayloadHash, built.Value.PayloadJson);
        }

        var first = await BuildAsync(keys);
        var second = await BuildAsync(keys.Reverse());

        Assert.All(keys, key => Assert.Contains(key, first.Payload, StringComparison.Ordinal));
        Assert.Equal(first, second);
    }
}
