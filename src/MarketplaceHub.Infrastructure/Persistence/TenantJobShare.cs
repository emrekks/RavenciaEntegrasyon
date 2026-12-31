using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Whose jobs a lane's lease leaves waiting so that the installation's own workspace always finds a slot (tenant plan 5.1). Allowed: only
// these workspaces' jobs may start (null: everybody's); Held: none of these workspaces'. The dispatcher's 20 slots (DispatcherSettings) are
// split without moving one: the other workspaces hold at most 12 of them together, so 8 are always the installation's (one each of the
// user, order read and status scan lanes' own slots, and five of the shared ones). In a lane the others hold at most its reserved number
// below and, beyond it, a part of the six shared slots that all their lanes have together. Within that a workspace runs at most its own limit (WorkspaceLimits.Jobs), its long jobs (the bulk lanes) in one place fewer, so
// the last place is always for an order, a return, stock or a price. What a person pressed and waits for (the user lane) is not held by the
// workspace's own limit. One workspace at a time makes its first import, one read at a time and beside its own limit: a new store's
// category or brand list may take an hour, and its products and its other stores do not wait for that. Nothing is dropped: a held job waits in the queue. While the limits
// are only counted (Tenants:Quotas) the lease holds nobody (Only and Waits are empty) and tells what it would have held.
public sealed record TenantJobShare(Guid[]? Allowed, Guid[] Held, bool Enforced = false)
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

    // Its long jobs leave the last place free however many short ones run: only long jobs count against that place, so a run of short ones
    // (one write a product) does not keep a long one waiting while a place is free.
    internal static bool AtOwnLimit(string lane, Guid tenantId, IReadOnlyList<Running> running, IReadOnlyDictionary<Guid, int> limits)
    {
        if (lane == DispatcherLanes.User || !limits.TryGetValue(tenantId, out var limit)) return false;
        if (lane == DispatcherLanes.InitialSync) return running.Any(row => row.TenantId == tenantId && row.Lane == lane);
        var own = running.Where(row => row.TenantId == tenantId && row.Lane != DispatcherLanes.InitialSync).ToList();
        return own.Sum(row => row.Jobs) >= limit
            || DispatcherLanes.IsBulk(lane) && own.Where(row => DispatcherLanes.IsBulk(row.Lane)).Sum(row => row.Jobs) >= Math.Max(1, limit - 1);
    }

    // For the queue-wait alarm: whether a workspace's jobs of a lane wait now for its own limit or for another's first import, not for a slot.
    // A full share of all workspaces is a want of slots and stays an alarm. Null while nothing is held.
    public static async Task<Func<Guid, string, bool>?> WaitsByRuleAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken) =>
        await HeldNowAsync(db, now, cancellationToken) is not { } held ? null : (tenantId, lane) => AtOwnLimit(lane, tenantId, held.Running, held.Limits)
            || lane == DispatcherLanes.InitialSync && Decide(lane, held.Host, held.Running, held.Limits) is { Allowed.Length: > 1 } turn && turn.Holds(tenantId);

    // The dispatcher's census (QueueHealthService.RunnableJobKindsAsync) lists what a lease could take. A job this share holds is not free: it
    // waits for running jobs, so it is listed as held by their stores (Blockers). Listed as free it made its lane retry once a second at
    // most, the installation's own jobs of that lane with it.
    public static async Task<IReadOnlyList<QueueHealthService.JobKindRow>> WithBlockersAsync(AppDbContext db, IReadOnlyList<QueueHealthService.JobKindRow> rows,
        Func<string, int, string> laneOf, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (rows.All(row => row.HeldBy is not null) || await HeldNowAsync(db, now, cancellationToken) is not { } held) return rows;
        var shares = DispatcherLanes.Names.ToDictionary(lane => lane, lane => Decide(lane, held.Host, held.Running, held.Limits), StringComparer.Ordinal);
        return [.. rows.SelectMany(row =>
        {
            var lane = laneOf(row.JobType, row.Priority);
            return row.HeldBy is null && shares[lane].Holds(row.TenantId) && Blockers(lane, held.Host, row.TenantId, held.Running, held.Limits) is { Count: > 0 } stores
                ? stores.Select(store => row with { HeldBy = store }) : [row];
        })];
    }

    // The stores whose job's end lets the held job start; everybody's when it takes more than one job's.
    internal static IReadOnlyCollection<Guid> Blockers(string lane, Guid host, Guid tenantId, IReadOnlyList<Running> running, IReadOnlyDictionary<Guid, int> limits)
    {
        var freeing = running.Where(row => !Decide(lane, host, [.. running.Select(other => ReferenceEquals(other, row) ? other with { Jobs = other.Jobs - 1 } : other).Where(other => other.Jobs > 0)], limits).Holds(tenantId))
            .SelectMany(row => row.Stores).Distinct().ToList();
        return freeing.Count > 0 ? freeing : [.. running.SelectMany(row => row.Stores).Distinct()];
    }

    private static async Task<(Guid Host, List<Running> Running, Dictionary<Guid, int> Limits)?> HeldNowAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (db.Quotas is not { Enforces: true } quotas || await quotas.HostBesideOthersAsync(db, cancellationToken) is not { } host) return null;
        var running = await RunningAsync(db, host, now, cancellationToken);
        return (host, running, await LimitsAsync(db, quotas, running, cancellationToken));
    }

    private static async Task<List<Running>> RunningAsync(AppDbContext db, Guid host, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<Running>($"""
            SELECT job."TenantId" AS "TenantId", attempt."Lane" AS "Lane", count(*)::int AS "Jobs",
                   array_remove(array_agg(DISTINCT job."ConnectionId"), NULL) AS "Stores"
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
            if (await quotas.LimitsAsync(db, tenantId, cancellationToken) is { } given) limits[tenantId] = given.Jobs;
        return limits;
    }

    internal sealed record Running(Guid TenantId, string Lane, int Jobs, Guid[] Stores);
}
