using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-010 D6 (20 Dec 2026): a read of a shared list writes it into the store only (SharedReferenceWriter); the connection keeps its
// snapshot row. Each test runs in a rolled-back transaction on an environment name of its own, like the rest of the class.
public sealed partial class SharedReferenceStorePostgreSqlTests
{
    private static readonly IConfiguration StoreOnly = Switches(connectionWrites: false);

    private static IConfiguration StoreOnlyBrands(bool diff) => Switches(brandDiff: diff, connectionWrites: false);

    private async Task<JobExecutionResult> ReadAsync(AppDbContext db, PlatformConnection connection, string payload, IReadOnlyList<RemoteReferenceItem> items, IConfiguration configuration)
    {
        var processor = new MarketplaceJobProcessor(db, null!, new ListPort(items), null!, null!, null!, null!, null!, null!, null!, null!, configuration, fixture.TimeProvider);
        var result = await processor.ProcessAsync(connection.TenantId, connection.Id, MarketplaceJobTypes.ReferenceSync, payload, "shared-reference-d6", CancellationToken.None);
        db.ChangeTracker.Clear();
        return result;
    }

    internal sealed record Stamp(string ExternalId, string Value);

    // Each shared entry of the environment's lists by its id: (xmin, ctid) equal before and after means the entry was not written.
    private static async Task<Dictionary<string, string>> StampMapAsync(AppDbContext db, string environment) =>
        (await db.Database.SqlQuery<Stamp>($"""
            SELECT i."ExternalId", i.xmin::text || '/' || i.ctid::text AS "Value"
            FROM integration.shared_reference_items i JOIN integration.shared_reference_lists l ON l."Id" = i."ListId" WHERE l."Environment" = {environment}
            """).ToListAsync()).ToDictionary(x => x.ExternalId, x => x.Value, StringComparer.Ordinal);

    private static Task<int> OwnRowsAsync(AppDbContext db, Guid tenantId) => db.ReferenceItems.CountAsync(x => x.TenantId == tenantId);

    private static Task<ReferenceSnapshot> CurrentAsync(AppDbContext db, PlatformConnection connection, string resourceType, string scope = "") =>
        db.ReferenceSnapshots.AsNoTracking().SingleAsync(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && x.ResourceType == resourceType && x.ScopeExternalId == scope && x.IsCurrent);

    private static async Task<SharedReferenceList> ListAsync(AppDbContext db, string environment, string resourceType, string scope = "") =>
        (await SharedListsAsync(db, environment)).Single(x => x.ResourceType == resourceType && x.ScopeExternalId == scope);

    private async Task<(Category Local, CategoryMapping Mapping)> MapCategoryAsync(AppDbContext db, Tenant tenant, PlatformConnection connection, Guid snapshotId, string externalId)
    {
        var local = new Category { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = $"Yerel {externalId}", NormalizedName = $"YEREL {externalId}", Path = $"Yerel {externalId}", IsLeaf = true, IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var mapping = new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshotId, LocalId = local.Id, ExternalId = externalId, Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 };
        db.Categories.Add(local);
        db.CategoryMappings.Add(mapping);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (local, mapping);
    }

    private async Task<BrandMapping> MapBrandAsync(AppDbContext db, Tenant tenant, PlatformConnection connection, Guid snapshotId, string externalId)
    {
        var local = new Brand { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = $"Yerel {externalId}", NormalizedName = $"YEREL {externalId}", IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var mapping = new BrandMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshotId, LocalId = local.Id, ExternalId = externalId, Status = "VERIFIED", VerifiedAt = fixture.Now, Version = 1 };
        db.Brands.Add(local);
        db.BrandMappings.Add(mapping);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return mapping;
    }

    [PostgreSqlFact]
    public async Task D6_ACategoryReadWritesTheStoreOnly_AChangedOneOnlyItsDifference_AndTheMappingsFollowTheirEntries()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-d6-tree", PlatformCodes.Trendyol, environment));
        RemoteReferenceItem[] first = [Category("1", "Giyim", leaf: false), Category("11", "Elbise", "1"), Category("12", "Gömlek", "1")];
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", first, StoreOnly)).Succeeded);

        // No row on the connection; its snapshot names the store's list, which holds the read.
        Assert.Equal(0, await OwnRowsAsync(db, tenant.Id));
        var snapshot = await CurrentAsync(db, connection, "CATEGORIES");
        var list = await ListAsync(db, environment, "CATEGORIES");
        Assert.Equal((snapshot.ContentHash, 3, 3), (list.ContentHash, list.ItemCount, snapshot.ItemCount));
        Assert.Equal(["1", "11", "12"], (await SharedRowsAsync(db, environment, "CATEGORIES")).Select(x => x.ExternalId));
        Assert.Equal(["1", "11", "12"], (await db.ReferenceEntriesOf(tenant.Id).Where(x => x.SnapshotId == snapshot.Id).OrderBy(x => x.ExternalId).ToListAsync()).Select(x => x.ExternalId));
        var verified = Assert.Single(await SharedReferenceVerifier.VerifyAsync(db, CancellationToken.None, tenant.Id));
        Assert.Equal(SharedReferenceVerifier.Outcome.StoreOnly, verified.Outcome);

        var (_, kept) = await MapCategoryAsync(db, tenant, connection, snapshot.Id, "11");
        var (_, gone) = await MapCategoryAsync(db, tenant, connection, snapshot.Id, "12");
        var stamps = await SharedStampsAsync(db, environment);

        // The same list again writes nothing.
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", first, StoreOnly)).Succeeded);
        Assert.Equal(stamps, await SharedStampsAsync(db, environment));

        // One gone, one new: only those entries change; the untouched ones keep their rows.
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", [first[0], first[1], Category("13", "Etek", "1")], StoreOnly)).Succeeded);
        var after = (await SharedStampsAsync(db, environment)).Split(',');
        foreach (var untouched in new[] { "1:", "11:" })
            Assert.Equal(stamps.Split(',').Single(x => x.StartsWith(untouched, StringComparison.Ordinal)), after.Single(x => x.StartsWith(untouched, StringComparison.Ordinal)));
        Assert.Equal(["1", "11", "13"], (await SharedRowsAsync(db, environment, "CATEGORIES")).Select(x => x.ExternalId));
        var next = await CurrentAsync(db, connection, "CATEGORIES");
        Assert.NotEqual(snapshot.Id, next.Id);
        Assert.Equal(next.ContentHash, (await ListAsync(db, environment, "CATEGORIES")).ContentHash);
        // The mapping whose entry stayed moves to the new list (read before the store changed).
        Assert.Equal(next.Id, (await db.CategoryMappings.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == kept.Id)).SnapshotId);
        // The one whose entry went keeps it in a not-current RETIRED- list of the connection's own rows: its earlier list kept no rows,
        // so without it the mapping would point at nothing.
        var retired = (await db.CategoryMappings.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == gone.Id)).SnapshotId;
        var archive = await db.ReferenceSnapshots.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == retired);
        Assert.StartsWith(ReferenceSyncService.RetiredSnapshotPrefix, archive.ContentHash, StringComparison.Ordinal);
        Assert.False(archive.IsCurrent);
        var previous = Assert.Single(await db.ReferenceEntriesOf(tenant.Id).Where(x => x.SnapshotId == archive.Id).ToListAsync());
        Assert.Equal(("12", "Gömlek", "1"), (previous.ExternalId, previous.Name, previous.ParentExternalId));
        Assert.Equal(1, await OwnRowsAsync(db, tenant.Id));
        Assert.Equal(["1", "11", "13"], (await SharedRowsAsync(db, environment, "CATEGORIES")).Select(x => x.ExternalId));

        // A read that brings the entry back moves the retired mapping to the current list again.
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", [.. first, Category("13", "Etek", "1")], StoreOnly)).Succeeded);
        var third = await CurrentAsync(db, connection, "CATEGORIES");
        Assert.Equal(third.Id, (await db.CategoryMappings.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == gone.Id)).SnapshotId);
        Assert.Equal(third.Id, (await db.CategoryMappings.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == kept.Id)).SnapshotId);

        // A field list is a list of its own, keyed by its category, written to the store only as well; so is a value list.
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORY_ATTRIBUTES","parentExternalId":"11"}""",
            [new("CATEGORY_ATTRIBUTES", "beden", "11", "Beden", "Beden", 0, true, true, "{}", true, false, false)], StoreOnly)).Succeeded);
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"ATTRIBUTE_VALUES","parentExternalId":"11/beden"}""",
            [new("ATTRIBUTE_VALUES", "m", "11/beden", "M", "M", 0, true, true, "{}"), new("ATTRIBUTE_VALUES", "l", "11/beden", "L", "L", 0, true, true, "{}")], StoreOnly)).Succeeded);
        Assert.False(await db.ReferenceItems.AnyAsync(x => x.TenantId == tenant.Id && x.ResourceType != "CATEGORIES"));
        Assert.Equal("Beden", Assert.Single(await db.ReferenceEntriesOf(tenant.Id).Where(x => x.ResourceType == "CATEGORY_ATTRIBUTES").ToListAsync()).Name);
        Assert.Equal(["l", "m"], (await db.ReferenceEntriesOf(tenant.Id).Where(x => x.ResourceType == "ATTRIBUTE_VALUES").OrderBy(x => x.ExternalId).ToListAsync()).Select(x => x.ExternalId));
        Assert.Equal(["l", "m"], (await SharedRowsAsync(db, environment, "ATTRIBUTE_VALUES", "11/beden")).Select(x => x.ExternalId));
        await transaction.RollbackAsync();
    }

    // Shopify's categories are the store's own product types: with D6 on they stay the connection's rows and never reach the store.
    [PostgreSqlFact]
    public async Task D6_AShopifyListStaysTheConnectionsOwnRows()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-d6-shopify", PlatformCodes.Shopify, environment));
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", [Category("Elbise", "Elbise"), Category("Gömlek", "Gömlek")], StoreOnly)).Succeeded);
        Assert.Equal(2, await OwnRowsAsync(db, tenant.Id));
        Assert.Empty(await SharedListsAsync(db, environment));
        var snapshot = await CurrentAsync(db, connection, "CATEGORIES");
        Assert.Equal((await db.ReferenceItems.AsNoTracking().Where(x => x.TenantId == tenant.Id).OrderBy(x => x.ExternalId).Select(x => x.Id).ToListAsync()),
            (await db.ReferenceEntriesOf(tenant.Id).Where(x => x.SnapshotId == snapshot.Id).OrderBy(x => x.ExternalId).Select(x => x.Id).ToListAsync()));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task D6_TheRollbackSetting_WritesTheConnectionsRowsAsBefore_AndCopiesThem()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-d6-back", PlatformCodes.N11, environment));
        RemoteReferenceItem[] first = [Category("5", "Ayakkabı"), Category("6", "Çanta")];
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", first, StoreOnly)).Succeeded);
        Assert.Equal(0, await OwnRowsAsync(db, tenant.Id));

        // The setting turned on after D6 ran: the same list again keeps its rowless snapshot, which still reads the store (never empty).
        var back = Switches(connectionWrites: true);
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", first, back)).Succeeded);
        Assert.Equal(0, await OwnRowsAsync(db, tenant.Id));
        Assert.Equal(["5", "6"], (await db.ReferenceEntriesOf(tenant.Id).OrderBy(x => x.ExternalId).ToListAsync()).Select(x => x.ExternalId));

        // A changed list is written into the connection's rows as before D6 and copied into the store.
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", [.. first, Category("7", "Cüzdan")], back)).Succeeded);
        var current = await CurrentAsync(db, connection, "CATEGORIES");
        Assert.Equal(3, await db.ReferenceItems.CountAsync(x => x.TenantId == tenant.Id && x.SnapshotId == current.Id));
        Assert.Equal((current.ContentHash, 3), ((await ListAsync(db, environment, "CATEGORIES")).ContentHash, (await ListAsync(db, environment, "CATEGORIES")).ItemCount));
        Assert.Equal(SharedReferenceVerifier.Outcome.Equal, Assert.Single(await SharedReferenceVerifier.VerifyAsync(db, CancellationToken.None, tenant.Id)).Outcome);
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task D6_TheBrandListIsStoredWholeFirst_ThenChangedInPlaceInTheStore_AndAVanishedMappedBrandKeepsItsEntryInARetiredList()
    {
        var environment = NewEnvironment();
        var twin = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-d6-brand", PlatformCodes.Pazarama, environment));
        // The same lists through the connection's rows (the rollback setting), to hold the content hashes against.
        var (twinTenant, twinConnection) = await AddAsync(db, NewConnection("shared-ref-d6-twin", PlatformCodes.Pazarama, twin));
        var brands = Enumerable.Range(0, 250).Select(i => Brand($"B{i:D4}", $"Marka {i}")).ToList();

        // The first list of the marketplace: staged on the connection, copied into the store, the staging rows gone.
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        Assert.True((await ReadAsync(db, twinConnection, """{"resourceType":"BRANDS"}""", brands, Switches(connectionWrites: true))).Succeeded);
        Assert.Equal(0, await OwnRowsAsync(db, tenant.Id));
        Assert.False(await db.ReferenceSnapshots.AnyAsync(x => x.TenantId == tenant.Id && x.ContentHash.StartsWith("PENDING-")));
        var snapshot = await CurrentAsync(db, connection, "BRANDS");
        Assert.Equal((await CurrentAsync(db, twinConnection, "BRANDS")).ContentHash, snapshot.ContentHash);
        Assert.Equal((snapshot.ContentHash, 250), ((await ListAsync(db, environment, "BRANDS")).ContentHash, (await ListAsync(db, environment, "BRANDS")).ItemCount));

        var vanishing = await MapBrandAsync(db, tenant, connection, snapshot.Id, "B0007");
        var staying = await MapBrandAsync(db, tenant, connection, snapshot.Id, "B0010");
        var stamps = await StampMapAsync(db, environment);

        // Read again with one renamed, one gone, one new: the diff path changes the store's list in place, exactly those entries.
        var next = brands.Where(x => x.ExternalId != "B0007").Select(x => x.ExternalId == "B0003" ? Brand("B0003", "Yeni Ad") : x).Append(Brand("B9999", "Eklenen")).ToList();
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", next, StoreOnlyBrands(diff: true))).Succeeded);
        Assert.True((await ReadAsync(db, twinConnection, """{"resourceType":"BRANDS"}""", next, Switches(connectionWrites: true))).Succeeded);
        var after = await StampMapAsync(db, environment);
        var rewritten = stamps.Where(x => after.TryGetValue(x.Key, out var now) && now != x.Value).Select(x => x.Key).ToList();
        Assert.Equal(["B0003"], rewritten);
        Assert.False(after.ContainsKey("B0007"));
        Assert.True(after.ContainsKey("B9999"));
        // In place: the connection's snapshot is the same row; its hash is the one the connection's own rows give for the same list.
        var current = await CurrentAsync(db, connection, "BRANDS");
        Assert.Equal(snapshot.Id, current.Id);
        Assert.Equal((await CurrentAsync(db, twinConnection, "BRANDS")).ContentHash, current.ContentHash);
        Assert.Equal((current.ContentHash, 250), ((await ListAsync(db, environment, "BRANDS")).ContentHash, (await ListAsync(db, environment, "BRANDS")).ItemCount));

        // The vanished brand's mapping keeps its entry in a RETIRED- list of the connection's own rows; the other mapping stays.
        var retired = await db.BrandMappings.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == vanishing.Id);
        Assert.NotEqual(snapshot.Id, retired.SnapshotId);
        var archive = await db.ReferenceSnapshots.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == retired.SnapshotId);
        Assert.StartsWith(ReferenceSyncService.RetiredSnapshotPrefix, archive.ContentHash, StringComparison.Ordinal);
        Assert.Equal("Marka 7", Assert.Single(await db.ReferenceEntriesOf(tenant.Id).Where(x => x.SnapshotId == archive.Id).ToListAsync()).Name);
        Assert.Equal(snapshot.Id, (await db.BrandMappings.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Id == staying.Id)).SnapshotId);
        Assert.Equal(1, await OwnRowsAsync(db, tenant.Id));
        _ = twinTenant;
        await transaction.RollbackAsync();
    }

    // Kuyruk Faz 1B's property kept on the store: a large list read again with a few changes writes those changes and nothing else.
    [PostgreSqlFact]
    public async Task D6_ALargeBrandListReadAgainWritesOnlyItsFewChangesInTheStore()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-d6-large", PlatformCodes.Trendyol, environment));
        var brands = Enumerable.Range(0, 20_000).Select(i => Brand($"L{i:D6}", $"Büyük Marka {i}")).ToList();
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        var list = await ListAsync(db, environment, "BRANDS");
        Assert.Equal(20_000, list.ItemCount);
        var stamps = await StampMapAsync(db, environment);

        var next = brands.Select(x => x.ExternalId is "L000100" or "L015000" ? Brand(x.ExternalId, x.Name + " Yeni") : x).ToList();
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", next, StoreOnlyBrands(diff: true))).Succeeded);
        var changed = (await StampMapAsync(db, environment)).Where(x => stamps[x.Key] != x.Value).Select(x => x.Key).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["L000100", "L015000"], changed);
        Assert.Equal(0, await OwnRowsAsync(db, tenant.Id));
        Assert.Equal(20_000, (await ListAsync(db, environment, "BRANDS")).ItemCount);
        await transaction.RollbackAsync();
    }

    // A brand list read before D6 keeps its own rows until D7 removes them: the in-place difference of a D6 read keeps them equal to the
    // store's list (the same hash names both), so the brand picker with Reads off and the verifier never meet a stale list.
    [PostgreSqlFact]
    public async Task D6_ABrandListReadBeforeD6_KeepsItsOwnRowsEqualToTheStoresList()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-d6-before", PlatformCodes.Trendyol, environment));
        var brands = Enumerable.Range(0, 120).Select(i => Brand($"P{i:D4}", $"Marka {i}")).ToList();
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, Switches(connectionWrites: true))).Succeeded);
        Assert.Equal(120, await OwnRowsAsync(db, tenant.Id));

        var next = brands.Where(x => x.ExternalId != "P0005").Select(x => x.ExternalId == "P0009" ? Brand("P0009", "Yeni Ad") : x).Append(Brand("P9999", "Eklenen")).ToList();
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"BRANDS"}""", next, StoreOnlyBrands(diff: true))).Succeeded);
        var snapshot = await CurrentAsync(db, connection, "BRANDS");
        var list = await ListAsync(db, environment, "BRANDS");
        Assert.Equal((snapshot.ContentHash, 120), (list.ContentHash, list.ItemCount));
        var own = await db.ReferenceItems.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.SnapshotId == snapshot.Id).OrderBy(x => x.ExternalId)
            .Select(x => new SharedRow(x.ExternalId, x.ParentExternalId, x.Name, x.NormalizedName, x.PayloadHash)).ToListAsync();
        Assert.Equal(await SharedRowsAsync(db, environment, "BRANDS"), own);
        Assert.Contains(own, x => x is { ExternalId: "P0009", Name: "Yeni Ad" });
        Assert.DoesNotContain(own, x => x.ExternalId == "P0005");
        Assert.Equal(SharedReferenceVerifier.Outcome.Equal, Assert.Single(await SharedReferenceVerifier.VerifyAsync(db, CancellationToken.None, tenant.Id)).Outcome);
        await transaction.RollbackAsync();
    }

    // Two connections of one marketplace share the list: the later read is the store's list; the other connection reads it too and is
    // never left empty, its snapshot is never copied over the store, and a part of a list read by one never removes the rest.
    [PostgreSqlFact]
    public async Task D6_TwoConnectionsShareTheList_OnesReadNeverEmptiesTheOthers_AndAShrunkReadChangesNothing()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (first, a) = await AddAsync(db, NewConnection("shared-ref-d6-a", PlatformCodes.Hepsiburada, environment));
        var (second, b) = await AddAsync(db, NewConnection("shared-ref-d6-b", PlatformCodes.Hepsiburada, environment));
        Assert.True((await ReadAsync(db, a, """{"resourceType":"CATEGORIES"}""", [Category("1", "Giyim"), Category("2", "Ev")], StoreOnly)).Succeeded);
        RemoteReferenceItem[] newer = [Category("1", "Giyim"), Category("2", "Ev ve Yaşam"), Category("3", "Spor")];
        Assert.True((await ReadAsync(db, b, """{"resourceType":"CATEGORIES"}""", newer, StoreOnly)).Succeeded);

        // A's snapshot still names the older list; it is current and keeps no rows, so A reads the store's list (the newer one).
        var ofA = await CurrentAsync(db, a, "CATEGORIES");
        Assert.NotEqual(ofA.ContentHash, (await ListAsync(db, environment, "CATEGORIES")).ContentHash);
        Assert.Equal(["1", "2", "3"], (await db.ReferenceEntriesOf(first.Id).Where(x => x.SnapshotId == ofA.Id).OrderBy(x => x.ExternalId).ToListAsync()).Select(x => x.ExternalId));
        Assert.NotNull(await SharedReferenceReads.ListForAsync(db, first.Id, a.Id, "CATEGORIES", "", ofA.ContentHash, ofA.ItemCount, CancellationToken.None, ofA.Id));
        // Neither the fill nor a copy ever takes A's rowless snapshot over the store.
        var stamps = await SharedStampsAsync(db, environment);
        Assert.Empty(await SharedReferenceBackfill.CandidatesAsync(db, CancellationToken.None, first.Id));
        Assert.Equal(SharedReferenceCopy.Skipped, await new SharedReferenceStore(db, fixture.TimeProvider, null).CopyAsync(first.Id, ofA.Id, CancellationToken.None));
        Assert.Equal(stamps, await SharedStampsAsync(db, environment));

        // A reads the newer list: nothing is written to the store, A's snapshot now names it.
        Assert.True((await ReadAsync(db, a, """{"resourceType":"CATEGORIES"}""", newer, StoreOnly)).Succeeded);
        Assert.Equal(stamps, await SharedStampsAsync(db, environment));
        Assert.Equal((await ListAsync(db, environment, "CATEGORIES")).ContentHash, (await CurrentAsync(db, a, "CATEGORIES")).ContentHash);

        // Brands: A stores 200; B's read of 10 is a part of the list (the shrink rule against the store's 200): refused, nothing changes.
        var brands = Enumerable.Range(0, 200).Select(i => Brand($"H{i:D4}", $"Marka {i}")).ToList();
        Assert.True((await ReadAsync(db, a, """{"resourceType":"BRANDS"}""", brands, StoreOnlyBrands(diff: true))).Succeeded);
        var brandStamps = await SharedStampsAsync(db, environment);
        var shrunk = await ReadAsync(db, b, """{"resourceType":"BRANDS"}""", brands.Take(10).ToList(), StoreOnlyBrands(diff: true));
        Assert.False(shrunk.Succeeded);
        Assert.Equal(ReferenceSyncService.BrandListShrankCode, shrunk.ErrorCode);
        Assert.Equal(brandStamps, await SharedStampsAsync(db, environment));
        Assert.Equal(200, (await ListAsync(db, environment, "BRANDS")).ItemCount);
        _ = second;
        await transaction.RollbackAsync();
    }

    // The retention pass never removes a current snapshot (it holds no rows since D6) and still removes an old one nobody maps.
    [PostgreSqlFact]
    public async Task D6_TheRetentionKeepsTheCurrentRowlessSnapshotAndRemovesAnOldOne()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-d6-keep", PlatformCodes.PttAvm, environment));
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", [Category("7", "Kitap")], StoreOnly)).Succeeded);
        var old = await CurrentAsync(db, connection, "CATEGORIES");
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", [Category("7", "Kitap"), Category("8", "Müzik")], StoreOnly)).Succeeded);
        var current = await CurrentAsync(db, connection, "CATEGORIES");
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE integration.reference_snapshots SET "FetchedAt" = {fixture.Now.AddDays(-3).ToUniversalTime()} WHERE "TenantId" = {tenant.Id}""");
        var stamps = await SharedStampsAsync(db, environment);

        await new JobRetentionService(db, fixture.TimeProvider).PurgeStaleReferenceSnapshotsAsync(10, CancellationToken.None);

        Assert.Equal([current.Id], await db.ReferenceSnapshots.Where(x => x.TenantId == tenant.Id).Select(x => x.Id).ToListAsync());
        Assert.NotEqual(old.Id, current.Id);
        Assert.Equal(stamps, await SharedStampsAsync(db, environment));
        Assert.Equal(["7", "8"], (await db.ReferenceEntriesOf(tenant.Id).OrderBy(x => x.ExternalId).ToListAsync()).Select(x => x.ExternalId));
        await transaction.RollbackAsync();
    }

    // ---- The resets (each commits, as the services do; a tenant and an environment of its own) ----

    private sealed record ResetWorld(string Environment, Tenant Tenant, PlatformConnection Connection, Tenant OtherTenant, string Stamps);

    // Two tenants' connections of one marketplace read the same category tree, store only: one list in the store, two snapshots.
    private async Task<ResetWorld> ResetWorldAsync(string code)
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        var (tenant, connection) = await AddAsync(db, NewConnection($"shared-ref-d6-{code}", PlatformCodes.Trendyol, environment));
        var (other, otherConnection) = await AddAsync(db, NewConnection($"shared-ref-d6-{code}-other", PlatformCodes.Trendyol, environment));
        RemoteReferenceItem[] tree = [Category("1", "Giyim", leaf: false), Category("11", "Elbise", "1"), Category("12", "Gömlek", "1")];
        Assert.True((await ReadAsync(db, connection, """{"resourceType":"CATEGORIES"}""", tree, StoreOnly)).Succeeded);
        Assert.True((await ReadAsync(db, otherConnection, """{"resourceType":"CATEGORIES"}""", tree, StoreOnly)).Succeeded);
        return new(environment, tenant, connection, other, await SharedStampsAsync(db, environment));
    }

    // The reset connection keeps no snapshot; the store's list is untouched; the other tenant still reads it whole.
    private async Task AssertResetLeftTheStoreAsync(ResetWorld world)
    {
        await using var db = fixture.CreateContext();
        Assert.False(await db.ReferenceSnapshots.AnyAsync(x => x.TenantId == world.Tenant.Id && x.ConnectionId == world.Connection.Id));
        Assert.Equal(world.Stamps, await SharedStampsAsync(db, world.Environment));
        Assert.Equal(["1", "11", "12"], (await db.ReferenceEntriesOf(world.OtherTenant.Id).OrderBy(x => x.ExternalId).ToListAsync()).Select(x => x.ExternalId));
    }

    private OperationalDataMaintenanceService Maintenance(AppDbContext db) =>
        new(db, fixture.TimeProvider, new NoResetDashboard(), Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationalDataMaintenanceService>.Instance);

    [PostgreSqlFact]
    public async Task D6_AConnectionsFullReset_RemovesItsSnapshotsAndKeepsTheStore()
    {
        var world = await ResetWorldAsync("full");
        await using (var db = fixture.CreateContext())
        {
            var outcome = await Maintenance(db).RunFullResetAsync(world.Tenant.Id, world.Connection.Id, null, CancellationToken.None);
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
        }
        await AssertResetLeftTheStoreAsync(world);
    }

    [PostgreSqlFact]
    public async Task D6_DeletingAConnection_RemovesItsSnapshotsAndKeepsTheStore()
    {
        var world = await ResetWorldAsync("delete");
        await using (var db = fixture.CreateContext())
        {
            var version = await db.PlatformConnections.Where(x => x.TenantId == world.Tenant.Id && x.Id == world.Connection.Id).Select(x => x.Version).SingleAsync();
            var result = await Maintenance(db).DeleteConnectionAsync(world.Tenant.Id, Guid.CreateVersion7(), world.Connection.Id, version,
                new DeleteConnectionCommand(world.Connection.DisplayName), "shared-ref-d6", CancellationToken.None);
            Assert.True(result.Succeeded, result.Error?.Message);
        }
        await AssertResetLeftTheStoreAsync(world);
    }

    [PostgreSqlFact]
    public async Task D6_TheLeftoversOfADeletedConnection_GoWithoutTouchingTheStore()
    {
        var world = await ResetWorldAsync("leftover");
        await using (var db = fixture.CreateContext())
        {
            await db.PlatformConnections.Where(x => x.TenantId == world.Tenant.Id && x.Id == world.Connection.Id).ExecuteUpdateAsync(x => x.SetProperty(c => c.Status, ConnectionLeftovers.DeletedStatus));
            Assert.True(await ConnectionLeftovers.PurgeAsync(db, world.Tenant.Id, world.Connection.Id, fixture.Now, CancellationToken.None));
        }
        await AssertResetLeftTheStoreAsync(world);
    }

    [PostgreSqlFact]
    public async Task D6_ThePanelResetOfTheReferenceLists_RemovesTheTenantsSnapshotsAndKeepsTheStore()
    {
        var world = await ResetWorldAsync("panel");
        await using (var db = fixture.CreateContext())
        {
            var payload = System.Text.Json.JsonSerializer.Serialize(new { KeepSessionId = (Guid?)null, ActorUserId = Guid.CreateVersion7(), Categories = new[] { "REFERENCES" } });
            var result = await new PanelFactoryResetService(db, fixture.TimeProvider, new NoResetDashboard(), Microsoft.Extensions.Logging.Abstractions.NullLogger<PanelFactoryResetService>.Instance)
                .RunAsync(world.Tenant.Id, Guid.CreateVersion7(), payload, CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        await AssertResetLeftTheStoreAsync(world);
    }

    private sealed class NoResetDashboard : IDashboardReadService
    {
        public Task<DashboardBootstrapView> BootstrapAsync(Guid tenantId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<DashboardPerformanceView>> PerformanceAsync(Guid tenantId, DateOnly? from, DateOnly? to, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<DashboardCancellationsView>> CancellationsAsync(Guid tenantId, DateOnly? day, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RebuildTenantAsync(Guid tenantId, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
