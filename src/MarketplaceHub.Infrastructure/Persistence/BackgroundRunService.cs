using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The top bar's Çalışanlar: the tenant's running background runs with their counts, read from their items (no counter is
// stored, so two jobs closing items at once never race on one). A run that ended is not listed: its end notice tells it. Read only.
internal sealed partial class BackgroundRunService(AppDbContext db, TimeProvider timeProvider) : IBackgroundRunService
{
    private const int MaximumListed = 20;

    public async Task<IReadOnlyList<BackgroundRunView>> ActiveAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var runs = await db.Set<BackgroundRun>().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status == BackgroundRunStatuses.Running)
            .OrderByDescending(x => x.CreatedAt).Take(MaximumListed).ToListAsync(cancellationToken);
        if (runs.Count == 0) return [];
        var runIds = runs.Select(x => x.Id).ToArray();
        var items = await db.Set<BackgroundRunItem>().AsNoTracking().Where(x => x.TenantId == tenantId && runIds.Contains(x.RunId))
            .Select(x => new { x.Id, x.RunId, x.SubjectId, x.Label, x.Status, x.PlatformCode }).ToListAsync(cancellationToken);
        var byRun = items.ToLookup(x => x.RunId);
        var singles = await SingleInvoicesAsync(tenantId, runs, cancellationToken);
        return [.. runs.Select(run =>
        {
            var own = byRun[run.Id].ToList();
            var view = View(run, own.Select(x => x.Status).ToList(), own.Select(x => x.PlatformCode));
            return singles.TryGetValue(run.Id, out var single) ? view with { Label = single.Label, Step = single.Step } : view;
        })];
    }

    // A run of one invoice names its order and the step it stands at, read from the invoice itself.
    private async Task<Dictionary<Guid, (string Label, string? Step)>> SingleInvoicesAsync(Guid tenantId, IReadOnlyList<BackgroundRun> runs, CancellationToken cancellationToken)
    {
        var ids = runs.Where(run => run.Total == 1 && InvoiceRunPolicy.IsKind(run.Kind)).Select(run => run.Id).ToArray();
        if (ids.Length == 0) return [];
        var items = await db.Set<BackgroundRunItem>().AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.RunId)).ToListAsync(cancellationToken);
        var states = await InvoiceRuns.StatesAsync(db, tenantId, items, timeProvider.GetUtcNow(), cancellationToken);
        return items.ToDictionary(item => item.RunId, item => (item.Label, InvoiceRunPolicy.StepCode(states[item.Id])));
    }

    public async Task<IReadOnlyList<Guid>> OpenSubjectsAsync(Guid tenantId, CancellationToken cancellationToken) =>
        await db.Set<BackgroundRunItem>().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.SubjectType == ReturnBulkActionPolicy.SubjectType && (x.Status == BackgroundRunItemStatuses.Queued || x.Status == BackgroundRunItemStatuses.Running))
            .Select(x => x.SubjectId).Distinct().ToListAsync(cancellationToken);

    public async Task<BackgroundRunDetailView?> DetailAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken)
    {
        var run = await db.Set<BackgroundRun>().AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (run is null) return null;
        var items = await db.Set<BackgroundRunItem>().AsNoTracking().Where(x => x.TenantId == tenantId && x.RunId == runId)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Label).ToListAsync(cancellationToken);
        var invoices = InvoiceRunPolicy.IsKind(run.Kind) ? await InvoiceRunDetails.ReadAsync(db, tenantId, items, timeProvider.GetUtcNow(), cancellationToken) : null;
        var jobs = invoices is null ? await KeptJobsAsync(tenantId, items, cancellationToken) : [];
        return new(View(run, items.Select(x => x.Status).ToList(), items.Select(x => x.PlatformCode)),
            [.. items.Select(x => new BackgroundRunItemView(x.Id, x.SubjectId, x.Label, x.PlatformCode, x.Status, x.Message,
                invoices is not null ? invoices[x.Id].JobId : x.JobId is { } job && jobs.Contains(job) ? job : null, x.CompletedAt, invoices?[x.Id].View))]);
    }

    // An item keeps its job's id after the job retention removed the job: only a job İşlem Takibi can still open is named.
    private async Task<HashSet<Guid>> KeptJobsAsync(Guid tenantId, IReadOnlyList<BackgroundRunItem> items, CancellationToken cancellationToken)
    {
        var ids = items.Select(item => item.JobId).OfType<Guid>().ToArray();
        return ids.Length == 0 ? [] : [.. await db.IntegrationJobs.AsNoTracking().Where(job => job.TenantId == tenantId && ids.Contains(job.Id)).Select(job => job.Id).ToListAsync(cancellationToken)];
    }

    private static BackgroundRunView View(BackgroundRun run, IReadOnlyList<string> statuses, IEnumerable<string?> platforms) => new(
        run.Id, run.Kind, run.Title, run.Status, run.Total,
        statuses.Count(x => x == BackgroundRunItemStatuses.Succeeded), statuses.Count(x => x == BackgroundRunItemStatuses.Failed),
        statuses.Count(x => x == BackgroundRunItemStatuses.Unknown), statuses.Count(x => x == BackgroundRunItemStatuses.Running),
        statuses.Count(x => x == BackgroundRunItemStatuses.Queued), run.CreatedAt,
        [.. platforms.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], run.CompletedAt);
}
