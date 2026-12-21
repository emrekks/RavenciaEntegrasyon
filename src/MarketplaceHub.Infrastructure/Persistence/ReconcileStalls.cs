using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The connections' "Stok ve Fiyat Kontrolü" judged by ReconcileStallPolicy, for OperationalIssueSync (one tenant a pass).
// Reads the runs and the schedules only. Whether a check should have run is taken from the scheduler's own record of its last
// slot (LastSkipReason), so a connection whose writes are off, or one just switched on again, is never called stalled.
internal static class ReconcileStalls
{
    // Problem: the summary of the open problem (null: none) and since when. CompletedAt: the last check that completed with a
    // trusted read. Off: nothing expects a check of this connection now (no schedule or its slots answer "not eligible") and
    // no run waits. Rang: the run's own pause notice already rang for it.
    internal sealed record Judged(Guid ConnectionId, string? Problem, DateTimeOffset Since, DateTimeOffset? CompletedAt, bool Off, bool Rang);

    // How far back a paused or ended run is looked for: an older one says nothing of the check today.
    private static readonly TimeSpan Lookback = TimeSpan.FromDays(14);

    internal static async Task<IReadOnlyList<Judged>> JudgeAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var connectionIds = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.Status == ConnectionStatus.Active || x.Status == ConnectionStatus.Verified))
            .Select(x => x.Id).ToListAsync(cancellationToken);
        var schedules = await db.FullStockReconcileSchedules.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.ConnectionId)).ToDictionaryAsync(x => x.ConnectionId, cancellationToken);
        var finished = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.Status == FullStockReconcilePolicy.Completed || x.Status == FullStockReconcilePolicy.Incomplete))
            .GroupBy(x => x.ConnectionId)
            .Select(group => new
            {
                ConnectionId = group.Key,
                Any = group.Max(x => x.CompletedAt),
                // A read no breaker distrusted (HourlyBreakers.ReadTrusted); a failed read has its own SYNC_FAILING record.
                Trusted = group.Max(x => x.Breaker == null || x.Breaker == HourlyBreakers.DiffCap ? x.CompletedAt : null)
            }).ToDictionaryAsync(x => x.ConnectionId, cancellationToken);
        var since = (now - Lookback).ToUniversalTime();
        var waiting = (await db.FullStockReconcileRuns.AsNoTracking()
                .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.ConnectionId)
                    && (x.Status == FullStockReconcilePolicy.Running || x.Status == FullStockReconcilePolicy.Paused
                        || x.Status == FullStockReconcilePolicy.Cancelled && x.PausedAt != null && x.PausedAt >= since))
                .Select(x => new { x.ConnectionId, x.Status, x.Trigger, x.RequestedByUserId, x.RequestKey, x.Cycle, x.PauseReason, x.PausedAt, x.UpdatedAt, x.CreatedAt })
                .ToListAsync(cancellationToken))
            .GroupBy(x => x.ConnectionId).ToDictionary(group => group.Key, group => group.OrderByDescending(x => x.CreatedAt).ToList());

        var judged = new List<Judged>();
        foreach (var connectionId in connectionIds)
        {
            var runs = waiting.GetValueOrDefault(connectionId) ?? [];
            var done = finished.GetValueOrDefault(connectionId);
            var trusted = done?.Trusted;
            schedules.TryGetValue(connectionId, out var schedule);
            var paused = runs.FirstOrDefault(x => x.Status == FullStockReconcilePolicy.Paused);
            // A run that paused by itself waits for the owner now, or was ended by the sweep: a problem until a check completes.
            if (paused is not null && paused.PauseReason != FullStockReconcilePolicy.StoppedReason)
            {
                var endsByItself = paused.Cycle == FullStockReconcileCycles.Hourly || FullStockReconcileRuns.StartedBySchedule(paused.Trigger, paused.RequestedByUserId, paused.RequestKey);
                judged.Add(new(connectionId, ReconcileStallPolicy.PausedSummary(paused.PauseReason, endsByItself), paused.PausedAt ?? paused.UpdatedAt, trusted, false, true));
                continue;
            }
            if (runs.FirstOrDefault(x => x.Status == FullStockReconcilePolicy.Cancelled && ReconcileStallPolicy.EndedBySweep(x.PauseReason)) is { PausedAt: { } endedPause } ended
                && (trusted is null || trusted < endedPause))
            {
                judged.Add(new(connectionId, ReconcileStallPolicy.EndedSummary(ended.PauseReason), endedPause, trusted, false, true));
                continue;
            }
            if (schedule is null || ReconcileStallPolicy.Threshold(schedule.Frequency) is not { } threshold)
            {
                judged.Add(new(connectionId, null, now, trusted, paused is null, false));
                continue;
            }
            // The flow last answered: a check completed (whatever its read said), the schedule was saved, a slot said the
            // connection is not eligible or has nothing to send, or the running run last moved.
            var notEligible = schedule.LastSkipReason is not null && !ReconcileStallPolicy.SkipIsStall(schedule.LastSkipReason);
            var moved = new[] { done?.Any, schedule.UpdatedAt, notEligible ? schedule.LastSkippedAt : null, runs.FirstOrDefault(x => x.Status == FullStockReconcilePolicy.Running)?.UpdatedAt }.Max()!.Value;
            var stalled = now - moved > threshold;
            judged.Add(new(connectionId, stalled ? ReconcileStallPolicy.StalledSummary(now - moved, paused is not null) : null, moved + threshold, trusted, notEligible, false));
        }
        return judged;
    }
}
