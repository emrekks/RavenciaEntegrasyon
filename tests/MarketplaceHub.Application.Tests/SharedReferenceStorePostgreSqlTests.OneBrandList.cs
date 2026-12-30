using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// One read of a brand list for every workspace (References:SharedStore:OneBrandList): the installation's own workspace reads the marketplace,
// every other takes its list from the store, and a list that changed takes them along with their mappings' entries kept.
public sealed partial class SharedReferenceStorePostgreSqlTests
{
    private const string Asked = "marketplace_reference_sync:";
    private const string BrandsPayload = """{"resourceType":"BRANDS"}""";

    private static IConfiguration OneBrandList(bool diff = true, bool on = true, bool connectionWrites = false) => new ConfigurationBuilder()
        .AddConfiguration(Switches(brandDiff: diff, connectionWrites: connectionWrites))
        .AddInMemoryCollection(new Dictionary<string, string?> { [SharedReferenceStore.OneBrandListKey] = on ? "true" : "false" }).Build();

    private sealed class CountedPort(IReadOnlyList<RemoteReferenceItem> items) : IReferenceDataPort
    {
        public int Reads { get; private set; }

        public Task<AdapterResult<AdapterPageResult<RemoteReferenceItem>>> ReadAsync(AdapterContext context, ReferenceResource resource, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            Reads++;
            return new ListPort(items).ReadAsync(context, resource, page, cancellationToken);
        }
    }

    // Whether the marketplace was asked.
    private async Task<bool> ReadsBrandsAsync(AppDbContext db, PlatformConnection connection, IReadOnlyList<RemoteReferenceItem> items, IConfiguration configuration, string? dedup = null)
    {
        var port = new CountedPort(items);
        // dedup: the read runs as a job a user started under that key.
        IntegrationJob? job = null;
        if (dedup is not null)
        {
            db.IntegrationJobs.Add(job = ConnectionReferencePlan.NewJob(connection.TenantId, connection.Id, MarketplaceJobTypes.ReferenceSync, $"{dedup}{Guid.NewGuid():N}", BrandsPayload, "one-brand", 5, "user",
                fixture.TimeProvider.GetUtcNow()));
            await db.SaveChangesAsync();
        }
        var processor = new MarketplaceJobProcessor(db, null!, port, null!, null!, null!, null!, null!, null!, null!, null!, configuration, fixture.TimeProvider);
        var result = await processor.ProcessAsync(connection.TenantId, connection.Id, MarketplaceJobTypes.ReferenceSync, BrandsPayload, "one-brand", CancellationToken.None, job?.Id);
        db.ChangeTracker.Clear();
        Assert.True(result.Succeeded, $"{result.ErrorCode}: {result.ErrorSummary}");
        return port.Reads > 0;
    }

    private static Task AgeSharedBrandsAsync(AppDbContext db, string environment, int days) => db.Database.ExecuteSqlAsync(
        $"""UPDATE integration.shared_reference_lists SET "FetchedAt" = "FetchedAt" - make_interval(days => {days}) WHERE "Environment" = {environment}""");

    private static List<RemoteReferenceItem> Brands(int count) => [.. Enumerable.Range(0, count).Select(i => Brand($"B{i:D4}", $"Marka {i}"))];

    private async Task<(Tenant Owner, PlatformConnection Own, Tenant Other, PlatformConnection Others)> TwoWorkspacesAsync(AppDbContext db, string environment)
    {
        var (owner, own) = await AddAsync(db, NewConnection("one-brand-own", PlatformCodes.Trendyol, environment));
        var (other, others) = await AddAsync(db, NewConnection("one-brand-other", PlatformCodes.Trendyol, environment));
        await HostMarker.SetAsync(db, owner.Id);
        db.ChangeTracker.Clear();
        return (owner, own, other, others);
    }

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneBrandRead_ServesTheOtherWorkspace_AndCarriesItToTheNextList(bool diff)
    {
        var environment = NewEnvironment();
        await using var db = WithQuotas();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (owner, own, other, others) = await TwoWorkspacesAsync(db, environment);
        var brands = Brands(200);
        Assert.True(await ReadsBrandsAsync(db, own, brands, OneBrandList(diff)));

        // Its first list, and the one it asks for on the screen the same day.
        Assert.False(await ReadsBrandsAsync(db, others, [], OneBrandList(diff)));
        Assert.False(await ReadsBrandsAsync(db, others, [], OneBrandList(diff), Asked));
        var list = await ListAsync(db, environment, "BRANDS");
        var taken = await CurrentAsync(db, others, "BRANDS");
        Assert.Equal((list.ContentHash, 200, list.FetchedAt), (taken.ContentHash, taken.ItemCount, taken.FetchedAt));
        Assert.Equal(0, await OwnRowsAsync(db, other.Id));
        var staying = await MapBrandAsync(db, other, others, taken.Id, "B0005");
        var renamed = await MapBrandAsync(db, other, others, taken.Id, "B0006");
        var vanishing = await MapBrandAsync(db, other, others, taken.Id, "B0007");

        // The owner's next read: one gone, one renamed, one new. The store moves in place and the other workspace with it.
        List<RemoteReferenceItem> next = [.. brands.Where(x => x.ExternalId is not ("B0006" or "B0007")), Brand("B0006", "Yeni Ad"), Brand("B9999", "Yeni Marka")];
        Assert.True(await ReadsBrandsAsync(db, own, next, OneBrandList(diff)));
        var moved = await ListAsync(db, environment, "BRANDS");
        Assert.NotEqual(list.ContentHash, moved.ContentHash);
        Assert.Equal(0, await OwnRowsAsync(db, owner.Id));
        var carried = await CurrentAsync(db, others, "BRANDS");
        Assert.Equal((taken.Id, moved.ContentHash, 200, taken.FetchedAt), (carried.Id, carried.ContentHash, carried.ItemCount, carried.FetchedAt));
        Assert.Equal("Yeni Marka", (await db.ReferenceEntriesOf(other.Id).SingleAsync(x => x.SnapshotId == carried.Id && x.ExternalId == "B9999")).Name);
        var kept = await MappingAsync(db, other.Id, staying.Id, "BRANDS");
        Assert.Equal((carried.Id, 1L), (kept.SnapshotId, kept.Version));
        foreach (var (mapping, name) in new[] { (renamed, "Marka 6"), (vanishing, "Marka 7") })
        {
            var left = await MappingAsync(db, other.Id, mapping.Id, "BRANDS");
            Assert.NotEqual(carried.Id, left.SnapshotId);
            Assert.Equal((2L, name), (left.Version, await MappedNameAsync(db, left)));
        }
        Assert.Equal(2, await OwnRowsAsync(db, other.Id));

        // The brand that went is back: the other workspace's next read takes its mapping back to the list, without the marketplace.
        Assert.True(await ReadsBrandsAsync(db, own, [.. next, brands[7]], OneBrandList(diff)));
        Assert.False(await ReadsBrandsAsync(db, others, [], OneBrandList(diff)));
        Assert.Equal((await CurrentAsync(db, others, "BRANDS")).Id, (await MappingAsync(db, other.Id, vanishing.Id, "BRANDS")).SnapshotId);
        await transaction.RollbackAsync();
    }

    // The installation's own list is moved by its own read alone, and nobody waits for a list that is not read any more.
    [PostgreSqlFact]
    public async Task AnOldBrandList_IsReadByTheWorkspaceItself_AndLeavesTheOwnersList()
    {
        var environment = NewEnvironment();
        await using var db = WithQuotas();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (owner, own, other, others) = await TwoWorkspacesAsync(db, environment);
        var brands = Brands(60);
        Assert.True(await ReadsBrandsAsync(db, own, brands, OneBrandList()));
        Assert.False(await ReadsBrandsAsync(db, others, [], OneBrandList()));
        var stamps = await SharedStampsAsync(db, environment);
        List<RemoteReferenceItem> next = [.. brands, Brand("B9999", "Yeni Marka")];

        // Two days old: enough for the scheduled read, not for a brand somebody looks for now.
        await AgeSharedBrandsAsync(db, environment, 2);
        Assert.False(await ReadsBrandsAsync(db, others, [], OneBrandList()));
        Assert.False(await ReadsBrandsAsync(db, others, [], OneBrandList(), ManualReadWait.InitialSyncPrefix(others.Id)));
        Assert.True(await ReadsBrandsAsync(db, others, next, OneBrandList(), Asked));
        Assert.Equal(stamps, await SharedStampsAsync(db, environment));
        Assert.Equal((60, 61), ((await CurrentAsync(db, own, "BRANDS")).ItemCount, (await CurrentAsync(db, others, "BRANDS")).ItemCount));
        Assert.Equal(61, await OwnRowsAsync(db, other.Id));

        // The list it read itself is newer than the store's: it is not taken back. The owner's next read is newer again; a mapping whose brand
        // it no longer has keeps that one entry, not the whole list the workspace had read.
        var left = await MapBrandAsync(db, other, others, (await CurrentAsync(db, others, "BRANDS")).Id, "B0007");
        Assert.True(await ReadsBrandsAsync(db, others, next, OneBrandList()));
        Assert.True(await ReadsBrandsAsync(db, own, [.. next.Where(x => x.ExternalId != "B0007"), Brand("C1", "Bir Marka Daha")], OneBrandList()));
        Assert.False(await ReadsBrandsAsync(db, others, [], OneBrandList()));
        Assert.Equal(((await ListAsync(db, environment, "BRANDS")).ContentHash, 61), ((await CurrentAsync(db, others, "BRANDS")).ContentHash, (await CurrentAsync(db, others, "BRANDS")).ItemCount));
        var archived = await MappingAsync(db, other.Id, left.Id, "BRANDS");
        Assert.Equal((1, "Marka 7"), (await db.ReferenceItems.CountAsync(x => x.TenantId == other.Id && x.SnapshotId == archived.SnapshotId), await MappedNameAsync(db, archived)));

        await AgeSharedBrandsAsync(db, environment, 11);
        Assert.True(await ReadsBrandsAsync(db, others, brands, OneBrandList()));
        Assert.Equal(0, await OwnRowsAsync(db, owner.Id));
        await transaction.RollbackAsync();
    }

    // Among workspaces that take the list, the one that has to read it reads it for all of them; an approved shrink stays its own.
    [PostgreSqlFact]
    public async Task WithTheOwnersStoreClosed_OneOfTheOthersReadsForAll()
    {
        var environment = NewEnvironment();
        await using var db = WithQuotas();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (owner, own, _, others) = await TwoWorkspacesAsync(db, environment);
        var (third, thirds) = await AddAsync(db, NewConnection("one-brand-third", PlatformCodes.Trendyol, environment));
        var brands = Brands(200);
        Assert.True(await ReadsBrandsAsync(db, own, brands, OneBrandList()));
        Assert.False(await ReadsBrandsAsync(db, others, [], OneBrandList()));
        Assert.False(await ReadsBrandsAsync(db, thirds, [], OneBrandList()));
        await db.PlatformConnections.Where(x => x.Id == own.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ConnectionStatus.Disabled));
        await AgeSharedBrandsAsync(db, environment, 11);

        Assert.True(await ReadsBrandsAsync(db, others, [.. brands, Brand("B9999", "Yeni Marka")], OneBrandList()));
        Assert.False(await ReadsBrandsAsync(db, thirds, [], OneBrandList()));
        Assert.Equal((201, 201), ((await CurrentAsync(db, others, "BRANDS")).ItemCount, (await CurrentAsync(db, thirds, "BRANDS")).ItemCount));
        Assert.Equal(0, await OwnRowsAsync(db, third.Id));
        // The closed store keeps the list it had.
        Assert.Equal((200, 200), ((await CurrentAsync(db, own, "BRANDS")).ItemCount, await OwnRowsAsync(db, owner.Id)));

        var shrunk = brands.Take(10).ToList();
        await AgeSharedBrandsAsync(db, environment, 11);
        Assert.Equal(ReferenceListShrink.Code, (await ReadAsync(db, others, BrandsPayload, shrunk, OneBrandList())).ErrorCode);
        Assert.True((await ApproveShrinkAsync(db, others)).Succeeded);
        Assert.True(await ReadsBrandsAsync(db, others, shrunk, OneBrandList()));
        Assert.Equal((10, 201), ((await CurrentAsync(db, others, "BRANDS")).ItemCount, (await CurrentAsync(db, thirds, "BRANDS")).ItemCount));
        await transaction.RollbackAsync();
    }

    // The owner's rows kept from an earlier read (another workspace held the store then) go into the store with everybody carried along.
    [PostgreSqlFact]
    public async Task TheOwnersOwnCopy_ReturnsToTheStore_WhenTheSwitchIsTurnedOn()
    {
        var environment = NewEnvironment();
        await using var db = WithQuotas();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (owner, own, other, others) = await TwoWorkspacesAsync(db, environment);
        var brands = Brands(60);
        Assert.True(await ReadsBrandsAsync(db, own, brands, OneBrandList(on: false)));
        Assert.True(await ReadsBrandsAsync(db, others, brands, OneBrandList(on: false)));
        List<RemoteReferenceItem> next = [.. brands, Brand("B9999", "Yeni Marka")];
        Assert.True(await ReadsBrandsAsync(db, own, next, OneBrandList(on: false)));
        Assert.Equal(61, await OwnRowsAsync(db, owner.Id));

        Assert.True(await ReadsBrandsAsync(db, own, [.. next, Brand("C1", "Bir Marka Daha")], OneBrandList()));
        Assert.Equal((0, 0), (await OwnRowsAsync(db, owner.Id), await OwnRowsAsync(db, other.Id)));
        var list = await ListAsync(db, environment, "BRANDS");
        Assert.Equal((62, list.ContentHash, list.ContentHash), (list.ItemCount, (await CurrentAsync(db, own, "BRANDS")).ContentHash, (await CurrentAsync(db, others, "BRANDS")).ContentHash));
        await transaction.RollbackAsync();
    }

    // The workspace maps the brand anew while the owner's read is moving the list: the new choice stays on the list.
    [PostgreSqlFact]
    public async Task AMappingChangedDuringTheMove_IsLeftAlone()
    {
        var environment = NewEnvironment();
        await using var db = WithQuotas();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (_, own, other, others) = await TwoWorkspacesAsync(db, environment);
        Assert.True(await ReadsBrandsAsync(db, own, Brands(60), OneBrandList()));
        Assert.False(await ReadsBrandsAsync(db, others, [], OneBrandList()));
        var (list, snapshot) = (await ListAsync(db, environment, "BRANDS"), await CurrentAsync(db, others, "BRANDS"));
        var (changed, vanishing) = (await MapBrandAsync(db, other, others, snapshot.Id, "B0010"), await MapBrandAsync(db, other, others, snapshot.Id, "B0011"));
        await db.PlatformConnections.Where(x => x.Id == own.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ConnectionStatus.Disabled));
        var (third, thirds) = await AddAsync(db, NewConnection("one-brand-reader", PlatformCodes.Trendyol, environment));

        var followers = await SharedBrandFollowers.MayMoveAsync(db, carries: true, new(PlatformCodes.Trendyol, environment, "BRANDS", "", list.Id, list.ContentHash, list.ItemCount), 60, third.Id, thirds.Id,
            fixture.TimeProvider.GetUtcNow(), CancellationToken.None);
        await db.BrandMappings.Where(x => x.Id == changed.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ExternalId, "B0020").SetProperty(x => x.Version, 2));
        await db.Set<SharedReferenceItem>().Where(x => x.ListId == list.Id && (x.ExternalId == "B0010" || x.ExternalId == "B0011")).ExecuteDeleteAsync();
        await followers!.CarryAsync("NEW-LIST", 58, CancellationToken.None);

        var kept = await MappingAsync(db, other.Id, changed.Id, "BRANDS");
        Assert.Equal((snapshot.Id, "B0020", 2L), (kept.SnapshotId, kept.ExternalId, kept.Version));
        Assert.NotEqual(snapshot.Id, (await MappingAsync(db, other.Id, vanishing.Id, "BRANDS")).SnapshotId);
        await transaction.RollbackAsync();
    }

    // As its own read would have left them: a mapping an import made of a brand the old list did not hold, and one whose panel brand is closed,
    // stay on the current list when the workspace takes the store's list the first time.
    [PostgreSqlFact]
    public async Task TheFirstTake_KeepsEveryMappingWhoseBrandDidNotChange()
    {
        var environment = NewEnvironment();
        await using var db = WithQuotas();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (_, own, other, others) = await TwoWorkspacesAsync(db, environment);
        var brands = Brands(60);
        List<RemoteReferenceItem> owners = [.. brands.Where(x => x.ExternalId != "B0011"), Brand("B9999", "Yeni Marka")];
        Assert.True(await ReadsBrandsAsync(db, own, owners, OneBrandList(on: false)));
        // The owner holds the store: the other workspace's list is its own rows.
        Assert.True(await ReadsBrandsAsync(db, others, brands, OneBrandList(on: false)));
        Assert.Equal(60, await OwnRowsAsync(db, other.Id));
        var before = (await CurrentAsync(db, others, "BRANDS")).Id;
        var (imported, closed, vanished) = (await MapBrandAsync(db, other, others, before, "B9999"), await MapBrandAsync(db, other, others, before, "B0010"), await MapBrandAsync(db, other, others, before, "B0011"));
        await db.Brands.Where(x => x.Id == closed.LocalId).ExecuteUpdateAsync(set => set.SetProperty(x => x.IsActive, false));

        Assert.True(await ReadsBrandsAsync(db, own, [.. owners, Brand("C1", "Bir Marka Daha")], OneBrandList()));
        Assert.False(await ReadsBrandsAsync(db, others, [], OneBrandList()));

        var current = (await CurrentAsync(db, others, "BRANDS")).Id;
        Assert.NotEqual(before, current);
        Assert.Equal((current, current), ((await MappingAsync(db, other.Id, imported.Id, "BRANDS")).SnapshotId, (await MappingAsync(db, other.Id, closed.Id, "BRANDS")).SnapshotId));
        var left = await MappingAsync(db, other.Id, vanished.Id, "BRANDS");
        Assert.NotEqual(current, left.SnapshotId);
        Assert.Equal((1, "Marka 11"), (await db.ReferenceItems.CountAsync(x => x.SnapshotId == left.SnapshotId), await MappedNameAsync(db, left)));
        await transaction.RollbackAsync();
    }
}
