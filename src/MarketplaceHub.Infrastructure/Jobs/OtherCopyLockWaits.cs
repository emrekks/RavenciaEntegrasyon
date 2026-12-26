using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Jobs;

// 07-4, measurement only: JobWaitLedger knows the runs of its own process, so with two worker copies the time a job waited for its
// connection's earlier job on the other copy was written as "no free slot". The runs of every copy are in the database
// (job_attempts): what they held the job's lock group for moves from the attempt's slot figure to its lock figure. Never more than
// the slot figure: under-stated, never over-stated.
// A run handed back (a slice of a long job, a deferral, a park for quota) leaves no attempt row, only its "jobs" event: when it began is
// not known, so the wait up to its end is neither lock nor slot, and the slot figure keeps at most what came after it. The same goes
// for this job's own park on another copy: that wait is not slot before the park's end (all of it when the end is no longer kept). What
// leaves the slot figure this way is in no figure: the panel shows it as "Nedeni bilinmeyen". A hand-back this copy's ledger saw is known.
// A run's group is read the way the lease reads it: the stored one, else its type's (almost no job stores one; until 26 Dec 2026
// only the stored one was compared, so this moved nothing on live).
public static class OtherCopyLockWaits
{
    // A shorter wait is left as it is; it does not move the panel's figures.
    public static readonly TimeSpan MinimumWait = TimeSpan.FromSeconds(1);

    // How far back a run that held the group during the wait may have started (longer than any job may run).
    private static readonly TimeSpan LongestRun = TimeSpan.FromHours(2);

    public static bool Concerns(LeasedJob job) => job is { ConnectionId: not null, LockGroup.Length: > 0, EligibleAt: not null } && job.QueueWait >= MinimumWait;

    // The hand-back's event is written a moment before the ledger's own end of the same run, or after its park's.
    private static readonly TimeSpan SameHandBack = TimeSpan.FromSeconds(5);

    public static async Task<int> ApplyAsync(AppDbContext db, LeasedJob job, IReadOnlyList<JobWaitLedger.Span> knownHolds, CancellationToken cancellationToken)
    {
        if (!Concerns(job)) return 0;
        var from = job.EligibleAt!.Value.ToUniversalTime();
        var to = from + job.QueueWait!.Value;
        var earliest = from - LongestRun;
        var knownFrom = knownHolds.Select(span => span.From.ToUniversalTime()).ToArray();
        var knownTo = knownHolds.Select(span => span.To.ToUniversalTime() + SameHandBack).ToArray();
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH held AS (
                SELECT range_agg(tstzrange(greatest(run."StartedAt", {from}), least(run."CompletedAt", {to}))) AS spans
                FROM integration.job_attempts run
                JOIN integration.jobs other ON other."Id" = run."JobId"
                LEFT JOIN unnest({JobLeaseService.LockGroupJobTypes}::text[], {JobLeaseService.LockGroups}::text[]) AS other_group(job_type, lock_group)
                  ON other_group.job_type = other."JobType"
                WHERE run."TenantId" = {job.TenantId} AND run."StartedAt" >= {earliest} AND run."StartedAt" < {to} AND run."CompletedAt" > {from}
                  AND other."Id" <> {job.Id} AND other."ConnectionId" = {job.ConnectionId} AND coalesce(other."LockGroup", other_group.lock_group) = {job.LockGroup}),
            handed_back AS (
                SELECT max(CASE WHEN other."Id" <> {job.Id} THEN event."CreatedAt" WHEN park."ParkedUntil" IS NULL THEN {to} ELSE least(greatest(park."ParkedUntil", event."CreatedAt"), {to}) END) AS until
                FROM integration.outbox_events event
                JOIN integration.jobs other ON other."Id" = event."AggregateId"
                LEFT JOIN unnest({JobLeaseService.LockGroupJobTypes}::text[], {JobLeaseService.LockGroups}::text[]) AS other_group(job_type, lock_group)
                  ON other_group.job_type = other."JobType"
                LEFT JOIN integration.job_quota_parks park ON park."JobId" = other."Id"
                WHERE event."TenantId" = {job.TenantId} AND event."CreatedAt" > {from} AND event."CreatedAt" <= {to}
                  AND event."ResourceType" = {JobStateMachine.JobEventResource} AND event."OperationType" <> {JobStateMachine.RetriedOperation}
                  AND event."PayloadJson"->>'status' IN ('PENDING', 'RETRY_SCHEDULED')
                  AND other."ConnectionId" = {job.ConnectionId} AND coalesce(other."LockGroup", other_group.lock_group) = {job.LockGroup}
                  -- a run that failed and waits for its retry has its attempt row, ended at the event's own moment
                  AND NOT EXISTS (SELECT 1 FROM integration.job_attempts run WHERE run."JobId" = other."Id" AND run."CompletedAt" = event."CreatedAt")
                  AND NOT EXISTS (SELECT 1 FROM unnest({knownFrom}::timestamptz[], {knownTo}::timestamptz[]) AS known(held_from, held_to) WHERE event."CreatedAt" BETWEEN known.held_from AND known.held_to)),
            busy AS (
                SELECT coalesce(sum(extract(epoch FROM upper(span) - lower(span)) * 1000), 0)::int AS ms,
                       coalesce(sum(extract(epoch FROM upper(span) - greatest(lower(span), handed_back.until)) * 1000) FILTER (WHERE upper(span) > handed_back.until), 0)::int AS later_ms
                FROM handed_back LEFT JOIN (SELECT unnest(held.spans) AS span FROM held) spans ON true),
            split AS (
                SELECT attempt."Id", greatest(0, least(attempt."WaitSlotMs", busy.ms - attempt."WaitLockMs" - known.ms)) AS lock_ms,
                       CASE WHEN handed_back.until IS NOT NULL THEN greatest(0, (extract(epoch FROM {to} - handed_back.until) * 1000)::int - busy.later_ms - known.ms) END AS slot_limit
                FROM integration.job_attempts attempt
                CROSS JOIN busy CROSS JOIN handed_back
                CROSS JOIN LATERAL (SELECT coalesce(attempt."WaitBackoffMs", 0) + coalesce(attempt."WaitQuotaHoldMs", 0) AS ms) known
                WHERE attempt."TenantId" = {job.TenantId} AND attempt."JobId" = {job.Id} AND attempt."EligibleAt" = {from} AND attempt."CompletedAt" IS NULL
                  AND attempt."WaitSlotMs" IS NOT NULL AND attempt."WaitLockMs" IS NOT NULL)
            UPDATE integration.job_attempts attempt
            SET "WaitLockMs" = attempt."WaitLockMs" + split.lock_ms, "WaitSlotMs" = least(attempt."WaitSlotMs" - split.lock_ms, split.slot_limit)
            FROM split WHERE attempt."Id" = split."Id" AND (split.lock_ms > 0 OR split.slot_limit < attempt."WaitSlotMs")
            """, cancellationToken);
    }
}
