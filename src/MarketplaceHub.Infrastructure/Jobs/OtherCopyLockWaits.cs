using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Jobs;

// 07-4, measurement only: JobWaitLedger knows the runs of its own process, so with two worker copies the time a job waited for its
// connection's earlier job on the other copy was written as "no free slot". The runs of every copy are in the database
// (job_attempts): what they held the job's lock group for moves from the attempt's slot figure to its lock figure. Never more than
// the slot figure, and less when a run left no finished attempt row (handed back, or still open): under-stated, never over-stated.
// A run's group is read the way the lease reads it: the stored one, else its type's (almost no job stores one; until 26 Dec 2026
// only the stored one was compared, so this moved nothing on live).
public static class OtherCopyLockWaits
{
    // A shorter wait is left as it is; it does not move the panel's figures.
    public static readonly TimeSpan MinimumWait = TimeSpan.FromSeconds(1);

    // How far back a run that held the group during the wait may have started (longer than any job may run).
    private static readonly TimeSpan LongestRun = TimeSpan.FromHours(2);

    public static bool Concerns(LeasedJob job) => job is { ConnectionId: not null, LockGroup.Length: > 0, EligibleAt: not null } && job.QueueWait >= MinimumWait;

    public static async Task<int> ApplyAsync(AppDbContext db, LeasedJob job, CancellationToken cancellationToken)
    {
        if (!Concerns(job)) return 0;
        var from = job.EligibleAt!.Value.ToUniversalTime();
        var to = from + job.QueueWait!.Value;
        var earliest = from - LongestRun;
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH held AS (
                SELECT range_agg(tstzrange(greatest(run."StartedAt", {from}), least(run."CompletedAt", {to}))) AS spans
                FROM integration.job_attempts run
                JOIN integration.jobs other ON other."Id" = run."JobId"
                LEFT JOIN unnest({JobLeaseService.LockGroupJobTypes}::text[], {JobLeaseService.LockGroups}::text[]) AS other_group(job_type, lock_group)
                  ON other_group.job_type = other."JobType"
                WHERE run."TenantId" = {job.TenantId} AND run."StartedAt" >= {earliest} AND run."StartedAt" < {to} AND run."CompletedAt" > {from}
                  AND other."Id" <> {job.Id} AND other."ConnectionId" = {job.ConnectionId} AND coalesce(other."LockGroup", other_group.lock_group) = {job.LockGroup}),
            busy AS (SELECT sum(extract(epoch FROM upper(span) - lower(span)) * 1000)::int AS ms FROM held, unnest(held.spans) AS span),
            moved AS (
                SELECT attempt."Id", least(attempt."WaitSlotMs", busy.ms - attempt."WaitLockMs" - coalesce(attempt."WaitBackoffMs", 0) - coalesce(attempt."WaitQuotaHoldMs", 0)) AS ms
                FROM integration.job_attempts attempt, busy
                WHERE attempt."TenantId" = {job.TenantId} AND attempt."JobId" = {job.Id} AND attempt."EligibleAt" = {from} AND attempt."CompletedAt" IS NULL)
            UPDATE integration.job_attempts attempt
            SET "WaitLockMs" = attempt."WaitLockMs" + moved.ms, "WaitSlotMs" = attempt."WaitSlotMs" - moved.ms
            FROM moved WHERE attempt."Id" = moved."Id" AND moved.ms > 0
            """, cancellationToken);
    }
}
