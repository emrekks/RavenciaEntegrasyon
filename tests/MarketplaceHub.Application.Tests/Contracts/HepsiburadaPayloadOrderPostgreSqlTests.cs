using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// A publication's payload hash is its job's key: the same card built twice must give the same one, whatever order the database
// returns the store's default values in, or the same request is queued a second time.
[Collection("postgres-integration")]
public sealed class HepsiburadaPayloadOrderPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task TheSameCardBuildsTheSamePayload_WhateverOrderTheDefaultsAreStoredIn()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var (tenantId, store) = (seeded.Tenant.Id, seeded.Connections.Single(x => x.PlatformCode == "HEPSIBURADA"));
        string[] keys = ["kalip_property", "kol_property", "yaka_property"];
        await using var db = fixture.CreateContext();
        var snapshot = await db.ReferenceSnapshots.SingleAsync(x => x.ConnectionId == store.Id && x.ResourceType == "CATEGORY_ATTRIBUTES");
        foreach (var key in keys)
            db.ReferenceItems.Add(new ReferenceItem { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = store.Id, SnapshotId = snapshot.Id, ResourceType = "CATEGORY_ATTRIBUTES", ExternalId = key, Name = key, NormalizedName = key, Path = key, PayloadHash = "h", IsActive = true, AllowsCustomValue = true });
        await db.SaveChangesAsync();
        // The rows come back as they lie in the table, not by an index.
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("SET enable_indexscan = off; SET enable_bitmapscan = off; SET enable_indexonlyscan = off");

        async Task<(string Hash, string Payload)> BuildAsync(IEnumerable<string> stored)
        {
            await db.ConnectionAttributeDefaults.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            foreach (var key in stored)
            {
                db.ConnectionAttributeDefaults.Add(new ConnectionAttributeDefault { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = store.Id, ExternalAttributeId = key, AttributeName = key, CustomValue = $"değer {key}", UpdatedAt = seeded.Now });
                await db.SaveChangesAsync();
            }
            var built = await new HepsiburadaProductPublicationComposer(db, new ConfigurationBuilder().Build()).BuildAsync(tenantId, seeded.Cards[0].Id, store.Id, CancellationToken.None);
            Assert.True(built.Succeeded, built.Error?.Message);
            return (built.Value!.PayloadHash, built.Value.PayloadJson);
        }

        var first = await BuildAsync(keys);
        var second = await BuildAsync(keys.Reverse());

        Assert.All(keys, key => Assert.Contains(key, first.Payload, StringComparison.Ordinal));
        Assert.Equal(first, second);
    }
}
