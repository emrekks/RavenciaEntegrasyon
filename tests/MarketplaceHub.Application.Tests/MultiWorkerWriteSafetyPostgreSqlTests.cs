using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Scale plan A5 (11 Dec 2026): before a second worker replica goes live, two worker processes against one PostgreSQL. Each
// "process" has its own connection pool (its own Application Name), its own DbContexts and its own JobLeaseService; they
// share only the database and the clock. Interleavings are forced with a save interceptor that holds a lease inside its
// transaction (the row is locked FOR UPDATE, nothing committed), never with delays.
// The invoice half (a fiscal submit handed to the second worker) is in PostgreSqlInvoicingDeepAuditTests.TwoWorkers.cs, next to
// the invoice seed it reuses. Scheduler leadership (one leader of two, the other takes over) is already covered by
// SchedulerLeadershipPostgreSqlTests.TwoWorkers_OnlyOneRunsTheLoops, .WhenTheLeadersConnectionIsKilled_TheOtherWorkerTakesOverWithinSeconds
// and .TwoWorkers_OnlyTheLeaderProducesScheduledJobs_AndTheOtherTakesOverWhenItStops (the real Worker twice), so it is not repeated here.
[Collection("postgres-integration")]
public sealed class MultiWorkerWriteSafetyPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // (1) One job is never leased by both: while worker A holds the row (leased, not yet committed), worker B's lease skips it
    // at once (SKIP LOCKED: no wait, no second lease), and after A's commit the job is no longer leasable.
    [PostgreSqlFact]
    public async Task S1_AJobLockedByOneWorkersLeaseIsSkippedByTheOther_AndLeasedOnce()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("mw-s1");
        try
        {
            var jobId = await AddJobAsync(seed, seed.JobType, clock);
            var pause = new PauseBeforeLeaseCommit();
            var leaseA = Task.Run(() => LeaseAsync("a", clock, onlyJobId: jobId, interceptor: pause));
            await pause.Reached.Task.WaitAsync(Wait);

            // A holds the row lock: B neither waits for it nor takes it.
            Assert.Null(await LeaseAsync("b", clock, onlyJobId: jobId).WaitAsync(Wait));
            pause.Release.TrySetResult();
            var leasedByA = await leaseA.WaitAsync(Wait);
            Assert.NotNull(leasedByA);
            Assert.Null(await LeaseAsync("b", clock, onlyJobId: jobId));

            await using var db = fixture.CreateContext();
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
            Assert.Equal((JobStatus.Leased, 1), (job.Status, job.AttemptCount));
            Assert.Equal(1, await db.JobAttempts.CountAsync(x => x.JobId == jobId));
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // (1) The same under free-running load: two workers lease from one queue of 40 jobs at the same time until it is empty;
    // every job is leased exactly once.
    [PostgreSqlFact]
    public async Task S1_TwoWorkersDrainingOneQueueTogether_LeaseEveryJobExactlyOnce()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("mw-s1-drain");
        try
        {
            var jobIds = new List<Guid>();
            for (var i = 0; i < 40; i++) jobIds.Add(await AddJobAsync(seed, seed.JobType, clock));
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<List<Guid>> DrainAsync(string process)
            {
                await start.Task;
                var mine = new List<Guid>();
                while (await LeaseAsync(process, clock, onlyJobType: seed.JobType) is { } leased) mine.Add(leased.Id);
                return mine;
            }

            var a = Task.Run(() => DrainAsync("a"));
            var b = Task.Run(() => DrainAsync("b"));
            start.SetResult();
            var byA = await a.WaitAsync(TimeSpan.FromMinutes(2));
            var byB = await b.WaitAsync(TimeSpan.FromMinutes(2));

            Assert.Empty(byA.Intersect(byB));
            Assert.Equal(jobIds.Order(), byA.Concat(byB).Order());
            await using var db = fixture.CreateContext();
            Assert.Equal(40, await db.JobAttempts.CountAsync(x => jobIds.Contains(x.JobId)));
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // (2) A price/stock write whose lease ran out while worker A still runs it (A holds the connection's "stock" execution lock,
    // as MarketplaceJobProcessor takes it before any send) is leased again by worker B, but B's processor does not start the
    // write: it finds the lock held and defers the job. Its marketplace ports are null here, so any send would throw.
    [PostgreSqlTheory]
    [InlineData(MarketplaceJobTypes.PriceInventorySync)]
    [InlineData(MarketplaceJobTypes.StockProjectionDispatch)]
    public async Task S2_AnExpiredWriteReleasedToTheSecondWorker_DoesNotStartWhileTheFirstHoldsTheExecutionLock(string jobType)
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync($"mw-s2-{jobType.ToLowerInvariant()[..5]}");
        try
        {
            var jobId = await AddJobAsync(seed, jobType, clock);
            var leasedByA = await LeaseAsync("a", clock, onlyJobId: jobId) ?? throw new InvalidOperationException("A did not lease the job.");
            await using var processA = Context("a", clock);
            await using var lockA = await MarketplaceSyncExecutionLock.AcquireForJobAsync(processA, seed.ConnectionId, jobType, "{}", clock, CancellationToken.None);
            Assert.NotNull(lockA);

            // A stalls past its lease; B's reaper hands the job back and B leases it (an expired lease is not "busy").
            var leasedByB = await ExpireAndReleaseToBAsync(jobId, clock);

            await using (var processB = Context("b", clock))
            {
                var processor = new MarketplaceJobProcessor(processB, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), clock);
                var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, jobType, "{}", "mw-s2", CancellationToken.None, jobId);
                Assert.Equal((JobCompletionKind.Retry, "CONNECTION_OPERATION_BUSY", true), (result.Kind, result.ErrorCode, result.RefundAttempt));
                Assert.True(await WithLeasesAsync("b", clock, leases => leases.CompleteAsync(jobId, leasedByB.LeaseToken, result, CancellationToken.None)));
            }

            // A's own outcome can no longer be written.
            Assert.False(await WithLeasesAsync("a", clock, leases => leases.CompleteAsync(jobId, leasedByA.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));
            await using var db = fixture.CreateContext();
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
            Assert.Equal((JobStatus.RetryScheduled, "CONNECTION_OPERATION_BUSY"), (job.Status, job.LastErrorCode));
            Assert.Null(job.CompletedAt);
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // (3) Worker A's lease token is worthless once its lease ran out: before the reaper (expired) and after worker B leased the
    // job again (another token), A can neither renew nor complete it; B's outcome is the one written.
    [PostgreSqlFact]
    public async Task S3_TheFirstWorkersStaleTokenCanNeitherRenewNorCompleteTheJob()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("mw-s3");
        try
        {
            var jobId = await AddJobAsync(seed, MarketplaceJobTypes.PriceInventorySync, clock);
            var leasedByA = await LeaseAsync("a", clock, onlyJobId: jobId) ?? throw new InvalidOperationException("A did not lease the job.");
            clock.Advance(JobRetryPolicy.DefaultLeaseDuration + TimeSpan.FromSeconds(1));
            Assert.False(await WithLeasesAsync("a", clock, leases => leases.HeartbeatAsync(leasedByA.TenantId, jobId, leasedByA.LeaseToken, JobRetryPolicy.DefaultLeaseDuration, CancellationToken.None)));
            Assert.False(await WithLeasesAsync("a", clock, leases => leases.CompleteAsync(jobId, leasedByA.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));

            var leasedByB = await ExpireAndReleaseToBAsync(jobId, clock, alreadyExpired: true);
            Assert.NotEqual(leasedByA.LeaseToken, leasedByB.LeaseToken);
            Assert.False(await WithLeasesAsync("a", clock, leases => leases.HeartbeatAsync(leasedByA.TenantId, jobId, leasedByA.LeaseToken, JobRetryPolicy.DefaultLeaseDuration, CancellationToken.None)));
            Assert.False(await WithLeasesAsync("a", clock, leases => leases.CompleteAsync(jobId, leasedByA.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));
            await using (var db = fixture.CreateContext())
            {
                var stillB = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
                Assert.Equal((JobStatus.Leased, 2), (stillB.Status, stillB.AttemptCount));
            }

            Assert.True(await WithLeasesAsync("b", clock, leases => leases.CompleteAsync(jobId, leasedByB.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));
            await using var verification = fixture.CreateContext();
            Assert.Equal(JobStatus.Succeeded, (await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId)).Status);
            var attempts = await verification.JobAttempts.AsNoTracking().Where(x => x.JobId == jobId).OrderBy(x => x.AttemptNumber).ToListAsync();
            Assert.Equal([("LEASE_EXPIRED", false), (null, true)], attempts.Select(x => (x.ErrorCode, x.Succeeded)).ToArray());
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // (5) ONE COPY'S LEASE, measured 11 Dec 2026: the per-store cap (JobConnectionCap) is counted from committed LEASED rows under
    // READ COMMITTED. Leases that do not overlap keep it; two workers whose leases overlap (A's row locked, not yet committed) both
    // see cap - 1 and the store runs cap + 1. A process leases one job at a time (the dispatcher), so this is the lease of a single
    // copy, kept unchanged; with more than one copy the worker serialises the capped leases (A4, S5b below).
    [PostgreSqlFact]
    [Trait("KnownLimit", "A4")]
    public async Task S5_ThePerStoreCapHoldsForSequentialLeases_AndIsExceededByOneWhenTwoWorkersLeaseAtOnce()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("mw-s5-cap");
        var cap = new JobConnectionCap(1, [new JobConnectionCap.Rule(null, null, [seed.JobType], [])]);
        try
        {
            for (var i = 0; i < 3; i++) await AddJobAsync(seed, seed.JobType, clock);
            Assert.True(await RunningCountAfterOverlapAsync(seed, clock, cap: cap) is (true, 2));
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // (5) KNOWN LIMIT, the same for the per-marketplace class bulkhead (JobBulkhead, class cap 1): kept sequentially, exceeded by
    // one when two workers lease at once (JobLeaseService's own note of 24 Nov 2026 names this race).
    [PostgreSqlFact]
    [Trait("KnownLimit", "A4")]
    public async Task S5_TheClassBulkheadHoldsForSequentialLeases_AndIsExceededByOneWhenTwoWorkersLeaseAtOnce()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("mw-s5-bulk");
        var bulkhead = new JobBulkhead([seed.JobType], ["mw-class"], ["mw-class"], [1], LaneCap: null);
        try
        {
            for (var i = 0; i < 3; i++) await AddJobAsync(seed, seed.JobType, clock);
            Assert.True(await RunningCountAfterOverlapAsync(seed, clock, bulkhead: bulkhead) is (true, 2));
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // (5b) Second worker A4: with AcrossProcesses (Worker:Replicas above 1) the capped lease takes a transaction advisory lock
    // first. B's lease, started while A's lease sits inside its transaction, waits for A's commit and then reads A's lease: it gets
    // nothing, and the store runs exactly the cap. Nothing ran twice and no cap was exceeded.
    [PostgreSqlFact]
    public async Task S5b_WithMoreThanOneCopy_ThePerStoreCapHoldsWhenTwoWorkersLeaseAtOnce()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("mw-s5b-cap");
        var cap = new JobConnectionCap(1, [new JobConnectionCap.Rule(null, null, [seed.JobType], [])]) { AcrossProcesses = true };
        try
        {
            for (var i = 0; i < 3; i++) await AddJobAsync(seed, seed.JobType, clock);
            Assert.Equal(1, await RunningCountWhenSerializedAsync(seed, clock, cap: cap));
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    [PostgreSqlFact]
    public async Task S5b_WithMoreThanOneCopy_TheClassBulkheadHoldsWhenTwoWorkersLeaseAtOnce()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("mw-s5b-bulk");
        var bulkhead = new JobBulkhead([seed.JobType], ["mw-class"], ["mw-class"], [1], LaneCap: null) { AcrossProcesses = true };
        try
        {
            for (var i = 0; i < 3; i++) await AddJobAsync(seed, seed.JobType, clock);
            Assert.Equal(1, await RunningCountWhenSerializedAsync(seed, clock, bulkhead: bulkhead));
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // A's lease stops inside its transaction (its row locked, the advisory lock held); B leases meanwhile and must wait for A's
    // commit, then gets nothing. Answers how many jobs of the store run.
    private async Task<int> RunningCountWhenSerializedAsync(Seed seed, StepClock clock, JobConnectionCap? cap = null, JobBulkhead? bulkhead = null)
    {
        var pause = new PauseBeforeLeaseCommit();
        var leaseA = Task.Run(() => LeaseAsync("a", clock, onlyJobType: seed.JobType, cap: cap, bulkhead: bulkhead, interceptor: pause));
        await pause.Reached.Task.WaitAsync(Wait);
        var leaseB = Task.Run(() => LeaseAsync("b", clock, onlyJobType: seed.JobType, cap: cap, bulkhead: bulkhead));
        // B waits on the lock while A's transaction is open.
        Assert.NotSame(leaseB, await Task.WhenAny(leaseB, Task.Delay(TimeSpan.FromMilliseconds(500))));
        pause.Release.TrySetResult();
        Assert.NotNull(await leaseA.WaitAsync(Wait));
        Assert.Null(await leaseB.WaitAsync(Wait));

        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.CountAsync(x => x.ConnectionId == seed.ConnectionId && x.Status == JobStatus.Leased);
    }

    // A leases first and commits: B (sequential) gets nothing. Then A's lease is completed, A leases again but stops inside its
    // transaction, and B leases meanwhile. Answers whether the sequential lease was refused and how many jobs of the store run.
    private async Task<(bool SequentialRefused, int Running)> RunningCountAfterOverlapAsync(Seed seed, StepClock clock, JobConnectionCap? cap = null, JobBulkhead? bulkhead = null)
    {
        var first = await LeaseAsync("a", clock, onlyJobType: seed.JobType, cap: cap, bulkhead: bulkhead) ?? throw new InvalidOperationException("A leased nothing.");
        var sequentialRefused = await LeaseAsync("b", clock, onlyJobType: seed.JobType, cap: cap, bulkhead: bulkhead) is null;
        Assert.True(await WithLeasesAsync("a", clock, leases => leases.CompleteAsync(first.Id, first.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));

        var pause = new PauseBeforeLeaseCommit();
        var leaseA = Task.Run(() => LeaseAsync("a", clock, onlyJobType: seed.JobType, cap: cap, bulkhead: bulkhead, interceptor: pause));
        await pause.Reached.Task.WaitAsync(Wait);
        var leasedByB = await LeaseAsync("b", clock, onlyJobType: seed.JobType, cap: cap, bulkhead: bulkhead).WaitAsync(Wait);
        pause.Release.TrySetResult();
        var leasedByA = await leaseA.WaitAsync(Wait);
        Assert.NotNull(leasedByA);
        Assert.NotNull(leasedByB);
        Assert.NotEqual(leasedByA!.Id, leasedByB!.Id);

        await using var db = fixture.CreateContext();
        var running = await db.IntegrationJobs.CountAsync(x => x.ConnectionId == seed.ConnectionId && x.Status == JobStatus.Leased);
        return (sequentialRefused, running);
    }

    // A's lease runs out (unless already), B's reaper requeues the job, and once its retry time has come B leases it.
    private async Task<LeasedJob> ExpireAndReleaseToBAsync(Guid jobId, StepClock clock, bool alreadyExpired = false)
    {
        if (!alreadyExpired) clock.Advance(JobRetryPolicy.DefaultLeaseDuration + TimeSpan.FromSeconds(1));
        Assert.True(await WithLeasesAsync("b", clock, leases => leases.ReapExpiredAsync(CancellationToken.None)) >= 1);
        clock.Advance(TimeSpan.FromDays(1));
        return await LeaseAsync("b", clock, onlyJobId: jobId) ?? throw new InvalidOperationException("B did not lease the released job.");
    }

    private Task<LeasedJob?> LeaseAsync(string process, StepClock clock, Guid? onlyJobId = null, string? onlyJobType = null, JobConnectionCap? cap = null,
        JobBulkhead? bulkhead = null, IInterceptor? interceptor = null) =>
        WithLeasesAsync(process, clock, leases => leases.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None,
            onlyJobType: onlyJobType, onlyJobId: onlyJobId, bulkhead: bulkhead, connectionCap: cap), interceptor);

    private async Task<T> WithLeasesAsync<T>(string process, StepClock clock, Func<JobLeaseService, Task<T>> action, IInterceptor? interceptor = null)
    {
        await using var db = Context(process, clock, interceptor);
        return await action(JobLeases.For(db, fixture.TokenHasher, clock));
    }

    // One "process": its own pool (Npgsql pools by connection string), its own context.
    private static AppDbContext Context(string process, TimeProvider clock, IInterceptor? interceptor = null)
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")) { ApplicationName = $"mw-worker-{process}" }.ConnectionString;
        var builder = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection);
        if (interceptor is not null) builder.AddInterceptors(interceptor);
        return new AppDbContext(builder.Options, clock);
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, string JobType);

    // A tenant with one active Trendyol connection; JobType is a type of this test only, so the queue's other jobs never match.
    private async Task<Seed> SeedAsync(string code)
    {
        var tenant = ScheduledPolicyIsolationTests.NewTenant(code);
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "PRODUCTION",
            DisplayName = "TRENDYOL test",
            ExternalStoreId = $"{code}-store",
            Status = "ACTIVE",
            ApiVersion = "V1"
        };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, $"MW_TEST_{Guid.NewGuid():N}"[..20].ToUpperInvariant());
    }

    private async Task<Guid> AddJobAsync(Seed seed, string jobType, StepClock clock)
    {
        var id = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        JobEnqueuer.Add(db, new IntegrationJobRequest(seed.TenantId, seed.ConnectionId, jobType, "{}", $"mw:{id:N}", "mw-test", clock.GetUtcNow().AddMinutes(-5)) { Id = id, Priority = 1 });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task CleanupAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.job_attempts WHERE \"TenantId\" = {seed.TenantId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.outbox_events WHERE \"TenantId\" = {seed.TenantId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = {seed.TenantId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.connection_backoffs WHERE \"ConnectionId\" = {seed.ConnectionId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.platform_connections WHERE \"TenantId\" = {seed.TenantId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM iam.tenants WHERE \"Id\" = {seed.TenantId}");
    }

    // Holds the first lease's save inside its transaction (the job row locked FOR UPDATE, nothing committed) until released.
    private sealed class PauseBeforeLeaseCommit : SaveChangesInterceptor
    {
        private int fired;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<IntegrationJob>().Any(entry => entry.Entity.Status == JobStatus.Leased)
                && Interlocked.Exchange(ref fired, 1) == 0)
            {
                Reached.TrySetResult();
                await Release.Task;
            }
            return result;
        }
    }

    private sealed class StepClock(DateTimeOffset start) : TimeProvider
    {
        private long ticks = start.UtcTicks;
        public void Advance(TimeSpan delta) => Interlocked.Add(ref ticks, delta.Ticks);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
    }
}
