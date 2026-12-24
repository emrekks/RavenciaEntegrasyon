using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// Pazaryeri Karşılaştırması history (owner, 2 Dec 2026: no hand deleting; the newest result is the current state, the older
// ones are history under an automatic, visible retention). Per marketplace connection and purpose: the newest RunsKept
// finished runs and none older than MaxAgeDays (whichever removes more), the newest finished run always kept whatever its
// age; the detailed rows (the heavy part) only for the newest RowsKeptRuns runs, the older history entries keep their
// summary figures (RowsPurgedAt). Applied when a run ends and in the worker's retention pass; a pending or running run is
// never touched. Settings: MarketplaceComparison:Retention:{RunsKept, MaxAgeDays, RowsKeptRuns} (appsettings.json).
// The nightly reconciliation's reads and proofs (plan of 2 Dec 2026, §5.3: MarketplaceComparisonPurposes) are grouped
// apart, so they never push the owner's own runs out of his history, and keep their own rule: rows for the last 3, summaries
// for 30 days (MarketplaceComparison:Retention:Nightly:*); RunsKept is above what an hourly check makes in that time (720), so
// the days decide. The nightly run lines (full_stock_reconcile_lines) go after 30 days.
public static class MarketplaceComparisonRetention
{
    public sealed record Settings(int RunsKept, int MaxAgeDays, int RowsKeptRuns)
    {
        public static readonly Settings Default = new(5, 30, 2);
        public static readonly Settings NightlyDefault = new(1_000, 30, 3);
    }

    public const int ReconcileLinesKeptDays = 30;

    public static Settings Read(IConfiguration? configuration) => Read(configuration, "MarketplaceComparison:Retention", Settings.Default, 50);

    public static Settings ReadNightly(IConfiguration? configuration) => Read(configuration, "MarketplaceComparison:Retention:Nightly", Settings.NightlyDefault, 2_000);

    private static Settings Read(IConfiguration? configuration, string section, Settings defaults, int maximumRuns)
    {
        if (configuration is null) return defaults;
        var runsKept = Math.Clamp(configuration.GetValue($"{section}:RunsKept", defaults.RunsKept), 1, maximumRuns);
        var maxAgeDays = Math.Clamp(configuration.GetValue($"{section}:MaxAgeDays", defaults.MaxAgeDays), 1, 365);
        var rowsKept = Math.Clamp(configuration.GetValue($"{section}:RowsKeptRuns", defaults.RowsKeptRuns), 1, runsKept);
        return new(runsKept, maxAgeDays, rowsKept);
    }

    // What one connection's finished runs of one purpose (newest first) become: the runs to remove, and the kept runs whose
    // rows go.
    public static (IReadOnlyList<Guid> Remove, IReadOnlyList<Guid> PurgeRows) Plan(IReadOnlyList<(Guid Id, DateTimeOffset CreatedAt, bool RowsPurged)> newestFirst, Settings settings, DateTimeOffset now)
    {
        var oldest = now - TimeSpan.FromDays(settings.MaxAgeDays);
        var remove = new List<Guid>();
        var purge = new List<Guid>();
        var kept = 0;
        for (var index = 0; index < newestFirst.Count; index++)
        {
            var run = newestFirst[index];
            if (index > 0 && (index >= settings.RunsKept || run.CreatedAt < oldest)) { remove.Add(run.Id); continue; }
            if (kept >= settings.RowsKeptRuns && !run.RowsPurged) purge.Add(run.Id);
            kept++;
        }
        return (remove, purge);
    }

    // The plan of every connection's finished runs, grouped by connection and purpose (null: the owner's own); the owner's
    // runs go by settings, the nightly ones by nightly.
    public static (IReadOnlyList<Guid> Remove,
        IReadOnlyList<Guid> PurgeRows) PlanAll(IEnumerable<(Guid Id, Guid TenantId, Guid ConnectionId, string? Purpose, DateTimeOffset CreatedAt,
            bool RowsPurged)> finished,
        Settings settings, Settings nightly, DateTimeOffset now)
    {
        var remove = new List<Guid>();
        var purge = new List<Guid>();
        foreach (var group in finished.GroupBy(x => (x.TenantId, x.ConnectionId, Purpose: MarketplaceComparisonPurposes.Group(x.Purpose))))
        {
            var plan = Plan(group.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => (x.Id, x.CreatedAt, x.RowsPurged)).ToList(),
                group.Key.Purpose == MarketplaceComparisonPurposes.Manual ? settings : nightly, now);
            remove.AddRange(plan.Remove);
            purge.AddRange(plan.PurgeRows);
        }
        return (remove, purge);
    }

    // Applies the plan to the given connection (or every connection of every tenant when null); returns the runs removed
    // and the runs whose rows went.
    public static async Task<(int Removed, int RowsPurged)> ApplyAsync(AppDbContext db, Settings settings, DateTimeOffset now, Guid? tenantId, Guid? connectionId, CancellationToken cancellationToken, Settings? nightly = null)
    {
        var finished = await db.MarketplaceComparisonRuns.AcrossTenants("MarketplaceComparisonRun@MarketplaceComparisonRetention.ApplyAsync").AsNoTracking()
            .Where(x => x.Status != MarketplaceComparisonStatuses.Pending && x.Status != MarketplaceComparisonStatuses.Running
                && (tenantId == null || x.TenantId == tenantId) && (connectionId == null || x.ConnectionId == connectionId))
            .Select(x => new { x.Id, x.TenantId, x.ConnectionId, x.Purpose, x.CreatedAt, x.RowsPurgedAt })
            .ToListAsync(cancellationToken);
        var (remove, purge) = PlanAll(finished.Select(x => (x.Id, x.TenantId, x.ConnectionId, x.Purpose, x.CreatedAt, x.RowsPurgedAt != null)), settings, nightly ?? Settings.NightlyDefault, now);
        foreach (var chunk in remove.Chunk(500))
        {
            await db.MarketplaceComparisonSamePages.AcrossTenants("MarketplaceComparisonSamePage@MarketplaceComparisonRetention.ApplyAsync").Where(x => chunk.Contains(x.RunId)).ExecuteDeleteAsync(cancellationToken);
            await db.MarketplaceComparisonRows.AcrossTenants("MarketplaceComparisonRow@MarketplaceComparisonRetention.ApplyAsync").Where(x => chunk.Contains(x.RunId)).ExecuteDeleteAsync(cancellationToken);
            await db.MarketplaceComparisonRuns.AcrossTenants("MarketplaceComparisonRun@MarketplaceComparisonRetention.ApplyAsync").Where(x => chunk.Contains(x.Id)).ExecuteDeleteAsync(cancellationToken);
        }
        var stamp = now.ToUniversalTime();
        foreach (var chunk in purge.Chunk(500))
        {
            await db.MarketplaceComparisonSamePages.AcrossTenants("MarketplaceComparisonSamePage@MarketplaceComparisonRetention.ApplyAsync").Where(x => chunk.Contains(x.RunId)).ExecuteDeleteAsync(cancellationToken);
            await db.MarketplaceComparisonRows.AcrossTenants("MarketplaceComparisonRow@MarketplaceComparisonRetention.ApplyAsync").Where(x => chunk.Contains(x.RunId)).ExecuteDeleteAsync(cancellationToken);
            await db.MarketplaceComparisonRuns.AcrossTenants("MarketplaceComparisonRun@MarketplaceComparisonRetention.ApplyAsync").Where(x => chunk.Contains(x.Id))
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RowsPurgedAt, stamp), cancellationToken);
        }
        var linesBefore = (now - TimeSpan.FromDays(ReconcileLinesKeptDays)).ToUniversalTime();
        await db.FullStockReconcileLines.AcrossTenants("FullStockReconcileLine@MarketplaceComparisonRetention.ApplyAsync")
            .Where(x => x.CreatedAt < linesBefore && (tenantId == null || x.TenantId == tenantId) && (connectionId == null || x.ConnectionId == connectionId))
            .ExecuteDeleteAsync(cancellationToken);
        return (remove.Count, purge.Count);
    }
}
