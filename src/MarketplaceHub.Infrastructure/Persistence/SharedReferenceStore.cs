using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010 / PRF-005, phase 1 (14 Dec 2026): the shared reference store (SharedReferenceModels) written next to the
// per-connection snapshot. After a reference read has stored its list on the connection (ReferenceSyncService), the
// connection's current snapshot is copied into the marketplace's shared list, in the same transaction, as a difference:
//   - nothing is written while the shared list already holds the snapshot's ContentHash and item count;
//   - otherwise the shared list row is locked (FOR UPDATE: two connections of one marketplace take turns), the entries the
//     snapshot no longer holds are deleted, the changed ones updated (only where a column IS DISTINCT FROM it, SortOrder
//     included since D6: the mapping screens list by it) and the new ones inserted, all in SQL, and the
//     entry count is checked against the snapshot's.
// It can never fail the read: the copy runs inside a savepoint, and any error rolls the copy back to it (the connection's
// own list, its mappings and the job's result stay exactly as without the store), logs a warning and the read goes on. A
// cancellation still cancels the read, as it would one statement later. Only the brand picker may read the store, and only
// while References:SharedStore:Reads is on (SharedReferenceReads, phase 3; on by default since 20 Dec 2026); every other reader reads the connection.
// Which lists are shared (SharedReferenceScopes): the lists of Trendyol, Hepsiburada, n11, Pazarama and PTT AVM, read
// without a storefront (TrendyolHttpClient.ReadAsync sends none), are the marketplace's public catalogue. Shopify's
// "categories" are the store's own product types, with the types a user typed on Eşleştirmeler (ReferenceDataService),
// so they are not shared. The switch References:SharedStore:Writes turns the copy on. It was OFF by default from 14 Dec 2026
// (one connection per marketplace: the copy saves nothing yet); ON by code default since 19 Dec 2026 (ARC-010 phase 2: the
// store fills so the verifier can compare and the readers can move, SharedReferenceReads). Its price: ~930k shared brand rows
// (~440 MB of table, ~300 MB of key and search indexes) and, on the first copy of a list, one insert of the whole list.
internal static class SharedReferenceScopes
{
    private static readonly HashSet<string> SharedPlatforms = new(StringComparer.Ordinal)
    {
        PlatformCodes.Trendyol, PlatformCodes.Hepsiburada, PlatformCodes.N11, PlatformCodes.Pazarama, PlatformCodes.PttAvm,
    };

    private static readonly HashSet<string> SharedResourceTypes = new(StringComparer.Ordinal)
    {
        "BRANDS", "CATEGORIES", "CATEGORY_ATTRIBUTES", "ATTRIBUTE_VALUES",
    };

    // The region of every list read today: none (the home storefront). A storefront-specific list would get its own code.
    public const string NoRegion = "";

    public static bool IsShared(string platformCode, string resourceType) =>
        SharedPlatforms.Contains(platformCode) && SharedResourceTypes.Contains(resourceType);

    // The SQL IN list of the shared platforms (constants only), for the fill's scan (SharedReferenceBackfill).
    internal static IReadOnlyCollection<string> Platforms => SharedPlatforms;
}

internal enum SharedReferenceCopy
{
    Skipped,
    // Another connection still reads the store's version (SharedReferenceHolders): the connection keeps its own rows.
    Kept,
    Unchanged,
    Written,
    Failed,
}

internal sealed class SharedReferenceStore(AppDbContext db, TimeProvider timeProvider, ILogger? logger)
{
    public const string WritesKey = "References:SharedStore:Writes";
    private const string Savepoint = "shared_reference_copy";

    // The writes and the comparison are ON by code default since 19 Dec 2026, the readers' switch (SharedReferenceReads) since 20 Dec;
    // compose passes them empty unless production.env sets them (MARKETPLACEHUB_SHARED_REFERENCE_WRITES / _VERIFY / _READS). A
    // readable "true" or "false" decides; missing, empty or unreadable is the switch's code default.
    public const bool WritesByDefault = true;

    internal static bool IsOn(IConfiguration configuration, string key, bool byDefault) =>
        bool.TryParse(configuration[key]?.Trim(), out var on) ? on : byDefault;

    // The first copy of a list inserts the whole list in one statement: Trendyol's 825k brands, with the brand search
    // indexes, measured 33 s on a developer machine; the default 120 s command timeout is too close for the live host.
    // Only the store's statements get the longer limit, and it is set back when the copy ends.
    internal static readonly TimeSpan CopyCommandTimeout = TimeSpan.FromMinutes(10);

    // The store of a job run, or null when the switch is off: then the read runs exactly as without the store (no
    // statement, savepoint, lock or read of the shared tables).
    // D6 (20 Dec 2026): with the store on, a read of a shared list writes it into the store only and the connection keeps its snapshot
    // row (SharedReferenceWriter). References:SharedStore:ConnectionWrites=true (compose MARKETPLACEHUB_SHARED_REFERENCE_CONNECTION_WRITES)
    // brings the connection's rows back exactly as before D6 (written, then copied here): the rollback of D6 by one setting.
    public const string ConnectionWritesKey = "References:SharedStore:ConnectionWrites";
    public const bool ConnectionWritesByDefault = false;

    public bool ConnectionWrites { get; init; }

    // Whether a Hepsiburada list read for one workspace may serve another's read (SharedReferenceReuse).
    public bool Reuses { get; init; }

    // Whether one workspace's read of a brand list serves every other (ReferenceSyncService.TakeSharedBrandsAsync, SharedBrandFollowers).
    // Compose variable MARKETPLACEHUB_SHARED_REFERENCE_ONE_BRAND_LIST.
    public const string OneBrandListKey = "References:SharedStore:OneBrandList";
    public const bool OneBrandListByDefault = false;

    public bool OneBrandList { get; init; }

    public static SharedReferenceStore? ForRun(AppDbContext db, IConfiguration configuration, TimeProvider timeProvider, ILogger? logger) =>
        IsOn(configuration, WritesKey, WritesByDefault)
            ? new SharedReferenceStore(db, timeProvider, logger)
            {
                ConnectionWrites = IsOn(configuration, ConnectionWritesKey, ConnectionWritesByDefault),
                OneBrandList = IsOn(configuration, OneBrandListKey, OneBrandListByDefault),
                Reuses = Adapters.Hepsiburada.HepsiburadaOptions.SharesCatalog(configuration[Adapters.Hepsiburada.HepsiburadaOptions.CatalogSharingKey]),
            }
            : null;

    // The difference of two whole lists (a snapshot's rows and a store list) joins them on the marketplace's id. A list written in this
    // transaction (the snapshot just read, a store list just created) counts as one row in the planner's statistics, and the join then
    // becomes a nested loop that reads the whole of one list for every row of the other: 200 000 brands ran for minutes, 825 000 would not
    // end (Validate of D6, 20 Dec 2026, load lane). These statements run with hash or merge joins only, linear in the two lists whatever the
    // estimates: enable_nestloop off for the transaction (they always run in one), set back after them. A statement that fails leaves it to
    // the rollback, which undoes it with the rest. Like every statement of the store, each names it (a switched-off store sends none).
    internal static async Task<string> NestedLoopsOffAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var before = await db.Database.SqlQuery<string>($"""
            /* shared_reference_store: the planner setting before the list difference */
            SELECT current_setting('enable_nestloop') AS "Value"
            """).SingleAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            /* shared_reference_store: the list difference without nested loops */
            SET LOCAL enable_nestloop = off
            """, cancellationToken);
        return before;
    }

    internal static Task NestedLoopsBackAsync(AppDbContext db, string before, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<string>($"""
            /* shared_reference_store: the planner setting back after the list difference */
            SELECT set_config('enable_nestloop', {before}, true) AS "Value"
            """).SingleAsync(cancellationToken);

    internal sealed record SourceSnapshot(string PlatformCode, string Environment, string ResourceType, string ScopeExternalId, string ContentHash,
        int ItemCount, string SourceVersion, DateTimeOffset FetchedAt, bool IsCurrent, Guid ConnectionId);

    internal sealed record ListRow(Guid Id, string ContentHash, int ItemCount);

    // Copies the connection's snapshot into its marketplace's shared list (see above). Call it after the snapshot is saved
    // and before the read's transaction commits.
    public async Task<SharedReferenceCopy> CopyAsync(Guid tenantId, Guid snapshotId, CancellationToken cancellationToken)
    {
        // Every statement runs inside the savepoint, the reads too: in PostgreSQL one failed statement fails the whole
        // transaction, so nothing of the store may run outside it.
        var transaction = db.Database.CurrentTransaction;
        await using var own = transaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var active = transaction ?? own!;
        await active.CreateSavepointAsync(Savepoint, cancellationToken);
        try
        {
            SharedReferenceCopy outcome;
            var timeout = db.Database.GetCommandTimeout();
            db.Database.SetCommandTimeout(CopyCommandTimeout);
            try { outcome = await CopyInSavepointAsync(tenantId, snapshotId, cancellationToken); }
            finally { db.Database.SetCommandTimeout(timeout); }
            await active.ReleaseSavepointAsync(Savepoint, cancellationToken);
            if (own is not null) await own.CommitAsync(cancellationToken);
            return outcome;
        }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception))
        {
            try { await active.RollbackToSavepointAsync(Savepoint, CancellationToken.None); }
            catch (Exception rollback) when (DatabaseFaults.IsStoreFault(rollback)) { Warn(rollback, "savepoint-rollback"); throw; }
            if (own is not null) await own.CommitAsync(CancellationToken.None);
            Warn(exception, "write");
            return SharedReferenceCopy.Failed;
        }
    }

    // A staging snapshot (PENDING-), a mapping's kept brand rows (RETIRED-) and a hash an older snapshot gave up
    // (SUPERSEDED-) are not a list the marketplace answered.
    private static bool IsFinal(string contentHash) =>
        !contentHash.StartsWith("PENDING-", StringComparison.Ordinal)
        && !contentHash.StartsWith(ReferenceSyncService.RetiredSnapshotPrefix, StringComparison.Ordinal)
        && !contentHash.StartsWith("SUPERSEDED-", StringComparison.Ordinal);

    private static bool SameContent(ListRow list, SourceSnapshot source) =>
        string.Equals(list.ContentHash, source.ContentHash, StringComparison.Ordinal) && list.ItemCount == source.ItemCount;

    private async Task<SourceSnapshot?> SourceAsync(Guid tenantId, Guid snapshotId, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<SourceSnapshot>($"""
            /* shared_reference_store: the snapshot to copy */
            SELECT c."PlatformCode", c."Environment", s."ResourceType", s."ScopeExternalId", s."ContentHash", s."ItemCount", s."SourceVersion", s."FetchedAt", s."IsCurrent", s."ConnectionId"
            FROM integration.reference_snapshots s
            JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId"
            WHERE s."TenantId" = {tenantId} AND s."Id" = {snapshotId}
            """).ToListAsync(cancellationToken)).SingleOrDefault();

    private async Task<ListRow?> ListAsync(SourceSnapshot source, bool lockRow, CancellationToken cancellationToken)
    {
        var (platform, environment, region, type, scope) = (source.PlatformCode, source.Environment, SharedReferenceScopes.NoRegion, source.ResourceType, source.ScopeExternalId);
        var query = lockRow
            ? db.Database.SqlQuery<ListRow>($"""
                SELECT "Id", "ContentHash", "ItemCount" FROM integration.shared_reference_lists
                WHERE "PlatformCode" = {platform} AND "Environment" = {environment} AND "Region" = {region} AND "ResourceType" = {type} AND "ScopeExternalId" = {scope}
                FOR UPDATE
                """)
            : db.Database.SqlQuery<ListRow>($"""
                SELECT "Id", "ContentHash", "ItemCount" FROM integration.shared_reference_lists
                WHERE "PlatformCode" = {platform} AND "Environment" = {environment} AND "Region" = {region} AND "ResourceType" = {type} AND "ScopeExternalId" = {scope}
                """);
        return (await query.ToListAsync(cancellationToken)).SingleOrDefault();
    }

    private async Task<SharedReferenceCopy> CopyInSavepointAsync(Guid tenantId, Guid snapshotId, CancellationToken cancellationToken)
    {
        var source = await SourceAsync(tenantId, snapshotId, cancellationToken);
        if (source is null || !source.IsCurrent || !IsFinal(source.ContentHash) || !SharedReferenceScopes.IsShared(source.PlatformCode, source.ResourceType))
            return SharedReferenceCopy.Skipped;
        // D6: a snapshot whose list lives in the store keeps no rows of its own; copied, it would empty the store's list.
        if (source.ItemCount > 0 && !await db.Database.SqlQuery<bool>($"""
                /* shared_reference_store: does the snapshot hold rows of its own */
                SELECT EXISTS (SELECT 1 FROM integration.reference_items WHERE "TenantId" = {tenantId} AND "SnapshotId" = {snapshotId}) AS "Value"
                """).SingleAsync(cancellationToken))
            return SharedReferenceCopy.Skipped;
        var existing = await ListAsync(source, lockRow: false, cancellationToken);
        if (existing is not null && SameContent(existing, source)) return SharedReferenceCopy.Unchanged;
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO integration.shared_reference_lists ("Id", "PlatformCode", "Environment", "Region", "ResourceType", "ScopeExternalId", "ContentHash", "ItemCount", "SourceVersion", "FetchedAt", "UpdatedAt")
            VALUES ({Guid.CreateVersion7()}, {source.PlatformCode}, {source.Environment}, {SharedReferenceScopes.NoRegion}, {source.ResourceType}, {source.ScopeExternalId},
                    'NEW', 0, {source.SourceVersion}, {source.FetchedAt.ToUniversalTime()}, {now})
            ON CONFLICT ("PlatformCode", "Environment", "Region", "ResourceType", "ScopeExternalId") DO NOTHING
            """, cancellationToken);
        var list = (await ListAsync(source, lockRow: true, cancellationToken))!;
        // Another connection of the marketplace copied the same list while this one waited for the lock.
        if (SameContent(list, source)) return SharedReferenceCopy.Unchanged;
        // D6: another active connection still reads the store's version of the list (SharedReferenceHolders): it is not moved under it;
        // this connection keeps its own rows, and the other connection's own read moves the store later. An inactive one gets the version
        // in its own rows first.
        var version = new SharedReferenceHolders.Version(source.PlatformCode, source.Environment, source.ResourceType, source.ScopeExternalId, list.Id, list.ContentHash, list.ItemCount);
        if (await SharedBrandFollowers.MayMoveAsync(db, OneBrandList, version, source.ItemCount, tenantId, source.ConnectionId, now, cancellationToken) is not { } followers)
            return SharedReferenceCopy.Kept;
        var resourceType = source.ResourceType;
        var nestedLoops = await NestedLoopsOffAsync(db, cancellationToken);
        var deleted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM integration.shared_reference_items t
            WHERE t."ListId" = {list.Id}
              AND NOT EXISTS (SELECT 1 FROM integration.reference_items r
                              WHERE r."TenantId" = {tenantId} AND r."SnapshotId" = {snapshotId} AND r."ResourceType" = {resourceType} AND r."ExternalId" = t."ExternalId")
            """, cancellationToken);
        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE integration.shared_reference_items t
            SET "ParentExternalId" = r."ParentExternalId", "Name" = r."Name", "NormalizedName" = r."NormalizedName", "Path" = r."Path", "Depth" = r."Depth",
                "IsLeaf" = r."IsLeaf", "IsActive" = r."IsActive", "IsRequired" = r."IsRequired", "AllowsCustomValue" = r."AllowsCustomValue",
                "AllowsMultipleValues" = r."AllowsMultipleValues", "PayloadHash" = r."PayloadHash", "SortOrder" = r."SortOrder"
            FROM integration.reference_items r
            WHERE r."TenantId" = {tenantId} AND r."SnapshotId" = {snapshotId} AND r."ResourceType" = {resourceType}
              AND t."ListId" = {list.Id} AND t."ExternalId" = r."ExternalId"
              AND (t."ParentExternalId", t."Name", t."NormalizedName", t."Path", t."Depth", t."IsLeaf", t."IsActive", t."IsRequired", t."AllowsCustomValue", t."AllowsMultipleValues", t."PayloadHash", t."SortOrder")
                  IS DISTINCT FROM (r."ParentExternalId", r."Name", r."NormalizedName", r."Path", r."Depth", r."IsLeaf", r."IsActive", r."IsRequired", r."AllowsCustomValue", r."AllowsMultipleValues", r."PayloadHash", r."SortOrder")
            """, cancellationToken);
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO integration.shared_reference_items ("ListId", "ExternalId", "ParentExternalId", "Name", "NormalizedName", "Path", "Depth", "IsLeaf", "IsActive", "IsRequired",
                "AllowsCustomValue", "AllowsMultipleValues", "PayloadHash", "SortOrder")
            SELECT {list.Id}, r."ExternalId", r."ParentExternalId", r."Name", r."NormalizedName", r."Path", r."Depth", r."IsLeaf", r."IsActive", r."IsRequired", r."AllowsCustomValue", r."AllowsMultipleValues", r."PayloadHash", r."SortOrder"
            FROM integration.reference_items r
            WHERE r."TenantId" = {tenantId} AND r."SnapshotId" = {snapshotId} AND r."ResourceType" = {resourceType}
              AND NOT EXISTS (SELECT 1 FROM integration.shared_reference_items t WHERE t."ListId" = {list.Id} AND t."ExternalId" = r."ExternalId")
            """, cancellationToken);
        await NestedLoopsBackAsync(db, nestedLoops, cancellationToken);
        var counts = await db.Database.SqlQuery<int>($"""
            SELECT (SELECT count(*)::int FROM integration.shared_reference_items WHERE "ListId" = {list.Id})
                 - (SELECT count(*)::int FROM integration.reference_items WHERE "TenantId" = {tenantId} AND "SnapshotId" = {snapshotId} AND "ResourceType" = {resourceType}) AS "Value"
            """).SingleAsync(cancellationToken);
        if (counts != 0) throw new InvalidOperationException($"Shared reference list {list.Id} holds {counts} entries more than the copied snapshot.");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE integration.shared_reference_lists
            SET "ContentHash" = {source.ContentHash}, "ItemCount" = {source.ItemCount}, "SourceVersion" = {source.SourceVersion},
                "FetchedAt" = {source.FetchedAt.ToUniversalTime()}, "UpdatedAt" = {now}
            WHERE "Id" = {list.Id}
            """, cancellationToken);
        await followers.CarryAsync(source.ContentHash, source.ItemCount, source.FetchedAt, cancellationToken);
        logger?.LogInformation("Shared reference store: {PlatformCode} {ResourceType} list copied ({Inserted} added, {Updated} changed, {Deleted} removed, {ItemCount} entries).",
            source.PlatformCode, source.ResourceType, inserted, updated, deleted, source.ItemCount);
        return SharedReferenceCopy.Written;
    }

    private void Warn(Exception exception, string step) =>
        logger?.LogWarning("Shared reference store: the copy failed at {Step} ({ExceptionType}: {Message}); the connection's own list is kept as read, nothing else changed.",
            step, exception.GetType().Name, exception.Message);
}
