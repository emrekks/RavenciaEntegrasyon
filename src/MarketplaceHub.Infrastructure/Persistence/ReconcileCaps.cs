using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// VLW-1 (owner, 24 Dec 2026): an hourly "Yalnız Farkı Gönder" cycle that found more stock differences than its cap sends nothing
// (HourlyBreakers.DiffCap; the cap stays), and only the connection's screen said so. The connection's newest trusted hourly cycle
// is judged here for OperationalIssueSync: stopped at the cap is one RECONCILE_CAPPED problem until a cycle under it. A failed or
// distrusted read in between says nothing. Reads the runs and the schedules only.
internal static class ReconcileCaps
{
    // Problem: the open problem's text (null: none). Fresh: the stop is recent enough to open a problem (an old one of a schedule
    // switched off and on again is not news).
    internal sealed record Judged(Guid ConnectionId, string? Problem, int Offers, DateTimeOffset Since, bool Fresh);

    // The connections whose hourly cycles send now; any other is not judged (its open problem closes STALE).
    internal static async Task<IReadOnlyList<Judged>> JudgeAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, IConfiguration? configuration, CancellationToken cancellationToken)
    {
        var schedules = (await db.FullStockReconcileSchedules.AsNoTracking().Where(x => x.TenantId == tenantId && x.CycleMode == FullStockReconcileModes.Diff).ToListAsync(cancellationToken))
            .Where(x => FullStockReconcilePolicy.SubDaily(x.Frequency)).ToList();
        if (schedules.Count == 0) return [];
        var (_, eligible) = await ReconcileStalls.EligibleAsync(db, tenantId, configuration, cancellationToken);
        var judged = new List<Judged>();
        foreach (var schedule in schedules.Where(x => eligible.Contains(x.ConnectionId)))
        {
            var connectionId = schedule.ConnectionId;
            var last = await db.FullStockReconcileRuns.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Cycle == FullStockReconcileCycles.Hourly && x.Mode == FullStockReconcileModes.Diff
                    && (x.Status == FullStockReconcilePolicy.Completed || x.Status == FullStockReconcilePolicy.Incomplete)
                    && x.ListingsRead != null && (x.Breaker == null || x.Breaker == HourlyBreakers.DiffCap))
                .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
                .Select(x => new { x.Breaker, x.PauseReason, x.DiffStockCount, At = x.CompletedAt ?? x.UpdatedAt }).FirstOrDefaultAsync(cancellationToken);
            if (last?.Breaker is null) { judged.Add(new(connectionId, null, 0, now, false)); continue; }
            judged.Add(new(connectionId, HourlySummaryText.CappedProblem(last.PauseReason), last.DiffStockCount ?? 0, last.At,
                now - last.At <= ReconcileStallPolicy.Threshold(schedule.Frequency)));
        }
        return judged;
    }
}
