using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010 / PRF-005, phase 3: the readers that may take a list from the shared reference store instead of the connection's own
// copy. Brands first (the brand picker of Eşleştirmeler: BrandReferenceReader.cs, every path through CurrentBrandSnapshotAsync);
// categories, fields and values, and the publication composers, keep reading the connection's lists.
// The switch References:SharedStore:Reads is ON by code default since 20 Dec 2026 (off from 19 Dec): the guard below makes it
// safe while the store fills. A reader takes the shared list only when it holds exactly the connection's current list: the same
// platform, environment, kind and scope, the same ContentHash and the same entry count (the copy writes both from the
// connection's snapshot in the read's own transaction). Any other case (no shared list yet, a list copied from another connection
// of the marketplace or not copied again, a lookup that failed) reads the connection's own list, as with the switch off. What a
// reader returns names the connection's snapshot either way, so a mapping keeps pointing at it. Every decision is counted
// (Shared / NoList / OtherList / Failed); SharedReferenceReadsLog writes the counts every five minutes when they moved.
// Rollback: MARKETPLACEHUB_SHARED_REFERENCE_READS=false in production.env and a redeploy (RUNBOOK-GERI-ALMA §14).
internal static class SharedReferenceReads
{
    public const string Key = "References:SharedStore:Reads";
    public const bool OnByDefault = true;

    // No configuration (a service built by hand, a test) reads the connection's own list.
    public static bool IsOn(IConfiguration? configuration) =>
        configuration is not null && SharedReferenceStore.IsOn(configuration, Key, OnByDefault);

    public enum Decision
    {
        Shared,
        NoList,
        OtherList,
        Failed,
    }

    private static long shared, noList, otherList, failed;

    internal readonly record struct Counts(long Shared, long NoList, long OtherList, long Failed)
    {
        public long Fallback => NoList + OtherList + Failed;
    }

    internal static Counts Current => new(Interlocked.Read(ref shared), Interlocked.Read(ref noList), Interlocked.Read(ref otherList), Interlocked.Read(ref failed));

    internal static void Count(Decision decision)
    {
        switch (decision)
        {
            case Decision.Shared: Interlocked.Increment(ref shared); break;
            case Decision.NoList: Interlocked.Increment(ref noList); break;
            case Decision.OtherList: Interlocked.Increment(ref otherList); break;
            default: Interlocked.Increment(ref failed); break;
        }
    }

    internal sealed record ListRow(Guid Id, string ContentHash, int ItemCount);

    // The shared list holding exactly the connection's current list, or null (then the caller reads the connection's own). The
    // decision is counted. A failed lookup reads the connection's own list too (the read itself must not fail because of the
    // store); a cancellation still cancels.
    public static async Task<Guid?> ListForAsync(AppDbContext db, Guid tenantId, Guid connectionId, string resourceType, string scopeExternalId,
        string contentHash, int itemCount, CancellationToken cancellationToken, Guid? snapshotId = null)
    {
        Decision decision;
        Guid? listId = null;
        try
        {
            (decision, listId) = await DecideAsync(db, tenantId, connectionId, resourceType, scopeExternalId, contentHash, itemCount, snapshotId, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            decision = Decision.Failed;
        }
        Count(decision);
        return decision == Decision.Shared ? listId : null;
    }

    private static async Task<(Decision, Guid?)> DecideAsync(AppDbContext db, Guid tenantId, Guid connectionId, string resourceType, string scopeExternalId,
        string contentHash, int itemCount, Guid? snapshotId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == connectionId)
            .Select(x => new { x.PlatformCode, x.Environment })
            .FirstOrDefaultAsync(cancellationToken);
        if (connection is null || !SharedReferenceScopes.IsShared(connection.PlatformCode, resourceType)) return (Decision.NoList, null);
        var region = SharedReferenceScopes.NoRegion;
        var list = await db.Set<SharedReferenceList>().AsNoTracking()
            .Where(x => x.PlatformCode == connection.PlatformCode && x.Environment == connection.Environment && x.Region == region
                && x.ResourceType == resourceType && x.ScopeExternalId == scopeExternalId)
            .Select(x => new ListRow(x.Id, x.ContentHash, x.ItemCount))
            .FirstOrDefaultAsync(cancellationToken);
        if (list is null) return (Decision.NoList, null);
        if (string.Equals(list.ContentHash, contentHash, StringComparison.Ordinal) && list.ItemCount == itemCount) return (Decision.Shared, list.Id);
        // D6: a current snapshot that keeps no rows of its own reads its list from the store, whatever version the store holds (another
        // connection of the marketplace read it since); only a connection that still has its own rows reads them.
        return snapshotId is { } own && !await db.ReferenceItems.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.SnapshotId == own, cancellationToken)
            ? (Decision.Shared, list.Id)
            : (Decision.OtherList, null);
    }
}

// The five-minute line of the read decisions (only when they moved) and one at shutdown, in the process that reads (the API's
// brand picker). Nothing is written while the switch is off: no decision is made then.
internal sealed class SharedReferenceReadsLog(IConfiguration configuration, ILogger<SharedReferenceReadsLog> logger, TimeProvider timeProvider) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    private SharedReferenceReads.Counts last;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Shared reference reads (References:SharedStore:Reads): {State}", SharedReferenceReads.IsOn(configuration) ? "on" : "off");
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Summarize("at shutdown", always: false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(Every, timeProvider, stoppingToken);
                Summarize("last 5 minutes", always: false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal void Summarize(string window, bool always)
    {
        var now = SharedReferenceReads.Current;
        if (!always && now == last) return;
        logger.LogInformation("Shared reference reads, {Window}: {Shared} from the shared store, {Fallback} from the connection's own list "
            + "({NoList} no shared list, {OtherList} shared list holds another list, {Failed} lookup failed); since start {TotalShared} / {TotalFallback}",
            window, now.Shared - last.Shared, now.Fallback - last.Fallback, now.NoList - last.NoList, now.OtherList - last.OtherList, now.Failed - last.Failed,
            now.Shared, now.Fallback);
        last = now;
    }
}
