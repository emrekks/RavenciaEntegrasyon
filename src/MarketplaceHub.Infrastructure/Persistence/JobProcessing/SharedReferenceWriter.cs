using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010 phase 4 (D6, 20 Dec 2026): a reference read of a shared list (SharedReferenceScopes: Trendyol, Hepsiburada, n11,
// Pazarama and PTT AVM; brands, categories, fields, values) writes the list into the shared store and keeps nothing but its snapshot
// row on the connection (ContentHash, count, read time, current): the readers take the entries from the store (ReferenceEntries.cs).
// Off with References:SharedStore:ConnectionWrites=true (or the copy itself off, References:SharedStore:Writes=false): the read
// writes the connection's rows as before D6 and copies them (SharedReferenceStore.CopyAsync). Every write here is part of the read's
// transaction and fails the read when it fails (the store is the list now; nothing falls back silently).
//   - Categories, fields and values: the read's list, from memory, as a difference (gone entries deleted, changed ones updated
//     where a column differs, new ones inserted), the entry count checked, then the list row (hash, count, read time). A mapping the
//     revalidation cannot move to the new list keeps its previous entry in a RETIRED- snapshot of the connection's own rows
//     (ReferenceMappingArchive).
//   - The brand list read again by a connection that keeps no rows of it: the difference (Kuyruk Faz 1B, ReferenceSyncService.BrandDiff)
//     against the shared list itself, in place, by the marketplace's id: the current entries are loaded as digests, the read streams
//     in, only the differences are written. The list row is locked (FOR UPDATE) and must still hold what was loaded; the shrink rule
//     is held against the store's count; a mapping whose brand vanishes or changes keeps its previous entry in a RETIRED- snapshot of
//     the connection's own rows, as before. A connection that still keeps its own rows (read before D6, or with the rollback setting)
//     takes the connection's diff path and copies (ReferenceSyncService.SyncBrandReferences).
//   - The first brand list of a marketplace (or the full-copy path, References:BrandDiffWrites=false): staged in the connection's
//     rows as before, copied into the store, and the staging rows deleted.
// One connection's read never moves another's list (SharedReferenceHolders; a brand list with one read for everybody carries them along:
// SharedBrandFollowers): while another active connection still reads the store's
// version, a read that differs from it keeps the new list in the reading connection's own rows and leaves the store as it is; an
// inactive one gets the version in its own rows first and the store moves. A read that changes nothing writes no entry (only the list
// row's read time), so the requirements cache, cleared by a statement on the entries, stays.
internal sealed class SharedReferenceWriter
{
    internal sealed record ListRow(Guid Id, string ContentHash, int ItemCount);

    private const int Chunk = 5_000;

    private readonly AppDbContext db;
    private readonly Guid tenantId;
    private readonly Guid connectionId;
    private readonly string platformCode;
    private readonly string environment;
    private readonly string resourceType;
    private readonly string scope;
    private readonly bool carriesFollowers;

    private SharedReferenceWriter(AppDbContext db, Guid tenantId, Guid connectionId, string platformCode, string environment, string resourceType, string scope, bool carriesFollowers)
    {
        this.db = db;
        this.tenantId = tenantId;
        this.connectionId = connectionId;
        this.platformCode = platformCode;
        this.environment = environment;
        this.resourceType = resourceType;
        this.scope = scope;
        this.carriesFollowers = carriesFollowers;
    }

    // The writer of this connection list, or null when the read keeps writing the connection's rows: the store off, its connection
    // writes on, or a list that is not shared (Shopify's own types).
    public static async Task<SharedReferenceWriter?> ForAsync(AppDbContext db, SharedReferenceStore? store, Guid tenantId, Guid connectionId, string resourceType, string scope,
        CancellationToken cancellationToken)
    {
        if (store is null || store.ConnectionWrites) return null;
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == connectionId)
            .Select(x => new { x.PlatformCode, x.Environment })
            .FirstOrDefaultAsync(cancellationToken);
        return connection is not null && SharedReferenceScopes.IsShared(connection.PlatformCode, resourceType)
            ? new SharedReferenceWriter(db, tenantId, connectionId, connection.PlatformCode, connection.Environment, resourceType, scope, store.OneBrandList)
            : null;
    }

    private Task<List<ListRow>> ListQueryAsync(bool forUpdate, CancellationToken cancellationToken)
    {
        var (platform, env, region, type, key) = (platformCode, environment, SharedReferenceScopes.NoRegion, resourceType, scope);
        return (forUpdate
            ? db.Database.SqlQuery<ListRow>($"""
                SELECT "Id", "ContentHash", "ItemCount" FROM integration.shared_reference_lists
                WHERE "PlatformCode" = {platform} AND "Environment" = {env} AND "Region" = {region} AND "ResourceType" = {type} AND "ScopeExternalId" = {key}
                FOR UPDATE
                """)
            : db.Database.SqlQuery<ListRow>($"""
                SELECT "Id", "ContentHash", "ItemCount" FROM integration.shared_reference_lists
                WHERE "PlatformCode" = {platform} AND "Environment" = {env} AND "Region" = {region} AND "ResourceType" = {type} AND "ScopeExternalId" = {key}
                """)).ToListAsync(cancellationToken);
    }

    public async Task<ListRow?> FindAsync(CancellationToken cancellationToken) => (await ListQueryAsync(false, cancellationToken)).SingleOrDefault();

    // The list row, made when missing, locked for the rest of the read's transaction (a second read of the list waits).
    private async Task<ListRow> LockAsync(string sourceVersion, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO integration.shared_reference_lists ("Id", "PlatformCode", "Environment", "Region", "ResourceType", "ScopeExternalId", "ContentHash", "ItemCount", "SourceVersion", "FetchedAt", "UpdatedAt")
            VALUES ({Guid.CreateVersion7()}, {platformCode}, {environment}, {SharedReferenceScopes.NoRegion}, {resourceType}, {scope}, 'NEW', 0, {sourceVersion}, {now.ToUniversalTime()}, {now.ToUniversalTime()})
            ON CONFLICT ("PlatformCode", "Environment", "Region", "ResourceType", "ScopeExternalId") DO NOTHING
            """, cancellationToken);
        return (await ListQueryAsync(true, cancellationToken)).Single();
    }

    private async Task<bool> ReadLaterAsync(Guid listId, DateTimeOffset than, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<DateTimeOffset>($"""SELECT "FetchedAt" AS "Value" FROM integration.shared_reference_lists WHERE "Id" = {listId}""").ToListAsync(cancellationToken)).Single() > than;

    // Whether this read may move the store's version (SharedReferenceHolders.MayMoveAsync): null while another active connection reads it,
    // unless the read carries those along (SharedBrandFollowers); an inactive one first gets the version in its own rows.
    private Task<SharedBrandFollowers?> MayMoveAsync(ListRow list, int readCount, DateTimeOffset now, CancellationToken cancellationToken) =>
        SharedBrandFollowers.MayMoveAsync(db, carriesFollowers, new(platformCode, environment, resourceType, scope, list.Id, list.ContentHash, list.ItemCount), readCount, tenantId, connectionId, now, cancellationToken);

    // A category, field or value list as the read built it (ordered, one entry per id): the difference to the store's list. False when
    // the store holds another version that another connection still reads: nothing is written, the caller keeps the list in the
    // connection's own rows.
    public async Task<bool> WriteAsync(IReadOnlyList<RemoteReferenceItem> ordered, string contentHash, string sourceVersion, DateTimeOffset now, CancellationToken cancellationToken, bool reused = false)
    {
        using var _ = LongStatements();
        var list = await LockAsync(sourceVersion, now, cancellationToken);
        // A list taken from the store (SharedReferenceReuse) never moves it back: whoever read it again meanwhile keeps the newer time and version.
        if (reused && await ReadLaterAsync(list.Id, now, cancellationToken)) return list.ContentHash == contentHash && list.ItemCount == ordered.Count;
        if (list.ContentHash != contentHash || list.ItemCount != ordered.Count)
        {
            if (await MayMoveAsync(list, ordered.Count, now, cancellationToken) is null) return false;
            var rows = ordered.Select((item, index) => new Row(item.ExternalId, item.ParentExternalId, item.Name, item.Name.Trim().ToUpperInvariant(), item.Path, item.Depth, item.IsLeaf,
                item.IsActive, item.IsRequired, item.AllowsCustomValue, item.AllowsMultipleValues, TextValues.Sha256Hex(item.RawJson), index)).ToArray();
            await db.Database.ExecuteSqlRawAsync("""
                DELETE FROM integration.shared_reference_items t WHERE t."ListId" = @list AND NOT (t."ExternalId" = ANY(@externals))
                """, [new NpgsqlParameter("list", list.Id), Array("externals", NpgsqlDbType.Text, rows.Select(x => x.ExternalId).ToArray())], cancellationToken);
            foreach (var chunk in rows.Chunk(Chunk))
            {
                await db.Database.ExecuteSqlRawAsync("""
                    UPDATE integration.shared_reference_items t
                    SET "ParentExternalId" = u.parent, "Name" = u.name, "NormalizedName" = u.normalized, "Path" = u.path, "Depth" = u.depth, "IsLeaf" = u.leaf,
                        "IsActive" = u.active, "IsRequired" = u.required, "AllowsCustomValue" = u.custom, "AllowsMultipleValues" = u.multiple,
                        "PayloadHash" = u.payload, "SortOrder" = u.sort
                    FROM unnest(@externals, @parents, @names, @normalized, @paths, @depths, @leaves, @actives, @required, @custom, @multiple, @payloads, @sorts)
                        AS u(external, parent, name, normalized, path, depth, leaf, active, required, custom, multiple, payload, sort)
                    WHERE t."ListId" = @list AND t."ExternalId" = u.external
                      AND (t."ParentExternalId", t."Name", t."NormalizedName", t."Path", t."Depth", t."IsLeaf", t."IsActive", t."IsRequired", t."AllowsCustomValue",
                           t."AllowsMultipleValues", t."PayloadHash", t."SortOrder")
                          IS DISTINCT FROM (u.parent, u.name, u.normalized, u.path, u.depth, u.leaf, u.active, u.required, u.custom, u.multiple, u.payload, u.sort)
                    """, [new NpgsqlParameter("list", list.Id), .. Arrays(chunk)], cancellationToken);
                await InsertAsync(list.Id, chunk, cancellationToken);
            }
        }
        await FinishAsync(list.Id, contentHash, ordered.Count, sourceVersion, now, cancellationToken);
        return true;
    }

    // A list staged in the connection's rows (the brand full-copy path): copied into the store as a difference. False, as WriteAsync,
    // when another connection still reads the store's other version: the staged rows stay the connection's own.
    public async Task<bool> CopyFromSnapshotAsync(Guid sourceSnapshotId, string contentHash, int itemCount, string sourceVersion, DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var _ = LongStatements();
        var list = await LockAsync(sourceVersion, now, cancellationToken);
        SharedBrandFollowers? followers = null;
        if (list.ContentHash != contentHash || list.ItemCount != itemCount)
        {
            followers = await MayMoveAsync(list, itemCount, now, cancellationToken);
            if (followers is null) return false;
            var (listId, source, type) = (list.Id, sourceSnapshotId, resourceType);
            // A staging snapshot written in this transaction against the store's list: joins without nested loops (SharedReferenceStore.NestedLoopsOffAsync).
            var nestedLoops = await SharedReferenceStore.NestedLoopsOffAsync(db, cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM integration.shared_reference_items t
                WHERE t."ListId" = {listId}
                  AND NOT EXISTS (SELECT 1 FROM integration.reference_items r WHERE r."TenantId" = {tenantId} AND r."SnapshotId" = {source} AND r."ResourceType" = {type} AND r."ExternalId" = t."ExternalId")
                """, cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE integration.shared_reference_items t
                SET "ParentExternalId" = r."ParentExternalId", "Name" = r."Name", "NormalizedName" = r."NormalizedName", "Path" = r."Path", "Depth" = r."Depth",
                    "IsLeaf" = r."IsLeaf", "IsActive" = r."IsActive", "IsRequired" = r."IsRequired", "AllowsCustomValue" = r."AllowsCustomValue",
                    "AllowsMultipleValues" = r."AllowsMultipleValues", "PayloadHash" = r."PayloadHash", "SortOrder" = r."SortOrder"
                FROM integration.reference_items r
                WHERE r."TenantId" = {tenantId} AND r."SnapshotId" = {source} AND r."ResourceType" = {type} AND t."ListId" = {listId} AND t."ExternalId" = r."ExternalId"
                  AND (t."ParentExternalId", t."Name", t."NormalizedName", t."Path", t."Depth", t."IsLeaf", t."IsActive", t."IsRequired", t."AllowsCustomValue",
                       t."AllowsMultipleValues", t."PayloadHash", t."SortOrder")
                      IS DISTINCT FROM (r."ParentExternalId", r."Name", r."NormalizedName", r."Path", r."Depth", r."IsLeaf", r."IsActive", r."IsRequired",
                       r."AllowsCustomValue", r."AllowsMultipleValues", r."PayloadHash", r."SortOrder")
                """, cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.shared_reference_items ("ListId", "ExternalId", "ParentExternalId", "Name", "NormalizedName", "Path", "Depth", "IsLeaf", "IsActive",
                    "IsRequired", "AllowsCustomValue", "AllowsMultipleValues", "PayloadHash", "SortOrder")
                SELECT {listId}, r."ExternalId", r."ParentExternalId", r."Name", r."NormalizedName", r."Path", r."Depth", r."IsLeaf", r."IsActive", r."IsRequired",
                       r."AllowsCustomValue", r."AllowsMultipleValues", r."PayloadHash", r."SortOrder"
                FROM integration.reference_items r
                WHERE r."TenantId" = {tenantId} AND r."SnapshotId" = {source} AND r."ResourceType" = {type}
                  AND NOT EXISTS (SELECT 1 FROM integration.shared_reference_items t WHERE t."ListId" = {listId} AND t."ExternalId" = r."ExternalId")
                """, cancellationToken);
            await SharedReferenceStore.NestedLoopsBackAsync(db, nestedLoops, cancellationToken);
        }
        await FinishAsync(list.Id, contentHash, itemCount, sourceVersion, now, cancellationToken);
        if (followers is not null) await followers.CarryAsync(contentHash, itemCount, now, cancellationToken);
        return true;
    }

    // The store's statements get the copy's longer limit (SharedReferenceStore.CopyCommandTimeout: a first list of 825k brands is one
    // insert); the context's own limit comes back when the write ends.
    private Restore LongStatements()
    {
        var before = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(SharedReferenceStore.CopyCommandTimeout);
        return new Restore(() => db.Database.SetCommandTimeout(before));
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    // The connection keeps no rows of a shared list: the staging rows go once the store holds them.
    public Task DropConnectionRowsAsync(Guid snapshotId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM integration.reference_items WHERE "TenantId" = {tenantId} AND "SnapshotId" = {snapshotId}""", cancellationToken);

    // The entry count checked against the list the read took, then the list row: what readers match a snapshot by.
    private async Task FinishAsync(Guid listId, string contentHash, int itemCount, string sourceVersion, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stored = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM integration.shared_reference_items WHERE "ListId" = {listId}""").SingleAsync(cancellationToken);
        if (stored != itemCount)
            throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_SHARED_COUNT_MISMATCH",
                $"Ortak referans listesi yazıldıktan sonra {stored} kayıt tutuyor, okunan {itemCount}; değişiklik geri alındı, liste korunuyor."));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE integration.shared_reference_lists
            SET "ContentHash" = {contentHash}, "ItemCount" = {itemCount}, "SourceVersion" = {sourceVersion}, "FetchedAt" = {now.ToUniversalTime()}, "UpdatedAt" = {now.ToUniversalTime()}
            WHERE "Id" = {listId}
            """, cancellationToken);
    }

    // ---- the brand list read again, against the shared list in place ----

    internal sealed record BrandDiffHooks(
        Func<int, int, DateTimeOffset, CancellationToken, Task> RefuseUntrusted,
        Func<CancellationToken, Task<string>> SourceVersion,
        Func<ReferenceSnapshot, DateTimeOffset, CancellationToken, Task> Revalidate,
        Func<DateTimeOffset, CancellationToken, Task> ResolveShrink);

    // True when the list was written as a difference; false when the store holds no brand list of the marketplace yet (the caller
    // stores the first one whole). Every other outcome throws the job's result and leaves the store as it was. The connection keeps no
    // rows of its brand list here (ReferenceSyncService.SyncBrandReferences sends one that does to the connection's diff path). While
    // another connection still reads the store's version (SharedReferenceHolders), a read that differs from it is kept in this
    // connection's own rows (the store's version copied, the difference applied to the copy) and the store stays as it is.
    public async Task<bool> SyncBrandsByDiffAsync(IAsyncEnumerable<List<RemoteReferenceItem>> pages, BrandDiffHooks hooks, TimeProvider timeProvider, JobRunContext run,
        CancellationToken cancellationToken)
    {
        var list = await FindAsync(cancellationToken);
        if (list is null || list.ItemCount <= 0) return false;
        var current = await LoadBrandRowsAsync(list, cancellationToken);
        if (current is null) return false;
        var diff = await ReferenceSyncService.DiffBrandListAsync(current, pages, cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (diff.ReadCount == 0)
            throw new JobProcessingException(JobExecutionResult.Blocked("REFERENCE_EMPTY_RESPONSE", "Marka listesi salt-okunur çağrısı boş koleksiyon döndürdü; mevcut liste korunuyor."));
        // The shrink rule against the store's list: a part of a list never removes the rest, whichever connection read it.
        await hooks.RefuseUntrusted(current.Count, diff.ReadCount, now, cancellationToken);
        var sourceVersion = await hooks.SourceVersion(cancellationToken);

        using var longStatements = LongStatements();
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var locked = (await ListQueryAsync(true, cancellationToken)).SingleOrDefault();
        // Another read changed the list since it was loaded: this one is compared again on the next attempt.
        if (locked != list)
            throw new JobProcessingException(JobExecutionResult.Retry(ReferenceSyncService.BrandListMovedCode,
                "Marka listesi bu okuma sürerken başka bir çalışmada değişti; liste bir sonraki denemede yeniden karşılaştırılacak.", TimeSpan.FromMinutes(2)));
        var snapshot = await db.ReferenceSnapshots
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "BRANDS" && x.ScopeExternalId == "" && x.IsCurrent)
            .OrderByDescending(x => x.FetchedAt)
            .FirstOrDefaultAsync(cancellationToken);
        var contentHash = list.ContentHash;
        var followers = diff.IsEmpty ? null : await MayMoveAsync(list, diff.ReadCount, now, cancellationToken);
        var ownCopy = !diff.IsEmpty && followers is null;
        if (!diff.IsEmpty)
        {
            if (snapshot is not null) await RetireChangedMappedBrandsAsync(snapshot, list.Id, diff, cancellationToken);
            if (ownCopy)
            {
                snapshot ??= await NewBrandSnapshotAsync(sourceVersion, now, cancellationToken);
                contentHash = await KeepOwnCopyAsync(snapshot.Id, list.Id, diff, cancellationToken);
            }
            else
            {
                foreach (var chunk in diff.Vanished.Select(x => x.ExternalId).Chunk(Chunk))
                    await db.Database.ExecuteSqlRawAsync("""DELETE FROM integration.shared_reference_items WHERE "ListId" = @list AND "ExternalId" = ANY(@externals)""",
                        [new NpgsqlParameter("list", list.Id), Array("externals", NpgsqlDbType.Text, chunk)], cancellationToken);
                foreach (var chunk in diff.Changed.Select(x => BrandRowOf(x.Row)).Chunk(Chunk))
                    await db.Database.ExecuteSqlRawAsync("""
                        UPDATE integration.shared_reference_items AS t
                        SET "Name" = u.name, "NormalizedName" = u.normalized, "Path" = u.path, "Depth" = u.depth, "IsLeaf" = u.leaf, "IsActive" = u.active,
                            "IsRequired" = u.required, "AllowsCustomValue" = u.custom, "AllowsMultipleValues" = u.multiple, "PayloadHash" = u.payload, "SortOrder" = u.sort
                        FROM unnest(@externals, @parents, @names, @normalized, @paths, @depths, @leaves, @actives, @required, @custom, @multiple, @payloads, @sorts)
                            AS u(external, parent, name, normalized, path, depth, leaf, active, required, custom, multiple, payload, sort)
                        WHERE t."ListId" = @list AND t."ExternalId" = u.external
                          AND (t."Name", t."NormalizedName", t."Path", t."Depth", t."IsLeaf", t."IsActive", t."IsRequired", t."AllowsCustomValue", t."AllowsMultipleValues", t."PayloadHash")
                              IS DISTINCT FROM (u.name, u.normalized, u.path, u.depth, u.leaf, u.active, u.required, u.custom, u.multiple, u.payload)
                        """, [new NpgsqlParameter("list", list.Id), .. Arrays(chunk)], cancellationToken);
                foreach (var chunk in diff.Added.Select(BrandRowOf).Chunk(Chunk)) await InsertAsync(list.Id, chunk, cancellationToken);
                var stored = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM integration.shared_reference_items WHERE "ListId" = {list.Id}""").SingleAsync(cancellationToken);
                if (stored != diff.ReadCount)
                    throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_DIFF_MISMATCH",
                        $"Marka listesi farkı uygulandıktan sonra {stored} kayıt kaldı, okunan {diff.ReadCount}; değişiklik geri alındı, paneldeki liste korunuyor."));
                contentHash = await HashAsync(db.Set<SharedReferenceItem>().AsNoTracking().Where(x => x.ListId == list.Id).OrderBy(x => x.ExternalId)
                    .Select(x => new { x.ExternalId, x.ParentExternalId, x.Name, x.Path, x.Depth, x.IsLeaf, x.IsActive, x.IsRequired, x.AllowsCustomValue, x.AllowsMultipleValues })
                    .AsAsyncEnumerable(), cancellationToken);
            }
        }
        if (!ownCopy)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE integration.shared_reference_lists
                SET "ContentHash" = {contentHash}, "ItemCount" = {diff.ReadCount}, "SourceVersion" = {sourceVersion}, "FetchedAt" = {now.ToUniversalTime()}, "UpdatedAt" = {now.ToUniversalTime()}
                WHERE "Id" = {list.Id}
                """, cancellationToken);
        if (followers is not null) await followers.CarryAsync(contentHash, diff.ReadCount, now, cancellationToken);
        // The connection's snapshot names the list it now reads; the content hash is unique per connection list, so an older snapshot of
        // the same content gives its hash up first.
        var keptId = snapshot?.Id ?? Guid.Empty;
        var clashes = await db.ReferenceSnapshots
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "BRANDS" && x.ScopeExternalId == "" && x.ContentHash == contentHash
                && x.Id != keptId)
            .ToListAsync(cancellationToken);
        foreach (var clash in clashes) clash.ContentHash = $"SUPERSEDED-{Guid.CreateVersion7():N}";
        if (clashes.Count > 0) await db.SaveChangesAsync(cancellationToken);
        if (snapshot is null)
        {
            snapshot = new ReferenceSnapshot
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                ResourceType = "BRANDS",
                ScopeExternalId = "",
                SourceVersion = sourceVersion,
                ContentHash = contentHash,
                FetchedAt = now,
                IsCurrent = true,
                ItemCount = diff.ReadCount
            };
            db.ReferenceSnapshots.Add(snapshot);
        }
        else
        {
            snapshot.ContentHash = contentHash;
            snapshot.ItemCount = diff.ReadCount;
            snapshot.SourceVersion = sourceVersion;
            snapshot.FetchedAt = now;
        }
        await hooks.ResolveShrink(now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await hooks.Revalidate(snapshot, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        run.InsertedCount += diff.Added.Count;
        run.UpdatedCount += diff.Changed.Count;
        run.ChangedCount += diff.Added.Count + diff.Changed.Count + diff.Vanished.Count;
        return true;
    }

    // The connection's first brand list kept in its own rows: its snapshot is saved first (the rows name it); the read sets its hash.
    private async Task<ReferenceSnapshot> NewBrandSnapshotAsync(string sourceVersion, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var snapshot = new ReferenceSnapshot
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            ResourceType = "BRANDS",
            ScopeExternalId = "",
            SourceVersion = sourceVersion,
            ContentHash = $"PENDING-{Guid.CreateVersion7():N}",
            FetchedAt = now,
            IsCurrent = true,
            ItemCount = 0
        };
        db.ReferenceSnapshots.Add(snapshot);
        await db.SaveChangesAsync(cancellationToken);
        return snapshot;
    }

    // Another connection still reads the store's version: this connection's newer list goes into its own rows, as before D6. The store's
    // version (the one this connection read until now) is copied, the difference applied to the copy by the marketplace's id, the count
    // checked; the hash is the one the connection's rows always gave (ReferenceSyncService.HashReferenceItemsAsync).
    private async Task<string> KeepOwnCopyAsync(Guid snapshotId, Guid listId, ReferenceSyncService.BrandDiff diff, CancellationToken cancellationToken)
    {
        var (tenant, connection) = (tenantId, connectionId);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO integration.reference_items ("Id", "TenantId", "ConnectionId", "SnapshotId", "ResourceType", "ExternalId", "ParentExternalId", "Name", "NormalizedName",
                "Path", "Depth", "IsLeaf", "IsActive", "IsRequired", "AllowsCustomValue", "AllowsMultipleValues", "PayloadHash", "SortOrder")
            SELECT gen_random_uuid(), {tenant}, {connection}, {snapshotId}, 'BRANDS', i."ExternalId", i."ParentExternalId", i."Name", i."NormalizedName", i."Path",
                   i."Depth", i."IsLeaf", i."IsActive", i."IsRequired", i."AllowsCustomValue", i."AllowsMultipleValues", i."PayloadHash", i."SortOrder"
            FROM integration.shared_reference_items i
            WHERE i."ListId" = {listId}
            """, cancellationToken);
        NpgsqlParameter[] own = [new("tenant", tenant), new("snapshot", snapshotId)];
        foreach (var chunk in diff.Vanished.Select(x => x.ExternalId).Chunk(Chunk))
            await db.Database.ExecuteSqlRawAsync("""
                DELETE FROM integration.reference_items WHERE "TenantId" = @tenant AND "SnapshotId" = @snapshot AND "ResourceType" = 'BRANDS' AND "ExternalId" = ANY(@externals)
                """, [.. Fresh(own), Array("externals", NpgsqlDbType.Text, chunk)], cancellationToken);
        foreach (var chunk in diff.Changed.Select(x => BrandRowOf(x.Row)).Chunk(Chunk))
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE integration.reference_items AS t
                SET "Name" = u.name, "NormalizedName" = u.normalized, "Path" = u.path, "Depth" = u.depth, "IsLeaf" = u.leaf, "IsActive" = u.active,
                    "IsRequired" = u.required, "AllowsCustomValue" = u.custom, "AllowsMultipleValues" = u.multiple, "PayloadHash" = u.payload, "SortOrder" = u.sort
                FROM unnest(@externals, @parents, @names, @normalized, @paths, @depths, @leaves, @actives, @required, @custom, @multiple, @payloads, @sorts)
                    AS u(external, parent, name, normalized, path, depth, leaf, active, required, custom, multiple, payload, sort)
                WHERE t."TenantId" = @tenant AND t."SnapshotId" = @snapshot AND t."ResourceType" = 'BRANDS' AND t."ExternalId" = u.external
                """, [.. Fresh(own), .. Arrays(chunk)], cancellationToken);
        foreach (var chunk in diff.Added.Select(BrandRowOf).Chunk(Chunk))
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO integration.reference_items ("Id", "TenantId", "ConnectionId", "SnapshotId", "ResourceType", "ExternalId", "ParentExternalId", "Name", "NormalizedName",
                    "Path", "Depth", "IsLeaf", "IsActive", "IsRequired", "AllowsCustomValue", "AllowsMultipleValues", "PayloadHash", "SortOrder")
                SELECT gen_random_uuid(), @tenant, @connection, @snapshot, 'BRANDS', u.external, u.parent, u.name, u.normalized, u.path, u.depth, u.leaf, u.active,
                       u.required, u.custom, u.multiple, u.payload, u.sort
                FROM unnest(@externals, @parents, @names, @normalized, @paths, @depths, @leaves, @actives, @required, @custom, @multiple, @payloads, @sorts)
                    AS u(external, parent, name, normalized, path, depth, leaf, active, required, custom, multiple, payload, sort)
                """, [.. Fresh(own), new NpgsqlParameter("connection", connection), .. Arrays(chunk)], cancellationToken);
        var count = await db.ReferenceItems.AsNoTracking().CountAsync(x => x.TenantId == tenant && x.SnapshotId == snapshotId, cancellationToken);
        if (count != diff.ReadCount)
            throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_DIFF_MISMATCH",
                $"Marka listesinin bağlantıdaki kopyası farktan sonra {count} kayıt tutuyor, okunan {diff.ReadCount}; değişiklik geri alındı, liste korunuyor."));
        return await HashAsync(db.ReferenceItems.AsNoTracking()
            .Where(x => x.TenantId == tenant && x.SnapshotId == snapshotId && x.ResourceType == "BRANDS")
            .OrderBy(x => x.ExternalId)
            .Select(x => new { x.ExternalId, x.ParentExternalId, x.Name, x.Path, x.Depth, x.IsLeaf, x.IsActive, x.IsRequired, x.AllowsCustomValue, x.AllowsMultipleValues })
            .AsAsyncEnumerable(), cancellationToken);
    }

    // A parameter belongs to one command: each statement gets its own copies.
    private static IEnumerable<NpgsqlParameter> Fresh(NpgsqlParameter[] parameters) => parameters.Select(x => new NpgsqlParameter(x.ParameterName, x.Value));

    // The store's brand list as digests (the columns ReferenceSyncService.BrandRowDigest reads), by the marketplace's id.
    private async Task<ReferenceSyncService.CurrentBrandRows?> LoadBrandRowsAsync(ListRow list, CancellationToken cancellationToken)
    {
        var index = new Dictionary<string, int>(list.ItemCount, StringComparer.Ordinal);
        var externalIds = new List<string>(list.ItemCount);
        var digests = new List<UInt128>(list.ItemCount);
        await foreach (var row in db.Set<SharedReferenceItem>().AsNoTracking().Where(x => x.ListId == list.Id)
            .Select(x => new { x.ExternalId, x.Name, x.NormalizedName, x.Path, x.Depth, x.IsLeaf, x.IsActive, x.IsRequired, x.AllowsCustomValue, x.AllowsMultipleValues, x.PayloadHash })
            .AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (!index.TryAdd(row.ExternalId, externalIds.Count)) continue;
            externalIds.Add(row.ExternalId);
            digests.Add(ReferenceSyncService.BrandRowDigest(new ReferenceSyncService.BrandRow(row.ExternalId, row.Name, row.NormalizedName, row.Path, row.Depth, row.IsLeaf,
                row.IsActive, row.IsRequired, row.AllowsCustomValue, row.AllowsMultipleValues, row.PayloadHash, 0)));
        }
        return externalIds.Count == 0 ? null : new(list.Id, list.ContentHash, default, index, new Guid[externalIds.Count], [.. externalIds], [.. digests]);
    }

    // As ReferenceSyncService.RetireChangedMappedBrandsAsync: a mapping on the connection's current snapshot whose brand vanishes, or
    // changes so that it would not be carried, keeps the store's previous entry in a not-current RETIRED- snapshot of its own rows.
    private async Task RetireChangedMappedBrandsAsync(ReferenceSnapshot snapshot, Guid listId, ReferenceSyncService.BrandDiff diff, CancellationToken cancellationToken)
    {
        var mappings = await db.BrandMappings
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == "" && x.Status == "VERIFIED" && x.SnapshotId == snapshot.Id)
            .ToListAsync(cancellationToken);
        if (mappings.Count == 0) return;
        var vanished = diff.Vanished.Select(x => x.ExternalId).ToHashSet(StringComparer.Ordinal);
        var changed = diff.Changed.ToDictionary(x => x.Row.ExternalId, x => x.Row, StringComparer.Ordinal);
        var touched = mappings.Where(x => vanished.Contains(x.ExternalId) || changed.ContainsKey(x.ExternalId)).ToList();
        if (touched.Count == 0) return;
        var touchedIds = touched.Select(x => x.ExternalId).Distinct(StringComparer.Ordinal).ToArray();
        var previous = await db.Set<SharedReferenceItem>().AsNoTracking()
            .Where(x => x.ListId == listId && touchedIds.Contains(x.ExternalId))
            .ToDictionaryAsync(x => x.ExternalId, x => ItemOf(x, snapshot.Id), StringComparer.Ordinal, cancellationToken);
        var retired = touched.Where(mapping => previous.TryGetValue(mapping.ExternalId, out var before)
                && (vanished.Contains(mapping.ExternalId) || !ReferenceMappingRevalidationPolicy.CanRevalidate("BRANDS", before, ItemOf(changed[mapping.ExternalId], snapshot.Id))))
            .ToList();
        if (retired.Count == 0) return;
        var retiredIds = retired.Select(x => x.ExternalId).Distinct(StringComparer.Ordinal).ToArray();
        var archive = new ReferenceSnapshot
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            ResourceType = "BRANDS",
            ScopeExternalId = "",
            SourceVersion = snapshot.SourceVersion,
            ContentHash = $"{ReferenceSyncService.RetiredSnapshotPrefix}{Guid.CreateVersion7():N}",
            FetchedAt = snapshot.FetchedAt,
            IsCurrent = false,
            ItemCount = retiredIds.Length
        };
        db.ReferenceSnapshots.Add(archive);
        await db.SaveChangesAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO integration.reference_items ("Id", "TenantId", "ConnectionId", "SnapshotId", "ResourceType", "ExternalId", "ParentExternalId", "Name", "NormalizedName", "Path",
                "Depth", "IsLeaf", "IsActive", "IsRequired", "AllowsCustomValue", "AllowsMultipleValues", "PayloadHash", "SortOrder")
            SELECT gen_random_uuid(), {tenantId}, {connectionId}, {archive.Id}, 'BRANDS', i."ExternalId", i."ParentExternalId", i."Name", i."NormalizedName", i."Path",
                   i."Depth", i."IsLeaf", i."IsActive", i."IsRequired", i."AllowsCustomValue", i."AllowsMultipleValues", i."PayloadHash", i."SortOrder"
            FROM integration.shared_reference_items i
            WHERE i."ListId" = {listId} AND i."ExternalId" = ANY({retiredIds})
            """, cancellationToken);
        foreach (var mapping in retired)
        {
            mapping.SnapshotId = archive.Id;
            mapping.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private ReferenceItem ItemOf(SharedReferenceItem x, Guid snapshotId) => new()
    {
        Id = Guid.Empty,
        TenantId = tenantId,
        ConnectionId = connectionId,
        SnapshotId = snapshotId,
        ResourceType = "BRANDS",
        ExternalId = x.ExternalId,
        ParentExternalId = x.ParentExternalId,
        Name = x.Name,
        NormalizedName = x.NormalizedName,
        Path = x.Path,
        Depth = x.Depth,
        IsLeaf = x.IsLeaf,
        IsActive = x.IsActive,
        IsRequired = x.IsRequired,
        AllowsCustomValue = x.AllowsCustomValue,
        AllowsMultipleValues = x.AllowsMultipleValues,
        PayloadHash = x.PayloadHash,
        SortOrder = x.SortOrder
    };

    private ReferenceItem ItemOf(ReferenceSyncService.BrandRow x, Guid snapshotId) => new()
    {
        Id = Guid.Empty,
        TenantId = tenantId,
        ConnectionId = connectionId,
        SnapshotId = snapshotId,
        ResourceType = "BRANDS",
        ExternalId = x.ExternalId,
        ParentExternalId = null,
        Name = x.Name,
        NormalizedName = x.NormalizedName,
        Path = x.Path,
        Depth = x.Depth,
        IsLeaf = x.IsLeaf,
        IsActive = x.IsActive,
        IsRequired = x.IsRequired,
        AllowsCustomValue = x.AllowsCustomValue,
        AllowsMultipleValues = x.AllowsMultipleValues,
        PayloadHash = x.PayloadHash,
        SortOrder = x.SortOrder
    };

    // ---- rows and their arrays ----

    private sealed record Row(string ExternalId, string? ParentExternalId, string Name, string NormalizedName, string Path, int Depth, bool IsLeaf, bool IsActive,
        bool? IsRequired, bool? AllowsCustomValue, bool? AllowsMultipleValues, string PayloadHash, int SortOrder);

    private static Row BrandRowOf(ReferenceSyncService.BrandRow x) =>
        new(x.ExternalId, null, x.Name, x.NormalizedName, x.Path, x.Depth, x.IsLeaf, x.IsActive, x.IsRequired, x.AllowsCustomValue, x.AllowsMultipleValues, x.PayloadHash, x.SortOrder);

    private Task InsertAsync(Guid listId, Row[] rows, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync("""
            INSERT INTO integration.shared_reference_items ("ListId", "ExternalId", "ParentExternalId", "Name", "NormalizedName", "Path", "Depth", "IsLeaf", "IsActive",
                "IsRequired", "AllowsCustomValue", "AllowsMultipleValues", "PayloadHash", "SortOrder")
            SELECT @list, u.external, u.parent, u.name, u.normalized, u.path, u.depth, u.leaf, u.active, u.required, u.custom, u.multiple, u.payload, u.sort
            FROM unnest(@externals, @parents, @names, @normalized, @paths, @depths, @leaves, @actives, @required, @custom, @multiple, @payloads, @sorts)
                AS u(external, parent, name, normalized, path, depth, leaf, active, required, custom, multiple, payload, sort)
            WHERE NOT EXISTS (SELECT 1 FROM integration.shared_reference_items t WHERE t."ListId" = @list AND t."ExternalId" = u.external)
            """, [new NpgsqlParameter("list", listId), .. Arrays(rows)], cancellationToken);

    private static NpgsqlParameter Array<T>(string name, NpgsqlDbType type, T[] values) => new(name, NpgsqlDbType.Array | type) { Value = values };

    private static IEnumerable<NpgsqlParameter> Arrays(Row[] rows) =>
    [
        Array("externals", NpgsqlDbType.Text, rows.Select(x => x.ExternalId).ToArray()),
        Array("parents", NpgsqlDbType.Text, rows.Select(x => x.ParentExternalId).ToArray()),
        Array("names", NpgsqlDbType.Text, rows.Select(x => x.Name).ToArray()),
        Array("normalized", NpgsqlDbType.Text, rows.Select(x => x.NormalizedName).ToArray()),
        Array("paths", NpgsqlDbType.Text, rows.Select(x => x.Path).ToArray()),
        Array("depths", NpgsqlDbType.Integer, rows.Select(x => x.Depth).ToArray()),
        Array("leaves", NpgsqlDbType.Boolean, rows.Select(x => x.IsLeaf).ToArray()),
        Array("actives", NpgsqlDbType.Boolean, rows.Select(x => x.IsActive).ToArray()),
        Array("required", NpgsqlDbType.Boolean, rows.Select(x => x.IsRequired).ToArray()),
        Array("custom", NpgsqlDbType.Boolean, rows.Select(x => x.AllowsCustomValue).ToArray()),
        Array("multiple", NpgsqlDbType.Boolean, rows.Select(x => x.AllowsMultipleValues).ToArray()),
        Array("payloads", NpgsqlDbType.Text, rows.Select(x => x.PayloadHash).ToArray()),
        Array("sorts", NpgsqlDbType.Integer, rows.Select(x => x.SortOrder).ToArray()),
    ];

    // The content hash of a brand list (its entries by id, every content column but the payload hash and the position): one
    // implementation for the connection's rows (ReferenceSyncService) and the store's, so the same list has the same hash either way.
    internal static async Task<string> HashAsync<T>(IAsyncEnumerable<T> entries, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes("["));
        var first = true;
        await foreach (var item in entries.WithCancellation(cancellationToken))
        {
            if (!first) hash.AppendData(Encoding.UTF8.GetBytes(","));
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(item));
            first = false;
        }
        hash.AppendData(Encoding.UTF8.GetBytes("]"));
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
