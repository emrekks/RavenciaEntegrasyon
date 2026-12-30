using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Admin Paneli › Sunucu › Kuyruk ve Kota › İş Türüne Göre Kuyruk: the failed attempts behind a job type's Hata number. The rows
// are those MetricsAsync counts as Failed: attempts started in the window, finished, not succeeded, and not a waiting check
// (JobWaitingPolicy). everyFirm: those of every firm, each named; of a firm other than tenantId only what the code itself says is
// told, never its job or the stored sentence (a marketplace's own words can hold an order or a person). Read-only; served by job_attempts
// (TenantId, StartedAt) INCLUDE (JobId) and the jobs' primary key. Stored summaries are returned through
// JobErrorMessages.Display like every job screen; no payload, and nothing here is logged.
public sealed partial class JobOperationsService
{
    public async Task<JobTypeFailuresView> FailuresAsync(Guid tenantId, string jobType, TimeSpan window, int page, int pageSize, CancellationToken cancellationToken, bool everyFirm = false)
    {
        var type = jobType.Trim();
        var since = (timeProvider.GetUtcNow() - window).ToUniversalTime();
        var waitingCodes = JobWaitingPolicy.Codes.ToArray();
        var attempts = everyFirm ? db.JobAttempts.AcrossTenants("JobAttempt@JobOperationsService.FailuresAsync") : db.JobAttempts.Where(attempt => attempt.TenantId == tenantId);
        var jobs = everyFirm ? db.IntegrationJobs.AcrossTenants("IntegrationJob@JobOperationsService.FailuresAsync") : db.IntegrationJobs.Where(job => job.TenantId == tenantId);
        var failed =
            from attempt in attempts.AsNoTracking()
            join job in jobs.AsNoTracking() on attempt.JobId equals job.Id
            where job.JobType == type
                && attempt.StartedAt >= since && attempt.CompletedAt != null && !attempt.Succeeded
                && (attempt.ErrorCode == null || !waitingCodes.Contains(attempt.ErrorCode))
            select new { Attempt = attempt, job.Status, job.LastErrorCode, job.ConnectionId };

        // Grouped by the stored code and summary in SQL, then by the sentence a job screen shows (a code with a plain
        // sentence reads the same whatever its stored summary said).
        var stored = await failed
            .GroupBy(x => new { x.Attempt.TenantId, x.ConnectionId, x.Attempt.ErrorCode, x.Attempt.ErrorSummary })
            .Select(group => new { group.Key.TenantId, group.Key.ConnectionId, group.Key.ErrorCode, group.Key.ErrorSummary, Count = group.Count(), First = group.Min(x => x.Attempt.StartedAt), Last = group.Max(x => x.Attempt.StartedAt) })
            .ToListAsync(cancellationToken);
        var connectionIds = stored.Where(row => row.ConnectionId != null).Select(row => row.ConnectionId!.Value).Distinct().ToArray();
        Dictionary<Guid, FailureConnection> connections = connectionIds.Length == 0
            ? []
            : await (everyFirm ? db.PlatformConnections.AcrossTenants("PlatformConnection@JobOperationsService.FailuresAsync") : db.PlatformConnections.Where(connection => connection.TenantId == tenantId))
                .AsNoTracking().Where(connection => connectionIds.Contains(connection.Id))
                .Select(connection => new { connection.Id, connection.DisplayName, connection.PlatformCode })
                .ToDictionaryAsync(connection => connection.Id, connection => new FailureConnection(connection.DisplayName, connection.PlatformCode), cancellationToken);
        FailureConnection? Connection(Guid? connectionId) => connectionId is { } id ? connections.GetValueOrDefault(id) : null;
        string? Reason(Guid firm, Guid? connectionId, string? code, string? summary) =>
            OperationalIssueShownText.ForMarketplace(JobErrorMessages.Display(code, firm == tenantId ? summary : null), Connection(connectionId)?.PlatformCode);
        string? Code(Guid firm, string? code) => firm == tenantId ? code : PlatformTenantService.CodeOnly(code);
        var firmIds = everyFirm ? stored.Select(row => row.TenantId).Distinct().ToArray() : [];
        Dictionary<Guid, string> firms = firmIds.Length == 0
            ? []
            : await db.Tenants.AsNoTracking().Where(tenant => firmIds.Contains(tenant.Id)).ToDictionaryAsync(tenant => tenant.Id, tenant => tenant.DisplayName, cancellationToken);
        var groups = stored
            .GroupBy(row => (ErrorCode: Code(row.TenantId, row.ErrorCode), Reason: Reason(row.TenantId, row.ConnectionId, Code(row.TenantId, row.ErrorCode), row.ErrorSummary)))
            .Select(group => new JobTypeFailureGroupView(group.Key.ErrorCode, group.Key.Reason, group.Sum(row => row.Count), group.Min(row => row.First), group.Max(row => row.Last), ConnectionRetestPolicy.IsTransient(group.Key.ErrorCode)))
            .OrderByDescending(group => group.Count).ThenByDescending(group => group.LastSeen).ThenBy(group => group.ErrorCode, StringComparer.Ordinal)
            .ToList();
        var total = groups.Sum(group => group.Count);

        var rows = await failed
            .OrderByDescending(x => x.Attempt.StartedAt).ThenByDescending(x => x.Attempt.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new { x.Attempt.Id, x.Attempt.TenantId, x.Attempt.JobId, x.Attempt.StartedAt, x.Attempt.AttemptNumber, x.Attempt.ErrorCode, x.Attempt.ErrorSummary, x.Status, x.LastErrorCode, x.ConnectionId })
            .ToListAsync(cancellationToken);
        var items = rows.Select(row =>
        {
            var connection = Connection(row.ConnectionId);
            return new JobTypeFailureView(row.TenantId == tenantId ? row.JobId : null, row.Id, row.StartedAt, row.AttemptNumber, connection?.DisplayName, connection?.PlatformCode, Code(row.TenantId, row.ErrorCode),
                Reason(row.TenantId, row.ConnectionId, Code(row.TenantId, row.ErrorCode), row.ErrorSummary),
                JobStatusText(ReplacedJobs.Shown(row.Status, row.LastErrorCode)), ConnectionRetestPolicy.IsTransient(row.ErrorCode), firms.GetValueOrDefault(row.TenantId));
        }).ToList();
        return new(type, total, groups.Count, [.. groups.Take(JobTypeFailuresView.MaximumGroups)], items, page, pageSize);
    }

    private sealed record FailureConnection(string DisplayName, string PlatformCode);
}
