using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Second worker, slice A3: the parks for quota every worker copy reads (integration.job_quota_parks, migration AddJobQuotaParks;
// not in the EF model). JobLeaseService.ParkForQuotaAsync records a park here only with more than one worker copy
// (Worker:Replicas); the lease query (JobQuotaPark.Shared) and the lane wait alarm (LaneWaitMonitor) read the running ones.
internal static class JobQuotaParks
{
    // Saves the hand-back the context holds and records the job's park, in one transaction (the caller's when it has one), so a
    // job is never handed back with its park lost. The same statement deletes the parks that have ended, never the job's own row
    // (the insert below upserts it), so the table holds the running parks and the last few.
    public static async Task SaveWithParkAsync(AppDbContext db, Guid jobId, DateTimeOffset until, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        await db.SaveChangesAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH ended AS (DELETE FROM integration.job_quota_parks WHERE "ParkedUntil" <= {now} AND "JobId" <> {jobId})
            INSERT INTO integration.job_quota_parks ("JobId", "ParkedUntil") VALUES ({jobId}, {until})
            ON CONFLICT ("JobId") DO UPDATE SET "ParkedUntil" = EXCLUDED."ParkedUntil"
            """, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }
}
