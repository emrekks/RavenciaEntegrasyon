using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Application.Tests;

// ARC-010: the comparison the worker's daily verifier made (SharedReferenceVerifier, removed with D7 on 20 Dec 2026), kept for the
// tests: every current list of every connection of a shared marketplace against the shared list of its key, entry by entry on every
// content column but SortOrder. Equal, Missing (no shared list), Different (counts of entries only on either side), StoreOnly (the
// connection keeps no rows of the list: since D6 it lives in the store only).
internal static class SharedReferenceComparison
{
    public enum Outcome
    {
        Equal,
        Missing,
        Different,
        // D6: the connection keeps no rows of the list (it lives in the store only): nothing to compare.
        StoreOnly,
    }

    public sealed record Result(Guid TenantId, Guid ConnectionId, string PlatformCode, string Environment, string ResourceType, string ScopeExternalId,
        Outcome Outcome, int ConnectionEntries, int SharedEntries, int OnlyInConnection, int OnlyInShared);

    internal sealed record Candidate(Guid TenantId, Guid ConnectionId, Guid SnapshotId, string PlatformCode, string Environment, string ResourceType,
        string ScopeExternalId, Guid? ListId, bool OwnRows = true);

    internal sealed record Comparison(int ConnectionEntries, int SharedEntries, int OnlyInConnection, int OnlyInShared);

    // onlyTenantId: one tenant's connections (a test); null: every tenant.
    public static async Task<IReadOnlyList<Result>> VerifyAsync(AppDbContext db, CancellationToken cancellationToken, Guid? onlyTenantId = null)
    {
        var platforms = SharedReferenceScopes.Platforms.ToArray();
        var region = SharedReferenceScopes.NoRegion;
        var candidates = await db.Database.SqlQuery<Candidate>($"""
            SELECT s."TenantId", s."ConnectionId", s."Id" AS "SnapshotId", c."PlatformCode", c."Environment", s."ResourceType", s."ScopeExternalId", l."Id" AS "ListId",
                   EXISTS (SELECT 1 FROM integration.reference_items r WHERE r."TenantId" = s."TenantId" AND r."SnapshotId" = s."Id") AS "OwnRows"
            FROM integration.reference_snapshots s
            JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId"
            LEFT JOIN integration.shared_reference_lists l ON l."PlatformCode" = c."PlatformCode" AND l."Environment" = c."Environment" AND l."Region" = {region}
                 AND l."ResourceType" = s."ResourceType" AND l."ScopeExternalId" = s."ScopeExternalId"
            WHERE s."IsCurrent" AND c."Status" <> 'DELETED' AND c."PlatformCode" = ANY({platforms})
              AND s."ResourceType" IN ('BRANDS', 'CATEGORIES', 'CATEGORY_ATTRIBUTES', 'ATTRIBUTE_VALUES')
              AND s."ContentHash" NOT LIKE 'PENDING-%' AND s."ContentHash" NOT LIKE 'RETIRED-%' AND s."ContentHash" NOT LIKE 'SUPERSEDED-%'
              AND ({onlyTenantId}::uuid IS NULL OR s."TenantId" = {onlyTenantId}::uuid)
            ORDER BY c."PlatformCode", s."ResourceType", s."ScopeExternalId", s."ConnectionId"
            """).ToListAsync(cancellationToken);
        var results = new List<Result>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (!candidate.OwnRows && candidate.ListId is not null)
            {
                results.Add(new(candidate.TenantId, candidate.ConnectionId, candidate.PlatformCode, candidate.Environment, candidate.ResourceType, candidate.ScopeExternalId,
                    Outcome.StoreOnly, 0, 0, 0, 0));
                continue;
            }
            var comparison = await CompareAsync(db, candidate, cancellationToken);
            var outcome = candidate.ListId is null ? Outcome.Missing
                : comparison.OnlyInConnection == 0 && comparison.OnlyInShared == 0 ? Outcome.Equal : Outcome.Different;
            results.Add(new(candidate.TenantId, candidate.ConnectionId, candidate.PlatformCode, candidate.Environment, candidate.ResourceType, candidate.ScopeExternalId,
                outcome, comparison.ConnectionEntries, comparison.SharedEntries, comparison.OnlyInConnection, comparison.OnlyInShared));
        }
        return results;
    }

    private static async Task<Comparison> CompareAsync(AppDbContext db, Candidate candidate, CancellationToken cancellationToken)
    {
        var (tenant, snapshot, type) = (candidate.TenantId, candidate.SnapshotId, candidate.ResourceType);
        var list = candidate.ListId ?? Guid.Empty;
        return await db.Database.SqlQuery<Comparison>($"""
            WITH mine AS (
                SELECT "ExternalId", "ParentExternalId", "Name", "NormalizedName", "Path", "Depth", "IsLeaf", "IsActive", "IsRequired", "AllowsCustomValue", "AllowsMultipleValues", "PayloadHash"
                FROM integration.reference_items WHERE "TenantId" = {tenant} AND "SnapshotId" = {snapshot} AND "ResourceType" = {type}),
            shared AS (
                SELECT "ExternalId", "ParentExternalId", "Name", "NormalizedName", "Path", "Depth", "IsLeaf", "IsActive", "IsRequired", "AllowsCustomValue", "AllowsMultipleValues", "PayloadHash"
                FROM integration.shared_reference_items WHERE "ListId" = {list})
            SELECT (SELECT count(*)::int FROM mine) AS "ConnectionEntries", (SELECT count(*)::int FROM shared) AS "SharedEntries",
                   (SELECT count(*)::int FROM (SELECT * FROM mine EXCEPT SELECT * FROM shared) a) AS "OnlyInConnection",
                   (SELECT count(*)::int FROM (SELECT * FROM shared EXCEPT SELECT * FROM mine) b) AS "OnlyInShared"
            """).SingleAsync(cancellationToken);
    }
}
