using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Whose jobs a lane's lease leaves waiting so that the installation's own workspace always finds a slot (tenant plan 5.1). Allowed: only
// these workspaces' jobs may start (null: everybody's); Held: none of these workspaces'. The dispatcher's 20 slots (DispatcherSettings) are
// split without moving one: the other workspaces hold at most 12 of them together, so 8 are always the installation's (one each of the
// user, order read and status scan lanes' own slots, and five of the shared ones). In a lane the others hold at most its reserved number
// below and, beyond it, a part of the six shared slots that all their lanes have together. Within that a workspace runs at most its own limit (WorkspaceLimits.Jobs), its long jobs (the bulk lanes) one fewer, so
// the last place is always for an order, a return, stock or a price. What a person pressed and waits for (the user lane) is not held by the
// workspace's own limit. One workspace at a time makes its first import. Nothing is dropped: a held job waits in the queue. While the limits
// are only counted (Tenants:Quotas) the lease holds nobody (Only and Waits are empty) and tells what it would have held.
internal sealed record TenantJobShare(Guid[]? Allowed, Guid[] Held, bool Enforced = false)
{
    public static readonly TenantJobShare None = new(null, []);
    internal const int SharedSlots = 6;
    private static readonly Dictionary<string, int> Reserved = new(StringComparer.Ordinal)
    {
        [DispatcherLanes.User] = 1,
        [DispatcherLanes.Webhooks] = 1,
        [DispatcherLanes.Writes] = 1,
        [DispatcherLanes.OrderReads] = 2,
        [DispatcherLanes.StatusScans] = 1
    };

    internal static int ReservedOf(string lane) => Reserved.GetValueOrDefault(lane);

    // What the lease query asks: only these workspaces (empty: everybody), and none of those.
    public Guid[] Only => Enforced ? Allowed ?? [] : [];
    public Guid[] Waits => Enforced ? Held : [];

    public bool Holds(Guid tenantId) => Allowed is { } allowed && !allowed.Contains(tenantId) || Held.Contains(tenantId);

    // Read inside the lease's transaction, after the lease lock when the worker runs in more than one copy, so the count holds what the other
    // copy leased last. A lease outside the dispatcher (a job run inside a request, a single-job worker) is never held. An installation
    // without another workspace asks nothing here.
    public static async ValueTask<TenantJobShare> OfAsync(AppDbContext db, string? lane, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!DispatcherLanes.IsDispatcherLane(lane) || db.Quotas is not { } quotas || await quotas.HostBesideOthersAsync(db, cancellationToken) is not { } host) return None;
        var running = await RunningAsync(db, host, now, cancellationToken);
        return Decide(lane!, host, running, await LimitsAsync(db, quotas, running, cancellationToken)) with { Enforced = quotas.Enforces };
    }

    internal static TenantJobShare Decide(string lane, Guid host, IReadOnlyList<Running> running, IReadOnlyDictionary<Guid, int> limits)
    {
        var here = running.Where(row => row.Lane == lane).Sum(row => row.Jobs);
        var shared = running.GroupBy(row => row.Lane, StringComparer.Ordinal).Sum(rows => Math.Max(0, rows.Sum(row => row.Jobs) - ReservedOf(rows.Key)));
        if (here >= ReservedOf(lane) && shared >= SharedSlots) return new([host], []);
        Guid[]? allowed = null;
        if (lane == DispatcherLanes.InitialSync && here > 0) allowed = [host, .. running.Where(row => row.Lane == lane).Select(row => row.TenantId).Distinct()];
        return new(allowed, [.. running.Select(row => row.TenantId).Distinct().Where(tenantId => AtOwnLimit(lane, tenantId, running, limits))]);
    }

    internal static bool AtOwnLimit(string lane, Guid tenantId, IReadOnlyList<Running> running, IReadOnlyDictionary<Guid, int> limits) =>
        lane != DispatcherLanes.User && limits.TryGetValue(tenantId, out var limit)
        && running.Where(row => row.TenantId == tenantId).Sum(row => row.Jobs) >= (DispatcherLanes.IsBulk(lane) ? limit - 1 : limit);

    // For the queue-wait alarm: whether a workspace's jobs of a lane wait for its own limit now, not for a slot. Null while nothing is held.
    public static async Task<Func<Guid, string, bool>?> WaitsForOwnLimitAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (db.Quotas is not { Enforces: true } quotas || await quotas.HostBesideOthersAsync(db, cancellationToken) is not { } host) return null;
        var running = await RunningAsync(db, host, now, cancellationToken);
        var limits = await LimitsAsync(db, quotas, running, cancellationToken);
        return (tenantId, lane) => AtOwnLimit(lane, tenantId, running, limits);
    }

    private static async Task<List<Running>> RunningAsync(AppDbContext db, Guid host, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<Running>($"""
            SELECT job."TenantId" AS "TenantId", attempt."Lane" AS "Lane", count(*)::int AS "Jobs"
            FROM integration.jobs job
            JOIN integration.job_attempts attempt ON attempt."JobId" = job."Id" AND attempt."AttemptNumber" = job."AttemptCount"
            WHERE job."Status" = 'LEASED'
              AND job."LeaseExpiresAt" > {now.ToUniversalTime()}
              AND job."TenantId" <> {host}
              AND attempt."Lane" = ANY({DispatcherLanes.Names.ToArray()}::text[])
            GROUP BY job."TenantId", attempt."Lane"
            """).ToListAsync(cancellationToken);

    private static async Task<Dictionary<Guid, int>> LimitsAsync(AppDbContext db, TenantQuotas quotas, IReadOnlyList<Running> running, CancellationToken cancellationToken)
    {
        var limits = new Dictionary<Guid, int>();
        foreach (var tenantId in running.Select(row => row.TenantId).Distinct())
        {
            using var part = db.ServeTenant(tenantId);
            if (await quotas.LimitsAsync(db, tenantId, cancellationToken) is { } given) limits[tenantId] = given.Jobs;
        }
        return limits;
    }

    internal sealed record Running(Guid TenantId, string Lane, int Jobs);
}
