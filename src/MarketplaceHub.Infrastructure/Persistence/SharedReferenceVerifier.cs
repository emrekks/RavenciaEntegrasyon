using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010 / PRF-005, phase 1 (14 Dec 2026): the read-only comparison of the shared reference store (SharedReferenceStore) with
// the per-connection lists it is copied from. For every current list of every connection of a shared marketplace it compares
// the shared list of the same key entry by entry on every content column but SortOrder (a position the brand diff keeps and no
// reader orders brands by): entries only the connection holds as they are, and only the shared list. A connection list without
// a shared list yet is MISSING (not read again since the store exists); with two connections of one marketplace a different
// count shows that their lists differ. It reads only, in SQL (the tenant filter shadow sees nothing of it), and decides nothing:
// measurement code with an exit condition (docs/ISLEYIS-KILAVUZU.md 2.13, ShadowCodeRegistryArchitectureTests "shared-reference-store").
internal static class SharedReferenceVerifier
{
    public const string EnabledKey = "References:SharedStore:Verify";
    public const bool OnByDefault = true; // since 19 Dec 2026 (off from 14 Dec): the readers move after it shows 0 different lists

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

    // The pass's lines: one summary line (a warning when a list differs), and one line per differing list (at most 20).
    internal static void Report(ILogger logger, IReadOnlyList<Result> results, long elapsedMs)
    {
        var different = results.Where(x => x.Outcome == Outcome.Different).ToList();
        var missing = results.Count(x => x.Outcome == Outcome.Missing);
        var equal = results.Count(x => x.Outcome == Outcome.Equal);
        var storeOnly = results.Count(x => x.Outcome == Outcome.StoreOnly);
        if (different.Count == 0)
        {
            logger.LogInformation("Shared reference verifier: {Lists} connection lists compared, {Equal} equal, {Missing} not in the store yet, 0 different, "
                + "{StoreOnly} read from the store only, in {ElapsedMs} ms", results.Count, equal, missing, storeOnly, elapsedMs);
            return;
        }
        logger.LogWarning("Shared reference verifier: {Lists} connection lists compared, {Equal} equal, {Missing} not in the store yet, {Different} different, "
            + "{StoreOnly} read from the store only, in {ElapsedMs} ms", results.Count, equal, missing, different.Count, storeOnly, elapsedMs);
        foreach (var row in different.Take(20))
            logger.LogWarning("Shared reference verifier: {PlatformCode} {Environment} {ResourceType} [{Scope}] of connection {ConnectionId}: {OnlyInConnection} entries only in the connection list, "
                + "{OnlyInShared} only in the shared list ({ConnectionEntries} / {SharedEntries} entries)",
                row.PlatformCode, row.Environment, row.ResourceType, row.ScopeExternalId, row.ConnectionId, row.OnlyInConnection, row.OnlyInShared, row.ConnectionEntries, row.SharedEntries);
    }
}

// Runs the comparison in the worker once a day while References:SharedStore:Verify is on (on by code default since 19 Dec 2026;
// "false" in production.env turns it off). Off, it returns at once and reads nothing. A pass that
// fails or runs past its limit is logged once and tried again the next day. A read-only pass, so two worker hosts only read twice.
public sealed class SharedReferenceVerifierService(IServiceScopeFactory scopes, IConfiguration configuration, TimeProvider timeProvider,
    ILogger<SharedReferenceVerifierService> logger) : BackgroundService
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan Every = TimeSpan.FromHours(24);
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!SharedReferenceStore.IsOn(configuration, SharedReferenceVerifier.EnabledKey, SharedReferenceVerifier.OnByDefault)) return;
        try
        {
            await Task.Delay(StartDelay, timeProvider, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunOnceAsync(stoppingToken);
                await Task.Delay(Every, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task RunOnceAsync(CancellationToken stoppingToken)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            limit.CancelAfter(Limit);
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Database.SetCommandTimeout(Limit); // one comparison of 825k brands is one statement: the pass's limit bounds it, not 120 s
            var results = await SharedReferenceVerifier.VerifyAsync(db, limit.Token);
            SharedReferenceVerifier.Report(logger, results, watch.ElapsedMilliseconds);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Shared reference verifier failed; it runs again tomorrow");
        }
    }
}
