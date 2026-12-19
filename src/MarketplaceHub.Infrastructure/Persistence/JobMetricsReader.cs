using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.JobOperationsService;

namespace MarketplaceHub.Infrastructure.Persistence;

// The job metrics per type and lane over a window (split out of JobOperationsService, 19 Dec 2026). Read-only over the
// scope's DbContext; JobOperationsService answers MetricsAsync through it.
internal sealed class JobMetricsReader(AppDbContext db, TimeProvider timeProvider)
{
    // platforms keeps the jobs of those connection platforms, like the list and the counts (none = every job).
    public async Task<IReadOnlyList<JobTypeMetricView>> MetricsAsync(Guid tenantId, TimeSpan window, IReadOnlyList<string>? platforms, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var since = now - window;
        var codes = (platforms ?? []).Select(code => code.Trim().ToUpperInvariant()).Where(code => code.Length > 0).Distinct().ToArray();
        var anyPlatform = codes.Length == 0;
        // A waiting check (the marketplace was still processing) is not a failed attempt.
        var waitingCodes = JobWaitingPolicy.Codes.ToArray();
        var attempts = await db.Database.SqlQuery<JobAttemptMetricRow>($"""
            SELECT job."JobType" AS "JobType",
                   count(*)::int AS "Attempts",
                   count(*) FILTER (WHERE attempt."CompletedAt" IS NOT NULL AND NOT attempt."Succeeded"
                       AND NOT coalesce(attempt."ErrorCode" = ANY({waitingCodes}), false))::int AS "Failed",
                   avg(wait.seconds) AS "AverageWaitSeconds",
                   percentile_cont(0.95) WITHIN GROUP (ORDER BY wait.seconds) AS "P95WaitSeconds",
                   avg(run.seconds) AS "AverageDurationSeconds",
                   percentile_cont(0.95) WITHIN GROUP (ORDER BY run.seconds) AS "P95DurationSeconds"
            FROM integration.job_attempts attempt
            JOIN integration.jobs job ON job."Id" = attempt."JobId"
            -- Only first attempts whose job still carries the original AvailableAt: a retry moves it
            -- past the attempt start, which would otherwise count as a zero wait.
            CROSS JOIN LATERAL (SELECT CASE WHEN attempt."AttemptNumber" = 1 AND job."AttemptCount" <= 1 AND job."AvailableAt" <= attempt."StartedAt"
                THEN EXTRACT(EPOCH FROM attempt."StartedAt" - job."AvailableAt")::double precision END AS seconds) wait
            CROSS JOIN LATERAL (SELECT EXTRACT(EPOCH FROM attempt."CompletedAt" - attempt."StartedAt")::double precision AS seconds) run
            WHERE attempt."TenantId" = {tenantId} AND attempt."StartedAt" >= {since}
              AND ({anyPlatform} OR EXISTS (SELECT 1 FROM integration.platform_connections connection
                  WHERE connection."TenantId" = {tenantId} AND connection."Id" = job."ConnectionId" AND connection."PlatformCode" = ANY({codes})))
            GROUP BY job."JobType"
            """).ToListAsync(cancellationToken);
        // Queue phase 1A: the lanes that ran each type's attempts (recorded since phase 0; older attempts have none).
        var laneRows = await db.Database.SqlQuery<JobLaneMetricRow>($"""
            SELECT job."JobType" AS "JobType", attempt."Lane" AS "Lane", count(*)::int AS "Attempts",
                   count(*) FILTER (WHERE attempt."Borrowed")::int AS "Borrowed"
            FROM integration.job_attempts attempt
            JOIN integration.jobs job ON job."Id" = attempt."JobId"
            WHERE attempt."TenantId" = {tenantId} AND attempt."StartedAt" >= {since} AND attempt."Lane" IS NOT NULL
              AND ({anyPlatform} OR EXISTS (SELECT 1 FROM integration.platform_connections connection
                  WHERE connection."TenantId" = {tenantId} AND connection."Id" = job."ConnectionId" AND connection."PlatformCode" = ANY({codes})))
            GROUP BY job."JobType", attempt."Lane"
            """).ToListAsync(cancellationToken);
        var lanesByType = laneRows.GroupBy(row => row.JobType, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<JobTypeLaneView>)[.. group.OrderByDescending(row => row.Attempts).ThenBy(row => row.Lane, StringComparer.Ordinal)
                .Select(row => new JobTypeLaneView(QueueHealthService.LaneCode(row.Lane), row.Attempts, row.Borrowed))], StringComparer.Ordinal);
        // Queued counts only jobs a slot could take now, as the lane metrics do: one waiting for its connection's
        // busy lock group or quota backoff is not counted.
        var platformConnections = anyPlatform
            ? null
            : (await db.PlatformConnections.AsNoTracking().Where(connection => connection.TenantId == tenantId && codes.Contains(connection.PlatformCode)).Select(connection => connection.Id).ToListAsync(cancellationToken)).ToHashSet();
        var queue = (await QueueHealthService.RunnableDepthAsync(db, tenantId, now, cancellationToken))
            .Where(row => platformConnections is null || row.ConnectionId is { } connectionId && platformConnections.Contains(connectionId))
            .GroupBy(row => row.JobType)
            .Select(group => new { JobType = group.Key, Queued = group.Where(row => !row.Running).Sum(row => row.Count), Running = group.Where(row => row.Running).Sum(row => row.Count) })
            .ToDictionary(row => row.JobType);
        var rows = attempts.ToDictionary(row => row.JobType);
        return rows.Keys.Union(queue.Keys)
            .Select(jobType =>
            {
                rows.TryGetValue(jobType, out var attempt);
                queue.TryGetValue(jobType, out var depth);
                return new JobTypeMetricView(
                    jobType,
                    attempt?.Attempts ?? 0,
                    attempt?.Failed ?? 0,
                    Round(attempt?.AverageWaitSeconds),
                    Round(attempt?.P95WaitSeconds),
                    Round(attempt?.AverageDurationSeconds),
                    Round(attempt?.P95DurationSeconds),
                    depth?.Queued ?? 0,
                    depth?.Running ?? 0,
                    lanesByType.GetValueOrDefault(jobType) ?? []);
            })
            .OrderByDescending(row => row.Queued + row.Running)
            .ThenByDescending(row => row.Attempts)
            .ToList();

        static double? Round(double? value) => value is { } number ? Math.Round(number, 1) : null;
    }

    private sealed record JobLaneMetricRow(string JobType, string Lane, int Attempts, int Borrowed);

    private sealed record JobAttemptMetricRow(string JobType, int Attempts, int Failed, double? AverageWaitSeconds, double? P95WaitSeconds, double? AverageDurationSeconds, double? P95DurationSeconds);
}
