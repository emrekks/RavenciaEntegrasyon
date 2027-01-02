using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// errorMask is required: every way of building the service (the container's, the worker's lease-control pool) must say how the error
// text of a completed job is masked, so no path writes a marketplace's quoted keys into the queue (JobErrorMask).
public sealed class JobLeaseService(AppDbContext db, TokenHasher hasher, TimeProvider timeProvider, JobErrorMask errorMask, ILogger<JobLeaseService>? logger = null, TenantQuotas? quotas = null) : IJobLeaseService
{
    private static readonly TimeSpan MaximumDeferralAge = TimeSpan.FromHours(24);
    // pg_advisory_xact_lock key of the capped leases across worker copies (A4): "RVLEASEC" as ASCII.
    internal const long CappedLeaseLockKey = 0x52564C4541534543L;

    internal static readonly string[] LockGroupJobTypes = [.. MarketplaceJobTypes.ProcessorJobTypes];
    private static readonly string LockGroupOfType = System.Text.Json.JsonSerializer.Serialize(MarketplaceJobTypes.ProcessorJobTypes.Distinct().ToDictionary(type => type, MarketplaceSyncExecutionLock.GroupFor));
    internal static readonly string[] LockGroups = [.. MarketplaceJobTypes.ProcessorJobTypes.Select(MarketplaceSyncExecutionLock.GroupFor)];

    public async Task<LeasedJob?> TryLeaseAsync(TimeSpan leaseDuration, int? maximumPriority, int? minimumPriority,
        CancellationToken cancellationToken, string? onlyJobType = null, Guid? onlyJobId = null, string[]? includedJobTypes = null,
        string[]? excludedJobTypes = null, JobQuotaHold? quotaHold = null, JobFairness? fairness = null, JobBulkhead? bulkhead = null,
        JobAttemptStart? attemptStart = null, JobConnectionCap? connectionCap = null, JobDeferral? deferral = null, JobQuotaPark? quotaPark = null, JobLaneSlots? laneSlots = null)
    {
        // Queue phase 3, quota-aware work (JobQuotaPark): off (null or empty) the park term is constant false.
        var parkOn = quotaPark is { IsEmpty: false };
        var parkedJobIds = quotaPark?.JobIds.ToArray() ?? [];
        // Second worker A3: the parks every worker copy recorded (integration.job_quota_parks); off (constant false) with one copy.
        var sharedParkOn = quotaPark is { Shared: true };
        // Queue phase 2, the dispatcher's per-store cap (JobConnectionCap): off (null) for the earlier lane models, so their
        // lease is the same query as before (every cap term is constant false).
        var capOn = connectionCap is { Cap: > 0 };
        var cap = connectionCap?.Cap ?? 0;
        // Each rule as parallel arrays; its types as "|TYPE|TYPE|" ("" = any included type, none excluded).
        var capRules = connectionCap?.Rules ?? [];
        var capMinimums = capRules.Select(rule => rule.MinimumPriority ?? int.MinValue).ToArray();
        var capMaximums = capRules.Select(rule => rule.MaximumPriority ?? int.MaxValue).ToArray();
        var capIncluded = capRules.Select(rule => rule.IncludedJobTypes.Count == 0 ? "" : "|" + string.Join('|', rule.IncludedJobTypes) + "|").ToArray();
        var capExcluded = capRules.Select(rule => "|" + string.Join('|', rule.ExcludedJobTypes) + "|").ToArray();
        // Queue phase 2, deferral (JobDeferral): off (null) unless the dispatcher passes it for its status scans.
        var deferOn = deferral is { AheadJobTypes.Count: > 0 };
        var aheadJobTypes = deferral?.AheadJobTypes.ToArray() ?? [];
        var aheadMinimum = deferral?.MinimumAheadPriority ?? 0;
        var aheadMaximum = deferral?.MaximumAheadPriority ?? 0;
        var now = timeProvider.GetUtcNow();
        includedJobTypes ??= [];
        excludedJobTypes ??= [];
        // Quota-aware leasing (JobQuotaHold): the held pairs and the moment before which a held job became runnable too long
        // ago to be held any longer. No pairs: the condition matches nothing.
        var hold = quotaHold is { IsEmpty: false } ? quotaHold : JobQuotaHold.None;
        var heldConnections = hold.ConnectionIds.ToArray();
        var heldJobTypes = hold.JobTypes.ToArray();
        var holdRunnableAfter = now - hold.MaximumHold;
        // Connection fairness (JobFairness): candidates are taken per connection instead of per tenant, so one connection's
        // older jobs cannot fill the candidate list, and the order puts the least served connection first. Off: the same
        // candidates and order as before (every fairness term is constant).
        var fair = fairness is not null;
        var fairConnections = fairness?.ConnectionIds.ToArray() ?? [];
        var fairLeasedAt = fairness?.LastLeasedAt.ToArray() ?? [];
        var agedBefore = fairness is null ? DateTimeOffset.MinValue : now - fairness.Aging;
        var candidateLimit = fair ? FairCandidateLimit : CandidateLimit;
        // Bulkheads (JobBulkhead): at most N running jobs of a class, or of the leasing lane, per marketplace. The count is read under READ COMMITTED, so two
        // slots leasing at the same instant may both see N - 1 and run N + 1 for a moment. Left so (24 Nov 2026): a class's jobs of one connection share a lock
        // group (the busy check and the processor's advisory lock keep them apart), live has one connection per tenant and marketplace (no overlapping class job
        // in 7 days), and the marketplace's request rate is kept by its quota limiter, not by this cap. Serialising the lease (an advisory lock and a recount)
        // would cost every lease a round trip for a case that cannot happen today. With more than one worker copy it is serialised (A4, below).
        var bulk = bulkhead is { IsEmpty: false } ? bulkhead : null;
        var bulkJobTypes = bulk?.JobTypes.ToArray() ?? [];
        var bulkClasses = bulk?.Classes.ToArray() ?? [];
        var bulkClassNames = bulk?.ClassNames.ToArray() ?? [];
        var bulkClassCaps = bulk?.ClassCaps.ToArray() ?? [];
        var laneCap = bulk?.LaneCap;
        var classMinimumPriority = bulk?.ClassMinimumPriority ?? 0;
        var classMaximumPriority = bulk?.ClassMaximumPriority ?? 0;
        var bulkOn = bulk is not null;
        var heldAbovePriority = Math.Max(JobPriorityPolicy.BulkUserAction, hold.HeldAbovePriority);
        // Second worker G1: with more than one copy (laneSlots) the lease is serialised too and first counts every copy's lanes.
        await using var transaction = await BeginLeaseTransactionAsync(connectionCap is { AcrossProcesses: true } || bulkhead is { AcrossProcesses: true } || laneSlots is not null, cancellationToken);
        // A job whose connection already runs a job of the same execution-lock group, or whose connection and group wait out a quota
        // backoff, is skipped here instead of being leased and then deferred, so the slot takes the next job at once. Two slots leasing
        // at the same instant can still collide; the processor's advisory lock remains the final guard. A job's stored LockGroup wins
        // over its type's group, so the lease checks the same group the lock takes. Each tenant with runnable jobs contributes only its
        // first CandidateLimit runnable rows in (lease rank, AvailableAt) order (a top-N sort per tenant instead of sorting every
        // eligible row), and the tenant fairness order is applied to those: one tenant's hundreds of older jobs can no longer fill the
        // whole candidate list and keep the other tenants out of it. The status, availability and attempt conditions are repeated on
        // the locked row so a row another slot leased meanwhile is re-checked after its lock is taken.
        // Whose jobs wait now for the installation's share of the slots or for their own limit (TenantJobShare).
        var share = await JobFleetSlots.HasRoomAsync(db, laneSlots, now, cancellationToken) ? await TenantJobShare.OfAsync(db, attemptStart?.Lane, now, cancellationToken) : null;
        var job = share is null ? null : await db.IntegrationJobs.FromSqlInterpolated($"""
            WITH busy AS (
                SELECT DISTINCT running."ConnectionId", coalesce(running."LockGroup", running_group.lock_group) AS lock_group
                FROM integration.jobs running
                LEFT JOIN unnest({LockGroupJobTypes}::text[], {LockGroups}::text[]) AS running_group(job_type, lock_group)
                  ON running_group.job_type = running."JobType"
                WHERE running."Status" = 'LEASED' AND running."LeaseExpiresAt" > {now} AND running."ConnectionId" IS NOT NULL),
            -- Bulkheads: the running jobs with their marketplace (only read when a bulkhead is set).
            running_platform AS (
                SELECT running."TenantId", running."JobType", running."Priority", running_connection."PlatformCode" AS platform
                FROM integration.jobs running
                JOIN integration.platform_connections running_connection ON running_connection."Id" = running."ConnectionId"
                WHERE {bulkOn} AND running."Status" = 'LEASED' AND running."LeaseExpiresAt" > {now}),
            -- Queue phase 2: each connection's running jobs that count toward the per-store cap (only read when it is set).
            capped_load AS (
                SELECT running."ConnectionId", count(*) AS running_count
                FROM integration.jobs running
                WHERE {capOn} AND running."Status" = 'LEASED' AND running."LeaseExpiresAt" > {now} AND running."ConnectionId" IS NOT NULL
                  AND EXISTS (
                      SELECT 1 FROM unnest({capMinimums}::int[], {capMaximums}::int[], {capIncluded}::text[], {capExcluded}::text[]) AS rule(minimum, maximum, included, excluded)
                      WHERE running."Priority" BETWEEN rule.minimum AND rule.maximum
                        AND (rule.included = '' OR strpos(rule.included, '|' || running."JobType" || '|') > 0)
                        AND strpos(rule.excluded, '|' || running."JobType" || '|') = 0)
                GROUP BY running."ConnectionId"),
            -- Queue phase 2, deferral (JobDeferral), read once: each connection and lock group with a job queued ahead that the
            -- lease could take now. A per-candidate EXISTS over integration.jobs made a lease on a 200 000-job queue run past
            -- the command timeout (28 Nov 2026); read once it costs one index range scan of the ahead types' priorities.
            -- MATERIALIZED and an uncorrelated IN below: a CTE referenced once is otherwise inlined back into the candidate
            -- filter and recomputed for every candidate (seen in the plan on CI, 690e46b20); IN against it is one hashed lookup.
            deferring_pairs AS MATERIALIZED (
                SELECT DISTINCT ahead."ConnectionId", coalesce(ahead."LockGroup", ahead_group.lock_group, '') AS lock_group
                FROM integration.jobs ahead
                LEFT JOIN unnest({LockGroupJobTypes}::text[], {LockGroups}::text[]) AS ahead_group(job_type, lock_group)
                  ON ahead_group.job_type = ahead."JobType"
                WHERE {deferOn}
                  AND ahead."Status" IN ('PENDING', 'RETRY_SCHEDULED')
                  AND ahead."Priority" BETWEEN {aheadMinimum} AND {aheadMaximum}
                  AND ahead."AvailableAt" <= {now}
                  AND ahead."JobType" = ANY({aheadJobTypes}::text[])
                  -- nor held by a reopening (TenantReopening), else it would keep back the very read the hold waits for
                  AND NOT (ahead."JobType" = ANY({TenantReopening.HeldJobTypes}::text[]) AND ahead."TenantId" IN (SELECT held."Id" FROM iam.tenants held WHERE held."SendHeldSince" IS NOT NULL))
                  AND ahead."AttemptCount" < ahead."MaxAttempts"
                  AND ahead."ConnectionId" IS NOT NULL
                  AND NOT EXISTS (
                      SELECT 1 FROM integration.connection_backoffs ahead_backoff
                      WHERE ahead_backoff."ConnectionId" = ahead."ConnectionId"
                        AND ahead_backoff."LockGroup" = coalesce(ahead."LockGroup", ahead_group.lock_group)
                        AND ahead_backoff."Until" > {now})
                  -- the job ahead is leasable now: not held by the per-store cap (the quota hold never holds its range)
                  AND NOT ({capOn}
                      AND EXISTS (
                          SELECT 1 FROM unnest({capMinimums}::int[], {capMaximums}::int[], {capIncluded}::text[], {capExcluded}::text[]) AS ahead_rule(minimum, maximum, included, excluded)
                          WHERE ahead."Priority" BETWEEN ahead_rule.minimum AND ahead_rule.maximum
                            AND (ahead_rule.included = '' OR strpos(ahead_rule.included, '|' || ahead."JobType" || '|') > 0)
                            AND strpos(ahead_rule.excluded, '|' || ahead."JobType" || '|') = 0)
                      AND {cap} <= coalesce((SELECT capped_load.running_count FROM capped_load WHERE capped_load."ConnectionId" = ahead."ConnectionId"), 0))),
            -- Second worker A3: the jobs a worker copy parked for their quota (job_quota_parks, park still running), read once and
            -- only with more than one copy; MATERIALIZED like deferring_pairs.
            shared_parked AS MATERIALIZED (
                SELECT parked."Id", parked."ConnectionId", coalesce(parked."LockGroup", parked_group.lock_group) AS lock_group,
                       parked."Priority", parked."AvailableAt", parked."CreatedAt"
                FROM integration.job_quota_parks park
                JOIN integration.jobs parked ON parked."Id" = park."JobId"
                LEFT JOIN unnest({LockGroupJobTypes}::text[], {LockGroups}::text[]) AS parked_group(job_type, lock_group)
                  ON parked_group.job_type = parked."JobType"
                WHERE {sharedParkOn}
                  AND park."ParkedUntil" > {now}
                  AND parked."Status" IN ('PENDING', 'RETRY_SCHEDULED')),
            -- The quota backoffs still running, read once: a probe of the table for every queued job was a seventh of a long queue's lease.
            backing_off AS MATERIALIZED (
                SELECT backoff."ConnectionId", backoff."LockGroup" FROM integration.connection_backoffs backoff WHERE backoff."Until" > {now}),
            -- The lane's due jobs, read once with their lock group. MATERIALIZED: the tenants and connections below read these rows
            -- again instead of the table, and a long queue costs one pass however many stores wait (2 Jan 2027: 9 000 queued
            -- price sends made one lease read the queue once per store and match every row against the whole type list).
            due AS MATERIALIZED (
                SELECT due_job."Id", due_job."TenantId", due_job."ConnectionId", due_job."JobType", due_job."Priority", due_job."AvailableAt", due_job."CreatedAt",
                       coalesce(due_job."LockGroup", {LockGroupOfType}::jsonb ->> due_job."JobType") AS lock_group
                FROM integration.jobs due_job
                WHERE due_job."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND due_job."AttemptCount" < due_job."MaxAttempts" AND due_job."AvailableAt" <= {now}
                  AND due_job."TenantId" <> ALL({share.Waits}::uuid[]) AND (cardinality({share.Only}::uuid[]) = 0 OR due_job."TenantId" = ANY({share.Only}::uuid[]))
                  AND ({minimumPriority}::int IS NULL OR due_job."Priority" >= {minimumPriority}::int) AND ({maximumPriority}::int IS NULL OR due_job."Priority" <= {maximumPriority}::int)
                  AND ({onlyJobType}::text IS NULL OR due_job."JobType" = {onlyJobType}::text)
                  AND (cardinality({includedJobTypes}::text[]) = 0 OR due_job."JobType" = ANY({includedJobTypes}::text[])) AND NOT (due_job."JobType" = ANY({excludedJobTypes}::text[]))
                  AND ({onlyJobId}::uuid IS NULL OR due_job."Id" = {onlyJobId}::uuid)),
            -- One candidate owner per tenant, or per tenant and connection with connection fairness. A closed tenant (TenantGate) has none.
            queued_tenants AS (
                SELECT DISTINCT due."TenantId", CASE WHEN {fair} THEN due."ConnectionId" END AS "ConnectionId"
                FROM due
                WHERE NOT EXISTS (SELECT 1 FROM iam.tenants closed_tenant WHERE closed_tenant."Id" = due."TenantId" AND closed_tenant."Status" = {TenantGate.ClosedStatus})),
            picks AS (
                SELECT tenant_pick.*
                FROM queued_tenants
                CROSS JOIN LATERAL (
                SELECT owner_pick."Id", owner_pick."TenantId", owner_pick."ConnectionId", owner_pick."Priority", owner_pick."AvailableAt", owner_pick."CreatedAt", owner_pick.rank_priority
                FROM (
                SELECT candidate."Id", candidate."TenantId", candidate."ConnectionId", candidate."Priority", candidate."AvailableAt", candidate."CreatedAt", -- a product's content waits (3) only
                       CASE WHEN candidate."JobType" = ANY({JobPriorityPolicy.ProductContentJobTypes.ToArray()}::text[]) AND coalesce(min(CASE WHEN candidate."JobType" = ANY({JobPriorityPolicy.AgingStockSendJobTypes.ToArray()}::text[])
                           THEN candidate_rank.rank_priority END) OVER (PARTITION BY candidate."ConnectionId"), {JobPriorityPolicy.Default}) > {JobPriorityPolicy.Interactive} -- behind its own store's price sends
                           THEN least(candidate_rank.rank_priority, {JobPriorityPolicy.Interactive}) ELSE candidate_rank.rank_priority END AS rank_priority,
                       -- With connection fairness only the first job of each lock group is a candidate: two slots woken together would otherwise take the
                       -- same connection's next job of a group the first slot is leasing (SKIP LOCKED), and that lease is deferred by the lock. Jobs without a group stand alone.
                       row_number() OVER (
                           PARTITION BY coalesce(candidate.lock_group, candidate."Id"::text)
                           ORDER BY candidate_rank.rank_priority ASC, candidate."AvailableAt" ASC, candidate."CreatedAt" ASC) AS group_rank
                FROM due candidate
                LEFT JOIN integration.platform_connections candidate_connection
                  ON {bulkOn} AND candidate_connection."Id" = candidate."ConnectionId"
                CROSS JOIN LATERAL (SELECT CASE WHEN candidate."Priority" = {JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease)} -- the lease rank (JobPriorityPolicy.LeaseRank)
                    AND candidate."JobType" = ANY({JobPriorityPolicy.AgingStockSendJobTypes.ToArray()}::text[]) AND greatest(candidate."AvailableAt", candidate."CreatedAt") <= {now - JobPriorityPolicy.PriceSendAging}
                    THEN {JobPriorityPolicy.ForStockSend(StockSendTier.Decrease)} ELSE candidate."Priority" END AS rank_priority) AS candidate_rank
                WHERE candidate."TenantId" = queued_tenants."TenantId"
                  AND (NOT {fair} OR candidate."ConnectionId" IS NOT DISTINCT FROM queued_tenants."ConnectionId")
                  -- Bulkheads, per tenant and marketplace (a marketplace's quota is the seller account's, so one tenant
                  -- never limits another): a class counts and limits only jobs in its priority range (the range of the
                  -- dedicated lane it stands for: a recovery read in the background lane, a first import or a user's
                  -- refresh neither counts nor is limited); a lane cap counts the leasing lane's own jobs. Never a user
                  -- action, never a job without a connection.
                  AND NOT ({bulkOn} AND candidate."Priority" > {JobPriorityPolicy.BulkUserAction}
                      AND candidate_connection."PlatformCode" IS NOT NULL
                      AND ((candidate."Priority" BETWEEN {classMinimumPriority} AND {classMaximumPriority} AND EXISTS (
                              SELECT 1
                              FROM unnest({bulkJobTypes}::text[], {bulkClasses}::text[]) AS candidate_class(job_type, class_name)
                              JOIN unnest({bulkClassNames}::text[], {bulkClassCaps}::int[]) AS class_cap(class_name, cap)
                                ON class_cap.class_name = candidate_class.class_name
                              WHERE candidate_class.job_type = candidate."JobType"
                                AND class_cap.cap <= (
                                    SELECT count(*)
                                    FROM running_platform
                                    JOIN unnest({bulkJobTypes}::text[], {bulkClasses}::text[]) AS running_class(job_type, class_name)
                                      ON running_class.job_type = running_platform."JobType"
                                    WHERE running_class.class_name = candidate_class.class_name
                                      AND running_platform."TenantId" = candidate."TenantId"
                                      AND running_platform."Priority" BETWEEN {classMinimumPriority} AND {classMaximumPriority}
                                      AND running_platform.platform = candidate_connection."PlatformCode")))
                          OR ({laneCap}::int IS NOT NULL AND {laneCap}::int <= (
                              SELECT count(*)
                              FROM running_platform
                              WHERE running_platform.platform = candidate_connection."PlatformCode"
                                AND running_platform."TenantId" = candidate."TenantId"
                                AND ({minimumPriority}::int IS NULL OR running_platform."Priority" >= {minimumPriority}::int)
                                AND ({maximumPriority}::int IS NULL OR running_platform."Priority" <= {maximumPriority}::int)
                                AND (cardinality({includedJobTypes}::text[]) = 0 OR running_platform."JobType" = ANY({includedJobTypes}::text[]))
                                AND NOT (running_platform."JobType" = ANY({excludedJobTypes}::text[]))))))
                  -- A tenant being reopened (TenantReopening): no stock, price or product goes out while its hold lasts, and a store not back yet runs its test only.
                  AND NOT (candidate."JobType" = ANY({TenantReopening.HeldJobTypes}::text[]) AND candidate."TenantId" IN (SELECT held."Id" FROM iam.tenants held WHERE held."SendHeldSince" IS NOT NULL))
                  AND NOT (candidate."JobType" <> ALL({TenantReopening.TestJobTypes}::text[])
                      AND coalesce(candidate."ConnectionId" IN (SELECT back."Id" FROM integration.platform_connections back WHERE back."ReopenState" = 'TESTING' AND back."Status" = 'DISABLED'), false))
                  AND NOT EXISTS (SELECT 1 FROM busy WHERE busy."ConnectionId" = candidate."ConnectionId" AND busy.lock_group = candidate.lock_group)
                  -- A connection + lock group that hit a marketplace quota waits until its backoff ends.
                  AND NOT EXISTS (SELECT 1 FROM backing_off WHERE backing_off."ConnectionId" = candidate."ConnectionId" AND backing_off."LockGroup" = candidate.lock_group)
                  -- Queue phase 2, per-store cap: a capped job waits while its connection already runs the cap's number of capped jobs.
                  -- The full stores are read once; the rules are only matched for a job of one of them.
                  AND NOT ({capOn}
                      AND coalesce(candidate."ConnectionId" = ANY(ARRAY(SELECT capped_load."ConnectionId" FROM capped_load WHERE capped_load.running_count >= {cap})), false)
                      AND EXISTS (
                          SELECT 1 FROM unnest({capMinimums}::int[], {capMaximums}::int[], {capIncluded}::text[], {capExcluded}::text[]) AS rule(minimum, maximum, included, excluded)
                          WHERE candidate."Priority" BETWEEN rule.minimum AND rule.maximum
                            AND (rule.included = '' OR strpos(rule.included, '|' || candidate."JobType" || '|') > 0)
                            AND strpos(rule.excluded, '|' || candidate."JobType" || '|') = 0))
                  -- Queue phase 2, deferral: a job waits while its connection has a job queued ahead in its lock group
                  -- (deferring_pairs). The deferring lanes never take an ahead type, so the job is never its own ahead job.
                  AND NOT ({deferOn}
                      AND candidate."ConnectionId" IS NOT NULL
                      AND (candidate."ConnectionId", coalesce(candidate.lock_group, ''))
                          IN (SELECT deferring_pairs."ConnectionId", deferring_pairs.lock_group FROM deferring_pairs))
                  -- Quota-aware leasing: a job whose marketplace quota is full right now waits in the queue, not in a slot. Background work only
                  -- (never a user action, a new-order read, a webhook or a write), and never longer than the hold allows since the job became runnable.
                  AND NOT (candidate."Priority" > {heldAbovePriority}
                      AND greatest(candidate."AvailableAt", candidate."CreatedAt") > {holdRunnableAfter}
                      AND EXISTS (
                          SELECT 1 FROM unnest({heldConnections}::uuid[], {heldJobTypes}::text[]) AS held(connection_id, job_type)
                          WHERE held.connection_id = candidate."ConnectionId" AND held.job_type = candidate."JobType"))
                  -- Queue phase 3, quota-aware work: a job the worker parked for its quota is not leased until its moment, nor is
                  -- a job queued behind it in its connection's lock group (the group's order), so the store's group keeps its order.
                  AND NOT ({parkOn}
                      AND EXISTS (
                          SELECT 1
                          FROM integration.jobs parked
                          LEFT JOIN unnest({LockGroupJobTypes}::text[], {LockGroups}::text[]) AS parked_group(job_type, lock_group)
                            ON parked_group.job_type = parked."JobType"
                          WHERE parked."Id" = ANY({parkedJobIds}::uuid[])
                            AND (parked."Id" = candidate."Id"
                              OR (parked."ConnectionId" = candidate."ConnectionId"
                                  AND parked."Status" IN ('PENDING', 'RETRY_SCHEDULED')
                                  AND coalesce(parked."LockGroup", parked_group.lock_group) = candidate.lock_group
                                  AND (parked."Priority", parked."AvailableAt", parked."CreatedAt")
                                      <= (candidate."Priority", candidate."AvailableAt", candidate."CreatedAt")))))
                  -- Second worker A3: the same rule for the parks any worker copy recorded.
                  AND NOT ({sharedParkOn}
                      AND EXISTS (
                          SELECT 1 FROM shared_parked
                          WHERE shared_parked."Id" = candidate."Id"
                             OR (shared_parked."ConnectionId" = candidate."ConnectionId"
                                 AND shared_parked.lock_group = candidate.lock_group
                                 AND (shared_parked."Priority", shared_parked."AvailableAt", shared_parked."CreatedAt")
                                     <= (candidate."Priority", candidate."AvailableAt", candidate."CreatedAt"))))
                  -- Paneli Tamamen Sıfırla runs alone: from its request to its end nothing else of the tenant starts,
                  -- the scheduler's reads included (they would bring back the orders being deleted).
                  AND NOT EXISTS (
                      SELECT 1 FROM integration.jobs panel_reset
                      WHERE panel_reset."TenantId" = candidate."TenantId"
                        AND panel_reset."JobType" = {PanelJobTypes.FactoryReset}
                        AND panel_reset."Status" IN ('PENDING', 'LEASED', 'RETRY_SCHEDULED')
                        AND panel_reset."Id" <> candidate."Id"
                        -- Two open resets (queued before the request lock) do not block each other for ever: the
                        -- oldest one runs, the later one waits for it.
                        AND (candidate."JobType" <> {PanelJobTypes.FactoryReset}
                          OR (panel_reset."CreatedAt", panel_reset."Id") < (candidate."CreatedAt", candidate."Id")))
                ) owner_pick
                WHERE NOT {fair} OR owner_pick.group_rank = 1
                ORDER BY owner_pick.rank_priority ASC, owner_pick."AvailableAt" ASC, owner_pick."CreatedAt" ASC
                LIMIT {candidateLimit}) tenant_pick),
            -- Connection fairness orders jobs of a connection only: user actions and jobs without a connection keep the earlier order (lease rank,
            -- tenant load, age).
            fair_picks AS (
                SELECT picks.*,
                       {fair} AND picks."Priority" > {JobPriorityPolicy.BulkUserAction} AND picks."ConnectionId" IS NOT NULL AS fair_job,
                       {fair} AND picks."Priority" > {JobPriorityPolicy.BulkUserAction} AND picks."ConnectionId" IS NOT NULL
                           AND greatest(picks."AvailableAt", picks."CreatedAt") <= {agedBefore} AS aged
                FROM picks)
            SELECT job.* FROM integration.jobs job
            JOIN fair_picks picks ON picks."Id" = job."Id"
            LEFT JOIN (
                SELECT tenant_running."TenantId", count(*) AS running_count
                FROM integration.jobs tenant_running
                WHERE tenant_running."Status" = 'LEASED' AND tenant_running."LeaseExpiresAt" > {now}
                GROUP BY tenant_running."TenantId") tenant_load
              ON tenant_load."TenantId" = picks."TenantId"
            LEFT JOIN (
                SELECT connection_running."ConnectionId", count(*) AS running_count
                FROM integration.jobs connection_running
                WHERE {fair} AND connection_running."Status" = 'LEASED' AND connection_running."LeaseExpiresAt" > {now}
                  AND connection_running."ConnectionId" IS NOT NULL
                GROUP BY connection_running."ConnectionId") connection_load
              ON connection_load."ConnectionId" = picks."ConnectionId"
            LEFT JOIN unnest({fairConnections}::uuid[], {fairLeasedAt}::timestamptz[]) AS last_lease(connection_id, leased_at)
              ON last_lease.connection_id = picks."ConnectionId"
            WHERE job."Status" IN ('PENDING', 'RETRY_SCHEDULED')
              AND job."AttemptCount" < job."MaxAttempts"
              AND job."AvailableAt" <= {now}
            ORDER BY picks.rank_priority ASC,
              -- No starvation: a job runnable for the fairness aging time goes ahead, oldest first.
              picks.aged DESC,
              CASE WHEN picks.aged THEN greatest(picks."AvailableAt", picks."CreatedAt") END ASC,
              -- Fairness: within one priority, the tenant with fewer running jobs goes first, so a
              -- tenant with hundreds of queued jobs cannot keep every slot to itself.
              coalesce(tenant_load.running_count, 0) ASC,
              -- Connection fairness: then the connection with fewer running jobs, then the one served longest ago.
              CASE WHEN picks.fair_job THEN coalesce(connection_load.running_count, 0) ELSE 0 END ASC,
              CASE WHEN picks.fair_job THEN coalesce(last_lease.leased_at, '-infinity'::timestamptz) END ASC,
              picks."AvailableAt" ASC, picks."CreatedAt" ASC
            FOR UPDATE OF job SKIP LOCKED
            LIMIT 1
            """).AcrossTenants("IntegrationJob@JobLeaseService.TryLeaseAsync").SingleOrDefaultAsync(cancellationToken);
        if (job is null) { await transaction.CommitAsync(cancellationToken); return null; }
        return await TakeLeaseAsync(job, leaseDuration, attemptStart, share!, now, transaction, cancellationToken);
    }

    // The lease's READ COMMITTED transaction. Second worker A4: with more than one worker copy (acrossProcesses: the lease applies
    // the per-store cap or a bulkhead) it first waits for every other such lease of every copy (a transaction advisory lock, freed
    // at its commit or rollback). The lease query then reads the LEASED rows in a snapshot taken after the other lease committed
    // (READ COMMITTED takes one per statement), so two copies never both see cap - 1: across the copies the caps hold as within
    // one dispatcher, which leases one job at a time. G1: every dispatcher lease of a copy among several (laneSlots) takes the
    // lock too, so its count of every copy's lanes (JobFleetSlots) is read the same way. One copy: no lock, the transaction as before.
    private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> BeginLeaseTransactionAsync(bool acrossProcesses, CancellationToken cancellationToken)
    {
        var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        if (acrossProcesses) await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({CappedLeaseLockKey})", cancellationToken);
        return transaction;
    }

    // The row the lease query locked becomes this run's lease: its state, its attempt row (with the waits measured for it) and, on
    // its first lease, its "started" event, saved and committed in the lease's transaction. Moved out of TryLeaseAsync as is.
    private async Task<LeasedJob> TakeLeaseAsync(IntegrationJob job, TimeSpan leaseDuration, JobAttemptStart? attemptStart, TenantJobShare share, DateTimeOffset now,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        db.Quotas?.TellWouldWait(share, job.TenantId, attemptStart?.Lane);
        var token = TokenHasher.NewToken();
        var firstLease = job.StartedAt is null;
        var queueWait = QueueWait(job, now);
        // Queue phase 0: read before the job changes (the attempt count and error are those the job waited with).
        var eligibleAt = EligibleAt(job);
        var busyLockGroup = BusyLockGroupOf(job);
        var waits = AttemptWaits(attemptStart, new JobWaitQuery(job.Id, job.ConnectionId, job.JobType, job.Priority, busyLockGroup, job.CreatedAt, eligibleAt, now,
            Fresh: job.AttemptCount == 0 && job.LastErrorCode is null && job.RetriedAt is null));
        JobStateMachine.MoveTo(job, JobStatus.Leased);
        job.LeaseTokenHash = hasher.Hash(token);
        job.LeaseExpiresAt = now.Add(leaseDuration);
        job.HeartbeatAt = now;
        job.StartedAt ??= now;
        job.AttemptCount++;
        job.BumpVersion();
        db.JobAttempts.Add(new JobAttempt
        {
            Id = Guid.NewGuid(),
            TenantId = job.TenantId,
            JobId = job.Id,
            AttemptNumber = job.AttemptCount,
            StartedAt = now,
            EligibleAt = eligibleAt,
            Lane = attemptStart?.Lane is { Length: > 0 } lane ? lane[..Math.Min(lane.Length, 40)] : null,
            Borrowed = attemptStart?.Borrowed,
            NotDueMs = waits.NotDueMs,
            WaitLockMs = waits.LockMs,
            WaitBackoffMs = waits.BackoffMs,
            WaitQuotaHoldMs = waits.QuotaHoldMs,
            WaitSlotMs = waits.SlotMs
        });
        // The panel learns that the job started, once: later leases of the same job (retries, slices of a long
        // run) would only make every open screen refetch its job list again.
        if (firstLease) AddOutboxEvent(job, now);
        // The dispatcher's lease timeout stops before the row is locked, never at COMMIT (JobAttemptStart.FinishOnceLocked).
        var finishToken = attemptStart?.FinishOnceLocked == true ? CancellationToken.None : cancellationToken;
        await db.SaveChangesAsync(finishToken);
        await transaction.CommitAsync(finishToken);
        return new LeasedJob(job.Id, job.TenantId, job.ConnectionId, job.JobType, job.PayloadJson, job.CorrelationId, token, queueWait, job.Priority, busyLockGroup, eligibleAt, job.TriggerType);
    }

    // Queue phase 0: when the job became runnable for the attempt being leased (the later of AvailableAt and CreatedAt, the
    // moment QueueWait counts from), kept on the attempt row because the job's AvailableAt is overwritten by the next retry.
    internal static DateTimeOffset EligibleAt(IntegrationJob job) => job.AvailableAt > job.CreatedAt ? job.AvailableAt : job.CreatedAt;

    // The lock group the lease's busy check compares for this job: its stored group, else its job type's group when the type
    // is a processor type (the SQL's unnest map), else none.
    internal static string? BusyLockGroupOf(IntegrationJob job) =>
        job.LockGroup ?? (LockGroupJobTypes.Contains(job.JobType, StringComparer.Ordinal) ? MarketplaceSyncExecutionLock.GroupFor(job.JobType) : null);

    // The worker's wait attribution, guarded: a failure to attribute is recorded as unknown, never as a failed lease.
    internal static JobWaitBreakdown AttemptWaits(JobAttemptStart? attemptStart, JobWaitQuery query)
    {
        if (attemptStart?.Waits is not { } waits) return JobWaitBreakdown.Unknown;
        try { return waits(query) ?? JobWaitBreakdown.Unknown; }
        catch (Exception exception) when (exception is not OutOfMemoryException) { return JobWaitBreakdown.Unknown; }
    }

    internal const int CandidateLimit = 50;
    // With connection fairness the candidates are taken per connection (and per tenant for jobs without one).
    internal const int FairCandidateLimit = 20;

    // How long the job has been runnable: since it became available (or was created, whichever is later).
    internal static TimeSpan QueueWait(IntegrationJob job, DateTimeOffset now)
    {
        var runnableSince = job.AvailableAt > job.CreatedAt ? job.AvailableAt : job.CreatedAt;
        return now > runnableSince ? now - runnableSince : TimeSpan.Zero;
    }

    // The lock group a refusal of the job holds back (connection_backoffs): its stored group, otherwise its job type's group. The
    // submissions' group only puts them in a row: a refused sign-in or a full quota is each invoice's own answer, so the owner sees it on
    // all of them at once, and none goes out later by itself because the first one was refused.
    internal static string LockGroupOf(IntegrationJob job) =>
        string.IsNullOrWhiteSpace(job.LockGroup) || job.LockGroup == MarketplaceSyncExecutionLock.InvoiceSubmitGroup ? MarketplaceSyncExecutionLock.GroupFor(job.JobType) : job.LockGroup;

    // How long a quota backoff a result asks for holds its connection and lock group: its Retry-After, else 30 s, at most
    // 15 minutes (the worker's wait attribution reads the same window).
    internal static TimeSpan ConnectionBackoffWait(JobExecutionResult result)
    {
        var wait = result.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.FromSeconds(30);
        return wait > TimeSpan.FromMinutes(15) ? TimeSpan.FromMinutes(15) : wait;
    }

    private async Task RecordConnectionBackoffAsync(Guid connectionId, string lockGroup, DateTimeOffset now, JobExecutionResult result, CancellationToken cancellationToken)
    {
        var until = now.Add(ConnectionBackoffWait(result));
        var reason = result.ErrorCode is { Length: > 128 } code ? code[..128] : result.ErrorCode;
        // A wait shared with others (PlatformBlocks) is not lengthened into a refusal of this store's own: a gateway page takes its place with
        // its own time, anything shorter leaves it as it is.
        var blocked = PlatformBlockPolicy.IsGatewayBlock(reason);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO integration.connection_backoffs AS held ("ConnectionId", "LockGroup", "Until", "Reason")
            VALUES ({connectionId}, {lockGroup}, {until}, {reason})
            ON CONFLICT ("ConnectionId", "LockGroup") DO UPDATE
            SET "Until" = CASE WHEN {blocked} AND starts_with(held."Reason", {PlatformBlockPolicy.SharedPrefix}) THEN EXCLUDED."Until" ELSE GREATEST(held."Until", EXCLUDED."Until") END,
                "Reason" = CASE WHEN NOT {blocked} AND starts_with(held."Reason", {PlatformBlockPolicy.SharedPrefix}) AND held."Until" > EXCLUDED."Until" THEN held."Reason" ELSE EXCLUDED."Reason" END
            """, cancellationToken);
    }

    // A new job that is leased by its caller from the first moment (ARC-007: the panel's own connection test): the row, its first
    // attempt and its "started" event go into the caller's save as one unit, so there is no instant at which the job is queued
    // and runnable for a worker (the insert would wake the lanes at once, and the caller's own lease could lose the race). The
    // caller completes it with the returned token; if the caller dies, the lease runs out and the reaper hands the job back.
    // Nothing is saved here, and the general lease query is not involved.
    public LeasedJob AddLeased(IntegrationJobRequest request, TimeSpan leaseDuration)
    {
        var now = timeProvider.GetUtcNow();
        var job = IntegrationJobFactory.New(request);
        var token = TokenHasher.NewToken();
        JobStateMachine.MoveTo(job, JobStatus.Leased);
        job.LeaseTokenHash = hasher.Hash(token);
        job.LeaseExpiresAt = now.Add(leaseDuration);
        job.HeartbeatAt = now;
        job.StartedAt = now;
        job.AttemptCount = 1;
        db.IntegrationJobs.Add(job);
        db.JobAttempts.Add(new JobAttempt { Id = Guid.NewGuid(), TenantId = job.TenantId, JobId = job.Id, AttemptNumber = 1, StartedAt = now, EligibleAt = now });
        AddOutboxEvent(job, now);
        return new LeasedJob(job.Id, job.TenantId, job.ConnectionId, job.JobType, job.PayloadJson, job.CorrelationId, token, TimeSpan.Zero, job.Priority, BusyLockGroupOf(job), now, job.TriggerType);
    }

    public async Task<bool> ReleaseAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken)
    {
        var job = await JobStateMachine.JobOf(db, tenantId, jobId).SingleOrDefaultAsync(cancellationToken);
        if (job is null || job.Status != JobStatus.Leased || job.LeaseTokenHash is null || !hasher.Verify(leaseToken, job.LeaseTokenHash)) return false;
        var now = timeProvider.GetUtcNow();
        if (job.LeaseExpiresAt <= now) return false;
        return await TenantGate.IsClosedAsync(db, tenantId, cancellationToken)
            ? await ClosedTenantJobs.PutBackAsync(db, job, now, cancellationToken)
            : await ClosedTenantJobs.PutBackAsync(db, job, "WORKER_SHUTDOWN", "Sunucu yeniden başlatıldı; işlem sıraya geri alındı ve kendiliğinden devam edecek.", now, cancellationToken);
    }

    // Queue phase 3: the worker hands the job back before its run started (nothing was sent, no lock was taken), because a quota
    // bucket it uses would keep it waiting in its slot. The attempt is refunded like a shutdown release (its row dropped, the
    // count given back, no retry backoff, nothing recorded as a failure), but unlike it the job keeps its AvailableAt (its place
    // in the queue: the worker's park, JobQuotaPark, holds it until its token is expected) and its last error. A first lease's
    // start is undone too, so the job's StartedAt and its "started" event come with the run that really starts it.
    public Task<bool> ParkForQuotaAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken) =>
        ParkAsync(tenantId, jobId, leaseToken, null, cancellationToken);

    // Second worker A3 (more than one worker copy): the park's end is recorded in integration.job_quota_parks in the hand-back's
    // own transaction, so every copy's lease keeps off the job (JobQuotaPark.Shared). The same statement deletes the parks that
    // have ended (the table holds the running ones and the last few). A moment already past records nothing.
    public Task<bool> ParkForQuotaAsync(Guid tenantId, Guid jobId, string leaseToken, DateTimeOffset parkedUntil, CancellationToken cancellationToken) =>
        ParkAsync(tenantId, jobId, leaseToken, parkedUntil.ToUniversalTime(), cancellationToken);

    private async Task<bool> ParkAsync(Guid tenantId, Guid jobId, string leaseToken, DateTimeOffset? parkedUntil, CancellationToken cancellationToken)
    {
        var job = await JobStateMachine.JobOf(db, tenantId, jobId).SingleOrDefaultAsync(cancellationToken);
        if (job is null || job.Status != JobStatus.Leased || job.LeaseTokenHash is null || !hasher.Verify(leaseToken, job.LeaseTokenHash)) return false;
        var now = timeProvider.GetUtcNow();
        if (job.LeaseExpiresAt <= now) return false;
        var attempt = await AttemptOf(db, tenantId, jobId, job.AttemptCount).SingleOrDefaultAsync(cancellationToken);
        // Queue phase 4: a run marked for shutdown hand-over has run (it writes); it is never parked, so its attempt row and its
        // mark stay for the reaper. (A parked job has no lease left, so it can never be marked either.)
        if (HandedOver(attempt)) return false;
        if (attempt is not null)
        {
            if (job.AttemptCount == 1 && job.StartedAt == attempt.StartedAt) job.StartedAt = null;
            db.JobAttempts.Remove(attempt);
        }
        job.AttemptCount = Math.Max(0, job.AttemptCount - 1);
        JobStateMachine.MoveTo(job, ParkedStatus(job.LastErrorCode));
        JobStateMachine.ClearLease(job);
        job.BumpVersion();
        AddOutboxEvent(job, now);
        if (parkedUntil is { } until && until > now) await JobQuotaParks.SaveWithParkAsync(db, jobId, until, now, cancellationToken);
        else await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    // The error text of a finished run goes into the job, its attempt and what is derived from them (the failure alerts, the job
    // screens). An adapter's refusal can quote what it was sent, so the connection's saved keys (and every form they come back in,
    // InlineRunSecrets) are masked here, the one place every completion passes (the worker's, the inline runners'); see JobErrorMask.
    private async Task<JobExecutionResult> MaskedAsync(IntegrationJob job, JobExecutionResult result, CancellationToken cancellationToken) =>
        string.IsNullOrEmpty(result.ErrorSummary) ? result : result with { ErrorSummary = await errorMask.MaskedAsync(db, job.TenantId, job.ConnectionId, result.ErrorSummary, cancellationToken) };

    // Review of 28 Nov: a parked job is waiting, never shown as failing. A job with no error behind it (it came from PENDING, or
    // from a finished slice) goes back to PENDING: the panel's retry count, the Genel Bakış matrix and "Yeniden Denenecek" read
    // RETRY_SCHEDULED as a problem. A job retried after a real error keeps RETRY_SCHEDULED and its error, as it was leased.
    internal static JobStatus ParkedStatus(string? lastErrorCode) => lastErrorCode is null ? JobStatus.Pending : JobStatus.RetryScheduled;

    public async Task<bool> CompleteAsync(Guid jobId, string leaseToken, JobExecutionResult result, CancellationToken cancellationToken, JobAttemptRun? run = null)
    {
        var job = await db.IntegrationJobs.SingleOrDefaultAsync(x => x.Id == jobId, cancellationToken);
        if (job is null || job.Status != JobStatus.Leased || job.LeaseTokenHash is null || !hasher.Verify(leaseToken, job.LeaseTokenHash)) return false;
        var now = timeProvider.GetUtcNow();
        if (job.LeaseExpiresAt <= now) return false;
        if (await ClosedTenantJobs.WasHeldBackAsync(db, job, result, cancellationToken)) return await ClosedTenantJobs.PutBackAsync(db, job, now, cancellationToken);
        result = await MaskedAsync(job, result, cancellationToken);
        // Consecutive write conflicts are counted on the job: only the first few version conflicts go without an
        // attempt, and a duplicate insert that keeps coming back goes to review.
        (result, job.ConflictCount) = MarketplaceHub.Infrastructure.Jobs.JobConflictPolicy.Apply(result, job.ConflictCount);
        if (result.BackOffConnection && job.ConnectionId is { } backoffConnectionId)
            await RecordConnectionBackoffAsync(backoffConnectionId, LockGroupOf(job), now, result, cancellationToken);

        // A deferred job never ran, so its attempt is refunded. Jobs deferred for over a day fall
        // back to normal attempt accounting so a permanently busy lock cannot loop forever. A finished
        // slice of a long job (Continue) is progress, not waiting: a large import or a 90-day
        // reconciliation may take more than a day of slices and must not die of its age.
        if (RefundsAttempt(result, AllowanceAge(job, now)))
        {
            var deferredAttempt = await db.JobAttempts.SingleOrDefaultAsync(x => x.JobId == jobId && x.AttemptNumber == job.AttemptCount, cancellationToken);
            if (deferredAttempt is not null) db.JobAttempts.Remove(deferredAttempt);
            job.AttemptCount = Math.Max(0, job.AttemptCount - 1);
            JobStateMachine.MoveTo(job, JobStatus.RetryScheduled);
            var requested = result.RetryAfter is { } delay && delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(30);
            job.AvailableAt = now.Add(result.Continues ? requested : DeferralDelay(requested, job.Id, job.Version));
            job.LastErrorCode = result.ErrorCode;
            job.LastErrorSummary = result.ErrorSummary;
            job.LeaseTokenHash = null;
            job.LeaseExpiresAt = null;
            job.HeartbeatAt = null;
            job.BumpVersion();
            AddOutboxEvent(job, now);
            await db.SaveChangesAsync(cancellationToken);
            await PlatformBlocks.SpreadAsync(db, quotas, job, result, now, logger);
            return true;
        }

        var kind = result.Kind;
        // A waiting check (the marketplace is still processing what it accepted) is not a failed try: while the job is
        // young it gives the attempt back by raising the limit, so a long batch or approval is not killed by its own
        // polls. Its attempt row stays, as the record of the check.
        var waiting = JobWaitingPolicy.IsWaiting(result);
        if (waiting && AllowanceAge(job, now) < JobWaitingPolicy.FreeWaitingWindow(job.JobType))
        {
            job.MaxAttempts++;
            job.WaitingChecks++;
        }
        if (kind == JobCompletionKind.Retry && job.AttemptCount >= job.MaxAttempts) kind = JobCompletionKind.Dead;
        JobStateMachine.MoveTo(job, kind switch
        {
            JobCompletionKind.Succeeded => JobStatus.Succeeded,
            JobCompletionKind.Retry => JobStatus.RetryScheduled,
            JobCompletionKind.Blocked when CancelsWhenSuperseded(result.ErrorCode) => JobStatus.Cancelled,
            JobCompletionKind.Blocked => JobStatus.Blocked,
            JobCompletionKind.ManualReview => JobStatus.ManualReview,
            _ => JobStatus.Dead
        });
        job.CompletedAt = kind == JobCompletionKind.Retry ? null : now;
        job.AvailableAt = kind == JobCompletionKind.Retry
            ? now.Add(waiting ? WaitingRetryDelay(job, result) : EffectiveRetryDelay(job, result))
            : job.AvailableAt;
        job.LastErrorCode = result.ErrorCode;
        job.LastErrorSummary = result.ErrorSummary;
        job.LeaseTokenHash = null;
        job.LeaseExpiresAt = null;
        job.HeartbeatAt = null;
        job.BumpVersion();

        var attempt = await db.JobAttempts.SingleAsync(x => x.JobId == jobId && x.AttemptNumber == job.AttemptCount, cancellationToken);
        attempt.CompletedAt = now;
        attempt.Succeeded = kind == JobCompletionKind.Succeeded;
        attempt.ErrorCode = kind == JobCompletionKind.Dead && result.Kind == JobCompletionKind.Retry
            ? result.ErrorCode ?? "MAX_ATTEMPTS_EXHAUSTED"
            : result.ErrorCode;
        attempt.ErrorSummary = result.ErrorSummary;
        // Queue phase 0: the run's rate-limit token waits, written with the completion (null when the caller measured none).
        if (run is not null)
        {
            attempt.QuotaWaitMs = run.QuotaWaitMs;
            attempt.QuotaWaits = run.QuotaWaits;
        }
        if (kind == JobCompletionKind.Dead && result.Kind == JobCompletionKind.Retry)
        {
            job.LastErrorCode = attempt.ErrorCode;
            job.LastErrorSummary ??= "Maksimum otomatik deneme sayısına ulaşıldı.";
        }

        AddOutboxEvent(job, now);
        await db.SaveChangesAsync(cancellationToken);
        await PlatformBlocks.SpreadAsync(db, quotas, job, result, now, logger);
        return true;
    }

    // Jobs deferred at the same instant (simultaneous webhooks of one package losing the same lock) used to wake at
    // the same instant and collide again, one getting through per round (audit 2026-10-24 Q1). A deferral is spread
    // over up to 30 % more than asked, at least 3 s and at most 5 minutes more, never less: a quota or Retry-After
    // wait is a minimum. The spread comes from a hash of the job id and its version, which changes with every lease,
    // so the same jobs do not keep landing in the same order. A slice of a long job keeps its own short pause.
    // A product update, archive or approval check that stopped before any call because a newer job of the same product
    // carries a newer payload ends cancelled, not blocked: the newer job is the product's work and its result, nothing is
    // left for anyone to settle (scan 23 Nov 2026: seven PRODUCT_UPDATE jobs of 14 Nov stayed BLOCKED). The code stays on
    // the job, so the panel still says the newer update replaced it. The same goes for a price/stock send whose values moved
    // before its request (07-3): the send of the new values is the variant's.
    internal static readonly IReadOnlySet<string> SupersededStopCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "PRODUCT_UPDATE_SUPERSEDED", "PRODUCT_ARCHIVE_SUPERSEDED", "PRODUCT_APPROVAL_SUPERSEDED", "PRICE_INVENTORY_SUPERSEDED"
    };

    internal static bool CancelsWhenSuperseded(string? errorCode) => errorCode is not null && SupersededStopCodes.Contains(errorCode);

    internal static TimeSpan DeferralDelay(TimeSpan requested, Guid jobId, long version)
    {
        var spread = TimeSpan.FromTicks(requested.Ticks * 3 / 10);
        if (spread < MinimumDeferralSpread) spread = MinimumDeferralSpread;
        if (spread > MaximumDeferralSpread) spread = MaximumDeferralSpread;
        var hash = 2166136261u;
        foreach (var value in jobId.ToByteArray()) hash = (hash ^ value) * 16777619u;
        foreach (var value in BitConverter.GetBytes(version)) hash = (hash ^ value) * 16777619u;
        return requested + TimeSpan.FromTicks(spread.Ticks * (hash % 1001) / 1000);
    }

    private static readonly TimeSpan MinimumDeferralSpread = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaximumDeferralSpread = TimeSpan.FromMinutes(5);

    // The age the deferral and waiting allowances are measured by: since the job was created, or since an operator
    // last retried it by hand, whichever is later.
    internal static TimeSpan AllowanceAge(IntegrationJob job, DateTimeOffset now) =>
        now - (job.RetriedAt is { } retried && retried > job.CreatedAt ? retried : job.CreatedAt);

    internal static bool RefundsAttempt(JobExecutionResult result, TimeSpan jobAge) =>
        result.Kind == JobCompletionKind.Retry && result.RefundAttempt && (result.Continues || jobAge < MaximumDeferralAge);

    // A waiting check runs again when its processor asked, not on the failure backoff (which grew a 15-second batch
    // poll to minutes after three checks). An approval check keeps its own cadence below; every other wait slows down
    // only after a few checks (JobWaitingPolicy.Delay), and never waits longer than an hour.
    internal static TimeSpan WaitingRetryDelay(IntegrationJob job, JobExecutionResult result)
    {
        if (job.JobType == MarketplaceJobTypes.ProductApprovalReconcile || job.JobType is InvoicingJobTypes.MarketplaceDelivery or InvoicingJobTypes.ManualOrderInvoiceDelivery)
            return EffectiveRetryDelay(job, result);
        var delay = JobWaitingPolicy.Delay(result.RetryAfter, job.WaitingChecks);
        return delay > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : delay;
    }

    internal static TimeSpan EffectiveRetryDelay(IntegrationJob job, JobExecutionResult result)
    {
        var requested = result.RetryAfter;
        if (job.JobType is InvoicingJobTypes.MarketplaceDelivery or InvoicingJobTypes.ManualOrderInvoiceDelivery)
            return InvoiceDeliveryRetryPolicy.DelayAfterAttempt(Math.Max(1, job.AttemptCount), requested);

        // Product approval is a bounded, read-only reconciliation poll. Its processor
        // asks for its own backoff (five minutes, then 15, hourly and six-hourly, see
        // ProductApprovalReconciliationPolicy.PendingRecheckDelay); applying the generic terminal one-hour
        // backoff would prevent the seven-day acceptance window from being observed.
        // Provider/network retries still follow the generic policy and Retry-After.
        if (job.JobType == MarketplaceJobTypes.ProductApprovalReconcile
            && string.Equals(result.ErrorCode, "PRODUCT_APPROVAL_PENDING", StringComparison.Ordinal)
            && requested.HasValue
            && requested.Value > TimeSpan.Zero)
            // Approvals usually land within minutes, so poll every minute for the first
            // attempts and fall back to the processor's slower cadence afterwards.
            return job.AttemptCount < 10 && requested.Value > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : requested.Value;

        var policyDelay = JobRetryPolicy.DelayAfterAttempt(Math.Max(1, job.AttemptCount), job.Id);
        if (requested is null || requested <= TimeSpan.Zero) return policyDelay;
        // Hepsiburada's own waits (ProductApprovalReconciliationPolicy.HepsiburadaRecheckDelay) are not cut to an hour: a product that waits for days
        // would be asked for every hour.
        var bounded = requested > TimeSpan.FromHours(1) && !ProductApprovalReconciliationPolicy.IsHepsiburadaWait(result.ErrorCode) ? TimeSpan.FromHours(1) : requested.Value;
        return bounded > policyDelay ? bounded : policyDelay;
    }

    public async Task<bool> HeartbeatAsync(Guid tenantId, Guid jobId, string leaseToken, TimeSpan extension, CancellationToken cancellationToken)
    {
        if (extension <= TimeSpan.Zero || extension > TimeSpan.FromMinutes(5)) return false;
        var job = await JobStateMachine.JobOf(db, tenantId, jobId).SingleOrDefaultAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (job is null || job.Status != JobStatus.Leased || job.LeaseTokenHash is null || job.LeaseExpiresAt <= now || !hasher.Verify(leaseToken, job.LeaseTokenHash)) return false;
        // Queue phase 4: a run marked for shutdown hand-over keeps its cut lease whatever the caller does: the renewal is not
        // applied. It still answers true (the lease is this run's and still valid): false would make the worker cancel a write
        // that may be in flight, which the hand-over exists to avoid.
        var attempt = await AttemptOf(db, tenantId, jobId, job.AttemptCount).SingleOrDefaultAsync(cancellationToken);
        if (HandedOver(attempt)) return true;
        var stopped = await ClosedTenantJobs.StopsAsync(db, job, attempt, cancellationToken);
        if (!stopped) { job.HeartbeatAt = now; job.LeaseExpiresAt = now.Add(extension); }
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return !stopped;
        }
        catch (DbUpdateConcurrencyException)
        {
            // An operator may have cancelled the job while this heartbeat was in flight.
            // Treat the stale lease as lost so the worker cancels its local execution.
            return false;
        }
    }

    // Queue phase 4 (ShutdownHandover): a write still running near the shutdown deadline is marked under its lease token; its
    // lease is cut to what the process can still live. The job keeps running and may still complete with the same token.
    public async Task<bool> MarkShutdownHandoverAsync(Guid tenantId, Guid jobId, string leaseToken, TimeSpan remainingLease, CancellationToken cancellationToken)
    {
        if (remainingLease <= TimeSpan.Zero || remainingLease > JobRetryPolicy.DefaultLeaseDuration) return false;
        var job = await JobStateMachine.JobOf(db, tenantId, jobId).SingleOrDefaultAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (job is null || job.Status != JobStatus.Leased || job.LeaseTokenHash is null || job.LeaseExpiresAt <= now || !hasher.Verify(leaseToken, job.LeaseTokenHash)) return false;
        // The mark is on this run's attempt row, never on the job: a later run of the same job that dies another way (a crash)
        // is a plain expired lease again. A completion of this run overwrites the attempt's code with its own outcome.
        var attempt = await AttemptOf(db, tenantId, jobId, job.AttemptCount).SingleOrDefaultAsync(cancellationToken);
        if (attempt is null || attempt.CompletedAt is not null) return false;
        attempt.ErrorCode = MarketplaceHub.Infrastructure.Jobs.ShutdownHandover.Code;
        attempt.ErrorSummary = MarketplaceHub.Infrastructure.Jobs.ShutdownHandover.Summary;
        if (job.LeaseExpiresAt > now.Add(remainingLease)) job.LeaseExpiresAt = now.Add(remainingLease);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    // A handed-over run whose process ended before it finished: re-queued at once, its attempt not counted (the limit is raised
    // so the attempt row stays as the record of the interrupted run). Its effect records are left as they are.
    internal static bool HandedOver(JobAttempt? attempt) =>
        attempt is { CompletedAt: null } && attempt.ErrorCode == MarketplaceHub.Infrastructure.Jobs.ShutdownHandover.Code;

    public async Task<int> ReapExpiredAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var hasReapableJobs = await db.IntegrationJobs.AcrossTenants("IntegrationJob@JobLeaseService.ReapExpiredAsync").AsNoTracking().AnyAsync(x =>
            x.Status == JobStatus.Leased && x.LeaseExpiresAt < now
            || (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled) && x.AttemptCount >= x.MaxAttempts,
            cancellationToken);
        if (!hasReapableJobs) return 0;

        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        // Both sets are locked as they are read, so an operator cancelling one of them waits for this pass
        // instead of racing it. The two sets are still saved separately and a row that conflicts anyway is
        // left out on its own: one row can no longer cancel the recovery of every other expired lease.
        var exhausted = await db.IntegrationJobs
            .FromSqlInterpolated($"SELECT * FROM integration.jobs WHERE \"Status\" IN ('PENDING', 'RETRY_SCHEDULED') AND \"AttemptCount\" >= \"MaxAttempts\" FOR UPDATE SKIP LOCKED")
            .AcrossTenants("IntegrationJob@JobLeaseService.ReapExpiredAsync").ToListAsync(cancellationToken);
        var changes = new List<(IntegrationJob Job, IntegrationOutboxEvent Event, JobAttempt? Attempt)>();
        foreach (var job in exhausted)
        {
            JobStateMachine.MoveTo(job, JobStatus.Dead);
            job.CompletedAt = now;
            job.LastErrorCode ??= "MAX_ATTEMPTS_EXHAUSTED";
            job.BumpVersion();
            changes.Add((job, AddOutboxEvent(job, now), null));
        }
        var reaped = await SaveReapedAsync(changes, cancellationToken);

        var expired = await db.IntegrationJobs
            .FromSqlInterpolated($"SELECT * FROM integration.jobs WHERE \"Status\" = 'LEASED' AND \"LeaseExpiresAt\" < {now} ORDER BY \"LeaseExpiresAt\" ASC FOR UPDATE SKIP LOCKED")
            .AcrossTenants("IntegrationJob@JobLeaseService.ReapExpiredAsync").ToListAsync(cancellationToken);
        changes.Clear();
        var closedTenants = await ClosedTenantJobs.ClosedAmongAsync(db, expired, cancellationToken);
        var retiring = new List<UnreapableLease>();
        foreach (var job in expired)
        {
            // Read before the state change, which may bump the version before it throws.
            var (version, attemptNumber) = (job.Version, job.AttemptCount);
            var attempt = await db.JobAttempts.AcrossTenants("JobAttempt@JobLeaseService.ReapExpiredAsync").SingleOrDefaultAsync(x => x.JobId == job.Id && x.AttemptNumber == job.AttemptCount, cancellationToken);
            // At most MaximumHandovers free hand-overs per job (this one included); beyond that a plain expired lease below.
            var freeHandover = HandedOver(attempt)
                && await db.JobAttempts.AcrossTenants("JobAttempt@JobLeaseService.ReapExpiredAsync").CountAsync(x => x.JobId == job.Id && x.ErrorCode == MarketplaceHub.Infrastructure.Jobs.ShutdownHandover.Code,
                    cancellationToken) <= MarketplaceHub.Infrastructure.Jobs.ShutdownHandover.MaximumHandovers;
            // CI of 12 Dec 2026: one row whose state change threw rolled back the whole pass, and threw again on every later pass.
            // The block below only changes tracked entities and adds the outbox event last (no database call), so a row that
            // throws is detached with whatever it changed and stays leased for the next pass; the transaction and the other
            // rows are untouched. A database error still ends the pass (it aborts the transaction). The skipped row stays visible
            // as a stale lease on /health/queues (JobQueueHealthCheck, staleLeases: Degraded); its error is logged at most hourly.
            // Skipped on MaximumSkippedReaps passes in a row, it is retired as dead after the pass's commit (RetireUnreapableAsync).
            var tenantClosed = ClosedTenantJobs.GoesBackFree(job, attempt, closedTenants);
            try
            {
                if (freeHandover || tenantClosed)
                {
                    attempt!.CompletedAt = now; attempt.Succeeded = false;
                    (job.LastErrorCode, job.LastErrorSummary) = tenantClosed ? (TenantGate.ClosedCode, TenantGate.ClosedSummary)
                        : (MarketplaceHub.Infrastructure.Jobs.ShutdownHandover.Code, MarketplaceHub.Infrastructure.Jobs.ShutdownHandover.Summary);
                    job.MaxAttempts++;
                    job.LeaseTokenHash = null; job.LeaseExpiresAt = null; job.HeartbeatAt = null; job.BumpVersion();
                    JobStateMachine.MoveTo(job, JobStatus.RetryScheduled);
                    job.AvailableAt = now;
                    changes.Add((job, AddOutboxEvent(job, now), attempt));
                    SkippedReaps.TryRemove(job.Id, out _);
                    continue;
                }
                if (attempt is not null && attempt.CompletedAt is null) { attempt.CompletedAt = now; attempt.Succeeded = false; attempt.ErrorCode = "LEASE_EXPIRED"; }
                job.LastErrorCode = "LEASE_EXPIRED"; job.LeaseTokenHash = null; job.LeaseExpiresAt = null; job.HeartbeatAt = null; job.BumpVersion();
                if (job.AttemptCount >= job.MaxAttempts) { JobStateMachine.MoveTo(job, JobStatus.Dead); job.CompletedAt = now; }
                // A leased row always counts its attempt; one without (a hand-written row) is delayed like a first attempt.
                else { JobStateMachine.MoveTo(job, JobStatus.RetryScheduled); job.AvailableAt = now.Add(JobRetryPolicy.DelayAfterAttempt(Math.Max(1, job.AttemptCount), job.Id)); }
                changes.Add((job, AddOutboxEvent(job, now), attempt));
                SkippedReaps.TryRemove(job.Id, out _);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                db.Entry(job).State = EntityState.Detached;
                if (attempt is not null) db.Entry(attempt).State = EntityState.Detached;
                if (CountSkippedReap(job.Id) >= MaximumSkippedReaps) retiring.Add(new(job.Id, job.TenantId, version, attemptNumber, exception));
                else if (ShouldLogSkippedLease(job.Id, now))
                    logger?.LogError(exception, "Expired lease of job {JobId} was not reaped; it stays leased for the next pass", job.Id);
            }
        }
        reaped += await SaveReapedAsync(changes, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        // After the commit, in a transaction of its own: a failing retirement never takes back the reaps of the pass.
        return reaped + await RetireUnreapableAsync(retiring, now, cancellationToken);
    }

    // A row skipped on MaximumSkippedReaps passes in a row (three, as the shutdown hand-overs and the bell's failing reads) would
    // otherwise stay leased for ever: selected and skipped on every pass, never run, never counted as failed, and still an open
    // job of its connection to the scheduler (ScheduledJobProducer reads LEASED as active), so its flow is not queued again. It
    // is retired here as Dead with ReapFailedCode, the reaper's own terminal state for a lease it gives up (as an expired lease
    // out of attempts), and never run again: no retry time, no attempt spent, its effect records left as they are. The panel's
    // failure rule lists it (OpenJobFailures), so the issue sync opens its JOB_FAILED record and the bell rings; the owner can
    // retry it from İşlem Takibi. The state change that threw is not used: the job and its open attempt are written by plain
    // updates (JobStateMachine.RetireLeasedAsync), only while the job is still leased at the version the pass read.
    // It runs after the pass's own commit, in a transaction of its own: an error here rolls back the retirements only (logged),
    // never the pass's reaps, and the rows keep their count, so the next pass that skips them tries again. A row another writer
    // changed meanwhile (no row updated) is left as it is and keeps its count: the next pass looks at it afresh (reaped, its count
    // goes; skipped again, it is retired). A count goes only with a saved retirement. It is this process's (a restart resets it),
    // and one process counts: the reaper is a scheduler leader loop (Worker.SchedulerLoops), so with two worker copies the passes
    // are not split between two counts (a change of leader starts the counts again, as a restart does).
    internal async Task<int> RetireUnreapableAsync(IReadOnlyList<UnreapableLease> retiring, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (retiring.Count == 0) return 0;
        var retired = new List<UnreapableLease>();
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
            foreach (var lease in retiring)
            {
                using var part = db.ServeTenant(lease.TenantId);
                if (await JobStateMachine.RetireLeasedAsync(db, lease.TenantId, lease.Id, lease.Version, now, ReapFailedCode, ReapFailedSummary, cancellationToken) == 0) continue;
                await db.JobAttempts
                    .Where(x => x.TenantId == lease.TenantId && x.JobId == lease.Id && x.AttemptNumber == lease.AttemptNumber && x.CompletedAt == null)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.CompletedAt, now)
                        .SetProperty(x => x.Succeeded, false)
                        .SetProperty(x => x.ErrorCode, ReapFailedCode)
                        .SetProperty(x => x.ErrorSummary, ReapFailedSummary), cancellationToken);
                retired.Add(lease);
                // The job screens' event, from the row as saved; the job is retired without it if even that cannot be built.
                var saved = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == lease.TenantId && x.Id == lease.Id, cancellationToken);
                try
                {
                    AddOutboxEvent(saved, now);
                }
                // Building the event serializes a few plain fields and adds a row to the context.
                catch (Exception eventException) when (DatabaseFaults.IsStoreFault(eventException) || eventException is System.Text.Json.JsonException or NotSupportedException)
                {
                    logger?.LogError(eventException, "The jobs event of retired job {JobId} could not be built", lease.Id);
                }
            }
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception))
        {
            db.ChangeTracker.Clear();
            // The reaper runs every 30 seconds: the first failure is logged at once, then at most once an hour (the skipped rows' limit).
            if (ShouldLogSkippedLease(RetireFailureLogKey, now))
                logger?.LogError(exception, "Retiring {Count} unreapable leases failed; the next pass tries again", retiring.Count);
            return 0;
        }
        foreach (var lease in retired)
        {
            SkippedReaps.TryRemove(lease.Id, out _);
            logger?.LogError(lease.Exception, "Expired lease of job {JobId} could not be reaped on {Passes} passes in a row; the job is retired as dead ({Code}) and not run again",
                lease.Id, MaximumSkippedReaps, ReapFailedCode);
        }
        return retired.Count;
    }

    // One run's attempt row of a job, named by the job's tenant as well as its id (the lease writes; ARC-011).
    internal static IQueryable<JobAttempt> AttemptOf(AppDbContext db, Guid tenantId, Guid jobId, int attemptNumber) =>
        db.JobAttempts.Where(x => x.TenantId == tenantId && x.JobId == jobId && x.AttemptNumber == attemptNumber);

    internal readonly record struct UnreapableLease(Guid Id, Guid TenantId, long Version, int AttemptNumber, Exception Exception);

    internal const string ReapFailedSummary = "Süresi dolan kirası art arda geri alınamadığı için iş yeniden çalıştırılmadan durduruldu. "
        + "Pazaryerine yazan bir işse sonucunu pazaryerinde kontrol edin; gerekirse İşlem Takibi'nden yeniden başlatın.";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> SkippedReaps = new();

    // Counts one more skip of the row and returns the count. Bounded as the log entries are: past SkippedLeaseLogCapacity rows
    // the counts start again (more than that many unreapable rows at once is a broken reaper, which the pass's log shows).
    internal static int CountSkippedReap(Guid jobId)
    {
        if (SkippedReaps.Count >= SkippedLeaseLogCapacity && !SkippedReaps.ContainsKey(jobId)) SkippedReaps.Clear();
        return SkippedReaps.AddOrUpdate(jobId, 1, (_, count) => count + 1);
    }

    internal static int SkippedReapCount(Guid jobId) => SkippedReaps.GetValueOrDefault(jobId);

    // Tests only: the counts and log marks are per process, so a test that runs the reaper on a clock past every lease starts
    // and ends with none of another test's in them.
    internal static void ForgetSkippedReapsForTests()
    {
        SkippedReaps.Clear();
        SkippedLeaseLoggedAt.Clear();
    }

    // A row the reaper skips on this many passes in a row is retired (RetireUnreapableAsync).
    public const int MaximumSkippedReaps = 3;
    public const string ReapFailedCode = "LEASE_REAP_FAILED";

    // The reaper runs every 30 seconds in every worker process; a row it cannot reap is logged once an hour per process, not
    // every pass. Bounded: past SkippedLeaseLogCapacity ids the entries older than the interval go, and if none do, all go.
    internal static readonly TimeSpan SkippedLeaseLogInterval = TimeSpan.FromHours(1);
    private const int SkippedLeaseLogCapacity = 256;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTimeOffset> SkippedLeaseLoggedAt = new();

    // The log mark of the retirement failure (RetireUnreapableAsync) shares the table: no job has the empty id.
    private static readonly Guid RetireFailureLogKey = Guid.Empty;

    internal static bool ShouldLogSkippedLease(Guid jobId, DateTimeOffset now)
    {
        if (SkippedLeaseLoggedAt.TryGetValue(jobId, out var last) && now >= last && now - last < SkippedLeaseLogInterval) return false;
        if (SkippedLeaseLoggedAt.Count >= SkippedLeaseLogCapacity)
        {
            foreach (var entry in SkippedLeaseLoggedAt)
                if (now < entry.Value || now - entry.Value >= SkippedLeaseLogInterval) SkippedLeaseLoggedAt.TryRemove(entry);
            if (SkippedLeaseLoggedAt.Count >= SkippedLeaseLogCapacity) SkippedLeaseLoggedAt.Clear();
        }
        SkippedLeaseLoggedAt[jobId] = now;
        return true;
    }

    // Saves one reaper set. A row another writer changed meanwhile (concurrency token) is dropped together
    // with its outbox event and attempt update, and the rest is saved again; the next pass looks at it afresh.
    private async Task<int> SaveReapedAsync(List<(IntegrationJob Job, IntegrationOutboxEvent Event, JobAttempt? Attempt)> changes, CancellationToken cancellationToken)
    {
        while (changes.Count > 0)
        {
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return changes.Count;
            }
            catch (DbUpdateConcurrencyException exception)
            {
                var conflicting = exception.Entries.Select(entry => entry.Entity).OfType<IntegrationJob>().ToHashSet();
                if (conflicting.Count == 0) throw;
                foreach (var change in changes.Where(change => conflicting.Contains(change.Job)).ToArray())
                {
                    db.Entry(change.Job).State = EntityState.Detached;
                    db.Entry(change.Event).State = EntityState.Detached;
                    if (change.Attempt is not null) db.Entry(change.Attempt).State = EntityState.Detached;
                    changes.Remove(change);
                }
            }
        }
        return 0;
    }

    internal const string JobEventResource = JobStateMachine.JobEventResource;

    private IntegrationOutboxEvent AddOutboxEvent(IntegrationJob job, DateTimeOffset now) => JobStateMachine.Publish(db, job, now);

    // The "jobs" event for a job's state change (JobStateMachine.NewJobEvent), kept here for the writers that name it.
    internal static IntegrationOutboxEvent NewJobEvent(IntegrationJob job, DateTimeOffset now) => JobStateMachine.NewJobEvent(job, now);
}
