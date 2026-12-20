using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-010 D6, review of 20 Dec 2026: no read or approval of one connection orphans, or binds to content nobody verified, another
// connection's mapping (SharedReferenceHolders); the shrink rule holds for a snapshot without rows on every path; the brand picker shows
// an error instead of an empty list; the store keeps a list's order (SortOrder). Each test runs in a rolled-back transaction on an
// environment name of its own, like the rest of the class.
public sealed partial class SharedReferenceStorePostgreSqlTests
{
    private async Task<JobExecutionResult> ReadAsync(AppDbContext db, PlatformConnection connection, string payload, IReferenceDataPort port, IConfiguration configuration)
    {
        var processor = new MarketplaceJobProcessor(db, null!, port, null!, null!, null!, null!, null!, null!, null!, null!, configuration, fixture.TimeProvider);
        var result = await processor.ProcessAsync(connection.TenantId, connection.Id, MarketplaceJobTypes.ReferenceSync, payload, "shared-reference-d6", CancellationToken.None);
        db.ChangeTracker.Clear();
        return result;
    }

    private static async Task<CatalogMapping> MappingAsync(AppDbContext db, Guid tenantId, Guid id, string resourceType) => resourceType == "BRANDS"
        ? await db.BrandMappings.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == id)
        : await db.CategoryMappings.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == id);

    // The entry a mapping points at, as every reader sees it (ReferenceEntries.cs), or null when it points at nothing.
    private static async Task<string?> MappedNameAsync(AppDbContext db, CatalogMapping mapping) =>
        (await db.ReferenceEntriesOf(mapping.TenantId).Where(x => x.SnapshotId == mapping.SnapshotId && x.ExternalId == mapping.ExternalId).ToListAsync()).SingleOrDefault()?.Name;

    private async Task<ServiceResult<BrandListShrinkView>> ApproveShrinkAsync(AppDbContext db, PlatformConnection connection)
    {
        var approved = await new ReferenceDataService(db, fixture.TimeProvider).ApproveBrandListShrinkAsync(connection.TenantId, null, connection.Id, "shared-reference-d6", CancellationToken.None);
        db.ChangeTracker.Clear();
        return approved;
    }

    internal sealed record SortRow(string ExternalId, int SortOrder);

    private static async Task<List<SortRow>> SortOrdersAsync(AppDbContext db, string environment, string resourceType) =>
        await db.Database.SqlQuery<SortRow>($"""
            SELECT i."ExternalId", i."SortOrder" FROM integration.shared_reference_items i JOIN integration.shared_reference_lists l ON l."Id" = i."ListId"
            WHERE l."Environment" = {environment} AND l."ResourceType" = {resourceType} ORDER BY i."ExternalId"
            """).ToListAsync();

    // Two connections (two tenants) read one category list and map entries of it. One connection's read that removes an entry, changes
    // one and later brings the removed one back never moves the list the other reads: it keeps its newer list in its own rows. The
    // other connection's mappings keep their entries untouched; its own read moves the store, and then the first one drops its rows.
    [PostgreSqlFact]
    public async Task D6_OneConnectionsRead_NeverMovesTheListAnotherConnectionReads_ARemovedChangedAndReturnedEntry()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantA, a) = await AddAsync(db, NewConnection("shared-ref-d6-held-a", PlatformCodes.Hepsiburada, environment));
        var (tenantB, b) = await AddAsync(db, NewConnection("shared-ref-d6-held-b", PlatformCodes.Hepsiburada, environment));
        RemoteReferenceItem[] first = [Category("1", "Giyim"), Category("2", "Ev"), Category("3", "Spor")];
        Assert.True((await ReadAsync(db, a, """{"resourceType":"CATEGORIES"}""", first, StoreOnly)).Succeeded);
        Assert.True((await ReadAsync(db, b, """{"resourceType":"CATEGORIES"}""", first, StoreOnly)).Succeeded);
        var ofA = await CurrentAsync(db, a, "CATEGORIES");
        var ofB = await CurrentAsync(db, b, "CATEGORIES");
        var (_, aChanged) = await MapCategoryAsync(db, tenantA, a, ofA.Id, "2");
        var (_, aRemoved) = await MapCategoryAsync(db, tenantA, a, ofA.Id, "3");
        var (_, bChanged) = await MapCategoryAsync(db, tenantB, b, ofB.Id, "2");
        var (_, bRemoved) = await MapCategoryAsync(db, tenantB, b, ofB.Id, "3");
        var stamps = await SharedStampsAsync(db, environment);
        async Task AUntouched()
        {
            Assert.Equal(stamps, await SharedStampsAsync(db, environment));
            Assert.Equal(ofA.Id, (await CurrentAsync(db, a, "CATEGORIES")).Id);
            foreach (var (mapping, name) in new[] { (aChanged, "Ev"), (aRemoved, "Spor") })
            {
                var now = await MappingAsync(db, tenantA.Id, mapping.Id, "CATEGORIES");
                Assert.Equal((ofA.Id, 1L), (now.SnapshotId, now.Version));
                Assert.Equal(name, await MappedNameAsync(db, now));
            }
            Assert.Equal(0, await OwnRowsAsync(db, tenantA.Id));
        }

        // B reads its list with 3 removed and 2 renamed: A still reads the store's version, so B keeps its list in its own rows.
        RemoteReferenceItem[] changed = [Category("1", "Giyim"), Category("2", "Ev ve Yaşam")];
        Assert.True((await ReadAsync(db, b, """{"resourceType":"CATEGORIES"}""", changed, StoreOnly)).Succeeded);
        await AUntouched();
        var nextB = await CurrentAsync(db, b, "CATEGORIES");
        Assert.Equal(["1", "2"], (await db.ReferenceItems.AsNoTracking().Where(x => x.TenantId == tenantB.Id && x.SnapshotId == nextB.Id).OrderBy(x => x.ExternalId).ToListAsync()).Select(x => x.ExternalId));
        Assert.Equal("Ev ve Yaşam", (await db.ReferenceEntriesOf(tenantB.Id).SingleAsync(x => x.SnapshotId == nextB.Id && x.ExternalId == "2")).Name);
        // B's own mappings keep the entries they were verified on (RETIRED-): never bound to the renamed entry without a check.
        foreach (var (mapping, name) in new[] { (bChanged, "Ev"), (bRemoved, "Spor") })
        {
            var now = await MappingAsync(db, tenantB.Id, mapping.Id, "CATEGORIES");
            Assert.NotEqual(nextB.Id, now.SnapshotId);
            Assert.Equal(name, await MappedNameAsync(db, now));
        }

        // B reads the removed entry back: its mapping returns to B's current list; the store still holds A's version.
        RemoteReferenceItem[] returned = [.. changed, Category("3", "Spor")];
        Assert.True((await ReadAsync(db, b, """{"resourceType":"CATEGORIES"}""", returned, StoreOnly)).Succeeded);
        await AUntouched();
        var thirdB = await CurrentAsync(db, b, "CATEGORIES");
        Assert.Equal(thirdB.Id, (await MappingAsync(db, tenantB.Id, bRemoved.Id, "CATEGORIES")).SnapshotId);
        Assert.NotEqual(thirdB.Id, (await MappingAsync(db, tenantB.Id, bChanged.Id, "CATEGORIES")).SnapshotId);
        // The store is never copied over from B either (the fill and the copy wait while A reads the store's version).
        Assert.Equal(SharedReferenceCopy.Kept, await new SharedReferenceStore(db, fixture.TimeProvider, null).CopyAsync(tenantB.Id, thirdB.Id, CancellationToken.None));
        await AUntouched();

        // A meets the newer list on its own read: now nobody else reads the old version, the store moves; A's renamed entry's mapping
        // keeps its entry, the returned one moves on.
        Assert.True((await ReadAsync(db, a, """{"resourceType":"CATEGORIES"}""", returned, StoreOnly)).Succeeded);
        var nextA = await CurrentAsync(db, a, "CATEGORIES");
        Assert.Equal(nextA.ContentHash, (await ListAsync(db, environment, "CATEGORIES")).ContentHash);
        Assert.Equal(nextA.Id, (await MappingAsync(db, tenantA.Id, aRemoved.Id, "CATEGORIES")).SnapshotId);
        var keptA = await MappingAsync(db, tenantA.Id, aChanged.Id, "CATEGORIES");
        Assert.NotEqual(nextA.Id, keptA.SnapshotId);
        Assert.Equal("Ev", await MappedNameAsync(db, keptA));
        // B's next read finds the store holding its list and drops its own rows of it.
        Assert.True((await ReadAsync(db, b, """{"resourceType":"CATEGORIES"}""", returned, StoreOnly)).Succeeded);
        Assert.Equal(0, await db.ReferenceItems.CountAsync(x => x.TenantId == tenantB.Id && x.SnapshotId == thirdB.Id));
        Assert.Equal(["1", "2", "3"], (await db.ReferenceEntriesOf(tenantB.Id).Where(x => x.SnapshotId == thirdB.Id).OrderBy(x => x.ExternalId).ToListAsync()).Select(x => x.ExternalId));
        await transaction.RollbackAsync();
    }

    // Brands: B's owner approves a shrink ("Küçülmeyi Onayla") of B's read. A still reads the store's 200 brands, so the approved read
    // goes into B's own rows only: A's list, its count in the picker and its brand mappings stay as they were.
    [PostgreSqlFact]
    public async Task D6_AnApprovedBrandShrinkOfOneConnection_LeavesTheOtherConnectionsListAndMappings()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantA, a) = await AddAsync(db, NewConnection("shared-ref-d6-shrink-a", PlatformCodes.Hepsiburada, environment));
        var (tenantB, b) = await AddAsync(db, NewConnection("shared-ref-d6-shrink-b", PlatformCodes.Hepsiburada, environment));
        var brands = Enumerable.Range(0, 200).Select(i => Brand($"H{i:D4}", $"Marka {i}")).ToList();
        Assert.True((await ReadAsync(db, a, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        Assert.True((await ReadAsync(db, b, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        var ofA = await CurrentAsync(db, a, "BRANDS");
        var ofB = await CurrentAsync(db, b, "BRANDS");
        Assert.Equal(ofA.ContentHash, ofB.ContentHash);
        Assert.Equal(0, await OwnRowsAsync(db, tenantB.Id));
        var aStaying = await MapBrandAsync(db, tenantA, a, ofA.Id, "H0005");
        var aVanishing = await MapBrandAsync(db, tenantA, a, ofA.Id, "H0150");
        var bStaying = await MapBrandAsync(db, tenantB, b, ofB.Id, "H0005");
        var bVanishing = await MapBrandAsync(db, tenantB, b, ofB.Id, "H0150");
        var stamps = await SharedStampsAsync(db, environment);

        var shrunk = brands.Take(10).ToList();
        Assert.Equal(ReferenceSyncService.BrandListShrankCode, (await ReadAsync(db, b, """{"resourceType":"BRANDS"}""", shrunk, StoreOnlyBrands(diff: true))).ErrorCode);
        Assert.True((await ApproveShrinkAsync(db, b)).Succeeded);
        Assert.True((await ReadAsync(db, b, """{"resourceType":"BRANDS"}""", shrunk, StoreOnlyBrands(diff: true))).Succeeded);

        // A: the store, its snapshot, its mappings and the picker are untouched.
        Assert.Equal(stamps, await SharedStampsAsync(db, environment));
        Assert.Equal(200, (await ListAsync(db, environment, "BRANDS")).ItemCount);
        Assert.Equal((ofA.Id, ofA.ContentHash), ((await CurrentAsync(db, a, "BRANDS")).Id, (await CurrentAsync(db, a, "BRANDS")).ContentHash));
        foreach (var mapping in new[] { aStaying, aVanishing })
        {
            var now = await MappingAsync(db, tenantA.Id, mapping.Id, "BRANDS");
            Assert.Equal((ofA.Id, 1L), (now.SnapshotId, now.Version));
            Assert.NotNull(await MappedNameAsync(db, now));
        }
        Assert.Equal(200, (await new ReferenceDataService(db, fixture.TimeProvider).BrandSummaryAsync(tenantA.Id, a.Id, CancellationToken.None)).Value!.ItemCount);
        Assert.Equal(0, await OwnRowsAsync(db, tenantA.Id));

        // B: its 10 brands in its own rows; its vanished brand's mapping keeps its entry (RETIRED-), the other stays on its list.
        var nextB = await CurrentAsync(db, b, "BRANDS");
        Assert.Equal(ofB.Id, nextB.Id);
        Assert.Equal(10, nextB.ItemCount);
        Assert.Equal(10, await db.ReferenceItems.CountAsync(x => x.TenantId == tenantB.Id && x.SnapshotId == nextB.Id));
        Assert.Equal(10, (await new ReferenceDataService(db, fixture.TimeProvider).BrandSummaryAsync(tenantB.Id, b.Id, CancellationToken.None)).Value!.ItemCount);
        Assert.Equal(nextB.Id, (await MappingAsync(db, tenantB.Id, bStaying.Id, "BRANDS")).SnapshotId);
        var retired = await MappingAsync(db, tenantB.Id, bVanishing.Id, "BRANDS");
        Assert.NotEqual(nextB.Id, retired.SnapshotId);
        Assert.Equal("Marka 150", await MappedNameAsync(db, retired));
        await transaction.RollbackAsync();
    }

    // The shrink rule on every path: a snapshot that keeps no rows of its own reads the store's 200 brands and is held against its count, so a
    // read of 10 is refused through the full copy (BrandDiffWrites off) and with the rollback setting as well, and the store stays.
    [PostgreSqlFact]
    public async Task D6_TheBrandShrinkRule_HoldsForARowlessSnapshot_OnTheFullCopyAndWithTheRollbackSetting()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-d6-shrink-all", PlatformCodes.Trendyol, environment));
        var brands = Enumerable.Range(0, 200).Select(i => Brand($"T{i:D4}", $"Marka {i}")).ToList();
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        Assert.Equal(0, await OwnRowsAsync(db, tenant.Id));
        var snapshot = await CurrentAsync(db, connection, "BRANDS");
        var stamps = await SharedStampsAsync(db, environment);

        foreach (var settings in new[] { StoreOnlyBrands(diff: false), Switches(brandDiff: true, connectionWrites: true), Switches(brandDiff: false, connectionWrites: true) })
        {
            var refused = await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", brands.Take(10).ToList(), settings);
            Assert.Equal(ReferenceSyncService.BrandListShrankCode, refused.ErrorCode);
            Assert.Equal(stamps, await SharedStampsAsync(db, environment));
            Assert.Equal(200, (await ListAsync(db, environment, "BRANDS")).ItemCount);
            var current = await CurrentAsync(db, connection, "BRANDS");
            Assert.Equal((snapshot.Id, snapshot.ContentHash, 200), (current.Id, current.ContentHash, current.ItemCount));
            Assert.Equal(0, await OwnRowsAsync(db, tenant.Id));
        }
        await transaction.RollbackAsync();
    }

    // The brand picker of a connection that keeps no rows of its list: when the store does not answer with its version, an error, never
    // an empty list that reads as "no brand matches".
    [PostgreSqlFact]
    public async Task D6_TheBrandPicker_ShowsAnError_WhenTheStoreCannotGiveARowlessSnapshotItsList()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-d6-picker", PlatformCodes.Trendyol, environment));
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", [Brand("K1", "Koton"), Brand("K2", "Kotonella")], StoreOnlyBrands(diff: true))).Succeeded);
        var service = new ReferenceDataService(db, fixture.TimeProvider);
        Assert.Equal(["K1", "K2"], (await service.SearchBrandsAsync(tenant.Id, connection.Id, "kot", 10, CancellationToken.None)).Value!.Items.Select(x => x.ExternalId));

        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE integration.shared_reference_lists SET "ContentHash" = 'ANOTHER' WHERE "Environment" = {environment}""");
        foreach (var result in new[]
        {
            await service.SearchBrandsAsync(tenant.Id, connection.Id, "kot", 10, CancellationToken.None),
            await service.BrandSummaryAsync(tenant.Id, connection.Id, CancellationToken.None),
            await service.LookupBrandsAsync(tenant.Id, connection.Id, ["K1"], CancellationToken.None),
        })
        {
            Assert.False(result.Succeeded);
            Assert.Equal(("REFERENCE_LIST_UNAVAILABLE", 503), (result.Error!.Code, result.Error.Status));
        }
        await transaction.RollbackAsync();
    }

    // Two reads of one brand list at once: the list row changed between this read's load and its lock (another read committed), so this
    // read changes nothing and is compared again on its next attempt (REFERENCE_LIST_MOVED).
    [PostgreSqlFact]
    public async Task D6_ABrandListThatMovedWhileTheReadRan_IsLeftAsTheOtherReadWroteIt()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-d6-moved", PlatformCodes.Trendyol, environment));
        var brands = Enumerable.Range(0, 100).Select(i => Brand($"M{i:D4}", $"Marka {i}")).ToList();
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        var snapshot = await CurrentAsync(db, connection, "BRANDS");
        var stamps = await StampMapAsync(db, environment);

        // The other read's commit, as the list row shows it: a new hash while this read streams its pages.
        var next = brands.Select(x => x.ExternalId == "M0004" ? Brand("M0004", "Yeni Ad") : x).ToList();
        var port = new MovingPort(next, () => db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE integration.shared_reference_lists SET "ContentHash" = 'MOVED' WHERE "Environment" = {environment} AND "ResourceType" = 'BRANDS'"""));
        var moved = await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", port, StoreOnlyBrands(diff: true));
        Assert.False(moved.Succeeded);
        Assert.Equal(ReferenceSyncService.BrandListMovedCode, moved.ErrorCode);
        Assert.Equal(stamps, await StampMapAsync(db, environment));
        Assert.Equal("MOVED", (await ListAsync(db, environment, "BRANDS")).ContentHash);
        Assert.Equal(snapshot.ContentHash, (await CurrentAsync(db, connection, "BRANDS")).ContentHash);
        Assert.Equal(0, await OwnRowsAsync(db, tenant.Id));
        await transaction.RollbackAsync();
    }

    // The store path with one connection: an approved shrink changes the store's list in place (the vanished brand's mapping keeps its
    // entry in a RETIRED- list), and a later read that brings the brand back moves that mapping to the current list again.
    [PostgreSqlFact]
    public async Task D6_AnApprovedShrinkOnTheStorePath_ThenTheRetiredBrandMappingComesBack()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-d6-approved", PlatformCodes.Pazarama, environment));
        var brands = Enumerable.Range(0, 200).Select(i => Brand($"Z{i:D4}", $"Marka {i}")).ToList();
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        var snapshot = await CurrentAsync(db, connection, "BRANDS");
        var staying = await MapBrandAsync(db, tenant, connection, snapshot.Id, "Z0005");
        var vanishing = await MapBrandAsync(db, tenant, connection, snapshot.Id, "Z0150");

        var shrunk = brands.Take(10).ToList();
        Assert.Equal(ReferenceSyncService.BrandListShrankCode, (await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", shrunk, StoreOnlyBrands(diff: true))).ErrorCode);
        Assert.True((await ApproveShrinkAsync(db, connection)).Succeeded);
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", shrunk, StoreOnlyBrands(diff: true))).Succeeded);
        Assert.Equal(10, (await ListAsync(db, environment, "BRANDS")).ItemCount);
        Assert.Equal(["Z0000", "Z0001", "Z0002", "Z0003", "Z0004", "Z0005", "Z0006", "Z0007", "Z0008", "Z0009"], (await SharedRowsAsync(db, environment, "BRANDS")).Select(x => x.ExternalId));
        var current = await CurrentAsync(db, connection, "BRANDS");
        Assert.Equal((snapshot.Id, 10), (current.Id, current.ItemCount));
        Assert.Equal(current.ContentHash, (await ListAsync(db, environment, "BRANDS")).ContentHash);
        Assert.Equal(snapshot.Id, (await MappingAsync(db, tenant.Id, staying.Id, "BRANDS")).SnapshotId);
        var retired = await MappingAsync(db, tenant.Id, vanishing.Id, "BRANDS");
        Assert.StartsWith(ReferenceSyncService.RetiredSnapshotPrefix, (await db.ReferenceSnapshots.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == retired.SnapshotId)).ContentHash, StringComparison.Ordinal);
        Assert.Equal("Marka 150", await MappedNameAsync(db, retired));
        // The approval is used up.
        Assert.False(ReferenceSyncService.IsLiveShrinkApproval(await db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == tenant.Id && x.DedupeKey == ReferenceSyncService.BrandListShrankIssueKey(connection.Id)).SingleAsync(), fixture.TimeProvider.GetUtcNow()));

        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        Assert.Equal(200, (await ListAsync(db, environment, "BRANDS")).ItemCount);
        Assert.Equal(snapshot.Id, (await MappingAsync(db, tenant.Id, vanishing.Id, "BRANDS")).SnapshotId);
        Assert.Equal("Marka 150", await MappedNameAsync(db, await MappingAsync(db, tenant.Id, vanishing.Id, "BRANDS")));
        await transaction.RollbackAsync();
    }

    // The store keeps a list's order: an entry inserted before the others moves their SortOrder (the mapping screens list by it), on the
    // store path, through the rollback setting's copy and through the brand full copy.
    [PostgreSqlFact]
    public async Task D6_TheStoreKeepsTheListsOrder_WhenAnEntryIsInsertedBeforeTheOthers()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        SortRow[] expected = [new("A", 0), new("B", 1), new("C", 2)];
        foreach (var settings in new[] { StoreOnly, Switches(connectionWrites: true) })
        {
            var environment = NewEnvironment();
            var (_, connection) = await AddAsync(db, NewConnection("shared-ref-d6-order", PlatformCodes.N11, environment));
            Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", [Category("B", "Bebek"), Category("C", "Çocuk")], settings)).Succeeded);
            Assert.Equal([new SortRow("B", 0), new SortRow("C", 1)], await SortOrdersAsync(db, environment, "CATEGORIES"));
            Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", [Category("A", "Anne"), Category("B", "Bebek"), Category("C", "Çocuk")], settings)).Succeeded);
            Assert.Equal(expected, await SortOrdersAsync(db, environment, "CATEGORIES"));
        }
        var brandEnvironment = NewEnvironment();
        var (_, brandConnection) = await AddAsync(db, NewConnection("shared-ref-d6-order-brand", PlatformCodes.N11, brandEnvironment));
        Assert.True((await ReadAsync(db, brandConnection, """{"resourceType":"BRANDS"}""", [Brand("B", "Bebek"), Brand("C", "Çocuk")], StoreOnlyBrands(diff: false))).Succeeded);
        Assert.True((await ReadAsync(db, brandConnection, """{"resourceType":"BRANDS"}""", [Brand("A", "Anne"), Brand("B", "Bebek"), Brand("C", "Çocuk")], StoreOnlyBrands(diff: false))).Succeeded);
        Assert.Equal(expected, await SortOrdersAsync(db, brandEnvironment, "BRANDS"));
        await transaction.RollbackAsync();
    }

    // The shrink rule against the store's own count: the store holds 200 brands nobody else reads (its reader is gone). A connection with
    // no list of its own yet reads 10 and is refused on every path (the full copy, the rollback setting with the diff on and off, the store
    // path): its first list is the store's. A connection whose own rows hold 10 of them reads its 10 again: its own list did not shrink, so the
    // read is taken on every path without asking the owner, and only the store, which would shrink, does not take it.
    [PostgreSqlFact]
    public async Task D6_TheBrandShrinkRule_HoldsAgainstTheStoresCount_ForAConnectionWithoutAList_AndSkipsOnlyTheStoreForAnUnshrunkOwnList()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenantA, a) = await AddAsync(db, NewConnection("shared-ref-d6-store-count-a", PlatformCodes.Trendyol, environment));
        var brands = Enumerable.Range(0, 200).Select(i => Brand($"S{i:D4}", $"Marka {i}")).ToList();
        Assert.True((await ReadAsync(db, a, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM integration.reference_snapshots WHERE "TenantId" = {tenantA.Id}""");
        var stamps = await SharedStampsAsync(db, environment);
        var (tenantB, b) = await AddAsync(db, NewConnection("shared-ref-d6-store-count-b", PlatformCodes.Trendyol, environment));
        var cut = brands.Take(10).ToList();
        IConfiguration[] everyPath = [StoreOnlyBrands(diff: false), StoreOnlyBrands(diff: true), Switches(brandDiff: true, connectionWrites: true), Switches(brandDiff: false, connectionWrites: true)];

        foreach (var settings in everyPath)
        {
            Assert.Equal(ReferenceSyncService.BrandListShrankCode, (await ReadAsync(db, b, """{"resourceType":"BRANDS"}""", cut, settings)).ErrorCode);
            Assert.Equal(stamps, await SharedStampsAsync(db, environment));
            Assert.Equal(200, (await ListAsync(db, environment, "BRANDS")).ItemCount);
            Assert.False(await db.ReferenceSnapshots.AnyAsync(x => x.TenantId == tenantB.Id && x.IsCurrent));
            Assert.Equal(0, await OwnRowsAsync(db, tenantB.Id));
        }

        // C keeps its own rows (the rollback setting) and they hold 10 brands; the store holds 200.
        var (tenantC, c) = await AddAsync(db, NewConnection("shared-ref-d6-store-count-c", PlatformCodes.Trendyol, environment));
        Assert.True((await ReadAsync(db, c, """{"resourceType":"BRANDS"}""", brands, Switches(brandDiff: true, connectionWrites: true))).Succeeded);
        var ofC = await CurrentAsync(db, c, "BRANDS");
        await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM integration.reference_items WHERE "TenantId" = {tenantC.Id} AND "SnapshotId" = {ofC.Id} AND "SortOrder" >= 10""");
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE integration.reference_snapshots SET "ItemCount" = 10, "ContentHash" = 'OWN-10' WHERE "TenantId" = {tenantC.Id} AND "Id" = {ofC.Id}""");
        foreach (var settings in everyPath)
        {
            Assert.True((await ReadAsync(db, c, """{"resourceType":"BRANDS"}""", cut, settings)).Succeeded);
            Assert.Equal(stamps, await SharedStampsAsync(db, environment));
            Assert.Equal(10, await db.ReferenceItems.CountAsync(x => x.TenantId == tenantC.Id && x.SnapshotId == ofC.Id));
            Assert.Equal(ofC.Id, (await CurrentAsync(db, c, "BRANDS")).Id);
            Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == tenantC.Id && x.DedupeKey == ReferenceSyncService.BrandListShrankIssueKey(c.Id)));
        }
        await transaction.RollbackAsync();
    }

    // The rollback setting on a brand list that keeps no rows (read after D6): a read that drops a mapped brand keeps that mapping's entry in a
    // RETIRED- list before the copy moves the store (it would otherwise point at nothing), the other mapping follows the new list; and a list
    // read again unchanged gets its rows back on the same snapshot, the store untouched.
    [PostgreSqlFact]
    public async Task D6_TheRollbackSetting_OnARowlessBrandList_KeepsAVanishedMappingsEntry_AndGivesAnUnchangedListItsRowsBack()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var rollback = Switches(brandDiff: true, connectionWrites: true);
        var brands = Enumerable.Range(0, 200).Select(i => Brand($"R{i:D4}", $"Marka {i}")).ToList();

        var environment = NewEnvironment();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-d6-brand-back", PlatformCodes.Trendyol, environment));
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        var rowless = await CurrentAsync(db, connection, "BRANDS");
        Assert.Equal(0, await OwnRowsAsync(db, tenant.Id));
        var staying = await MapBrandAsync(db, tenant, connection, rowless.Id, "R0002");
        var vanishing = await MapBrandAsync(db, tenant, connection, rowless.Id, "R0003");
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", brands.Where(x => x.ExternalId != "R0003").ToList(), rollback)).Succeeded);
        var current = await CurrentAsync(db, connection, "BRANDS");
        Assert.Equal(199, await db.ReferenceItems.CountAsync(x => x.TenantId == tenant.Id && x.SnapshotId == current.Id));
        Assert.Equal((current.ContentHash, 199), ((await ListAsync(db, environment, "BRANDS")).ContentHash, (await ListAsync(db, environment, "BRANDS")).ItemCount));
        Assert.Equal(current.Id, (await MappingAsync(db, tenant.Id, staying.Id, "BRANDS")).SnapshotId);
        var retired = await MappingAsync(db, tenant.Id, vanishing.Id, "BRANDS");
        Assert.StartsWith(ReferenceSyncService.RetiredSnapshotPrefix, (await db.ReferenceSnapshots.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == retired.SnapshotId)).ContentHash, StringComparison.Ordinal);
        Assert.Equal("Marka 3", await MappedNameAsync(db, retired));

        var unchangedEnvironment = NewEnvironment();
        var (unchangedTenant, unchanged) = await AddAsync(db, NewConnection("shared-ref-d6-brand-same", PlatformCodes.Trendyol, unchangedEnvironment));
        Assert.True((await ReadAsync(db, unchanged, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        var before = await CurrentAsync(db, unchanged, "BRANDS");
        var stamps = await SharedStampsAsync(db, unchangedEnvironment);
        Assert.True((await ReadAsync(db, unchanged, """{"resourceType":"BRANDS"}""", brands, rollback)).Succeeded);
        var after = await CurrentAsync(db, unchanged, "BRANDS");
        Assert.Equal((before.Id, before.ContentHash, 200), (after.Id, after.ContentHash, after.ItemCount));
        Assert.Equal(200, await db.ReferenceItems.CountAsync(x => x.TenantId == unchangedTenant.Id && x.SnapshotId == after.Id));
        Assert.Equal(1, await db.ReferenceSnapshots.CountAsync(x => x.TenantId == unchangedTenant.Id));
        Assert.Equal(stamps, await SharedStampsAsync(db, unchangedEnvironment));
        await transaction.RollbackAsync();
    }

    // A port whose first page runs the given change first (another read's commit while this one streams).
    private sealed class MovingPort(IReadOnlyList<RemoteReferenceItem> items, Func<Task> change) : IReferenceDataPort
    {
        private Func<Task>? pending = change;

        public async Task<AdapterResult<AdapterPageResult<RemoteReferenceItem>>> ReadAsync(AdapterContext context, ReferenceResource resource, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref pending, null) is { } run) await run();
            return await new ListPort(items).ReadAsync(context, resource, page, cancellationToken);
        }
    }
}
