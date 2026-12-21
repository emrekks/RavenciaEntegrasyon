using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The list differences of the store's copies join two whole lists without nested loops (SharedReferenceStore.NestedLoopsOffAsync: a list
// written in the same transaction is one row to the planner, and a nested loop over 200 000 brands ran for minutes). The setting is for
// those statements only: the read's transaction goes on with the planner as it was. The time itself is pinned by the load lane
// (PostgreSqlTenantIsolationTests.BrandDiff_LargeListWithATenthOfAPercentChanged_WritesOnlyTheChanges, under the 8-minute hang limit).
public sealed partial class SharedReferenceStorePostgreSqlTests
{
    private static Task<string> NestedLoopsAsync(AppDbContext db) =>
        db.Database.SqlQuery<string>($"""SELECT current_setting('enable_nestloop') AS "Value" """).SingleAsync();

    [PostgreSqlFact]
    public async Task TheStoreCopiesSetThePlannerBackForTheRestOfTheRead()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (_, connection) = await AddAsync(db, NewConnection("shared-ref-planner", PlatformCodes.Pazarama, environment));
        var brands = Enumerable.Range(0, 60).Select(i => Brand($"N{i:D4}", $"Marka {i}")).ToList();

        // Every read changes the list, so each copy runs its difference: the store-only full copy (SharedReferenceWriter.CopyFromSnapshotAsync),
        // then with the rollback setting the connection's full-copy and diff paths (SharedReferenceStore.CopyAsync).
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: false))).Succeeded);
        Assert.Equal(60, (await SharedRowsAsync(db, environment, "BRANDS")).Count);
        Assert.Equal("on", await NestedLoopsAsync(db));

        var fewer = brands.Skip(1).ToList();
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", fewer, Switches(brandDiff: false, connectionWrites: true))).Succeeded);
        Assert.Equal(59, (await SharedRowsAsync(db, environment, "BRANDS")).Count);
        Assert.Equal("on", await NestedLoopsAsync(db));

        // Set back to what it was, not to a fixed value.
        await db.Database.ExecuteSqlRawAsync("SET LOCAL enable_nestloop = off");
        var renamed = fewer.Select(x => x.ExternalId == "N0005" ? Brand("N0005", "Yeni Ad") : x).ToList();
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", renamed, Switches(brandDiff: true, connectionWrites: true))).Succeeded);
        Assert.Equal("Yeni Ad", (await SharedRowsAsync(db, environment, "BRANDS")).Single(x => x.ExternalId == "N0005").Name);
        Assert.Equal("off", await NestedLoopsAsync(db));
        await transaction.RollbackAsync();
    }
}
