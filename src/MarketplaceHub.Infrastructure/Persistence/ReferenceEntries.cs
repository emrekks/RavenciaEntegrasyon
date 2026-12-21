using System.Linq.Expressions;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010 phase 4 (D4, 20 Dec 2026): the readers of a connection's reference lists (the publication composers, the mapping
// screens, the catalogue import, the template filler, reports and job details) read ReferenceListEntry instead of reference_items.
// It is one SQL query (ToSqlQuery: no view, no migration) of two parts, and every connection snapshot is answered by exactly one:
//   1. the shared list (integration.shared_reference_items), when the store holds the snapshot's list: the same marketplace,
//      environment, region, kind and scope, and the same ContentHash and entry count as the connection's snapshot. The entry
//      carries the snapshot's TenantId, ConnectionId and SnapshotId, and an Id made from the snapshot and the marketplace's id
//      (stable from read to read, never a reference_items id). Since D6 (SharedReferenceWriter) a read of a shared list keeps no rows
//      on the connection: its list is the store's, and the store's version never moves while another connection still reads it
//      (SharedReferenceHolders), so a snapshot that keeps no rows always finds its own version here (a mapping's earlier snapshot whose
//      version moved on with its own connection's read has its entry kept in a RETIRED- list: ReferenceMappingArchive);
//   2. otherwise the connection's own rows (integration.reference_items): Shopify's store-own types, a kept RETIRED- list, a
//      staging PENDING- list, or a list the store does not hold (yet, or holds another connection's version of: that connection keeps
//      its newer read in its own rows until no other connection reads the store's version).
// The same snapshot gives the same entries either way (the store's copy is entry for entry the snapshot's: the daily verifier
// found 969 of 969 lists equal on live before D7 removed the connections' copies), so nothing a reader returns changes. A read of a
// shared list writes it into the store (D6, SharedReferenceWriter; the connection keeps its snapshot row), or with
// References:SharedStore:ConnectionWrites into reference_items as before D6.
// Both parts start from the snapshot (its TenantId, ConnectionId, Id and ResourceType are the entry's), so a reader's filter on
// them narrows the snapshots first and the entries are read through their list's key: the connection's rows by (TenantId,
// SnapshotId, ResourceType, ...), the shared ones by (ListId, ExternalId). An entry's kind and connection are its snapshot's on
// every row (live, 20 Dec 2026: 0 of 1,040,755 differ; the snapshot is the rows' foreign key). Live timings, warm, 20 Dec 2026, store
// full: a 3,866-entry category tree 1.6 ms, a field list 0.4 ms, the reports' category-path join 10-12 ms (11 ms on reference_items),
// a composer's "is the default value offered" check 0.1 ms (0.03 ms on reference_items). That check filters the entry's own snapshot
// columns (SnapshotScopeExternalId, SnapshotIsCurrent, SnapshotFetchedAt) through ReferenceListEntriesOf: joined to reference_snapshots
// instead it read every value list of the connection (4.5 ms), the planner does not push a join key into the two parts.
// Readers start from AppDbContext.ReferenceEntriesOf(tenantId): the tenant condition comes first (the tenant filter shadow and the
// tenant query filter see it on the root), then the entry as a ReferenceItem (untracked), so the readers' types stay as they were.
internal static class ReferenceEntries
{
    internal const string Sql = """
        SELECT r."Id", s."TenantId", s."ConnectionId", s."Id" AS "SnapshotId", s."ResourceType", r."ExternalId", r."ParentExternalId", r."Name", r."NormalizedName",
               r."Path", r."Depth", r."IsLeaf", r."IsActive", r."IsRequired", r."AllowsCustomValue", r."AllowsMultipleValues", r."PayloadHash", r."SortOrder",
               s."ScopeExternalId" AS "SnapshotScopeExternalId", s."IsCurrent" AS "SnapshotIsCurrent", s."FetchedAt" AS "SnapshotFetchedAt"
        FROM integration.reference_snapshots s
        JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId"
        LEFT JOIN integration.shared_reference_lists l ON l."PlatformCode" = c."PlatformCode" AND l."Environment" = c."Environment" AND l."Region" = ''
             AND l."ResourceType" = s."ResourceType" AND l."ScopeExternalId" = s."ScopeExternalId" AND l."ContentHash" = s."ContentHash" AND l."ItemCount" = s."ItemCount"
        JOIN integration.reference_items r ON r."TenantId" = s."TenantId" AND r."SnapshotId" = s."Id" AND r."ResourceType" = s."ResourceType"
        WHERE l."Id" IS NULL
        UNION ALL
        SELECT md5(s."Id"::text || '/' || i."ExternalId")::uuid, s."TenantId", s."ConnectionId", s."Id", s."ResourceType", i."ExternalId", i."ParentExternalId", i."Name", i."NormalizedName",
               i."Path", i."Depth", i."IsLeaf", i."IsActive", i."IsRequired", i."AllowsCustomValue", i."AllowsMultipleValues", i."PayloadHash", i."SortOrder",
               s."ScopeExternalId", s."IsCurrent", s."FetchedAt"
        FROM integration.reference_snapshots s
        JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId"
        JOIN integration.shared_reference_lists l ON l."PlatformCode" = c."PlatformCode" AND l."Environment" = c."Environment" AND l."Region" = ''
             AND l."ResourceType" = s."ResourceType" AND l."ScopeExternalId" = s."ScopeExternalId" AND l."ContentHash" = s."ContentHash" AND l."ItemCount" = s."ItemCount"
        JOIN integration.shared_reference_items i ON i."ListId" = l."Id"
        """;

    // The entry as the readers' type (never tracked: EF builds it from the columns).
    internal static readonly Expression<Func<ReferenceListEntry, ReferenceItem>> AsItem = x => new ReferenceItem
    {
        Id = x.Id,
        TenantId = x.TenantId,
        ConnectionId = x.ConnectionId,
        SnapshotId = x.SnapshotId,
        ResourceType = x.ResourceType,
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
        SortOrder = x.SortOrder,
    };

    public static void ConfigureReferenceEntries(this ModelBuilder builder) =>
        builder.Entity<ReferenceListEntry>(entity =>
        {
            entity.HasNoKey();
            entity.ToSqlQuery(Sql);
        });
}
