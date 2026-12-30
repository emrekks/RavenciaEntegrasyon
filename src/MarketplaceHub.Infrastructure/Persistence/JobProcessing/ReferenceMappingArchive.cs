using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010 D6: a mapping keeps the entry it was verified on. Since D6 a snapshot of a shared list keeps no rows of its own; its entries
// are the store's version of the list (ReferenceEntries.cs). When the connection's own read moves past that version, a mapping the
// revalidation cannot move to the new list (its entry went or changed, or its panel record is inactive) would point at nothing. It keeps
// the entry read before the list changed in a not-current RETIRED- snapshot of the connection's own rows, as the brand diff does
// (RetireChangedMappedBrandsAsync); a later read that brings the entry back moves it to the current list again. Every path of a read
// asks here, the rollback setting (References:SharedStore:ConnectionWrites) included, and only the reading connection's own mappings
// are touched: another connection's version stays in the store until its own read (SharedReferenceHolders).
internal static class ReferenceMappingArchive
{
    private static IQueryable<CatalogMapping>? MappingsOf(AppDbContext db, string resourceType) => resourceType switch
    {
        "CATEGORIES" => db.CategoryMappings,
        "BRANDS" => db.BrandMappings,
        "CATEGORY_ATTRIBUTES" => db.AttributeMappings,
        "ATTRIBUTE_VALUES" => db.AttributeValueMappings,
        _ => null,
    };

    private static readonly IReadOnlyDictionary<(Guid SnapshotId, string ExternalId), ReferenceItem> None = new Dictionary<(Guid, string), ReferenceItem>();

    // The entries the connection's mappings on its other snapshots point at, read before the list changes: the revalidation compares
    // them with the new list (ReferenceSyncService.RevalidateSnapshotMappingsAsync), the archive below keeps the ones that stay behind.
    public static async Task<IReadOnlyDictionary<(Guid SnapshotId, string ExternalId), ReferenceItem>> PreviousEntriesAsync(AppDbContext db, Guid tenantId, Guid connectionId,
        string resourceType, string scope, Guid currentSnapshotId, CancellationToken cancellationToken)
    {
        var mappings = MappingsOf(db, resourceType);
        if (mappings is null) return None;
        var pairs = await mappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == scope && x.Status == "VERIFIED" && x.SnapshotId != currentSnapshotId)
            .Select(x => new { x.SnapshotId, x.ExternalId })
            .ToListAsync(cancellationToken);
        if (pairs.Count == 0) return None;
        var snapshotIds = pairs.Select(x => x.SnapshotId).Distinct().ToArray();
        var externalIds = pairs.Select(x => x.ExternalId).Distinct().ToArray();
        var items = await db.ReferenceEntriesOf(tenantId)
            .Where(x => x.ResourceType == resourceType && snapshotIds.Contains(x.SnapshotId) && externalIds.Contains(x.ExternalId))
            .ToListAsync(cancellationToken);
        return items.ToDictionary(x => (x.SnapshotId, x.ExternalId));
    }

    // The mappings the revalidation left on an earlier snapshot that keeps no rows of its own move to a RETIRED- archive holding the entry
    // read before the list changed (one archive per earlier snapshot: two of them may hold different entries under one id). A mapping on
    // an earlier snapshot with rows of its own (read before D6, or with the rollback setting) keeps it: those rows stay,
    // unless the caller says that the snapshot is leaving (SharedBrandList).
    public static async Task RetireFromRowlessSnapshotsAsync(AppDbContext db, Guid tenantId, Guid connectionId, string resourceType, string scope,
        IReadOnlyDictionary<(Guid SnapshotId, string ExternalId), ReferenceItem> previous, Guid currentSnapshotId, DateTimeOffset now, CancellationToken cancellationToken,
        IReadOnlySet<Guid>? leaving = null)
    {
        var query = MappingsOf(db, resourceType);
        if (query is null || previous.Count == 0) return;
        var left = (await query
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == scope && x.Status == "VERIFIED" && x.SnapshotId != currentSnapshotId)
                .ToListAsync(cancellationToken))
            .Where(x => previous.ContainsKey((x.SnapshotId, x.ExternalId)))
            .ToList();
        if (left.Count == 0) return;
        var snapshotIds = left.Select(x => x.SnapshotId).Distinct().ToArray();
        // One EXISTS per snapshot (the first row of its index range), never a scan of a whole list of 825k brands.
        var withRows = (await db.ReferenceSnapshots.AsNoTracking()
                .Where(s => s.TenantId == tenantId && snapshotIds.Contains(s.Id)
                    && db.ReferenceItems.Any(x => x.TenantId == tenantId && x.SnapshotId == s.Id))
                .Select(s => s.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var retired = left.Where(x => leaving?.Contains(x.SnapshotId) == true || !withRows.Contains(x.SnapshotId)).ToList();
        if (retired.Count == 0) return;
        var sources = await db.ReferenceSnapshots.AsNoTracking()
            .Where(x => x.TenantId == tenantId && snapshotIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        foreach (var group in retired.GroupBy(x => x.SnapshotId))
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
}
