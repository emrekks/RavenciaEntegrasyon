using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Hepsiburada counts catalog requests per IP, so every workspace's come out of one quota, and a category's fields and values cost it one request
// a list (one category: some dozens). The lists are the marketplace's own, the same for every seller, and stand in the shared store already
// (SharedReferenceStore): a workspace beside the installation's own takes one from there while it is younger than a day, instead of asking
// Hepsiburada for it again (tenant plan 5.2; Hepsiburada:CatalogSharing). It keeps the time the list was read at, so no list grows older than
// it would have. The installation's own workspace always reads for itself, and so does everybody who asked for that very list on the screen.
internal static class SharedReferenceReuse
{
    internal sealed record Found(List<RemoteReferenceItem> Items, string ContentHash, DateTimeOffset FetchedAt);

    private sealed record ListRow(Guid Id, string ContentHash, int ItemCount, DateTimeOffset FetchedAt);

    // Null: the marketplace is asked.
    public static async Task<Found?> FindAsync(AppDbContext db, SharedReferenceStore? store, Guid tenantId, Guid connectionId, string resourceType, string? scope, TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (store is not { Reuses: true, ConnectionWrites: false } || scope is null || resourceType is not ("CATEGORY_ATTRIBUTES" or "ATTRIBUTE_VALUES")) return null;
        if (db.Quotas is not { } quotas || await quotas.HostBesideOthersAsync(db, cancellationToken) is not { } host || host == tenantId) return null;
        var (region, since) = (SharedReferenceScopes.NoRegion, (timeProvider.GetUtcNow() - ConnectionReferencePlan.FreshFor).ToUniversalTime());
        // Not one the workspace read itself later: its own rows then hold a newer list than the store (SharedReferenceHolders).
        var list = (await db.Database.SqlQuery<ListRow>($"""
            /* shared_reference_store: a list another workspace read lately */
            SELECT l."Id", l."ContentHash", l."ItemCount", l."FetchedAt"
            FROM integration.platform_connections c
            JOIN integration.shared_reference_lists l ON l."PlatformCode" = c."PlatformCode" AND l."Environment" = c."Environment"
            WHERE c."TenantId" = {tenantId} AND c."Id" = {connectionId} AND c."PlatformCode" = {PlatformCodes.Hepsiburada}
              AND l."Region" = {region} AND l."ResourceType" = {resourceType} AND l."ScopeExternalId" = {scope} AND l."FetchedAt" >= {since}
              AND NOT EXISTS (SELECT 1 FROM integration.reference_snapshots s WHERE s."TenantId" = c."TenantId" AND s."ConnectionId" = c."Id"
                              AND s."ResourceType" = l."ResourceType" AND s."ScopeExternalId" = l."ScopeExternalId" AND s."IsCurrent" AND s."FetchedAt" >= l."FetchedAt")
            """).ToListAsync(cancellationToken)).SingleOrDefault();
        if (list is null) return null;
        var entries = await db.Database.SqlQuery<SharedReferenceItem>($"""
            /* shared_reference_store: its entries */
            SELECT * FROM integration.shared_reference_items WHERE "ListId" = {list.Id}
            """).ToListAsync(cancellationToken);
        var items = entries.Select(x => new RemoteReferenceItem(resourceType, x.ExternalId, x.ParentExternalId, x.Name, x.Path, x.Depth, x.IsLeaf, x.IsActive, "",
            x.IsRequired, x.AllowsCustomValue, x.AllowsMultipleValues)).ToList();
        // Entries that are not the list its row names (one being written meanwhile) are not used.
        return items.Count == list.ItemCount && ReferenceSyncService.ContentHashOf(items) == list.ContentHash ? new(items, list.ContentHash, list.FetchedAt) : null;
    }
}
