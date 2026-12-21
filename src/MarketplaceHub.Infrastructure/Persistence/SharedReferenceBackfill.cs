using System.Diagnostics;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010, the fill of the shared reference store (20 Dec 2026). Since 19 Dec 2026 a reference read copies its list into the store
// (SharedReferenceStore.CopyAsync), but a list is read again only on its own schedule: the category trees daily, the brand lists
// weekly (Pazarama 25 Dec, Trendyol 26 Dec 2026) and the field and value lists only when someone opens them (Trendyol's last on
// 30 Nov 2026). On live 20 Dec 2026 the verifier found 5 of 969 lists in the store. This pass copies the lists the connections
// already hold, with the very copy a read makes, from the connection's current snapshot in the database: no marketplace is asked,
// and no connection list, mapping or snapshot changes.
// - The lists to copy: every current, final snapshot (not PENDING-, RETIRED- or SUPERSEDED-) of a shared marketplace and kind
//   that holds its own rows (D6: a list read since lives in the store only and has none to copy)
//   (SharedReferenceScopes) whose shared list is missing or holds another ContentHash or count. Where two connections of one
//   marketplace hold the same key, only the newest read is taken (what a read's copy leaves too), so a second pass finds nothing.
// - Small lists first, the brand lists last (Trendyol's 825k brands are one insert): a pass cut by a deploy has copied the most lists.
// - Each list is its own transaction (CopyAsync: a savepoint, the entry count checked, a failure rolls back that list's copy only,
//   with its warning). The pass waits while the scheduled reference reads run (the Istanbul window of ReferenceReadSchedulePolicy,
//   03:00-07:00 UTC by default), so it never copies a list a read is replacing.
// - Idempotent: it runs at every worker start and copies only what differs; with the store full it is one query and its line.
// - Off with the copy itself: References:SharedStore:Writes=false (SharedReferenceStore.WritesByDefault) runs no statement at all.
// One summary line per pass; the copy's own per-list line is left out (a warning of a failed list is kept).
internal static class SharedReferenceBackfill
{
    internal sealed record Candidate(Guid TenantId, Guid ConnectionId, Guid SnapshotId, string PlatformCode, string ResourceType, string ScopeExternalId, int ItemCount);

    public sealed record Summary(int Lists, int Copied, int Unchanged, int Skipped, int Failed, long CopiedEntries);

    // onlyTenantId: one tenant's connections (a test); null: every tenant.
    public static async Task<IReadOnlyList<Candidate>> CandidatesAsync(AppDbContext db, CancellationToken cancellationToken, Guid? onlyTenantId = null)
    {
        var platforms = SharedReferenceScopes.Platforms.ToArray();
        var region = SharedReferenceScopes.NoRegion;
        var rows = await db.Database.SqlQuery<Row>($"""
            /* shared_reference_backfill: the lists to copy */
            SELECT DISTINCT ON (c."PlatformCode", c."Environment", s."ResourceType", s."ScopeExternalId")
                   s."TenantId", s."ConnectionId", s."Id" AS "SnapshotId", c."PlatformCode", s."ResourceType", s."ScopeExternalId", s."ItemCount",
                   coalesce(l."ContentHash" = s."ContentHash" AND l."ItemCount" = s."ItemCount", false) AS "Same"
            FROM integration.reference_snapshots s
            JOIN integration.platform_connections c ON c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId"
            LEFT JOIN integration.shared_reference_lists l ON l."PlatformCode" = c."PlatformCode" AND l."Environment" = c."Environment" AND l."Region" = {region}
                 AND l."ResourceType" = s."ResourceType" AND l."ScopeExternalId" = s."ScopeExternalId"
            WHERE s."IsCurrent" AND c."Status" <> 'DELETED' AND c."PlatformCode" = ANY({platforms})
              AND s."ResourceType" IN ('BRANDS', 'CATEGORIES', 'CATEGORY_ATTRIBUTES', 'ATTRIBUTE_VALUES')
              AND s."ContentHash" NOT LIKE 'PENDING-%' AND s."ContentHash" NOT LIKE 'RETIRED-%' AND s."ContentHash" NOT LIKE 'SUPERSEDED-%'
              AND ({onlyTenantId}::uuid IS NULL OR s."TenantId" = {onlyTenantId}::uuid)
              AND (s."ItemCount" = 0 OR EXISTS (SELECT 1 FROM integration.reference_items r WHERE r."TenantId" = s."TenantId" AND r."SnapshotId" = s."Id"))
            ORDER BY c."PlatformCode", c."Environment", s."ResourceType", s."ScopeExternalId", s."FetchedAt" DESC, s."Id" DESC
            """).ToListAsync(cancellationToken);
        return Order(rows.Where(row => !row.Same).Select(row => new Candidate(row.TenantId, row.ConnectionId, row.SnapshotId, row.PlatformCode, row.ResourceType, row.ScopeExternalId, row.ItemCount)));
    }

    // Small lists first, the brand lists last (each kind by its size); ties by key, so every pass takes them in one order.
    internal static IReadOnlyList<Candidate> Order(IEnumerable<Candidate> candidates) =>
        candidates.OrderBy(x => x.ResourceType == "BRANDS" ? 1 : 0).ThenBy(x => x.ItemCount)
            .ThenBy(x => x.PlatformCode, StringComparer.Ordinal).ThenBy(x => x.ResourceType, StringComparer.Ordinal).ThenBy(x => x.ScopeExternalId, StringComparer.Ordinal)
            .ToList();

    // How long to wait before the next copy: the rest of the reference read window when now is inside it, else nothing. The
    // window is the scheduler's own (Worker:ReferenceReads:WindowStartHour / WindowHours, Istanbul time; may cross midnight).
    internal static TimeSpan WaitOutsideReadWindow(DateTimeOffset now, TimeSpan windowStart, TimeSpan windowLength)
    {
        var local = now.ToOffset(TurkeyClock.Offset);
        var today = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, TurkeyClock.Offset) + windowStart;
        foreach (var start in new[] { today.AddDays(-1), today })
        {
            var end = start + windowLength;
            if (now >= start && now < end) return end - now;
        }
        return TimeSpan.Zero;
    }

    // The pass: each candidate copied in its own transaction (none open on `db`), waiting out the read window between lists.
    // `wait` (a test) replaces the window wait; null waits with the clock.
    public static async Task<Summary> RunAsync(AppDbContext db, TimeProvider timeProvider, ILogger? logger, SchedulerTimingSettings timing, CancellationToken cancellationToken,
        Guid? onlyTenantId = null, Func<TimeSpan, CancellationToken, Task>? wait = null)
    {
        var candidates = await CandidatesAsync(db, cancellationToken, onlyTenantId);
        var store = new SharedReferenceStore(db, timeProvider, logger is null ? null : new WarningsOnly(logger));
        int copied = 0, unchanged = 0, skipped = 0, failed = 0;
        long entries = 0;
        foreach (var candidate in candidates)
        {
            var pause = WaitOutsideReadWindow(timeProvider.GetUtcNow(), timing.ReferenceWindowStart, timing.ReferenceWindowLength);
            if (pause > TimeSpan.Zero) await (wait ?? ((delay, token) => Task.Delay(delay, timeProvider, token)))(pause, cancellationToken);
            switch (await store.CopyAsync(candidate.TenantId, candidate.SnapshotId, cancellationToken))
            {
                case SharedReferenceCopy.Written: copied++; entries += candidate.ItemCount; break;
                case SharedReferenceCopy.Unchanged: unchanged++; break;
                case SharedReferenceCopy.Skipped or SharedReferenceCopy.Kept: skipped++; break;
                default: failed++; break;
            }
            db.ChangeTracker.Clear();
        }
        return new(candidates.Count, copied, unchanged, skipped, failed, entries);
    }

    internal static void Report(ILogger logger, Summary summary, long elapsedMs)
    {
        if (summary.Failed == 0)
            logger.LogInformation("Shared reference backfill: {Lists} lists to copy, {Copied} copied ({Entries} entries), {Unchanged} already equal, {Skipped} skipped, 0 failed, in {ElapsedMs} ms",
                summary.Lists, summary.Copied, summary.CopiedEntries, summary.Unchanged, summary.Skipped, elapsedMs);
        else
            logger.LogWarning("Shared reference backfill: {Lists} lists to copy, {Copied} copied ({Entries} entries), {Unchanged} already equal, {Skipped} skipped, {Failed} failed, in {ElapsedMs} ms",
                summary.Lists, summary.Copied, summary.CopiedEntries, summary.Unchanged, summary.Skipped, summary.Failed, elapsedMs);
    }

    // The copy's per-list information line would be one line per list (969 on live); its warnings stay.
    private sealed class WarningsOnly(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning && inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }

    internal sealed record Row(Guid TenantId, Guid ConnectionId, Guid SnapshotId, string PlatformCode, string ResourceType, string ScopeExternalId, int ItemCount, bool Same);
}

// Runs the fill once per worker start, a little after it (the seeding and the startup reads go first), while the copy itself is on.
// A pass cut by a stop (a deploy) leaves the lists it copied; the next start copies the rest. A failed pass is logged once.
public sealed class SharedReferenceBackfillService(IServiceScopeFactory scopes, IConfiguration configuration, TimeProvider timeProvider,
    ILogger<SharedReferenceBackfillService> logger) : BackgroundService
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!SharedReferenceStore.IsOn(configuration, SharedReferenceStore.WritesKey, SharedReferenceStore.WritesByDefault)) return;
        try
        {
            await Task.Delay(StartDelay, timeProvider, stoppingToken);
            await RunOnceAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task RunOnceAsync(CancellationToken stoppingToken)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // Second worker (A1): one copy fills; another that starts meanwhile leaves the pass to it.
            var ran = await SingleCopyWork.TryRunAsync(db, SingleCopyWork.SharedReferenceFill, async token =>
            {
                var summary = await SharedReferenceBackfill.RunAsync(db, timeProvider, logger, SchedulerTimingSettings.From(configuration), token);
                SharedReferenceBackfill.Report(logger, summary, watch.ElapsedMilliseconds);
            }, stoppingToken);
            if (!ran) logger.LogInformation("Shared reference backfill skipped: another worker copy is running it");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Shared reference backfill failed; the next worker start tries again");
        }
    }
}
