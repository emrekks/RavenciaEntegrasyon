using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// One read of a brand list for every workspace (References:SharedStore:OneBrandList). The other workspaces take the list from the store
// (SharedBrandList.TakeAsync) and never read it themselves, so the rule that a read leaves the store alone while another
// active connection reads its version (SharedReferenceHolders) would never let it move again. With the switch on a read of a brand list
// carries those connections along in its own transaction instead: their snapshot names the new version, and a mapping whose brand vanished
// or changed keeps the entry it was verified on in a RETIRED- snapshot, exactly as its own read would have left it.
// The store still stays, and the reader keeps its list in its own rows, when
//   - the installation's own workspace holds the version: only its own read moves its list;
//   - the read lacks more of the version than the shrink rule allows: an approval ("Küçülmeyi Onayla") is one workspace's, not everybody's;
//   - a connection holds the version by an earlier snapshot, not by its current one.
internal sealed class SharedBrandFollowers
{
    private sealed record Mapped(Guid Id, Guid TenantId, Guid SnapshotId, string ExternalId);

    private readonly AppDbContext db;
    private readonly Guid listId;
    private readonly IReadOnlyList<SharedReferenceHolders.Holder> holders;
    private readonly IReadOnlyList<Mapped> mappings;
    private readonly Dictionary<string, SharedReferenceItem> before;

    private SharedBrandFollowers(AppDbContext db, Guid listId, IReadOnlyList<SharedReferenceHolders.Holder> holders, IReadOnlyList<Mapped> mappings, Dictionary<string, SharedReferenceItem> before)
    {
        this.db = db;
        this.listId = listId;
        this.holders = holders;
        this.mappings = mappings;
        this.before = before;
    }

    // Asked before the store's entries change, with the list row locked. Null: the store stays, the reader keeps its list in its own rows.
    public static async Task<SharedBrandFollowers?> MayMoveAsync(AppDbContext db, bool carries, SharedReferenceHolders.Version version, int readCount, Guid tenantId, Guid connectionId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (carries && version.ResourceType == ReferenceListShrink.Brands && ReferenceListShrink.IsTrustedSize(readCount, version.ItemCount, version.ResourceType))
        {
            var holders = await SharedReferenceHolders.ActiveOthersAsync(db, version, tenantId, connectionId, now, cancellationToken);
            if (holders.Count > 0 && holders.All(x => x.IsCurrent) && await HostWorkspace.FindAsync(db, cancellationToken) is { } host && holders.All(x => x.TenantId != host))
            {
                var snapshots = holders.Select(x => x.Id).ToArray();
                await SharedReferenceHolders.KeepOthersAsync(db, version, tenantId, connectionId, snapshots, now, cancellationToken);
                var mappings = await db.Database.SqlQuery<Mapped>($"""
                    /* shared_reference_store: the brand mappings of the connections that follow the store */
                    SELECT m."Id", m."TenantId", m."SnapshotId", m."ExternalId" FROM catalog.brand_mappings m
                    WHERE m."SnapshotId" = ANY({snapshots}) AND m."ScopeExternalId" = '' AND m."Status" = 'VERIFIED'
                    """).ToListAsync(cancellationToken);
                return new(db, version.ListId, holders, mappings, await EntriesAsync(db, version.ListId, mappings, cancellationToken));
            }
        }
        return await SharedReferenceHolders.MayMoveAsync(db, version, tenantId, connectionId, now, cancellationToken) ? new(db, version.ListId, [], [], []) : null;
    }

    private static async Task<Dictionary<string, SharedReferenceItem>> EntriesAsync(AppDbContext db, Guid listId, IReadOnlyList<Mapped> mappings, CancellationToken cancellationToken)
    {
        var externalIds = mappings.Select(x => x.ExternalId).Distinct(StringComparer.Ordinal).ToArray();
        return externalIds.Length == 0 ? [] : await db.Set<SharedReferenceItem>().AsNoTracking()
            .Where(x => x.ListId == listId && externalIds.Contains(x.ExternalId))
            .ToDictionaryAsync(x => x.ExternalId, StringComparer.Ordinal, cancellationToken);
    }

    // The store's entries and its list row hold the new version now: the followers' snapshots name it. Their read time stays theirs: their own
    // read falls due as before, takes the list (SharedBrandList) and moves back a mapping whose brand returned.
    public async Task CarryAsync(string contentHash, int itemCount, CancellationToken cancellationToken)
    {
        if (holders.Count == 0) return;
        var after = await EntriesAsync(db, listId, mappings, cancellationToken);
        var left = mappings.Where(x => before.TryGetValue(x.ExternalId, out var was)
            && !(after.TryGetValue(x.ExternalId, out var now) && ReferenceMappingRevalidationPolicy.CanRevalidate(ReferenceListShrink.Brands, AsItem(was), AsItem(now))));
        foreach (var group in left.GroupBy(x => x.SnapshotId)) await RetireAsync(holders.Single(x => x.Id == group.Key), [.. group], cancellationToken);
        var snapshots = holders.Select(x => x.Id).ToArray();
        // The content hash is unique per connection list: an earlier snapshot of the same content gives its hash up first.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            /* shared_reference_store: the connections that follow the store name its new version */
            UPDATE integration.reference_snapshots o SET "ContentHash" = 'SUPERSEDED-' || replace(gen_random_uuid()::text, '-', '')
            FROM integration.reference_snapshots s
            WHERE s."Id" = ANY({snapshots}) AND o."TenantId" = s."TenantId" AND o."ConnectionId" = s."ConnectionId" AND o."ResourceType" = s."ResourceType"
              AND o."ScopeExternalId" = s."ScopeExternalId" AND o."ContentHash" = {contentHash} AND o."Id" <> s."Id"
            """, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            /* shared_reference_store: the connections that follow the store name its new version */
            UPDATE integration.reference_snapshots SET "ContentHash" = {contentHash}, "ItemCount" = {itemCount}
            WHERE "Id" = ANY({snapshots})
            """, cancellationToken);
    }

    // As SharedReferenceWriter.RetireChangedMappedBrandsAsync, for a connection of another workspace: the entries read before the list changed.
    private async Task RetireAsync(SharedReferenceHolders.Holder holder, Mapped[] retired, CancellationToken cancellationToken)
    {
        var archive = Guid.CreateVersion7();
        var entries = retired.Select(x => x.ExternalId).Distinct(StringComparer.Ordinal).Select(x => before[x]).ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            /* shared_reference_store: a follower's mapped brands that vanished or changed keep their entry */
            INSERT INTO integration.reference_snapshots ("Id", "TenantId", "ConnectionId", "ResourceType", "ScopeExternalId", "SourceVersion", "ContentHash", "FetchedAt", "IsCurrent", "ItemCount")
            SELECT {archive}, "TenantId", "ConnectionId", "ResourceType", "ScopeExternalId", "SourceVersion", {ReferenceSyncService.RetiredSnapshotPrefix + archive.ToString("N")}, "FetchedAt", FALSE, {entries.Length}
            FROM integration.reference_snapshots WHERE "Id" = {holder.Id} AND "TenantId" = {holder.TenantId}
            """, cancellationToken);
        foreach (var entry in entries)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                /* shared_reference_store: a follower's mapped brands that vanished or changed keep their entry */
                INSERT INTO integration.reference_items ("Id", "TenantId", "ConnectionId", "SnapshotId", "ResourceType", "ExternalId", "ParentExternalId", "Name", "NormalizedName", "Path",
                    "Depth", "IsLeaf", "IsActive", "IsRequired", "AllowsCustomValue", "AllowsMultipleValues", "PayloadHash", "SortOrder")
                VALUES ({Guid.CreateVersion7()}, {holder.TenantId}, {holder.ConnectionId}, {archive}, 'BRANDS', {entry.ExternalId}, {entry.ParentExternalId}, {entry.Name}, {entry.NormalizedName}, {entry.Path},
                    {entry.Depth}, {entry.IsLeaf}, {entry.IsActive}, {entry.IsRequired}, {entry.AllowsCustomValue}, {entry.AllowsMultipleValues}, {entry.PayloadHash}, {entry.SortOrder})
                """, cancellationToken);
        // Not one that its workspace mapped to another brand since the mappings were read: that mapping is on the list already.
        var (ids, externalIds) = (retired.Select(x => x.Id).ToArray(), entries.Select(x => x.ExternalId).ToArray());
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            /* shared_reference_store: a follower's mapped brands that vanished or changed keep their entry */
            UPDATE catalog.brand_mappings SET "SnapshotId" = {archive}, "Version" = "Version" + 1 WHERE "TenantId" = {holder.TenantId} AND "Id" = ANY({ids})
              AND "SnapshotId" = {holder.Id} AND "ExternalId" = ANY({externalIds})
            """, cancellationToken);
    }

    private static ReferenceItem AsItem(SharedReferenceItem x) => new()
    {
        ResourceType = ReferenceListShrink.Brands,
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
        PayloadHash = x.PayloadHash
    };
}
