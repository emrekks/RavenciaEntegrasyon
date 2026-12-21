using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Second worker G1 (21 Dec 2026): the dispatcher's slots counted over every worker copy (JobLaneSlots). Inside one worker the
// dispatcher counts its slots in memory (DispatcherCore); with more than one copy each copy runs its share of them
// (WorkerReplicas, rounded up), so two copies could run more than one worker did (24 where one ran 20, a lane of one slot one job
// per copy). With more than one copy JobLeaseService.TryLeaseAsync therefore also counts the jobs running in each lane from the
// database: the LEASED rows whose lease still runs, by the lane their current attempt was leased for (job_attempts.Lane, which
// the dispatcher writes on every attempt row). It reads them inside the lease's transaction after the lease lock
// (JobLeaseService.CappedLeaseLockKey), which every lease of every copy then takes: the other copy's last lease is committed
// before this one counts, so the fleet never runs more in a lane than one worker's slot rule allows. One copy: no count.
internal static class JobFleetSlots
{
    public static ValueTask<bool> HasRoomAsync(AppDbContext db, JobLaneSlots? slots, DateTimeOffset now, CancellationToken cancellationToken) =>
        slots is null ? ValueTask.FromResult(true) : CountedRoomAsync(db, slots, now, cancellationToken);

    private static async ValueTask<bool> CountedRoomAsync(AppDbContext db, JobLaneSlots slots, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var lanes = slots.Lanes.ToArray();
        var running = await db.Database.SqlQuery<LaneRunning>($"""
            SELECT attempt."Lane" AS "Lane", count(*)::int AS "Running"
            FROM integration.jobs job
            JOIN integration.job_attempts attempt ON attempt."JobId" = job."Id" AND attempt."AttemptNumber" = job."AttemptCount"
            WHERE job."Status" = 'LEASED'
              AND job."LeaseExpiresAt" > {now.ToUniversalTime()}
              AND attempt."Lane" = ANY({lanes}::text[])
            GROUP BY attempt."Lane"
            """).ToListAsync(cancellationToken);
        return slots.HasRoom(running.ToDictionary(row => row.Lane, row => row.Running, StringComparer.Ordinal));
    }

    private sealed record LaneRunning(string Lane, int Running);
}
