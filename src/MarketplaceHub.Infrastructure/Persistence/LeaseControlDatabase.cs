using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// Queue phase 4, item 3 (28 Nov 2026): a running job holds one pooled connection for its whole run (its context, which keeps
// the lock group's session advisory lock, MarketplaceSyncExecutionLock), and its heartbeat, completion and release each took a
// second one from the same pool. At full load that is two per slot (WorkerLanes.RequiredPoolSize) and a heartbeat queued
// behind the jobs' own connections could let a lease expire, so the job ran again. These three short, token-fenced writes now
// go over a small pool of their own: the jobs can no longer starve them, and the main pool needs one connection per slot.
// The lock and the lease rules are unchanged: the lock stays on the job's own connection, every write here still checks the
// lease token (JobLeaseService). Worker:Resilience:LeaseControlPool=false sends them through the main pool as before.
public sealed class LeaseControlDatabase(DbContextOptions<AppDbContext> options, TokenHasher hasher, TimeProvider timeProvider, JobErrorMask errorMask, TenantQuotas quotas, ILogger<JobLeaseService>? logger = null)
{
    // Twenty slots renew every 30 s and each write takes milliseconds; five also cover the burst of releases at a shutdown.
    internal const int MaxPoolSize = 5;
    internal const string ApplicationNameSuffix = "-lease";

    // The context has no tenant scope, so the limits its completions ask about (PlatformBlocks) are handed over beside it.
    public LeaseControl Open()
    {
        var db = new AppDbContext(options, timeProvider);
        return new LeaseControl(db, new JobLeaseService(db, hasher, timeProvider, errorMask, logger, quotas));
    }

    // Its own pool: Npgsql pools by connection string, and the size and application name (which also names these sessions in
    // pg_stat_activity) differ from the main pool's.
    internal static string ConnectionStringFor(string connection)
    {
        var builder = new Npgsql.NpgsqlConnectionStringBuilder(connection);
        builder.MaxPoolSize = MaxPoolSize;
        builder.MinPoolSize = Math.Min(builder.MinPoolSize, MaxPoolSize);
        builder.ApplicationName = (string.IsNullOrWhiteSpace(builder.ApplicationName) ? "marketplacehub" : builder.ApplicationName) + ApplicationNameSuffix;
        return builder.ConnectionString;
    }
}

// ARC-011: the context is made without a tenant scope (no job, no request), so with Database:TenantFilter:Enforce on its model carries no
// tenant filter and a lease write finds its job whatever tenant it is; each write is fenced by its own tenant condition instead (the leased
// job's tenant, given with its id: JobStateMachine.JobOf, JobLeaseService.AttemptOf).
public sealed class LeaseControl(AppDbContext db, IJobLeaseService jobs) : IAsyncDisposable
{
    public IJobLeaseService Jobs { get; } = jobs;

    internal AppDbContext Context => db;

    public ValueTask DisposeAsync() => db.DisposeAsync();
}
