using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-010 D7 (migration DropConnectionCopiesOfSharedReferenceLists): Up deletes a connection's own rows only of a current list the store
// holds entry for entry (the same key, content hash and count, every entry there and equal in every column), so no reader's entries change;
// Shopify's lists, RETIRED-, PENDING- and SUPERSEDED- lists, not-current snapshots and a list the store does not hold keep theirs. Down
// writes the store's current version back under new ids. Each step runs twice, as a retried deploy would. The steps run in the test's
// transaction and are rolled back with it.
public sealed partial class SharedReferenceStorePostgreSqlTests
{
    private static readonly DropConnectionCopiesOfSharedReferenceLists D7 = new();

    // Up's data step (its only transactional command; the index drops before it are suppressed) and Down's first command, the restore.
    private static string D7UpDelete => Assert.Single(D7.UpOperations.OfType<SqlOperation>(), x => !x.SuppressTransaction).Sql;
    private static string D7DownRestore => D7.DownOperations.OfType<SqlOperation>().First().Sql;

    internal sealed record OwnRow(Guid Id, Guid SnapshotId, string Content);

    private static async Task<List<OwnRow>> OwnRowListAsync(AppDbContext db, Guid tenantId) =>
        (await db.ReferenceItems.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.SnapshotId).ThenBy(x => x.ExternalId).ToListAsync())
        .Select(x => new OwnRow(x.Id, x.SnapshotId, Content(x))).ToList();

    private async Task<Guid> AddOwnListAsync(AppDbContext db, PlatformConnection connection, string contentHash)
    {
        var snapshot = new ReferenceSnapshot
        {
            Id = Guid.CreateVersion7(),
            TenantId = connection.TenantId,
            ConnectionId = connection.Id,
            ResourceType = "BRANDS",
            SourceVersion = "V1",
            ContentHash = contentHash,
            FetchedAt = fixture.Now,
            IsCurrent = false,
            ItemCount = 1
        };
        db.ReferenceSnapshots.Add(snapshot);
        db.ReferenceItems.Add(new ReferenceItem
        {
            Id = Guid.CreateVersion7(),
            TenantId = connection.TenantId,
            ConnectionId = connection.Id,
            SnapshotId = snapshot.Id,
            ResourceType = "BRANDS",
            ExternalId = "B0001",
            Name = "Marka 1",
            NormalizedName = "MARKA 1",
            Path = "Marka 1",
            Depth = 0,
            IsLeaf = false,
            IsActive = true,
            PayloadHash = "eski",
            SortOrder = 0
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return snapshot.Id;
    }

    [PostgreSqlFact]
    public async Task D7_UpDeletesOnlyTheCopiesTheStoreHolds_NoReaderSeesAChange_AndDownWritesThemBack()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, trendyol) = await AddAsync(db, NewConnection("shared-ref-d7", PlatformCodes.Trendyol, environment));
        var shopify = await AddConnectionAsync(db, tenant, PlatformCodes.Shopify, environment);
        var n11 = await AddConnectionAsync(db, tenant, PlatformCodes.N11, environment);
        // Lists as they stand on live before D7: the connection's own rows and the store's equal copy (the rollback setting writes both).
        var back = Switches(connectionWrites: true);
        await SyncAsync(db, trendyol, """{"resourceType":"CATEGORIES"}""", [Category("1", "Giyim", leaf: false), Category("11", "Elbise", "1"), Category("12", "Gömlek", "1")], back);
        await SyncAsync(db, trendyol, """{"resourceType":"BRANDS"}""", Enumerable.Range(0, 60).Select(i => Brand($"B{i:D4}", $"Marka {i}")).ToList(), back);
        await SyncAsync(db, trendyol, """{"resourceType":"CATEGORY_ATTRIBUTES","parentExternalId":"11"}""",
            [new("CATEGORY_ATTRIBUTES", "beden", "11", "Beden", "Beden", 0, true, true, "{}", true, false, false)], back);
        await SyncAsync(db, trendyol, """{"resourceType":"ATTRIBUTE_VALUES","parentExternalId":"11/beden"}""",
            [new("ATTRIBUTE_VALUES", "m", "11/beden", "M", "M", 0, true, true, "{}"), new("ATTRIBUTE_VALUES", "l", "11/beden", "L", "L", 0, true, true, "{}")], back);
        // Kept: Shopify's own types, a list the store does not hold (copy off), a RETIRED- list of a mapping and a PENDING- staging list.
        await SyncAsync(db, shopify, """{"resourceType":"CATEGORIES"}""", [Category("Elbise", "Elbise")], back);
        await SyncAsync(db, n11, """{"resourceType":"CATEGORIES"}""", [Category("5", "Ayakkabı")], StoreOff);
        var retired = await AddOwnListAsync(db, trendyol, $"{ReferenceSyncService.RetiredSnapshotPrefix}{Guid.NewGuid():N}");
        var pending = await AddOwnListAsync(db, trendyol, $"PENDING-{Guid.NewGuid():N}");
        var kept = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenant.Id && (x.ConnectionId != trendyol.Id || x.Id == retired || x.Id == pending)).Select(x => x.Id).ToListAsync();
        var own = await OwnRowListAsync(db, tenant.Id);
        Assert.Equal(4, await db.ReferenceSnapshots.CountAsync(x => x.TenantId == tenant.Id && x.ConnectionId == trendyol.Id && x.IsCurrent));
        Assert.All(await SharedReferenceComparison.VerifyAsync(db, CancellationToken.None, tenant.Id),
            x => Assert.Equal(x.ConnectionId == n11.Id ? SharedReferenceComparison.Outcome.Missing : SharedReferenceComparison.Outcome.Equal, x.Outcome));
        var before = await EntriesAsync(db, tenant.Id);
        var stamps = await SharedStampsAsync(db, environment);

        for (var run = 0; run < 2; run++) await db.Database.ExecuteSqlRawAsync(D7UpDelete);

        // Only the rows of the lists the store holds went; every kept row is the same row.
        Assert.Equal(own.Where(x => kept.Contains(x.SnapshotId)).Select(x => x.Id).Order(), (await OwnRowListAsync(db, tenant.Id)).Select(x => x.Id).Order());
        Assert.False(await db.ReferenceItems.AnyAsync(x => x.TenantId == tenant.Id && x.ConnectionId == trendyol.Id && x.SnapshotId != retired && x.SnapshotId != pending));
        // No reader's entry changed, ids included (those lists were already read from the store), and the store was not written.
        Assert.Equal(before.Select(x => (x.Id, Content(x))), (await EntriesAsync(db, tenant.Id)).Select(x => (x.Id, Content(x))));
        Assert.Equal(stamps, await SharedStampsAsync(db, environment));

        for (var run = 0; run < 2; run++) await db.Database.ExecuteSqlRawAsync(D7DownRestore);

        // Down: the deleted rows are back with the content they had (new ids), once; the readers still see the same entries.
        var restored = await OwnRowListAsync(db, tenant.Id);
        Assert.Equal(own.Select(x => (x.SnapshotId, x.Content)), restored.Select(x => (x.SnapshotId, x.Content)));
        Assert.Equal(own.Where(x => kept.Contains(x.SnapshotId)).Select(x => x.Id).Order(), restored.Where(x => kept.Contains(x.SnapshotId)).Select(x => x.Id).Order());
        Assert.Equal(before.Select(x => (x.Id, Content(x))), (await EntriesAsync(db, tenant.Id)).Select(x => (x.Id, Content(x))));
        Assert.Equal(stamps, await SharedStampsAsync(db, environment));
        await transaction.RollbackAsync();
    }

    // Every command of Down and then of Up, as EF runs them (each suppressed one alone, outside a transaction, on one session; the delete
    // inside one, as its LOCK TABLE needs): Down builds the two brand indexes again, Up drops them; the test database ends as the
    // migrations left it. The two data statements run in a transaction rolled back: this test checks the indexes and leaves the rows of
    // other tests alone.
    [PostgreSqlFact]
    public async Task D7_DownBuildsTheTwoBrandIndexesAgain_AndUpDropsThem()
    {
        await using var db = fixture.CreateContext();
        await db.Database.OpenConnectionAsync();
        try
        {
            Task<List<string>> IndexesAsync() => db.Database.SqlQuery<string>($"""
                SELECT indexname AS "Value" FROM pg_indexes
                WHERE schemaname = 'integration' AND tablename = 'reference_items' AND indexname LIKE 'IX_reference_items_brand_name_%' ORDER BY 1
                """).ToListAsync();
            async Task RunAsync(IEnumerable<MigrationOperation> operations)
            {
                foreach (var operation in operations.OfType<SqlOperation>())
                {
                    if (operation.Sql is not (DropConnectionCopiesOfSharedReferenceLists.DeleteCopiesSql or DropConnectionCopiesOfSharedReferenceLists.RestoreCopiesSql))
                    {
                        await db.Database.ExecuteSqlRawAsync(operation.Sql);
                        continue;
                    }
                    await using var data = await db.Database.BeginTransactionAsync();
                    await db.Database.ExecuteSqlRawAsync(operation.Sql);
                    await data.RollbackAsync();
                }
            }
            Assert.Empty(await IndexesAsync());
            await RunAsync(D7.DownOperations);
            Assert.Equal(["IX_reference_items_brand_name_prefix", "IX_reference_items_brand_name_trigram"], await IndexesAsync());
            await RunAsync(D7.UpOperations);
            Assert.Empty(await IndexesAsync());
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    // A list whose store copy is incomplete (fewer entries than its count says) or holds another version keeps its rows: Up deletes only
    // what the store can give back.
    [PostgreSqlFact]
    public async Task D7_UpKeepsTheRowsOfAListTheStoreDoesNotHoldWhole()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, trendyol) = await AddAsync(db, NewConnection("shared-ref-d7-part", PlatformCodes.Trendyol, environment));
        var hepsiburada = await AddConnectionAsync(db, tenant, PlatformCodes.Hepsiburada, environment);
        var back = Switches(connectionWrites: true);
        await SyncAsync(db, trendyol, """{"resourceType":"CATEGORIES"}""", [Category("1", "Giyim"), Category("2", "Ev")], back);
        await SyncAsync(db, hepsiburada, """{"resourceType":"CATEGORIES"}""", [Category("7", "Kitap"), Category("8", "Müzik")], back);
        // Trendyol's store list lost an entry (its count still says 2); Hepsiburada's holds another version.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM integration.shared_reference_items i USING integration.shared_reference_lists l
            WHERE l."Id" = i."ListId" AND l."Environment" = {environment} AND l."PlatformCode" = 'TRENDYOL' AND i."ExternalId" = '2'
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE integration.shared_reference_lists SET "ContentHash" = 'ANOTHER' WHERE "Environment" = {environment} AND "PlatformCode" = 'HEPSIBURADA'
            """);
        var own = await OwnRowListAsync(db, tenant.Id);
        Assert.Equal(4, own.Count);

        await db.Database.ExecuteSqlRawAsync(D7UpDelete);

        Assert.Equal(own.Select(x => x.Id).Order(), (await OwnRowListAsync(db, tenant.Id)).Select(x => x.Id).Order());
        await transaction.RollbackAsync();
    }

    // A hash and a count never delete a row on their own: Up proves every list entry by entry, all or nothing. Kept: a list whose store
    // copy has the same count but other ids, one whose order (SortOrder) differs, a not-current snapshot whose hash the store holds, and
    // a SUPERSEDED- list even when the store names that hash. The control list, equal entry by entry, goes.
    [PostgreSqlFact]
    public async Task D7_UpKeepsEveryListItCannotProveEntryByEntry_AndEveryNotCurrentOrSupersededOne()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, trendyol) = await AddAsync(db, NewConnection("shared-ref-d7-proof", PlatformCodes.Trendyol, environment));
        var hepsiburada = await AddConnectionAsync(db, tenant, PlatformCodes.Hepsiburada, environment);
        var n11 = await AddConnectionAsync(db, tenant, PlatformCodes.N11, environment);
        var pazarama = await AddConnectionAsync(db, tenant, PlatformCodes.Pazarama, environment);
        var pttavm = await AddConnectionAsync(db, tenant, PlatformCodes.PttAvm, environment);
        var back = Switches(connectionWrites: true);
        foreach (var connection in new[] { trendyol, hepsiburada, n11, pazarama, pttavm })
            await SyncAsync(db, connection, """{"resourceType":"CATEGORIES"}""", [Category("1", "Giyim"), Category("2", "Ev")], back);
        Task<int> Sql(FormattableString sql) => db.Database.ExecuteSqlInterpolatedAsync(sql);
        // Trendyol: the store's list holds 1 and 3 (the count and the hash still say 2 entries of this list).
        await Sql($"""
            UPDATE integration.shared_reference_items i SET "ExternalId" = '3' FROM integration.shared_reference_lists l
            WHERE l."Id" = i."ListId" AND l."Environment" = {environment} AND l."PlatformCode" = 'TRENDYOL' AND i."ExternalId" = '2'
            """);
        // Hepsiburada: the store's order differs.
        await Sql($"""
            UPDATE integration.shared_reference_items i SET "SortOrder" = 7 FROM integration.shared_reference_lists l
            WHERE l."Id" = i."ListId" AND l."Environment" = {environment} AND l."PlatformCode" = 'HEPSIBURADA' AND i."ExternalId" = '2'
            """);
        // n11: the connection's snapshot is not current (a mapping's earlier list), the store holds its hash.
        await Sql($"""UPDATE integration.reference_snapshots SET "IsCurrent" = false WHERE "TenantId" = {tenant.Id} AND "ConnectionId" = {n11.Id}""");
        // Pazarama: a SUPERSEDED- snapshot, current, and a store list naming the same hash.
        await Sql($"""UPDATE integration.reference_snapshots SET "ContentHash" = 'SUPERSEDED-proof' WHERE "TenantId" = {tenant.Id} AND "ConnectionId" = {pazarama.Id}""");
        await Sql($"""UPDATE integration.shared_reference_lists SET "ContentHash" = 'SUPERSEDED-proof' WHERE "Environment" = {environment} AND "PlatformCode" = 'PAZARAMA'""");
        var own = await OwnRowListAsync(db, tenant.Id);
        Assert.Equal(10, own.Count);
        var control = await db.ReferenceSnapshots.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ConnectionId == pttavm.Id).Select(x => x.Id).SingleAsync();

        await db.Database.ExecuteSqlRawAsync(D7UpDelete);

        Assert.Equal(own.Where(x => x.SnapshotId != control).Select(x => x.Id).Order(), (await OwnRowListAsync(db, tenant.Id)).Select(x => x.Id).Order());
        Assert.Equal(8, await db.ReferenceItems.CountAsync(x => x.TenantId == tenant.Id));
        // The list rows stay locked in SHARE mode until the delete's transaction ends: a read that would change a list waits.
        Assert.True(await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM pg_locks WHERE pid = pg_backend_pid() AND relation = 'integration.shared_reference_lists'::regclass
                AND mode = 'ShareLock' AND granted) AS "Value"
            """).SingleAsync());
        await transaction.RollbackAsync();
    }
}
