using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// One read of a brand list for every workspace (References:SharedStore:OneBrandList). Trendyol's 836 thousand brands take one read a quarter
// of an hour at best, an hour at worst, and are the same for every seller. The installation's own workspace reads them on its own weekly slot
// and writes them into the store; every other workspace's read takes the store's version instead of asking the marketplace, and a later
// version comes to it with that read (SharedBrandFollowers).
internal sealed class SharedBrandList(AppDbContext db, SharedReferenceStore? store, ReferenceListShrink shrink, TimeProvider timeProvider)
{
    // ReferenceSyncService.RevalidateMappingsForCurrentSnapshotAsync: the mappings of the connection's earlier lists on its current one.
    internal delegate Task Revalidation(Guid tenantId, Guid connectionId, string resourceType, string scope, ReferenceSnapshot current, DateTimeOffset now, CancellationToken cancellationToken,
        IReadOnlyDictionary<(Guid SnapshotId, string ExternalId), ReferenceItem>? previous);

    // The weekly read plus one three-day slot. Older than this the store's list has no reader any more (the installation's own store is closed,
    // or its read keeps failing), and the workspace asks the marketplace itself.
    private static readonly TimeSpan ServesFor = TimeSpan.FromDays(10);

    private sealed record StoreVersion(string ContentHash, int ItemCount, string SourceVersion, DateTimeOffset FetchedAt);

    // The list was asked for on the screen ("Marka Listesini Yenile"), or the press joined the read that waited already (ManualReadWait): a brand
    // opened since the weekly read is looked for, so only today's list answers. The first reads of a store ("Verileri Çek") are not that.
    private Task<bool> AskedForAsync(Guid tenantId, Guid connectionId, Guid jobId, CancellationToken cancellationToken)
    {
        var initial = ManualReadWait.InitialSyncPrefix(connectionId);
        return db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == jobId && x.TriggerType == QuotaAwareWorkSettings.UserTrigger
            && !x.JobDedupKey.StartsWith(initial) && !x.JobDedupKey.StartsWith(MarketplaceJobTypes.ActivationBootstrapPrefix), cancellationToken);
    }

    // True: the connection's current brand list is the store's version now. False: nothing changed, the marketplace is read.
    public async Task<bool> TakeAsync(Guid tenantId, Guid connectionId, Guid? jobId, Revalidation revalidate, CancellationToken cancellationToken)
    {
        if (store is not { OneBrandList: true, ConnectionWrites: false } || db.Quotas is not { } quotas
            || await quotas.HostBesideOthersAsync(db, cancellationToken) is not { } host || host == tenantId) return false;
        var now = timeProvider.GetUtcNow();
        var since = (now - (jobId is { } job && await AskedForAsync(tenantId, connectionId, job, cancellationToken) ? ConnectionReferencePlan.FreshFor : ServesFor)).ToUniversalTime();
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        // Locked against a read that is about to change it. Not when the connection read another list itself later than the store's.
        var list = (await db.Database.SqlQuery<StoreVersion>($"""
            /* shared_reference_store: the brand list every workspace takes */
            SELECT l."ContentHash", l."ItemCount", l."SourceVersion", l."FetchedAt"
            FROM integration.shared_reference_lists l
            JOIN integration.platform_connections c ON c."PlatformCode" = l."PlatformCode" AND c."Environment" = l."Environment"
            WHERE c."TenantId" = {tenantId} AND c."Id" = {connectionId} AND l."Region" = {SharedReferenceScopes.NoRegion} AND l."ResourceType" = 'BRANDS' AND l."ScopeExternalId" = ''
              AND l."ItemCount" > 0 AND l."FetchedAt" >= {since}
              AND NOT EXISTS (SELECT 1 FROM integration.reference_snapshots s WHERE s."TenantId" = c."TenantId" AND s."ConnectionId" = c."Id" AND s."ResourceType" = 'BRANDS'
                              AND s."ScopeExternalId" = '' AND s."IsCurrent" AND s."ContentHash" <> l."ContentHash" AND s."FetchedAt" > l."FetchedAt")
            FOR SHARE OF l
            """).ToListAsync(cancellationToken)).SingleOrDefault();
        if (list is null) return false;
        var snapshots = await db.ReferenceSnapshots.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "BRANDS" && x.ScopeExternalId == "").ToListAsync(cancellationToken);
        var snapshot = snapshots.SingleOrDefault(x => x.ContentHash == list.ContentHash);
        var replaced = snapshots.Where(x => x.IsCurrent && x.Id != snapshot?.Id).Select(x => x.Id).ToArray();
        foreach (var earlier in snapshots.Where(x => x.IsCurrent && x.Id != snapshot?.Id)) earlier.IsCurrent = false;
        if (snapshot is null)
            db.ReferenceSnapshots.Add(snapshot = new ReferenceSnapshot
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                ResourceType = "BRANDS",
                ScopeExternalId = "",
                SourceVersion = list.SourceVersion,
                ContentHash = list.ContentHash
            });
        (snapshot.IsCurrent, snapshot.ItemCount, snapshot.FetchedAt) = (true, list.ItemCount, list.FetchedAt > snapshot.FetchedAt ? list.FetchedAt : snapshot.FetchedAt);
        // A list the connection read itself goes with its rows: a mapping that stays behind keeps its one entry, never the whole list.
        var leaving = snapshots.Where(x => x.Id != snapshot.Id && !x.ContentHash.StartsWith(ReferenceSyncService.RetiredSnapshotPrefix, StringComparison.Ordinal)).Select(x => x.Id).ToHashSet();
        var previous = await ReferenceMappingArchive.PreviousEntriesAsync(db, tenantId, connectionId, "BRANDS", "", snapshot.Id, cancellationToken);
        await shrink.ResolveAsync(tenantId, connectionId, ReferenceListShrink.Brands, "", now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await ConnectionReferenceRows.DropAsync(db, tenantId, snapshot.Id, cancellationToken);
        await revalidate(tenantId, connectionId, "BRANDS", "", snapshot, now, cancellationToken, previous);
        await MoveCurrentMappingsAsync(tenantId, connectionId, replaced, snapshot.Id, previous, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await ReferenceMappingArchive.RetireFromRowlessSnapshotsAsync(db, tenantId, connectionId, "BRANDS", "", previous, snapshot.Id, now, cancellationToken, leaving);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return true;
    }

    // The workspace's own read changes its current list in place (ReferenceSyncService.BrandDiff): a mapping leaves it only when its brand vanished
    // or changed. So here too one whose panel brand is closed, or whose brand the old list never held (a product import maps it), goes along.
    private async Task MoveCurrentMappingsAsync(Guid tenantId, Guid connectionId, Guid[] replaced, Guid snapshotId, IReadOnlyDictionary<(Guid SnapshotId, string ExternalId), ReferenceItem> previous, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (replaced.Length == 0) return;
        // The revalidation's moves are tracked, not saved yet: it is asked of the tracked row which list the mapping is on.
        var mappings = (await db.BrandMappings.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == "" && x.Status == "VERIFIED" && replaced.Contains(x.SnapshotId))
            .ToListAsync(cancellationToken)).Where(x => replaced.Contains(x.SnapshotId)).ToList();
        if (mappings.Count == 0) return;
        var externalIds = mappings.Select(x => x.ExternalId).Distinct().ToArray();
        var current = await db.ReferenceEntriesOf(tenantId).Where(x => x.SnapshotId == snapshotId && x.ResourceType == "BRANDS" && externalIds.Contains(x.ExternalId)).ToDictionaryAsync(x => x.ExternalId, cancellationToken);
        foreach (var mapping in mappings)
        {
            if (previous.TryGetValue((mapping.SnapshotId, mapping.ExternalId), out var before)
                && !(current.TryGetValue(mapping.ExternalId, out var after) && ReferenceMappingRevalidationPolicy.CanRevalidate("BRANDS", before, after))) continue;
            mapping.SnapshotId = snapshotId;
            mapping.VerifiedAt = now;
            mapping.BumpVersion();
        }
    }
}
