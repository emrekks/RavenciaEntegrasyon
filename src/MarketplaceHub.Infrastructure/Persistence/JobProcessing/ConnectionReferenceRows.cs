using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010 D6: a connection's own rows of a reference list (integration.reference_items). Since D6 a shared list keeps none while the
// store holds it; a read writes them when the store cannot take its list (another connection still reads the store's version:
// SharedReferenceHolders), with the rollback setting (References:SharedStore:ConnectionWrites), and for Shopify's own types.
internal static class ConnectionReferenceRows
{
    public static Task<bool> AnyAsync(AppDbContext db, Guid tenantId, Guid snapshotId, CancellationToken cancellationToken) =>
        db.ReferenceItems.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.SnapshotId == snapshotId, cancellationToken);

    // The read's list (ordered, one entry per id) as the snapshot's rows, as every read wrote them before D6.
    public static void Add(AppDbContext db, Guid tenantId, Guid connectionId, Guid snapshotId, string resourceType, IReadOnlyList<RemoteReferenceItem> ordered)
    {
        for (var index = 0; index < ordered.Count; index++)
        {
            var item = ordered[index];
            db.ReferenceItems.Add(new ReferenceItem
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                SnapshotId = snapshotId,
                ResourceType = resourceType,
                ExternalId = item.ExternalId,
                ParentExternalId = item.ParentExternalId,
                Name = item.Name,
                NormalizedName = item.Name.Trim().ToUpperInvariant(),
                Path = item.Path,
                Depth = item.Depth,
                IsLeaf = item.IsLeaf,
                IsActive = item.IsActive,
                IsRequired = item.IsRequired,
                AllowsCustomValue = item.AllowsCustomValue,
                AllowsMultipleValues = item.AllowsMultipleValues,
                PayloadHash = TextValues.Sha256Hex(item.RawJson),
                SortOrder = index
            });
        }
    }

    // A staged list kept on the connection whose content an existing snapshot already names: that snapshot takes the rows (it kept
    // none: its list lived in the store) before the staging snapshot goes.
    public static Task MoveAsync(AppDbContext db, Guid tenantId, Guid fromSnapshotId, Guid toSnapshotId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE integration.reference_items SET "SnapshotId" = {toSnapshotId} WHERE "TenantId" = {tenantId} AND "SnapshotId" = {fromSnapshotId}
            """, cancellationToken);

    private static IQueryable<ReferenceSnapshot> CurrentBrandSnapshot(AppDbContext db, Guid tenantId, Guid connectionId) =>
        db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "BRANDS" && x.ScopeExternalId == "" && x.IsCurrent)
            .OrderByDescending(x => x.FetchedAt);

    public static async Task<bool> CurrentBrandSnapshotKeepsRowsAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var current = await CurrentBrandSnapshot(db, tenantId, connectionId).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
        return current is { } id && await AnyAsync(db, tenantId, id, cancellationToken);
    }

    // The count the shrink rule (ReferenceListShrink) holds a read of the full copy
    // against, besides the connection's own rows: its current snapshot's count (a snapshot that keeps no rows of its own reads the store's
    // version, which has this many entries). A connection without a list of its own yet is held against the store's list the read would
    // replace (SharedReferenceHolders.ReplaceableCountAsync) while the store is written: its first read is the list it will read, and a cut
    // one never shrinks the store. Whether the store takes a read the connection's own list took is asked separately
    // (ReferenceListShrink.StoreTakesAsync).
    public static async Task<int> ShrinkBaselineAsync(AppDbContext db, SharedReferenceStore? store, Guid tenantId, Guid connectionId, string resourceType, string scope,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var own = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == resourceType && x.ScopeExternalId == scope && x.IsCurrent)
            .OrderByDescending(x => x.FetchedAt).Select(x => x.ItemCount).FirstOrDefaultAsync(cancellationToken);
        return own > 0 || store is null ? own : await SharedReferenceHolders.ReplaceableCountAsync(db, tenantId, connectionId, resourceType, scope, now, cancellationToken);
    }

    // The snapshot's own rows go: the store holds exactly its list now (a copy answered Written or Unchanged), so they are the same entries.
    public static Task DropAsync(AppDbContext db, Guid tenantId, Guid snapshotId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM integration.reference_items WHERE "TenantId" = {tenantId} AND "SnapshotId" = {snapshotId}""", cancellationToken);
}
