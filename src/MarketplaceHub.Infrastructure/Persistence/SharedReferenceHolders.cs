using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010 D6: one connection's read never moves another connection's list. The store keeps one version of a list per key; a
// connection whose snapshot keeps no rows of its own reads that version, and its mappings were verified against it. Another
// connection holds the version when one of its snapshots of the key has the store's content hash and count, keeps no rows of its
// own, and is current or holds a mapping (any tenant). The version may move only while no ACTIVE holder is left:
//   - an active holder (its connection ACTIVE or VERIFIED, no failed connection test (LastErrorCode), the snapshot read within
//     InactiveAfter) reads the list itself soon: the reading connection keeps its newer list in its own rows (SharedReferenceWriter,
//     SharedReferenceStore.CopyAsync) and the store stays; the holder meets the newer list on its own read, revalidates or retires its
//     own mappings there (ReferenceMappingArchive), and that read moves the store;
//   - an inactive holder (paused, hidden, a draft, a failing credential, or a list it has not read for InactiveAfter) would freeze the
//     store for every other connection. Before the store moves, the version it reads is written into its own rows (MayMoveAsync):
//     the marketplace's public list, nothing of a tenant's own; its readers and mappings see exactly what they saw.
// A brand list one read keeps for every workspace carries its active holders along instead (SharedBrandFollowers).
// With one connection per marketplace (live, 20 Dec 2026) nobody else reads a list and every read writes the store in place.
internal static class SharedReferenceHolders
{
    // Longer than the slowest scheduled read of a list (the brand list, weekly); a field or value list read only when opened ages
    // past it too, and then gets its rows: always safe, it only costs the rows.
    internal static readonly TimeSpan InactiveAfter = TimeSpan.FromDays(21);

    private const string HolderSnapshots = """
        FROM integration.reference_snapshots s
        JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId"
        """;

    private const string Holding = $"""
        WHERE c."PlatformCode" = @platform AND c."Environment" = @environment AND c."Status" <> '{ConnectionStatus.Deleted}'
          AND s."ResourceType" = @type AND s."ScopeExternalId" = @scope AND s."ContentHash" = @hash AND s."ItemCount" = @count
          AND NOT (s."TenantId" = @tenant AND s."ConnectionId" = @connection)
          AND NOT EXISTS (SELECT 1 FROM integration.reference_items r WHERE r."TenantId" = s."TenantId" AND r."SnapshotId" = s."Id")
          AND (s."IsCurrent"
               OR EXISTS (SELECT 1 FROM catalog.category_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
               OR EXISTS (SELECT 1 FROM catalog.brand_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
               OR EXISTS (SELECT 1 FROM catalog.attribute_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
               OR EXISTS (SELECT 1 FROM catalog.attribute_value_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id"))
        """;

    private const string Active =
        $"""c."Status" IN ('{ConnectionStatus.Active}', '{ConnectionStatus.Verified}') AND c."LastErrorCode" IS NULL AND s."FetchedAt" >= @cutoff""";

    private const string ActiveHolderSql = $"""
        /* shared_reference_store: does another active connection read this version of the list from the store */
        SELECT EXISTS (SELECT 1 {HolderSnapshots} {Holding} AND {Active}) AS "Value"
        """;

    private const string ActiveHoldersSql = $"""
        /* shared_reference_store: the other active connections that read this version of the list from the store */
        SELECT s."Id", s."TenantId", s."ConnectionId", s."IsCurrent" {HolderSnapshots} {Holding} AND {Active}
        """;

    private const string ItemsJoin = """JOIN integration.shared_reference_items i ON i."ListId" = @list""";

    private const string KeepOthersSql = $"""
        /* shared_reference_store: a holder the read does not carry along keeps the version it reads in its own rows before the store moves */
        INSERT INTO integration.reference_items ("Id", "TenantId", "ConnectionId", "SnapshotId", "ResourceType", "ExternalId", "ParentExternalId", "Name",
            "NormalizedName", "Path", "Depth", "IsLeaf", "IsActive", "IsRequired", "AllowsCustomValue", "AllowsMultipleValues", "PayloadHash", "SortOrder")
        SELECT gen_random_uuid(), s."TenantId", s."ConnectionId", s."Id", s."ResourceType", i."ExternalId", i."ParentExternalId", i."Name", i."NormalizedName",
               i."Path", i."Depth", i."IsLeaf", i."IsActive", i."IsRequired", i."AllowsCustomValue", i."AllowsMultipleValues", i."PayloadHash", i."SortOrder"
        {HolderSnapshots} {ItemsJoin}
        {Holding} AND NOT (s."Id" = ANY(@carried))
        """;

    internal sealed record Version(string PlatformCode, string Environment, string ResourceType, string Scope, Guid ListId, string ContentHash, int ItemCount);

    // A connection's snapshot that reads the version from the store.
    internal sealed record Holder(Guid Id, Guid TenantId, Guid ConnectionId, bool IsCurrent);

    private static List<NpgsqlParameter> Parameters(Version version, Guid tenantId, Guid connectionId, DateTimeOffset now) =>
    [
        new("platform", version.PlatformCode), new("environment", version.Environment), new("type", version.ResourceType), new("scope", version.Scope),
        new("hash", version.ContentHash), new("count", version.ItemCount), new("tenant", tenantId), new("connection", connectionId),
        new("cutoff", (now - InactiveAfter).ToUniversalTime()),
    ];

    // Does an active holder other than this connection still read this version of the list from the store.
    public static Task<bool> ActiveOthersReadAsync(AppDbContext db, Version version, Guid tenantId, Guid connectionId, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<bool>(ActiveHolderSql, [.. Parameters(version, tenantId, connectionId, now)]).SingleAsync(cancellationToken);

    // Whether this connection's read may move the store's version: false while an active holder reads it (the caller keeps its list in
    // its own rows). Otherwise every inactive holder gets the version in its own rows first, in the read's transaction, and true.
    public static async Task<bool> MayMoveAsync(AppDbContext db, Version version, Guid tenantId, Guid connectionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await ActiveOthersReadAsync(db, version, tenantId, connectionId, now, cancellationToken)) return false;
        await KeepOthersAsync(db, version, tenantId, connectionId, [], now, cancellationToken);
        return true;
    }

    // Every holder but those the read carries along (SharedBrandFollowers), also one that turned active since they were read: each reads the
    // version from its own rows from now on.
    public static Task KeepOthersAsync(AppDbContext db, Version version, Guid tenantId, Guid connectionId, Guid[] carried, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync(KeepOthersSql, [.. Parameters(version, tenantId, connectionId, now), new NpgsqlParameter("list", version.ListId), new NpgsqlParameter("carried", carried)], cancellationToken);

    public static Task<List<Holder>> ActiveOthersAsync(AppDbContext db, Version version, Guid tenantId, Guid connectionId, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<Holder>(ActiveHoldersSql, [.. Parameters(version, tenantId, connectionId, now)]).ToListAsync(cancellationToken);

    // The entries of the store's list a read of this connection would replace: the list's count while no active holder reads its version
    // (an inactive one gets its rows when the store moves); 0 when the list is not shared, the store holds none of the connection's
    // marketplace, or an active holder reads it (the read then keeps its list in its own rows and the store stays).
    public static async Task<int> ReplaceableCountAsync(AppDbContext db, Guid tenantId, Guid connectionId, string resourceType, string scope, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // One statement of the store (the connection's marketplace joined in): with the store off nothing here runs at all.
        var list = (await db.Database.SqlQuery<StoreList>($"""
            /* shared_reference_store: the list a read of this connection would replace */
            SELECT c."PlatformCode", c."Environment", l."Id", l."ContentHash", l."ItemCount"
            FROM integration.platform_connections c
            JOIN integration.shared_reference_lists l ON l."PlatformCode" = c."PlatformCode" AND l."Environment" = c."Environment"
            WHERE c."TenantId" = {tenantId} AND c."Id" = {connectionId}
              AND l."Region" = {SharedReferenceScopes.NoRegion} AND l."ResourceType" = {resourceType} AND l."ScopeExternalId" = {scope}
            """).ToListAsync(cancellationToken)).SingleOrDefault();
        return list is null || !SharedReferenceScopes.IsShared(list.PlatformCode, resourceType)
            || await ActiveOthersReadAsync(db, new(list.PlatformCode, list.Environment, resourceType, scope, list.Id, list.ContentHash, list.ItemCount), tenantId, connectionId, now, cancellationToken)
            ? 0
            : list.ItemCount;
    }

    internal sealed record StoreList(string PlatformCode, string Environment, Guid Id, string ContentHash, int ItemCount);
}
