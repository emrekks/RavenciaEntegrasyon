using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010 / PRF-005, phase 1 (14 Dec 2026): the read-only comparison of the shared reference store (SharedReferenceStore)
// with the per-connection lists it is copied from. For every current list of every connection of a shared marketplace
// (SharedReferenceScopes) it finds the shared list of the same key and compares the two entry by entry on every content
// column but SortOrder (a position the brand diff leaves as it was on purpose and no reader orders brands by): how many
// entries only the connection holds as they are, and how many only the shared list does. A connection list without a shared
// list yet is MISSING (a list not read again since the store exists: the field and value lists are read on demand); with
// two connections of one marketplace a different count shows that their lists differ (the store holds the last one copied).
// It reads only, in SQL (no tenant-scoped entity is queried through EF, so the tenant filter shadow sees nothing of it), and
// decides nothing. It is measurement code with an exit condition (docs/ISLEYIS-KILAVUZU.md 2.13,
// ShadowCodeRegistryArchitectureTests family "shared-reference-store").
internal static class SharedReferenceVerifier
{
    public const string EnabledKey = "References:SharedStore:Verify";

    public enum Outcome
    {
        Equal,
        Missing,
        Different,
    }

    public sealed record Result(Guid TenantId, Guid ConnectionId, string PlatformCode, string Environment, string ResourceType, string ScopeExternalId,
        Outcome Outcome, int ConnectionEntries, int SharedEntries, int OnlyInConnection, int OnlyInShared);

    internal sealed record Candidate(Guid TenantId, Guid ConnectionId, Guid SnapshotId, string PlatformCode, string Environment, string ResourceType,
        string ScopeExternalId, Guid? ListId);

    internal sealed record Comparison(int ConnectionEntries, int SharedEntries, int OnlyInConnection, int OnlyInShared);

    // onlyTenantId: one tenant's connections (a test); null: every tenant.
    public static async Task<IReadOnlyList<Result>> VerifyAsync(AppDbContext db, CancellationToken cancellationToken, Guid? onlyTenantId = null)
    {
        var platforms = SharedReferenceScopes.Platforms.ToArray();
        var region = SharedReferenceScopes.NoRegion;
        var candidates = await db.Database.SqlQuery<Candidate>($"""
            SELECT s."TenantId", s."ConnectionId", s."Id" AS "SnapshotId", c."PlatformCode", c."Environment", s."ResourceType", s."ScopeExternalId", l."Id" AS "ListId"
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
        if (different.Count == 0)
        {
            logger.LogInformation("Shared reference verifier: {Lists} connection lists compared, {Equal} equal, {Missing} not in the store yet, 0 different, in {ElapsedMs} ms",
                results.Count, equal, missing, elapsedMs);
            return;
        }
        logger.LogWarning("Shared reference verifier: {Lists} connection lists compared, {Equal} equal, {Missing} not in the store yet, {Different} different, in {ElapsedMs} ms",
            results.Count, equal, missing, different.Count, elapsedMs);
        foreach (var row in different.Take(20))
            logger.LogWarning("Shared reference verifier: {PlatformCode} {Environment} {ResourceType} [{Scope}] of connection {ConnectionId}: {OnlyInConnection} entries only in the connection list, "
                + "{OnlyInShared} only in the shared list ({ConnectionEntries} / {SharedEntries} entries)",
                row.PlatformCode, row.Environment, row.ResourceType, row.ScopeExternalId, row.ConnectionId, row.OnlyInConnection, row.OnlyInShared, row.ConnectionEntries, row.SharedEntries);
    }
}

// Runs the comparison in the worker once a day while References:SharedStore:Verify is on (off by default, in production too:
// the owner or the manager turns it on for the phase 2 measurement). Off, it returns at once and reads nothing. A pass that
// fails or runs past its limit is logged once and tried again the next day. A read-only pass, so two worker hosts only read twice.
public sealed class SharedReferenceVerifierService(IServiceScopeFactory scopes, IConfiguration configuration, TimeProvider timeProvider,
    ILogger<SharedReferenceVerifierService> logger) : BackgroundService
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan Every = TimeSpan.FromHours(24);
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!ConfigurationBinder.GetValue(configuration, SharedReferenceVerifier.EnabledKey, false)) return;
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
            var results = await SharedReferenceVerifier.VerifyAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), limit.Token);
            SharedReferenceVerifier.Report(logger, results, watch.ElapsedMilliseconds);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Shared reference verifier failed; it runs again tomorrow");
        }
    }
}
