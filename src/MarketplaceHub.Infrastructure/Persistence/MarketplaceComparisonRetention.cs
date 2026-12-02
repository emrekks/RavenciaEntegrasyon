using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// Pazaryeri Karşılaştırması history (owner, 2 Dec 2026: no hand deleting; the newest result is the current state, the older
// ones are history under an automatic, visible retention). Per marketplace connection: the newest RunsKept finished runs
// and none older than MaxAgeDays (whichever removes more), the newest finished run always kept whatever its age; the
// detailed rows (the heavy part) only for the newest RowsKeptRuns runs, the older history entries keep their summary
// figures (RowsPurgedAt). Applied when a run ends and in the worker's retention pass; a pending or running run is never
// touched. Settings: MarketplaceComparison:Retention:{RunsKept, MaxAgeDays, RowsKeptRuns} (appsettings.json).
public static class MarketplaceComparisonRetention
{
    public sealed record Settings(int RunsKept, int MaxAgeDays, int RowsKeptRuns)
    {
        public static readonly Settings Default = new(5, 30, 2);
    }

    public static Settings Read(IConfiguration? configuration)
    {
        if (configuration is null) return Settings.Default;
        var runsKept = Math.Clamp(configuration.GetValue("MarketplaceComparison:Retention:RunsKept", Settings.Default.RunsKept), 1, 50);
        var maxAgeDays = Math.Clamp(configuration.GetValue("MarketplaceComparison:Retention:MaxAgeDays", Settings.Default.MaxAgeDays), 1, 365);
        var rowsKept = Math.Clamp(configuration.GetValue("MarketplaceComparison:Retention:RowsKeptRuns", Settings.Default.RowsKeptRuns), 1, runsKept);
        return new(runsKept, maxAgeDays, rowsKept);
    }

    // What one connection's finished runs (newest first) become: the runs to remove, and the kept runs whose rows go.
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

    // Applies the plan to the given connection (or every connection of every tenant when null); returns the runs removed
    // and the runs whose rows went.
    public static async Task<(int Removed, int RowsPurged)> ApplyAsync(AppDbContext db, Settings settings, DateTimeOffset now, Guid? tenantId, Guid? connectionId, CancellationToken cancellationToken)
    {
        var finished = await db.MarketplaceComparisonRuns.AsNoTracking()
            .Where(x => x.Status != MarketplaceComparisonStatuses.Pending && x.Status != MarketplaceComparisonStatuses.Running
                && (tenantId == null || x.TenantId == tenantId) && (connectionId == null || x.ConnectionId == connectionId))
            .Select(x => new { x.Id, x.TenantId, x.ConnectionId, x.CreatedAt, x.RowsPurgedAt })
            .ToListAsync(cancellationToken);
        var remove = new List<Guid>();
        var purge = new List<Guid>();
        foreach (var connection in finished.GroupBy(x => (x.TenantId, x.ConnectionId)))
        {
            var plan = Plan(connection.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => (x.Id, x.CreatedAt, x.RowsPurgedAt != null)).ToList(), settings, now);
            remove.AddRange(plan.Remove);
            purge.AddRange(plan.PurgeRows);
        }
        foreach (var chunk in remove.Chunk(500))
        {
            await db.MarketplaceComparisonRows.Where(x => chunk.Contains(x.RunId)).ExecuteDeleteAsync(cancellationToken);
            await db.MarketplaceComparisonRuns.Where(x => chunk.Contains(x.Id)).ExecuteDeleteAsync(cancellationToken);
        }
        var stamp = now.ToUniversalTime();
        foreach (var chunk in purge.Chunk(500))
        {
            await db.MarketplaceComparisonRows.Where(x => chunk.Contains(x.RunId)).ExecuteDeleteAsync(cancellationToken);
            await db.MarketplaceComparisonRuns.Where(x => chunk.Contains(x.Id)).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RowsPurgedAt, stamp), cancellationToken);
        }
        return (remove.Count, purge.Count);
    }
}
