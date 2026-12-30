using System.Runtime.CompilerServices;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The dashboard's integration matrix: one row per marketplace connection, one cell per kind of data, each saying
// when that data last synced for that connection and whether the latest attempts failed. Read-only.
public static class DashboardIntegrationMatrix
{
    // As far back as succeeded jobs are kept (Worker:JobRetention:SucceededDays), so a flow silent for a week still has
    // the last success it is measured from instead of turning grey.
    internal static readonly TimeSpan Window = TimeSpan.FromDays(14);
    // Problems older than a week are not shown: a failure the week has not repeated is no current sign.
    internal static readonly TimeSpan ProblemWindow = TimeSpan.FromDays(7);

    // Kinds of data and the jobs that carry them. Stock and price share the combined price/stock push. StaleAfter is
    // the least period a kind read on a schedule is measured against (a flow is late past its period, bad past twice
    // it; a flow whose sync policy runs it less often is measured against that interval); products, stock and price run
    // only when there is something to do (an import, a changed price or stock), so a quiet week is not "Gecikiyor"
    // (null: no age rule).
    public static readonly (string Key, string[] JobTypes, TimeSpan? StaleAfter)[] Kinds =
    [
        ("orders",
            [MarketplaceJobTypes.OrderSync, MarketplaceJobTypes.ShopifyOrderSync, MarketplaceJobTypes.HepsiburadaOrderSync,
                MarketplaceJobTypes.N11OrderSync, MarketplaceJobTypes.PazaramaOrderSync, MarketplaceJobTypes.PttAvmOrderSync,
                MarketplaceJobTypes.OrderRecoverySync, MarketplaceJobTypes.ShopifyOrderRecoverySync,
                MarketplaceJobTypes.HepsiburadaOrderRecoverySync, MarketplaceJobTypes.N11OrderRecoverySync,
                MarketplaceJobTypes.PazaramaOrderRecoverySync, MarketplaceJobTypes.PttAvmOrderRecoverySync, MarketplaceJobTypes.OrderStatusSync,
                MarketplaceJobTypes.ShopifyOrderStatusSync, MarketplaceJobTypes.HepsiburadaOrderStatusSync,
                MarketplaceJobTypes.PazaramaOrderStatusSync, MarketplaceJobTypes.PttAvmOrderStatusSync, MarketplaceJobTypes.OrderReconciliation,
                MarketplaceJobTypes.ShopifyOrderReconciliation, MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation,
                MarketplaceJobTypes.WebhookIngest, MarketplaceJobTypes.ShopifyWebhookIngest, MarketplaceJobTypes.HepsiburadaWebhookIngest],
            TimeSpan.FromHours(2)),
        ("products",
            [MarketplaceJobTypes.ProductSync, MarketplaceJobTypes.ShopifyProductSync, MarketplaceJobTypes.HepsiburadaProductSync,
                MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductArchive,
                MarketplaceJobTypes.ProductApprovalReconcile],
            null),
        ("stock", [MarketplaceJobTypes.StockProjectionDispatch, MarketplaceJobTypes.StockReconciliation, MarketplaceJobTypes.PriceInventorySync], null),
        ("price", [MarketplaceJobTypes.PriceInventorySync], null),
        ("returns", [MarketplaceJobTypes.ReturnSync, MarketplaceJobTypes.HepsiburadaReturnSync, MarketplaceJobTypes.ReturnStatusSync, MarketplaceJobTypes.ReturnReconciliation,
            MarketplaceJobTypes.ReturnAction, MarketplaceJobTypes.ReturnBulkAction], TimeSpan.FromHours(12)),
        ("invoices",
            [InvoicingJobTypes.MarketplaceDelivery, InvoicingJobTypes.ManualOrderInvoiceDelivery, MarketplaceJobTypes.OrderInvoiceReconciliation,
                MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation, MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation],
            TimeSpan.FromDays(2)),
    ];

    // Job types that run when something happens (a notification, a user's action, an invoice to send, an open return
    // claim to follow: ScheduledJobProducer queues the open-return scan only then), not on a fixed schedule: silence
    // says nothing about them, only their failures count.
    internal static readonly string[] EventDriven =
    [
        MarketplaceJobTypes.WebhookIngest, MarketplaceJobTypes.ShopifyWebhookIngest, MarketplaceJobTypes.HepsiburadaWebhookIngest,
        MarketplaceJobTypes.ReturnAction, MarketplaceJobTypes.ReturnBulkAction, MarketplaceJobTypes.ReturnStatusSync, InvoicingJobTypes.MarketplaceDelivery, InvoicingJobTypes.ManualOrderInvoiceDelivery
    ];

    // Blocked jobs are failures too, except the ones a policy stopped on purpose (external writes switched off, a
    // job that gave way to a newer one, a passive connection): those say nothing about the integration's health.
    private static readonly JobStatus[] Failed = [JobStatus.Dead, JobStatus.ManualReview, JobStatus.Blocked];
    private static readonly JobStatus[] Retrying = [JobStatus.RetryScheduled];
    // A retry that only waits its turn is no sign of trouble (owner, 1 Dec 2026: Stok showed "Gecikiyor · Az önce" while a
    // stock round waited for an order read). These are the codes a job is parked with without using an attempt
    // (JobExecutionResult.Deferred, a quota rejection, a finished slice): the order-freshness gate (ORDER_READ_PENDING, at
    // most OrderFreshnessGatePolicy.DefaultMaxWait), a busy lock (*_BUSY), the first sync still running, a Pazarama colour
    // waiting its turn, a write conflict, quota (*_RATE_LIMITED, LOCAL_QUOTA_*, *_REPEAT_REQUEST_WAIT) and the panel's
    // own circuit break (*_LOCAL_CIRCUIT_OPEN). The same job still waiting past NormalWaitBound is late after all.
    // JobWaitingPolicy's codes (a marketplace still processing a batch or approval) stay out without a bound, as before.
    public static readonly string[] NormalWaitCodes =
    [
        OrderFreshnessGatePolicy.WaitCode, JobExecutionResult.ContinueCode, "INITIAL_SYNC_PENDING", PazaramaFamilyOrder.WaitCode,
        MarketplaceHub.Infrastructure.Jobs.JobConflictPolicy.ConcurrentUpdate, "LOCAL_QUOTA_BUSY", "LOCAL_QUOTA_WAIT", "REMOTE_RATE_LIMITED"
    ];
    public static readonly string[] NormalWaitSuffixes = ["_BUSY", "_RATE_LIMITED", "_LOCAL_QUOTA_WAIT", "_REPEAT_REQUEST_WAIT", LocalCircuitOpen.Suffix];
    public static readonly TimeSpan NormalWaitBound = TimeSpan.FromMinutes(15);

    public static bool IsNormalWait(string? code) =>
        code is not null && (NormalWaitCodes.Contains(code, StringComparer.Ordinal) || NormalWaitSuffixes.Any(suffix => code.EndsWith(suffix, StringComparison.Ordinal)));

    public static readonly string[] PolicyBlockCodes = ["EXTERNAL_WRITES_DISABLED", "EXTERNAL_WRITE_POLICY_DISABLED", "HEPSIBURADA_WRITE_CAPABILITY_EVIDENCE_REQUIRED", "CONNECTION_INACTIVE", .. JobLeaseService.SupersededStopCodes];

    public static async Task<IReadOnlyList<DashboardIntegrationRowView>> QueryAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && DashboardMetricPolicy.OperationalConnectionStatuses.Contains(x.Status))
            .OrderBy(x => x.DisplayName)
            .Select(x => new { x.Id, x.PlatformCode, x.DisplayName, x.ExternalStoreId, x.Status })
            .ToListAsync(cancellationToken);
        if (connections.Count == 0) return [];
        var since = now - Window;
        var connectionIds = connections.Select(x => (Guid?)x.Id).ToArray();
        var plainIds = connections.Select(x => x.Id).ToArray();
        var successes = await SuccessQuery(db, tenantId, plainIds, since).ToListAsync(cancellationToken);
        // The newest problem of every store and job type, however many other stores fail more often.
        var problems = await ProblemQuery(db, tenantId, connectionIds, now - ProblemWindow).ToListAsync(cancellationToken);
        var policies = await db.ConnectionSyncPolicies.AsNoTracking()
            .Where(x => x.TenantId == tenantId && plainIds.Contains(x.ConnectionId))
            .Select(x => new PolicyRow(x.ConnectionId, x.ResourceType, x.IntervalSeconds, x.Enabled, x.IdleBackoffEnabled, x.IdleIntervalSeconds))
            .ToListAsync(cancellationToken);
        // Since when each connection has had an open package (its oldest open one): the status scans that follow open
        // packages only are queued just then (ScheduledJobProducer.LifecycleFollowsOpenPackagesOnly).
        var openPackagesSince = await OrderReadService.OpenPackages(db.ShipmentPackages.AsNoTracking(), tenantId)
            .Where(x => plainIds.Contains(x.ConnectionId))
            .GroupBy(x => x.ConnectionId)
            .Select(g => new { ConnectionId = g.Key, Since = g.Min(x => x.CreatedAt) })
            .ToDictionaryAsync(x => x.ConnectionId, x => x.Since, cancellationToken);
        // Sipariş karantinası: orders the store could not take in, open and not marked "Görüldü", are a problem of its
        // order flow like a failed read (OrderQuarantinePolicy).
        var quarantined = await OrderQuarantine.Unseen(db, tenantId, now)
            .Where(x => plainIds.Contains(x.ConnectionId))
            .GroupBy(x => x.ConnectionId)
            .Select(g => new { ConnectionId = g.Key, Count = g.Count(), Since = g.Min(x => x.FirstSeenAt) })
            .ToDictionaryAsync(x => x.ConnectionId, cancellationToken);
        // İade karantinası likewise for the return flow (ReturnQuarantinePolicy).
        var quarantinedReturns = await ReturnQuarantine.Unseen(db, tenantId)
            .Where(x => plainIds.Contains(x.ConnectionId))
            .GroupBy(x => x.ConnectionId)
            .Select(g => new { ConnectionId = g.Key, Count = g.Count(), Since = g.Min(x => x.FirstSeenAt) })
            .ToDictionaryAsync(x => x.ConnectionId, cancellationToken);
        return connections.Select(connection =>
        {
            string? issue = null;
            var silent = false;
            var cells = new Dictionary<string, DashboardIntegrationCellView>();
            var periods = Periods(connection.PlatformCode, policies.Where(x => x.ConnectionId == connection.Id));
            DateTimeOffset? openSince = openPackagesSince.TryGetValue(connection.Id, out var openAt) ? openAt : null;
            foreach (var (key, types, staleAfter) in Kinds)
            {
                var state = "off";
                DateTimeOffset? cellSuccess = null, cellProblem = null, cellNextAttempt = null, silentSince = null;
                string? retryCode = null;
                foreach (var type in types.Distinct())
                {
                    var success = successes.FirstOrDefault(x => x.ConnectionId == connection.Id && x.JobType == type)?.At;
                    var problem = problems.FirstOrDefault(x => x.ConnectionId == connection.Id && x.JobType == type);
                    if (problem is not null && success is not null && problem.CreatedAt <= success) problem = null;
                    var (measuredFrom, period) = OpenPackageGate(type, success, Period(type, staleAfter, periods), openSince);
                    var typeState = TypeState(measuredFrom, problem?.Status, period, now);
                    if (success is { } at && (cellSuccess is null || at > cellSuccess)) cellSuccess = at;
                    if (problem is not null && (cellProblem is null || problem.CreatedAt > cellProblem)) cellProblem = problem.CreatedAt;
                    if (problem is not null && Failed.Contains(problem.Status)) issue ??= OperationalIssueShownText.ForMarketplace(JobErrorMessages.Display(problem.LastErrorCode, problem.LastErrorSummary), connection.PlatformCode);
                    // The next try of a retry the cell shows (the earliest), for its title.
                    if (problem?.NextAttemptAt is { } next && (cellNextAttempt is null || next < cellNextAttempt)) cellNextAttempt = next;
                    if (problem?.NextAttemptAt is not null && (retryCode is null || ApiHealthSignalPolicy.IsRemoteSide(problem.LastErrorCode))) retryCode = problem.LastErrorCode;
                    if (typeState == "bad" && (problem is null || !Failed.Contains(problem.Status)))
                    {
                        silent = true;
                        if (silentSince is null || measuredFrom < silentSince) silentSince = measuredFrom;
                    }
                    state = Worst(state, typeState);
                }
                if (key == "orders" && quarantined.TryGetValue(connection.Id, out var unread))
                {
                    state = Worst(state, "bad");
                    if (cellProblem is null || unread.Since > cellProblem) cellProblem = unread.Since;
                    issue ??= $"{unread.Count} sipariş içeri alınamadı; Siparişler › Okunamayan Siparişler'de görün.";
                }
                if (key == "returns" && quarantinedReturns.TryGetValue(connection.Id, out var unreadReturns))
                {
                    state = Worst(state, "bad");
                    if (cellProblem is null || unreadReturns.Since > cellProblem) cellProblem = unreadReturns.Since;
                    issue ??= $"{unreadReturns.Count} iade talebi içeri alınamadı; İadeler › Okunamayan İadeler'de görün.";
                }
                cells[key] = new DashboardIntegrationCellView(state, cellSuccess, cellProblem, cellNextAttempt) { SilentSince = silentSince, RetryCode = retryCode };
            }
            if (issue is null && cells.Values.Any(x => x.State == "bad"))
                issue = silent ? "Bazı akışlar beklenen sürenin iki katından uzun süredir çalışmadı." : "Bazı işlemler tamamlanamadı.";
            return new DashboardIntegrationRowView(connection.Id, connection.PlatformCode, connection.DisplayName, connection.ExternalStoreId, connection.Status, cells, issue);
        }).ToList();
    }

    // One job type's latest result: a failure after its last success is bad, a retry warn; a scheduled flow silent past
    // its period is late (warn), past twice its period bad; one that never ran in the window says nothing (off).
    internal static string TypeState(DateTimeOffset? lastSuccess, JobStatus? problem, TimeSpan? period, DateTimeOffset now)
    {
        var state = problem is { } status ? Failed.Contains(status) ? "bad" : "warn" : lastSuccess is null ? "off" : "ok";
        if (lastSuccess is { } success && period is { } limit)
        {
            var age = now - success;
            state = Worst(state, age > limit * 2 ? "bad" : age > limit ? "warn" : "ok");
        }
        return state;
    }

    // A status scan the scheduler queues only while the connection has an open package to follow has no age rule while
    // none is open (its silence is the schedule, not a stall), and is measured from when a package opened after its last
    // run, since it is due only from then. Every other flow keeps its period and last success. Failures count either way.
    internal static (DateTimeOffset? MeasuredFrom, TimeSpan? Period) OpenPackageGate(string jobType, DateTimeOffset? lastSuccess, TimeSpan? period, DateTimeOffset? openPackagesSince)
    {
        if (!ScheduledJobProducer.LifecycleFollowsOpenPackagesOnly(jobType)) return (lastSuccess, period);
        if (openPackagesSince is not { } openedAt) return (lastSuccess, null);
        return (lastSuccess is { } success && openedAt > success ? openedAt : lastSuccess, period);
    }

    private static readonly string[] Severity = ["off", "ok", "warn", "bad"];
    internal static string Worst(string left, string right) => Array.IndexOf(Severity, right) > Array.IndexOf(Severity, left) ? right : left;

    // The period a scheduled job type is measured against: its sync policy's longest interval (thinned out while idle),
    // never less than the kind's own; none for event-driven types, kinds without an age rule, or a flow the user
    // switched off (every policy that runs it disabled).
    internal static TimeSpan? Period(string jobType, TimeSpan? kindPeriod, IReadOnlyDictionary<string, TimeSpan?> periods)
    {
        if (kindPeriod is not { } floor || EventDriven.Contains(jobType)) return null;
        if (!periods.TryGetValue(jobType, out var policy)) return floor;
        return policy is { } interval ? interval > floor ? interval : floor : null;
    }

    // The scheduled interval of each job type of a connection, from its sync policies: the shortest enabled one when
    // several policies run the same job type (short, medium and daily reconciliation); null when all are disabled.
    internal static IReadOnlyDictionary<string, TimeSpan?> Periods(string platformCode, IEnumerable<PolicyRow> policies)
    {
        var result = new Dictionary<string, TimeSpan?>(StringComparer.Ordinal);
        foreach (var policy in policies)
        {
            if (ScheduledJobType(platformCode, policy.ResourceType) is not { } jobType) continue;
            TimeSpan? interval = policy.Enabled
                ? TimeSpan.FromSeconds(policy.IdleBackoffEnabled ? SyncCadencePolicy.IdleSeconds(platformCode, policy.ResourceType, policy.IntervalSeconds, policy.IdleIntervalSeconds) : policy.IntervalSeconds)
                : null;
            result[jobType] = result.TryGetValue(jobType, out var known) ? known is null ? interval : interval is null ? known : interval < known ? interval : known : interval;
        }
        return result;
    }

    // The job a sync policy queues (ScheduledJobProducer.Definition), for the policies whose job types the matrix shows.
    internal static string? ScheduledJobType(string platformCode, string resourceType) => resourceType switch
    {
        "ORDERS" => MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.OrderSync),
        "ORDER_RECOVERY" => MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.OrderRecoverySync),
        "ORDER_LIFECYCLE" => MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.OrderStatusSync),
        "ORDER_CARGO_INFO" => MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation,
        "ORDER_RECONCILE_SHORT" or "ORDER_RECONCILE_MEDIUM" or "ORDER_RECONCILE_DAILY" => MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.OrderReconciliation),
        "ORDER_INVOICE_RECONCILIATION" => MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.OrderInvoiceReconciliation),
        "RETURNS" => MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.ReturnSync),
        "RETURN_LIFECYCLE" => MarketplaceJobTypes.ReturnStatusSync,
        "RETURN_RECONCILE_SHORT" or "RETURN_RECONCILE_MEDIUM" or "RETURN_RECONCILE_DAILY" => MarketplaceJobTypes.ReturnReconciliation,
        _ => null
    };

    internal sealed record SuccessRow(Guid? ConnectionId, string JobType, DateTimeOffset At);
    // NextAttemptAt: when a retrying job runs again (null for a failed one).
    internal sealed record ProblemRow(Guid? ConnectionId, string JobType, JobStatus Status, DateTimeOffset CreatedAt, string? LastErrorSummary, string? LastErrorCode = null, DateTimeOffset? NextAttemptAt = null);
    internal sealed record PolicyRow(Guid ConnectionId, string ResourceType, int IntervalSeconds, bool Enabled, bool IdleBackoffEnabled, int? IdleIntervalSeconds);

    // A scheduled read folded into the same read already running (MarketplaceSyncExecutionLock.CoalescedCode) did
    // nothing itself: it is no sign that the flow works. Nor is the owner's own click (InlineJobKeys): a one-order read says nothing
    // about the scheduled flow.
    // The newest success of each connection and job type: max(CompletedAt ?? CreatedAt) over the succeeded jobs created since
    // `since`. One index probe per pair instead of one GROUP BY over every succeeded job of the window: the pairs (the
    // connections times the matrix's job types) each take their newest CompletedAt from IX_jobs_succeeded_flow (TenantId,
    // ConnectionId, JobType, CompletedAt WHERE Status = 'SUCCEEDED') read backwards, the first row that passes the filters, and
    // the newest CreatedAt of a succeeded job without CompletedAt (none on live; kept so the value stays exactly the COALESCE).
    // Live 21 Dec 2026: the GROUP BY read 115,000 jobs, 70 ms on average (759 calls) and up to 200 ms per matrix read.
    internal static IQueryable<SuccessRow> SuccessQuery(AppDbContext db, Guid tenantId, Guid[] connectionIds, DateTimeOffset since)
    {
        var jobTypes = Kinds.SelectMany(x => x.JobTypes).Distinct().ToArray();
        return db.Database.SqlQuery<SuccessRow>(FormattableStringFactory.Create(SuccessSql, tenantId, connectionIds.Distinct().ToArray(), jobTypes,
            since.ToUniversalTime(), MarketplaceSyncExecutionLock.CoalescedCode, LikePrefix(InlineJobKeys.ConnectionTest), LikePrefix(InlineJobKeys.InstantOrderRead)));
    }

    // The status literal is IX_jobs_succeeded_flow's filter (JobStatus.Succeeded's text), written out so the planner matches the
    // partial index without depending on a parameter's value.
    private const string SuccessFilter = """
        j."TenantId" = {0} AND j."Status" = 'SUCCEEDED' AND j."ConnectionId" = pair.connection_id AND j."JobType" = pair.job_type
              AND j."CreatedAt" >= {3} AND (j."LastErrorCode" IS NULL OR j."LastErrorCode" <> {4})
              AND j."JobDedupKey" NOT LIKE {5} AND j."JobDedupKey" NOT LIKE {6}
        """;

    private const string SuccessSql = $$"""
        SELECT pair.connection_id AS "ConnectionId", pair.job_type AS "JobType", greatest(completed.at, undated.at) AS "At"
        FROM (SELECT c.id AS connection_id, t.job_type FROM unnest({1}) AS c(id) CROSS JOIN unnest({2}) AS t(job_type)) AS pair
        LEFT JOIN LATERAL (
            SELECT j."CompletedAt" AS at FROM integration.jobs j
            WHERE {{SuccessFilter}} AND j."CompletedAt" IS NOT NULL
            ORDER BY j."CompletedAt" DESC
            LIMIT 1) AS completed ON true
        LEFT JOIN LATERAL (
            SELECT max(j."CreatedAt") AS at FROM integration.jobs j
            WHERE {{SuccessFilter}} AND j."CompletedAt" IS NULL) AS undated ON true
        WHERE completed.at IS NOT NULL OR undated.at IS NOT NULL
        """;

    // A LIKE pattern for the values that start with prefix (the backslash is PostgreSQL's default LIKE escape).
    internal static string LikePrefix(string prefix) => prefix.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    // DISTINCT ON (connection, job type): one row each, the newest. A failed job the owner marked as seen in İşlem Takibi
    // ("Görüldü Olarak İşaretle", SeenMarks.JobMarkHolds) is left out: the cell shows the newest failure nobody marked,
    // a retry still running (a live state no mark hides) or nothing; a new failure is a new job and shows by itself.
    internal static IQueryable<ProblemRow> ProblemQuery(AppDbContext db, Guid tenantId, Guid?[] connectionIds, DateTimeOffset since, IReadOnlyCollection<string>? onlyJobTypes = null)
    {
        var jobTypes = (onlyJobTypes ?? Kinds.SelectMany(x => x.JobTypes).ToArray()).Distinct().ToArray();
        var policyCodes = PolicyBlockCodes;
        // A retry that only waits for the marketplace to finish what it accepted (a batch, an approval) is no problem.
        var waitingCodes = JobWaitingPolicy.Codes.ToArray();
        // A normal wait (NormalWaitCodes) counts only once the same job has waited past NormalWaitBound since it was queued
        // or last retried by hand (since is now less ProblemWindow).
        var normalCodes = NormalWaitCodes;
        var waitingSince = since + ProblemWindow - NormalWaitBound;
        var query = db.IntegrationJobs.AsNoTracking().ExcludingInlineRuns()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.ConnectionId) && x.CreatedAt >= since && jobTypes.Contains(x.JobType)
                && (Failed.Contains(x.Status) || Retrying.Contains(x.Status) && (x.LastErrorCode == null || !waitingCodes.Contains(x.LastErrorCode)
                    && !((normalCodes.Contains(x.LastErrorCode) || x.LastErrorCode.EndsWith("_BUSY") || x.LastErrorCode.EndsWith("_RATE_LIMITED") || x.LastErrorCode.EndsWith("_LOCAL_QUOTA_WAIT")
                        || x.LastErrorCode.EndsWith("_REPEAT_REQUEST_WAIT") || x.LastErrorCode.EndsWith(LocalCircuitOpen.Suffix)) && (x.RetriedAt ?? x.CreatedAt) > waitingSince)))
                && !(x.Status == JobStatus.Blocked && x.LastErrorCode != null && (policyCodes.Contains(x.LastErrorCode) || x.LastErrorCode.EndsWith("_DISABLED"))));
        query = query.Where(SeenMarks.JobUnseen(db));
        return query
            .GroupBy(x => new { x.ConnectionId, x.JobType })
            .Select(g => g.OrderByDescending(x => x.CreatedAt).Select(x => new ProblemRow(x.ConnectionId, x.JobType, x.Status, x.CreatedAt, x.LastErrorSummary, x.LastErrorCode, x.Status == JobStatus.RetryScheduled ? x.AvailableAt : null)).First());
    }
}
