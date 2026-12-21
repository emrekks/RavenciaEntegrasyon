using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-010 D6, second review of 20 Dec 2026: a brand list a connection kept in its own rows returns to the store once the store holds
// it; an inactive connection never freezes the store (its version goes into its own rows first); a read that changes nothing writes no
// entry of the store, so the requirements cache is not cleared on every read. Each test runs in a rolled-back transaction on an
// environment name of its own, like the rest of the class.
public sealed partial class SharedReferenceStorePostgreSqlTests
{
    private static readonly Regex StoreEntryWrite = new(@"(INSERT\s+INTO|UPDATE|DELETE\s+FROM|TRUNCATE)\s+integration\.shared_reference_items\b", RegexOptions.IgnoreCase);

    // A reads 200 brands, B approves a shrink to 10 while A still reads the store's 200 (B keeps its 10 in its own rows), then A approves
    // the same shrink and moves the store. B's next read finds the store holding exactly its list: its own rows go, on the diff path and
    // on the full copy alike, and its mapping still reads its brand.
    [PostgreSqlFact]
    public async Task D6_ABrandListKeptInTheConnectionsOwnRows_ReturnsToTheStoreOnceTheStoreHoldsIt()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var brands = Enumerable.Range(0, 200).Select(i => Brand($"V{i:D4}", $"Marka {i}")).ToList();
        var shrunk = brands.Take(10).ToList();
        foreach (var lastRead in new[] { StoreOnlyBrands(diff: true), StoreOnlyBrands(diff: false) })
        {
            var environment = NewEnvironment();
            var (_, a) = await AddAsync(db, NewConnection("shared-ref-d6-return-a", PlatformCodes.Hepsiburada, environment));
            var (tenantB, b) = await AddAsync(db, NewConnection("shared-ref-d6-return-b", PlatformCodes.Hepsiburada, environment));
            Assert.True((await ReadAsync(db, a, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
            Assert.True((await ReadAsync(db, b, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
            var mapping = await MapBrandAsync(db, tenantB, b, (await CurrentAsync(db, b, "BRANDS")).Id, "V0003");
            foreach (var connection in new[] { b, a })
            {
                Assert.Equal(ReferenceSyncService.BrandListShrankCode, (await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", shrunk, StoreOnlyBrands(diff: true))).ErrorCode);
                Assert.True((await ApproveShrinkAsync(db, connection)).Succeeded);
                Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", shrunk, StoreOnlyBrands(diff: true))).Succeeded);
            }
            var ofB = await CurrentAsync(db, b, "BRANDS");
            Assert.Equal(10, await db.ReferenceItems.CountAsync(x => x.TenantId == tenantB.Id && x.SnapshotId == ofB.Id));
            Assert.Equal((ofB.ContentHash, 10), ((await ListAsync(db, environment, "BRANDS")).ContentHash, (await ListAsync(db, environment, "BRANDS")).ItemCount));

            Assert.True((await ReadAsync(db, b, """{"resourceType":"BRANDS"}""", shrunk, lastRead)).Succeeded);
            var current = await CurrentAsync(db, b, "BRANDS");
            Assert.Equal((ofB.Id, ofB.ContentHash), (current.Id, current.ContentHash));
            Assert.Equal(0, await db.ReferenceItems.CountAsync(x => x.TenantId == tenantB.Id && x.SnapshotId == current.Id));
            Assert.Equal(10, await db.ReferenceEntriesOf(tenantB.Id).CountAsync(x => x.SnapshotId == current.Id));
            var mapped = await MappingAsync(db, tenantB.Id, mapping.Id, "BRANDS");
            Assert.Equal(current.Id, mapped.SnapshotId);
            Assert.Equal("Marka 3", await MappedNameAsync(db, mapped));
        }
        await transaction.RollbackAsync();
    }

    // A holds the store's category list and maps an entry of it, but A is inactive: switched off by its owner, failing its connection test,
    // or not reading the list for longer than SharedReferenceHolders.InactiveAfter. B's changed read then moves the store (it would wait
    // forever otherwise), and A gets the version it read in its own rows first: its list and its mapping read exactly what they read before.
    // An active A keeps the store as it is (B keeps its list in its own rows).
    [PostgreSqlFact]
    public async Task D6_AnInactiveConnection_NeverFreezesTheStore_ItKeepsTheVersionItReadsInItsOwnRows()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        RemoteReferenceItem[] first = [Category("1", "Giyim"), Category("2", "Ev")];
        RemoteReferenceItem[] changed = [Category("1", "Giyim"), Category("2", "Ev ve Yaşam"), Category("3", "Spor")];
        var stale = (fixture.Now - SharedReferenceHolders.InactiveAfter - TimeSpan.FromDays(1)).ToUniversalTime();
        foreach (var inactive in new Func<Guid, FormattableString>?[]
        {
            null,
            id => $"""UPDATE integration.platform_connections SET "Status" = 'DISABLED' WHERE "Id" = {id}""",
            id => $"""UPDATE integration.platform_connections SET "LastErrorCode" = 'AUTHENTICATION_FAILED' WHERE "Id" = {id}""",
            id => $"""UPDATE integration.reference_snapshots SET "FetchedAt" = {stale} WHERE "ConnectionId" = {id}""",
        })
        {
            var environment = NewEnvironment();
            var (tenantA, a) = await AddAsync(db, NewConnection("shared-ref-d6-inactive-a", PlatformCodes.N11, environment));
            var (tenantB, b) = await AddAsync(db, NewConnection("shared-ref-d6-inactive-b", PlatformCodes.N11, environment));
            Assert.True((await ReadAsync(db, a, """{"resourceType":"CATEGORIES"}""", first, StoreOnly)).Succeeded);
            var ofA = await CurrentAsync(db, a, "CATEGORIES");
            var (_, mapping) = await MapCategoryAsync(db, tenantA, a, ofA.Id, "2");
            if (inactive is not null) await db.Database.ExecuteSqlInterpolatedAsync(inactive(a.Id));

            Assert.True((await ReadAsync(db, b, """{"resourceType":"CATEGORIES"}""", changed, StoreOnly)).Succeeded);
            var ofB = await CurrentAsync(db, b, "CATEGORIES");
            var list = await ListAsync(db, environment, "CATEGORIES");
            if (inactive is null)
            {
                Assert.Equal((ofA.ContentHash, 2), (list.ContentHash, list.ItemCount));
                Assert.Equal(0, await OwnRowsAsync(db, tenantA.Id));
                Assert.Equal(3, await db.ReferenceItems.CountAsync(x => x.TenantId == tenantB.Id && x.SnapshotId == ofB.Id));
            }
            else
            {
                Assert.Equal((ofB.ContentHash, 3), (list.ContentHash, list.ItemCount));
                Assert.Equal(0, await OwnRowsAsync(db, tenantB.Id));
                Assert.Equal(["1:Giyim", "2:Ev"], (await db.ReferenceItems.AsNoTracking().Where(x => x.TenantId == tenantA.Id && x.SnapshotId == ofA.Id).OrderBy(x => x.ExternalId).ToListAsync())
                    .Select(x => $"{x.ExternalId}:{x.Name}"));
            }
            Assert.Equal(["Ev", "Giyim"], (await db.ReferenceEntriesOf(tenantA.Id).Where(x => x.SnapshotId == ofA.Id).ToListAsync()).Select(x => x.Name).Order());
            Assert.Equal("Ev", await MappedNameAsync(db, await MappingAsync(db, tenantA.Id, mapping.Id, "CATEGORIES")));
        }
        await transaction.RollbackAsync();
    }

    // The same for brands on the store path: a switched-off connection's 200 brands go into its own rows before B's read moves the store.
    [PostgreSqlFact]
    public async Task D6_AnInactiveConnectionsBrandList_GoesIntoItsOwnRowsBeforeTheStorePathMovesTheStore()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantA, a) = await AddAsync(db, NewConnection("shared-ref-d6-inactive-brand-a", PlatformCodes.Pazarama, environment));
        var (tenantB, b) = await AddAsync(db, NewConnection("shared-ref-d6-inactive-brand-b", PlatformCodes.Pazarama, environment));
        var brands = Enumerable.Range(0, 200).Select(i => Brand($"I{i:D4}", $"Marka {i}")).ToList();
        Assert.True((await ReadAsync(db, a, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        Assert.True((await ReadAsync(db, b, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        var ofA = await CurrentAsync(db, a, "BRANDS");
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE integration.platform_connections SET "Status" = 'DISABLED' WHERE "Id" = {a.Id}""");

        var next = brands.Select(x => x.ExternalId == "I0007" ? Brand("I0007", "Yeni Ad") : x).ToList();
        Assert.True((await ReadAsync(db, b, """{"resourceType":"BRANDS"}""", next, StoreOnlyBrands(diff: true))).Succeeded);
        var ofB = await CurrentAsync(db, b, "BRANDS");
        Assert.Equal(ofB.ContentHash, (await ListAsync(db, environment, "BRANDS")).ContentHash);
        Assert.Equal(0, await OwnRowsAsync(db, tenantB.Id));
        Assert.Equal(200, await db.ReferenceItems.CountAsync(x => x.TenantId == tenantA.Id && x.SnapshotId == ofA.Id));
        Assert.Equal("Marka 7", (await db.ReferenceEntriesOf(tenantA.Id).SingleAsync(x => x.SnapshotId == ofA.Id && x.ExternalId == "I0007")).Name);
        await transaction.RollbackAsync();
    }

    // The requirements cache is cleared by a statement on the store's entries (migration NotifyRequirementChangesFromSharedReferenceStore,
    // a statement trigger on integration.shared_reference_items only). A read that changes nothing sends no such statement, on the category
    // path and the brand store path, so it clears nothing; a read that changes an entry does.
    [PostgreSqlFact]
    public async Task D6_AReadThatChangesNothing_WritesNoEntryOfTheStore_SoTheRequirementsCacheStays()
    {
        var trace = new StoreTrace();
        var environment = NewEnvironment();
        await using var db = fixture.CreateContextWith(trace);
        await using var transaction = await db.Database.BeginTransactionAsync();
        Assert.Equal(new TriggerCount(1, 0), Assert.Single(await db.Database.SqlQuery<TriggerCount>($"""
            SELECT (SELECT count(*)::int FROM pg_trigger WHERE tgrelid = 'integration.shared_reference_items'::regclass AND tgname = 'trg_notify_requirements_changed') AS "Items",
                   (SELECT count(*)::int FROM pg_trigger WHERE tgrelid = 'integration.shared_reference_lists'::regclass AND tgname = 'trg_notify_requirements_changed') AS "Lists"
            """).ToListAsync()));
        var (_, connection) = await AddAsync(db, NewConnection("shared-ref-d6-quiet", PlatformCodes.Trendyol, environment));
        RemoteReferenceItem[] categories = [Category("1", "Giyim"), Category("2", "Ev")];
        var brands = Enumerable.Range(0, 50).Select(i => Brand($"Q{i:D4}", $"Marka {i}")).ToList();
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", categories, StoreOnly)).Succeeded);
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);

        trace.Clear();
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", categories, StoreOnly)).Succeeded);
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        Assert.DoesNotContain(trace.Statements, StoreEntryWrite.IsMatch);

        trace.Clear();
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", [Category("1", "Giyim"), Category("2", "Ev ve Yaşam")], StoreOnly)).Succeeded);
        Assert.Contains(trace.Statements, StoreEntryWrite.IsMatch);
        await transaction.RollbackAsync();
    }

    internal sealed record TriggerCount(int Items, int Lists);
}
