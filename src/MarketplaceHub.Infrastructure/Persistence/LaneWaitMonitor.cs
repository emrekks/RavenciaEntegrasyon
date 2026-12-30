using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// Worker lanes step 1 (19 Nov 2026): each lane's queue wait now, against its target (LaneWaitTargets), per tenant. The worker
// evaluates it every minute and opens or resolves the lane's operational issue (LaneWaitAlarm); the panel's lane metrics
// (QueueHealthService.LanesAsync) show the same snapshot with the target and the alert.
public sealed class LaneWaitMonitor(AppDbContext db, TimeProvider timeProvider, IConfiguration? configuration = null)
{
    private readonly int hotPriorityCeiling = Math.Clamp(configuration?.GetValue("Worker:HotPriorityCeiling", WorkerLanes.DefaultHotPriorityCeiling) ?? WorkerLanes.DefaultHotPriorityCeiling, 0, 5);

    private static readonly string[] LockGroupJobTypes = [.. MarketplaceJobTypes.ProcessorJobTypes];
    private static readonly string[] LockGroups = [.. MarketplaceJobTypes.ProcessorJobTypes.Select(MarketplaceSyncExecutionLock.GroupFor)];

    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(5);

    public sealed record LaneWait(Guid TenantId, string Lane, TimeSpan Target, int RecentAttempts, double? RecentP95WaitSeconds, double? OldestWaitSeconds)
    {
        public bool Breached => (RecentAttempts > 0 && RecentP95WaitSeconds > Target.TotalSeconds) || OldestWaitSeconds > Target.TotalSeconds;
    }

    // Every lane of every tenant with work in the window or queued now (tenantId: one tenant only). A job held for a full
    // marketplace quota (quota-aware leasing) counts as waiting: its delay must show against the target and in the alert. A
    // job waiting for its connection's busy lock group, a quota backoff or the tenant's Paneli Tamamen Sıfırla waits for that,
    // not for a slot, and does not count (the lease skips it the same way). In the user lane only UserAction jobs count
    // (LaneWaitTargets.CountsTowardTarget): bulk user work is queued on purpose.
    // Queue phase 3 (review of 28 Nov): parked (the worker's jobs handed back for their quota) wait for their token, not for a
    // slot: neither they nor the jobs behind them in their connection's lock group count as waiting, and the park a hot job
    // (priority 0..2, which the quota hold never holds) carried into its next attempt (WaitQuotaHoldMs) is not counted as its wait.
    public async Task<IReadOnlyList<LaneWait>> SnapshotAsync(Guid? tenantId, TimeSpan window, CancellationToken cancellationToken, JobQuotaPark? parked = null)
    {
        var now = timeProvider.GetUtcNow();
        var lanes = WorkerLaneModel.Lanes(configuration, hotPriorityCeiling);
        var lane = QueueHealthService.LaneCaseSql(WorkerLaneModel.ClassifyingLanes(lanes), out var laneParameters);
        var parameters = new List<object>
        {
            new Npgsql.NpgsqlParameter("since", now - window),
            new Npgsql.NpgsqlParameter("tenant", (object?)tenantId ?? DBNull.Value) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid },
            new Npgsql.NpgsqlParameter("closedStatus", TenantGate.ClosedStatus),
            new Npgsql.NpgsqlParameter("userAction", JobPriorityPolicy.UserAction),
            new Npgsql.NpgsqlParameter("firstNonUser", JobPriorityPolicy.InitialDataSync),
            new Npgsql.NpgsqlParameter("hotCeiling", hotPriorityCeiling)
        };
        parameters.AddRange(laneParameters);
        // The same wait İşlem Takibi shows: first attempts of jobs that were never retried, from AvailableAt to the lease. Bulk
        // user work (between UserAction and the first non-user priority) stays out of the target.
        var sql = "SELECT attempt.\"TenantId\" AS \"TenantId\", " + lane + """
             AS "Lane",
                   count(wait.seconds)::int AS "Attempts",
                   percentile_cont(0.95) WITHIN GROUP (ORDER BY wait.seconds) AS "P95WaitSeconds"
            FROM integration.job_attempts attempt
            JOIN integration.jobs job ON job."Id" = attempt."JobId"
            CROSS JOIN LATERAL (SELECT CASE WHEN attempt."AttemptNumber" = 1 AND job."AttemptCount" <= 1 AND job."AvailableAt" <= attempt."StartedAt"
                AND NOT (job."Priority" > @userAction AND job."Priority" < @firstNonUser)
                THEN greatest(0, EXTRACT(EPOCH FROM attempt."StartedAt" - job."AvailableAt")::double precision
                    - CASE WHEN job."Priority" <= @hotCeiling THEN coalesce(attempt."WaitQuotaHoldMs", 0) / 1000.0 ELSE 0 END) END AS seconds) wait
            WHERE attempt."StartedAt" >= @since AND (@tenant IS NULL OR attempt."TenantId" = @tenant)
              AND NOT EXISTS (SELECT 1 FROM iam.tenants closed_tenant WHERE closed_tenant."Id" = attempt."TenantId" AND closed_tenant."Status" = @closedStatus)
            GROUP BY 1, 2
            """;
        var recent = await db.Database.SqlQueryRaw<RecentRow>(sql, [.. parameters]).ToListAsync(cancellationToken);
        var waiting = await WaitingAsync(tenantId, now, cancellationToken, parked?.JobIds.ToArray() ?? [], parked?.Shared == true);

        var oldest = new Dictionary<(Guid, string), double>();
        foreach (var row in waiting)
        {
            var laneName = WorkerLaneModel.LaneFor(configuration, row.JobType, row.Priority, hotPriorityCeiling);
            if (!LaneWaitTargets.CountsTowardTarget(laneName, row.Priority)) continue;
            var key = (row.TenantId, laneName);
            var seconds = Math.Max(0, (now - row.RunnableSince).TotalSeconds);
            oldest[key] = Math.Max(oldest.GetValueOrDefault(key), seconds);
        }

        var tenants = recent.Select(row => row.TenantId).Concat(waiting.Select(row => row.TenantId)).Distinct().ToList();
        if (tenantId is { } only && !tenants.Contains(only)) tenants.Add(only);
        return [.. tenants.SelectMany(tenant => lanes.Select(definition =>
        {
            var row = recent.FirstOrDefault(item => item.TenantId == tenant && item.Lane == definition.Name);
            return new LaneWait(tenant, definition.Name, LaneWaitTargets.For(configuration, definition.Name), row?.Attempts ?? 0,
                row?.P95WaitSeconds is { } p95 ? Math.Round(p95, 1) : null,
                oldest.TryGetValue((tenant, definition.Name), out var seconds) ? Math.Round(seconds, 1) : null);
        }))];
    }

    // Opens an issue for each lane whose target has been missed for the alarm's sustain time and resolves the issues of lanes
    // back within target for its clear time. Returns how many issues changed.
    public async Task<int> EvaluateAsync(LaneWaitAlarm alarm, TimeSpan window, CancellationToken cancellationToken, JobQuotaPark? parked = null)
    {
        var now = timeProvider.GetUtcNow();
        var snapshot = await SnapshotAsync(null, window, cancellationToken, parked);
        var openIssues = await OpenIssuesAsync(cancellationToken);
        var open = openIssues.Select(issue => (issue.TenantId, issue.DedupeKey)).ToHashSet();
        // A tenant with an open alert but no work any more is healthy: its lanes are looked at too.
        var lanes = WorkerLaneModel.Lanes(configuration, hotPriorityCeiling).Select(lane => lane.Name).ToArray();
        var looked = snapshot.ToList();
        foreach (var tenant in openIssues.Select(issue => issue.TenantId).Distinct().Where(tenant => snapshot.All(row => row.TenantId != tenant)))
            looked.AddRange(lanes.Select(lane => new LaneWait(tenant, lane, LaneWaitTargets.For(configuration, lane), 0, null, null)));

        var recorder = new IssueRecorder(db);
        var changed = 0;
        // A workspace whose jobs wait for its own limit or its turn (TenantJobShare) waits for that, not for a slot.
        var byRule = await TenantJobShare.WaitsByRuleAsync(db, now, cancellationToken);
        foreach (var lane in looked)
        {
            using var part = db.ServeTenant(lane.TenantId);
            var key = LaneWaitTargets.IssueKey(lane.Lane);
            switch (alarm.Observe(lane.TenantId, lane.Lane, lane.Breached && byRule?.Invoke(lane.TenantId, lane.Lane) != true, open.Contains((lane.TenantId, key)), now))
            {
                case LaneAlarmTransition.Open:
                    await recorder.RecordAsync(lane.TenantId, key, LaneWaitTargets.IssueCode,
                        LaneWaitTargets.IssueSummary(lane.Lane, lane.Target, lane.RecentP95WaitSeconds, lane.OldestWaitSeconds), now, cancellationToken);
                    changed++;
                    break;
                case LaneAlarmTransition.Resolve:
                    await recorder.ResolveAsync(lane.TenantId, key, now, cancellationToken, IssueResolveStamps.ResolvedAt | IssueResolveStamps.LastSeenAt);
                    changed++;
                    break;
            }
        }
        // Queue phase 2: an alert of a lane the current lane model does not have (opened before a switch between the earlier
        // lanes and the dispatcher's) is never looked at again, so it is resolved now.
        // With the earlier lanes only the dispatcher's lanes' alerts are such (after a rollback); nothing else changes for them.
        var dispatcherModel = WorkerLaneModel.IsDispatcher(configuration);
        foreach (var (tenant, key) in openIssues.Where(issue => !lanes.Any(lane => LaneWaitTargets.IssueKey(lane) == issue.DedupeKey)
            && (dispatcherModel || DispatcherLanes.Names.Any(lane => LaneWaitTargets.IssueKey(lane) == issue.DedupeKey))))
        {
            using var part = db.ServeTenant(tenant);
            await recorder.ResolveAsync(tenant, key, now, cancellationToken, IssueResolveStamps.ResolvedAt | IssueResolveStamps.LastSeenAt);
            changed++;
        }
        // Lanes of tenants that dropped out of the snapshot start their count again when they come back.
        alarm.ForgetStale(now);
        if (changed > 0) await db.SaveChangesAsync(cancellationToken);
        return changed;
    }

    // Lane alerts switched off (Worker:LaneAlerts:Enabled=false): every open lane alert is resolved, nothing watches it any more.
    public async Task<int> ResolveAllAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var openIssues = await OpenIssuesAsync(cancellationToken);
        if (openIssues.Count == 0) return 0;
        var recorder = new IssueRecorder(db);
        foreach (var issue in openIssues)
        {
            using var part = db.ServeTenant(issue.TenantId);
            await recorder.ResolveAsync(issue.TenantId, issue.DedupeKey, now, cancellationToken, IssueResolveStamps.ResolvedAt | IssueResolveStamps.LastSeenAt);
        }
        await db.SaveChangesAsync(cancellationToken);
        return openIssues.Count;
    }

    private async Task<List<(Guid TenantId, string DedupeKey)>> OpenIssuesAsync(CancellationToken cancellationToken) =>
        [.. (await db.OperationalIssues.AcrossTenants("OperationalIssue@LaneWaitMonitor.OpenIssuesAsync").AsNoTracking()
            .Where(issue => issue.TenantId != null && issue.Code == LaneWaitTargets.IssueCode && issue.Status == IssueStatus.Open)
            .Select(issue => new { TenantId = issue.TenantId!.Value, issue.DedupeKey })
            .ToListAsync(cancellationToken)).Select(issue => (issue.TenantId, issue.DedupeKey))];

    public sealed record OpenAlert(Guid TenantId, DateTimeOffset Since);

    // The open lane alerts of a tenant, or with none each lane's oldest among every tenant's: lane name -> whose, and since when (the
    // issue's last opening).
    public async Task<Dictionary<string, OpenAlert>> OpenAlertsAsync(Guid? tenantId, CancellationToken cancellationToken)
    {
        var issues = await (tenantId is { } own ? db.OperationalIssues.Where(issue => issue.TenantId == own)
                : db.OperationalIssues.AcrossTenants("OperationalIssue@LaneWaitMonitor.OpenAlertsAsync").Where(issue => issue.TenantId != null)).AsNoTracking()
            .Where(issue => issue.Code == LaneWaitTargets.IssueCode && issue.Status == IssueStatus.Open)
            .Select(issue => new { TenantId = issue.TenantId!.Value, issue.DedupeKey, issue.LastSeenAt })
            .ToListAsync(cancellationToken);
        const string prefix = "queue-wait:";
        return issues.Where(issue => issue.DedupeKey.StartsWith(prefix, StringComparison.Ordinal))
            .GroupBy(issue => issue.DedupeKey[prefix.Length..], StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderBy(issue => issue.LastSeenAt).Select(issue => new OpenAlert(issue.TenantId, issue.LastSeenAt)).First(), StringComparer.Ordinal);
    }

    // Queued jobs a slot could take now (not waiting for a busy lock group, a quota backoff or the tenant's Paneli Tamamen
    // Sıfırla), with the moment the oldest of each group became runnable. Same rules as the lease (JobLeaseService).
    // The steps that do not depend on the waiting job (busy, parked, panel_resets) are MATERIALIZED, as in QueueHealthService:
    // with stale statistics PostgreSQL inlined busy into the per-row NOT EXISTS and scanned integration.jobs once per waiting
    // job, probed it for the open resets once per job and unnested the parked jobs' lock groups once per job. Each is now read
    // once and the per-row checks look at those few rows; the rows returned are the same.
    // sharedParks (second worker A3): the jobs any worker copy parked (integration.job_quota_parks, still running) count as parked too.
    private Task<List<WaitingRow>> WaitingAsync(Guid? tenantId, DateTimeOffset now, CancellationToken cancellationToken, Guid[] parkedJobIds, bool sharedParks = false) =>
        db.Database.SqlQuery<WaitingRow>($"""
            WITH busy AS MATERIALIZED (
                SELECT DISTINCT running."ConnectionId", coalesce(running."LockGroup", running_group.lock_group) AS lock_group
                FROM integration.jobs running
                LEFT JOIN unnest({LockGroupJobTypes}::text[], {LockGroups}::text[]) AS running_group(job_type, lock_group)
                  ON running_group.job_type = running."JobType"
                WHERE running."Status" = 'LEASED' AND running."LeaseExpiresAt" > {now} AND running."ConnectionId" IS NOT NULL),
            parked AS MATERIALIZED (
                SELECT parked."Id", parked."ConnectionId", coalesce(parked."LockGroup", parked_group.lock_group) AS lock_group
                FROM integration.jobs parked
                LEFT JOIN unnest({LockGroupJobTypes}::text[], {LockGroups}::text[]) AS parked_group(job_type, lock_group) ON parked_group.job_type = parked."JobType"
                WHERE parked."Id" = ANY({parkedJobIds}::uuid[])
                   OR ({sharedParks} AND parked."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND EXISTS (
                       SELECT 1 FROM integration.job_quota_parks park WHERE park."JobId" = parked."Id" AND park."ParkedUntil" > {now}))),
            panel_resets AS MATERIALIZED (
                SELECT panel_reset."TenantId", panel_reset."Id", panel_reset."CreatedAt"
                FROM integration.jobs panel_reset
                WHERE panel_reset."JobType" = {PanelJobTypes.FactoryReset} AND panel_reset."Status" IN ('PENDING', 'LEASED', 'RETRY_SCHEDULED'))
            SELECT job."TenantId" AS "TenantId", job."JobType" AS "JobType", job."Priority" AS "Priority", job."ConnectionId" AS "ConnectionId",
                   min(greatest(job."AvailableAt", job."CreatedAt")) AS "RunnableSince"
            FROM integration.jobs job
            LEFT JOIN unnest({LockGroupJobTypes}::text[], {LockGroups}::text[]) AS job_group(job_type, lock_group)
              ON job_group.job_type = job."JobType"
            WHERE ({tenantId}::uuid IS NULL OR job."TenantId" = {tenantId}::uuid)
              AND NOT EXISTS (SELECT 1 FROM iam.tenants closed_tenant WHERE closed_tenant."Id" = job."TenantId" AND closed_tenant."Status" = {TenantGate.ClosedStatus})
              -- a tenant being reopened: the jobs its hold keeps back (TenantReopening, as in the lease)
              AND NOT (job."JobType" = ANY({TenantReopening.HeldJobTypes}::text[]) AND job."TenantId" IN (SELECT held."Id" FROM iam.tenants held WHERE held."SendHeldSince" IS NOT NULL))
              AND NOT (job."JobType" <> ALL({TenantReopening.TestJobTypes}::text[])
                  AND coalesce(job."ConnectionId" IN (SELECT back."Id" FROM integration.platform_connections back WHERE back."ReopenState" = 'TESTING' AND back."Status" = 'DISABLED'), false))
              AND job."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND job."AvailableAt" <= {now} AND job."AttemptCount" < job."MaxAttempts"
              AND NOT EXISTS (SELECT 1 FROM busy WHERE busy."ConnectionId" = job."ConnectionId" AND busy.lock_group = coalesce(job."LockGroup", job_group.lock_group))
              AND NOT EXISTS (SELECT 1 FROM integration.connection_backoffs backoff
                  WHERE backoff."ConnectionId" = job."ConnectionId" AND backoff."LockGroup" = coalesce(job."LockGroup", job_group.lock_group) AND backoff."Until" > {now})
              AND NOT EXISTS (
                  SELECT 1 FROM parked
                  WHERE parked."Id" = job."Id" OR (parked."ConnectionId" = job."ConnectionId" AND parked.lock_group = coalesce(job."LockGroup", job_group.lock_group)))
              AND NOT EXISTS (
                  SELECT 1 FROM panel_resets panel_reset
                  WHERE panel_reset."TenantId" = job."TenantId"
                    AND panel_reset."Id" <> job."Id"
                    AND (job."JobType" <> {PanelJobTypes.FactoryReset}
                      OR (panel_reset."CreatedAt", panel_reset."Id") < (job."CreatedAt", job."Id")))
            GROUP BY 1, 2, 3, 4
            """).ToListAsync(cancellationToken);

    private sealed record RecentRow(Guid TenantId, string Lane, int Attempts, double? P95WaitSeconds);
    private sealed record WaitingRow(Guid TenantId, string JobType, int Priority, Guid? ConnectionId, DateTimeOffset RunnableSince);
}
