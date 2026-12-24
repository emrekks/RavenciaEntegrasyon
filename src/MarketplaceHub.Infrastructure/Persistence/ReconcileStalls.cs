using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The connections' "Stok ve Fiyat Kontrolü" judged by ReconcileStallPolicy, for OperationalIssueSync (one tenant a pass).
// Reads the runs and the schedules only. Whether a check should have run is taken from the scheduler's own record of its last
// slot (LastSkipReason), so a connection whose writes are off, or one just switched on again, is never called stalled.
internal static class ReconcileStalls
{
    // Problem: the summary of the open problem (null: none) and since when. CompletedAt: the last check that completed with a
    // trusted read. Off: nothing expects a check of this connection now (it may not write, or has no schedule and
    // no run waiting, or its slots answer "not eligible"). Rang: the run's own pause notice already rang for it.
    internal sealed record Judged(Guid ConnectionId, string? Problem, DateTimeOffset Since, DateTimeOffset? CompletedAt, bool Off, bool Rang);

    // How far back a paused or ended run is looked for: an older one says nothing of the check today.
    private static readonly TimeSpan Lookback = TimeSpan.FromDays(14);

    // The active connections, and those of them whose check may send now (the start's own rule, FullStockReconcileRuns.SkipReason):
    // a connection it refuses is expected to check nothing.
    internal static async Task<(IReadOnlyList<Guid> Connections, IReadOnlySet<Guid> Eligible)> EligibleAsync(AppDbContext db, Guid tenantId, IConfiguration? configuration, CancellationToken cancellationToken)
    {
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.Status == ConnectionStatus.Active || x.Status == ConnectionStatus.Verified)).ToListAsync(cancellationToken);
        var connectionIds = connections.Select(x => x.Id).ToList();
        var automatic = await AutomaticPriceStockWrites.OpenConnectionIdsAsync(db, tenantId, connectionIds, cancellationToken);
        var global = configuration is null || FullStockReconcileRuns.GlobalWritesEnabled(configuration);
        return (connectionIds, connections.Where(x => FullStockReconcileRuns.SkipReason(x, automatic.Contains(x.Id), global) is null).Select(x => x.Id).ToHashSet());
    }

    internal static async Task<IReadOnlyList<Judged>> JudgeAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, IConfiguration? configuration, CancellationToken cancellationToken)
    {
        var (connectionIds, eligible) = await EligibleAsync(db, tenantId, configuration, cancellationToken);
        var endsAfter = (int)FullStockReconcileRuns.HourlyStuck(configuration).TotalMinutes;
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
                .Select(x => new { x.ConnectionId, x.Status, x.Trigger, x.RequestedByUserId, x.RequestKey, x.Cycle, x.PauseReason, x.PausedAt, x.PausedSeconds, x.UpdatedAt, x.CreatedAt })
                .ToListAsync(cancellationToken))
            .GroupBy(x => x.ConnectionId).ToDictionary(group => group.Key, group => group.OrderByDescending(x => x.CreatedAt).ToList());

        var judged = new List<Judged>();
        foreach (var connectionId in connectionIds)
        {
            var runs = waiting.GetValueOrDefault(connectionId) ?? [];
            var done = finished.GetValueOrDefault(connectionId);
            var trusted = done?.Trusted;
            schedules.TryGetValue(connectionId, out var schedule);
            if (!eligible.Contains(connectionId))
            {
                judged.Add(new(connectionId, null, now, trusted, true, false));
                continue;
            }
            var threshold = schedule is null ? null : ReconcileStallPolicy.Threshold(schedule.Frequency);
            // A slot that said the connection is not eligible, or has nothing to send, is the flow's own answer.
            var answeredAt = schedule?.LastSkipReason is not null && !ReconcileStallPolicy.SkipIsStall(schedule.LastSkipReason) ? schedule.LastSkippedAt : null;
            var paused = runs.FirstOrDefault(x => x.Status == FullStockReconcilePolicy.Paused);
            // A run that paused by itself waits for the owner now, or was ended by the sweep: a problem until a check completes.
            if (paused is not null && paused.PauseReason != FullStockReconcilePolicy.StoppedReason)
            {
                var endsByItself = FullStockReconcileRuns.EndsByItself(paused.Cycle, paused.Trigger, paused.RequestedByUserId, paused.RequestKey, paused.PausedSeconds);
                judged.Add(new(connectionId, ReconcileStallPolicy.PausedSummary(paused.PauseReason, endsByItself ? endsAfter : null), paused.PausedAt ?? paused.UpdatedAt, trusted, false, true));
                continue;
            }
            if (threshold is not null && runs.FirstOrDefault(x => x.Status == FullStockReconcilePolicy.Cancelled && ReconcileStallPolicy.EndedBySweep(x.PauseReason)) is { PausedAt: { } endedPause } ended
                && (trusted is null || trusted < endedPause) && (answeredAt is null || answeredAt < endedPause))
            {
                judged.Add(new(connectionId, ReconcileStallPolicy.EndedSummary(ended.PauseReason), endedPause, trusted, false, true));
                continue;
            }
            if (schedule is null || threshold is not { } limit)
            {
                judged.Add(new(connectionId, null, now, trusted, paused is null, false));
                continue;
            }
            // The flow last answered: a check completed (whatever its read said), the schedule was saved, a slot said the
            // connection is not eligible or has nothing to send, or the running run last moved.
            var moved = new[] { done?.Any, schedule.UpdatedAt, answeredAt, runs.FirstOrDefault(x => x.Status == FullStockReconcilePolicy.Running)?.UpdatedAt }.Max()!.Value;
            var stalled = now - moved > limit;
            judged.Add(new(connectionId, stalled ? ReconcileStallPolicy.StalledSummary(now - moved, paused is not null) : null, moved + limit, trusted, answeredAt is not null, false));
        }
        return judged;
    }
}
