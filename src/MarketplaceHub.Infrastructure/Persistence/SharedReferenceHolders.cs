using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010 D6: one connection's read never moves another connection's list. The store keeps one version of a list per key; a
// connection whose snapshot keeps no rows of its own reads that version, and its mappings were verified against it. So the version
// may change only while no other connection still reads it from the store: another connection reads it when one of its snapshots
// of the key holds the store's content hash and count, keeps no rows of its own, and is current or holds a mapping (any tenant; a
// read-only check: nothing crosses a tenant). When one does, the reading connection keeps its newer list in its own rows
// (SharedReferenceWriter, SharedReferenceStore.CopyAsync) and the store stays; the other connection meets the newer list on its own
// read, revalidates or retires its own mappings there (ReferenceMappingArchive), and that read moves the store. With one connection
// per marketplace (live, 20 Dec 2026) nobody else reads a list and every read writes the store in place.
internal static class SharedReferenceHolders
{
    public static Task<bool> OthersReadAsync(AppDbContext db, string platformCode, string environment, string resourceType, string scope, string contentHash, int itemCount,
        Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<bool>($"""
            /* shared_reference_store: does another connection read this version of the list from the store */
            SELECT EXISTS (
                SELECT 1 FROM integration.reference_snapshots s
                JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId"
                WHERE c."PlatformCode" = {platformCode} AND c."Environment" = {environment} AND c."Status" <> {ConnectionLeftovers.DeletedStatus}
                  AND s."ResourceType" = {resourceType} AND s."ScopeExternalId" = {scope} AND s."ContentHash" = {contentHash} AND s."ItemCount" = {itemCount}
                  AND NOT (s."TenantId" = {tenantId} AND s."ConnectionId" = {connectionId})
                  AND NOT EXISTS (SELECT 1 FROM integration.reference_items r WHERE r."TenantId" = s."TenantId" AND r."SnapshotId" = s."Id")
                  AND (s."IsCurrent"
                       OR EXISTS (SELECT 1 FROM catalog.category_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
                       OR EXISTS (SELECT 1 FROM catalog.brand_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
                       OR EXISTS (SELECT 1 FROM catalog.attribute_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
                       OR EXISTS (SELECT 1 FROM catalog.attribute_value_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id"))
            ) AS "Value"
            """).SingleAsync(cancellationToken);

    // The entries of the store's list a read of this connection would replace: the list's count while no other connection reads its version
    // (OthersReadAsync); 0 when the list is not shared, the store holds none of the connection's marketplace, or another connection reads it
    // (the read then keeps its list in its own rows and the store stays, so the store is no baseline of that read).
    public static async Task<int> ReplaceableCountAsync(AppDbContext db, Guid tenantId, Guid connectionId, string resourceType, string scope, CancellationToken cancellationToken)
    {
        // One statement of the store (the connection's marketplace joined in): with the store off nothing here runs at all.
        var list = (await db.Database.SqlQuery<StoreList>($"""
            /* shared_reference_store: the list a read of this connection would replace */
            SELECT c."PlatformCode", c."Environment", l."ContentHash", l."ItemCount"
            FROM integration.platform_connections c
            JOIN integration.shared_reference_lists l ON l."PlatformCode" = c."PlatformCode" AND l."Environment" = c."Environment"
            WHERE c."TenantId" = {tenantId} AND c."Id" = {connectionId}
              AND l."Region" = {SharedReferenceScopes.NoRegion} AND l."ResourceType" = {resourceType} AND l."ScopeExternalId" = {scope}
            """).ToListAsync(cancellationToken)).SingleOrDefault();
        return list is null || !SharedReferenceScopes.IsShared(list.PlatformCode, resourceType)
            || await OthersReadAsync(db, list.PlatformCode, list.Environment, resourceType, scope, list.ContentHash, list.ItemCount, tenantId, connectionId, cancellationToken)
            ? 0
            : list.ItemCount;
    }

    internal sealed record StoreList(string PlatformCode, string Environment, string ContentHash, int ItemCount);
}
