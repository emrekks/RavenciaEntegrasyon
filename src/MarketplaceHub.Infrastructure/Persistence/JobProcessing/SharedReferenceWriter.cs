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
//     revalidation cannot move to the new list keeps its previous entry in a RETIRED- snapshot of the connection's own rows.
//   - The brand list read again: the difference (Kuyruk Faz 1B, ReferenceSyncService.BrandDiff) against the shared list itself, in
//     place, by the marketplace's id: the current entries are loaded as digests, the read streams in, only the differences are
//     written. The list row is locked (FOR UPDATE) and must still hold what was loaded; a mapping whose brand vanishes or changes
//     keeps its previous entry in a RETIRED- snapshot of the connection's own rows, as before.
//   - The first brand list of a marketplace (or the full-copy path, References:BrandDiffWrites=false): staged in the connection's
//     rows as before, copied into the store, and the staging rows deleted.
// Two connections of one marketplace share the list: the last read is the store's list, and a connection whose snapshot no longer
// matches it reads that list all the same while its snapshot is current and holds no rows (ReferenceEntries.cs).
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

    private SharedReferenceWriter(AppDbContext db, Guid tenantId, Guid connectionId, string platformCode, string environment, string resourceType, string scope)
    {
        this.db = db;
        this.tenantId = tenantId;
        this.connectionId = connectionId;
        this.platformCode = platformCode;
        this.environment = environment;
        this.resourceType = resourceType;
        this.scope = scope;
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
            ? new SharedReferenceWriter(db, tenantId, connectionId, connection.PlatformCode, connection.Environment, resourceType, scope)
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

    // The entries the connection's mappings on its other snapshots point at, read before the list changes: the mapping revalidation
    // compares them with the new list once it is written (ReferenceSyncService.RevalidateSnapshotMappingsAsync).
    public async Task<IReadOnlyDictionary<(Guid SnapshotId, string ExternalId), ReferenceItem>> PreviousMappedItemsAsync(Guid currentSnapshotId, CancellationToken cancellationToken)
    {
        var mappings = Mappings();
        if (mappings is null) return new Dictionary<(Guid, string), ReferenceItem>();
        var pairs = await mappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == scope && x.Status == "VERIFIED" && x.SnapshotId != currentSnapshotId)
            .Select(x => new { x.SnapshotId, x.ExternalId })
            .ToListAsync(cancellationToken);
        if (pairs.Count == 0) return new Dictionary<(Guid, string), ReferenceItem>();
        var snapshotIds = pairs.Select(x => x.SnapshotId).Distinct().ToArray();
        var externalIds = pairs.Select(x => x.ExternalId).Distinct().ToArray();
        var items = await db.ReferenceEntriesOf(tenantId)
            .Where(x => x.ResourceType == resourceType && snapshotIds.Contains(x.SnapshotId) && externalIds.Contains(x.ExternalId))
            .ToListAsync(cancellationToken);
        return items.ToDictionary(x => (x.SnapshotId, x.ExternalId));
    }

    private IQueryable<CatalogMapping>? Mappings() => resourceType switch
    {
        "CATEGORIES" => db.CategoryMappings,
        "BRANDS" => db.BrandMappings,
        "CATEGORY_ATTRIBUTES" => db.AttributeMappings,
        "ATTRIBUTE_VALUES" => db.AttributeValueMappings,
        _ => null,
    };

    // A mapping the revalidation left on an earlier snapshot whose entry can no longer be read (that snapshot kept no rows of its own:
    // its list lived in the store, which now holds the new read) keeps the entry read before the store changed in a not-current
    // RETIRED- snapshot of the connection's own rows, as the brand diff does (RetireChangedMappedBrandsAsync). Before D6 the earlier
    // snapshot kept its rows; without this the mapping would point at nothing, and a later read that brings its entry back could not
    // move it to the current list again (the revalidation compares the previous entry with the new one).
    public async Task RetireUnreadableMappingsAsync(IReadOnlyDictionary<(Guid SnapshotId, string ExternalId), ReferenceItem> previous, Guid currentSnapshotId,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var query = Mappings();
        if (query is null || previous.Count == 0) return;
        var left = (await query
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == scope && x.Status == "VERIFIED" && x.SnapshotId != currentSnapshotId)
                .ToListAsync(cancellationToken))
            .Where(x => previous.ContainsKey((x.SnapshotId, x.ExternalId)))
            .ToList();
        if (left.Count == 0) return;
        var snapshotIds = left.Select(x => x.SnapshotId).Distinct().ToArray();
        var externalIds = left.Select(x => x.ExternalId).Distinct().ToArray();
        var readable = (await db.ReferenceEntriesOf(tenantId)
                .Where(x => x.ResourceType == resourceType && snapshotIds.Contains(x.SnapshotId) && externalIds.Contains(x.ExternalId))
                .Select(x => new { x.SnapshotId, x.ExternalId })
                .ToListAsync(cancellationToken))
            .Select(x => (x.SnapshotId, x.ExternalId))
            .ToHashSet();
        var unreadable = left.Where(x => !readable.Contains((x.SnapshotId, x.ExternalId))).ToList();
        if (unreadable.Count == 0) return;
        var sources = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && snapshotIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        // One archive per earlier snapshot: two of them may hold different entries under the same id.
        foreach (var group in unreadable.GroupBy(x => x.SnapshotId))
        {
            var entries = group.Select(x => x.ExternalId).Distinct(StringComparer.Ordinal).Select(id => previous[(group.Key, id)]).ToList();
            var source = sources.GetValueOrDefault(group.Key);
            var archive = new ReferenceSnapshot
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                ResourceType = resourceType,
                ScopeExternalId = scope,
                SourceVersion = source?.SourceVersion ?? "",
                ContentHash = $"{ReferenceSyncService.RetiredSnapshotPrefix}{Guid.CreateVersion7():N}",
                FetchedAt = source?.FetchedAt ?? now,
                IsCurrent = false,
                ItemCount = entries.Count
            };
            db.ReferenceSnapshots.Add(archive);
            foreach (var entry in entries)
                db.ReferenceItems.Add(new ReferenceItem
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    ConnectionId = connectionId,
                    SnapshotId = archive.Id,
                    ResourceType = resourceType,
                    ExternalId = entry.ExternalId,
                    ParentExternalId = entry.ParentExternalId,
                    Name = entry.Name,
                    NormalizedName = entry.NormalizedName,
                    Path = entry.Path,
                    Depth = entry.Depth,
                    IsLeaf = entry.IsLeaf,
                    IsActive = entry.IsActive,
                    IsRequired = entry.IsRequired,
                    AllowsCustomValue = entry.AllowsCustomValue,
                    AllowsMultipleValues = entry.AllowsMultipleValues,
                    PayloadHash = entry.PayloadHash,
                    SortOrder = entry.SortOrder
                });
            foreach (var mapping in group)
            {
                mapping.SnapshotId = archive.Id;
                mapping.BumpVersion();
            }
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    // A category, field or value list as the read built it (ordered, one entry per id): the difference to the store's list.
    public async Task WriteAsync(IReadOnlyList<RemoteReferenceItem> ordered, string contentHash, string sourceVersion, DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var _ = LongStatements();
        var list = await LockAsync(sourceVersion, now, cancellationToken);
        if (list.ContentHash != contentHash || list.ItemCount != ordered.Count)
        {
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
                           t."AllowsMultipleValues", t."PayloadHash")
                          IS DISTINCT FROM (u.parent, u.name, u.normalized, u.path, u.depth, u.leaf, u.active, u.required, u.custom, u.multiple, u.payload)
                    """, [new NpgsqlParameter("list", list.Id), .. Arrays(chunk)], cancellationToken);
                await InsertAsync(list.Id, chunk, cancellationToken);
            }
        }
        await FinishAsync(list.Id, contentHash, ordered.Count, sourceVersion, now, cancellationToken);
    }

    // A list staged in the connection's rows (the brand full-copy path): copied into the store as a difference.
    public async Task CopyFromSnapshotAsync(Guid sourceSnapshotId, string contentHash, int itemCount, string sourceVersion, DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var _ = LongStatements();
        var list = await LockAsync(sourceVersion, now, cancellationToken);
        if (list.ContentHash != contentHash || list.ItemCount != itemCount)
        {
            var (listId, source, type) = (list.Id, sourceSnapshotId, resourceType);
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
                       t."AllowsMultipleValues", t."PayloadHash")
                      IS DISTINCT FROM (r."ParentExternalId", r."Name", r."NormalizedName", r."Path", r."Depth", r."IsLeaf", r."IsActive", r."IsRequired",
                       r."AllowsCustomValue", r."AllowsMultipleValues", r."PayloadHash")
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
        }
        await FinishAsync(list.Id, contentHash, itemCount, sourceVersion, now, cancellationToken);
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
    // stores the first one whole). Every other outcome throws the job's result and leaves the store as it was.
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
        if (!diff.IsEmpty)
        {
            if (snapshot is not null) await RetireChangedMappedBrandsAsync(snapshot, list.Id, diff, cancellationToken);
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
            if (snapshot is not null) await FollowOwnRowsAsync(snapshot, list, diff, cancellationToken);
            contentHash = await HashAsync(db.Set<SharedReferenceItem>().AsNoTracking().Where(x => x.ListId == list.Id).OrderBy(x => x.ExternalId)
                .Select(x => new { x.ExternalId, x.ParentExternalId, x.Name, x.Path, x.Depth, x.IsLeaf, x.IsActive, x.IsRequired, x.AllowsCustomValue, x.AllowsMultipleValues })
                .AsAsyncEnumerable(), cancellationToken);
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE integration.shared_reference_lists
            SET "ContentHash" = {contentHash}, "ItemCount" = {diff.ReadCount}, "SourceVersion" = {sourceVersion}, "FetchedAt" = {now.ToUniversalTime()}, "UpdatedAt" = {now.ToUniversalTime()}
            WHERE "Id" = {list.Id}
            """, cancellationToken);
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

    // A snapshot read before D6 (or while References:SharedStore:ConnectionWrites was on) still holds its own rows until D7 removes them.
    // The list changes in place, so those rows would turn stale under the new hash: what still reads them (the brand picker with
    // References:SharedStore:Reads off, the verifier) would meet the old list. While they held the store's list (the same hash) they
    // take the same difference; rows of another version are dropped, and the snapshot reads the store's list like every rowless one.
    private async Task FollowOwnRowsAsync(ReferenceSnapshot snapshot, ListRow list, ReferenceSyncService.BrandDiff diff, CancellationToken cancellationToken)
    {
        var (tenant, snapshotId) = (tenantId, snapshot.Id);
        if (!await db.ReferenceItems.AsNoTracking().AnyAsync(x => x.TenantId == tenant && x.SnapshotId == snapshotId, cancellationToken)) return;
        if (!string.Equals(snapshot.ContentHash, list.ContentHash, StringComparison.Ordinal) || snapshot.ItemCount != list.ItemCount)
        {
            await DropConnectionRowsAsync(snapshotId, cancellationToken);
            return;
        }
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
                """, [.. Fresh(own), new NpgsqlParameter("connection", connectionId), .. Arrays(chunk)], cancellationToken);
        var count = await db.ReferenceItems.AsNoTracking().CountAsync(x => x.TenantId == tenant && x.SnapshotId == snapshotId, cancellationToken);
        if (count != diff.ReadCount)
            throw new JobProcessingException(JobExecutionResult.ManualReview("REFERENCE_DIFF_MISMATCH",
                $"Marka listesinin bağlantıdaki eski kopyası farktan sonra {count} kayıt tutuyor, okunan {diff.ReadCount}; değişiklik geri alındı, liste korunuyor."));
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
