using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The bell's Çalışanlar tab: the tenant's running background runs with their counts, read from their items (no counter is
// stored, so two jobs closing items at once never race on one). Read only.
internal sealed partial class BackgroundRunService(AppDbContext db, TimeProvider timeProvider) : IBackgroundRunService
{
    private const int MaximumListed = 20;

    public async Task<IReadOnlyList<BackgroundRunView>> ActiveAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var finishedSince = timeProvider.GetUtcNow() - BackgroundRunPolicy.FinishedVisibleFor;
        var runs = await db.Set<BackgroundRun>().AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.Status == BackgroundRunStatuses.Running || x.CompletedAt >= finishedSince))
            .OrderByDescending(x => x.CreatedAt).Take(MaximumListed).ToListAsync(cancellationToken);
        if (runs.Count == 0) return [];
        var runIds = runs.Select(x => x.Id).ToArray();
        var items = await db.Set<BackgroundRunItem>().AsNoTracking().Where(x => x.TenantId == tenantId && runIds.Contains(x.RunId))
            .Select(x => new { x.RunId, x.Status, x.PlatformCode }).ToListAsync(cancellationToken);
        var byRun = items.ToLookup(x => x.RunId);
        return [.. runs.Select(run =>
        {
            var own = byRun[run.Id].ToList();
            return View(run, own.Select(x => x.Status).ToList(), own.Select(x => x.PlatformCode));
        })];
    }

    public async Task<IReadOnlyList<Guid>> OpenSubjectsAsync(Guid tenantId, CancellationToken cancellationToken) =>
        await db.Set<BackgroundRunItem>().AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.Status == BackgroundRunItemStatuses.Queued || x.Status == BackgroundRunItemStatuses.Running))
            .Select(x => x.SubjectId).Distinct().ToListAsync(cancellationToken);

    public async Task<BackgroundRunDetailView?> DetailAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken)
    {
        var run = await db.Set<BackgroundRun>().AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (run is null) return null;
        var items = await db.Set<BackgroundRunItem>().AsNoTracking().Where(x => x.TenantId == tenantId && x.RunId == runId)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Label).ToListAsync(cancellationToken);
        return new(View(run, items.Select(x => x.Status).ToList(), items.Select(x => x.PlatformCode)),
            [.. items.Select(x => new BackgroundRunItemView(x.Id, x.SubjectId, x.Label, x.PlatformCode, x.Status, x.Message, x.JobId, x.CompletedAt))]);
    }

    private static BackgroundRunView View(BackgroundRun run, IReadOnlyList<string> statuses, IEnumerable<string?> platforms) => new(
        run.Id, run.Kind, run.Title, run.Status, run.Total,
        statuses.Count(x => x == BackgroundRunItemStatuses.Succeeded), statuses.Count(x => x == BackgroundRunItemStatuses.Failed),
        statuses.Count(x => x == BackgroundRunItemStatuses.Unknown), statuses.Count(x => x == BackgroundRunItemStatuses.Running),
        statuses.Count(x => x == BackgroundRunItemStatuses.Queued), run.CreatedAt,
        [.. platforms.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], run.CompletedAt);
}
