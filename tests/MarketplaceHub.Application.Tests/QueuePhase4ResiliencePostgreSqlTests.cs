using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Queue phase 4 (28 Nov 2026) against PostgreSQL: the shared circuit store's rules (one probe, quota opens kept, other
// processes see an open circuit), the shutdown hand-over through the reaper, and the lease writes on their own pool.
[Collection("postgres-integration")]
public sealed class QueuePhase4ResiliencePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task TheSharedStoreLetsOtherProcessesSeeAnOpenCircuitAndHandsTheProbeToOneOfThem()
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString());
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var worker = new PostgresSharedCircuitStore(dataSource, clock);
        var api = new PostgresSharedCircuitStore(dataSource, clock);
        var key = $"phase4.test/packages/{Guid.NewGuid():N}";
        var stored = PostgresSharedCircuitStore.StoredKey(key);
        try
        {
            Assert.Null(await api.GetAsync(key, CancellationToken.None));
            var openUntil = clock.GetUtcNow().AddSeconds(30);
            await worker.OpenedAsync(key, "phase4.test/packages", openUntil, forQuota: false, probeOwner: null);

            // The other process sees it at its next refresh (at most two seconds later).
            clock.Advance(PostgresSharedCircuitStore.RefreshInterval);
            var seen = await api.GetAsync(key, CancellationToken.None);
            Assert.NotNull(seen);
            Assert.Equal(openUntil.ToUnixTimeMilliseconds(), seen!.OpenUntil.ToUnixTimeMilliseconds());
            Assert.False(seen.ForQuota);

            // Before the break no probe; after it exactly one owner gets it, until it releases or its lease runs out.
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            Assert.False(await api.TryClaimProbeAsync(key, "s", first, TimeSpan.FromSeconds(60)));
            clock.Advance(TimeSpan.FromSeconds(31));
            Assert.True(await api.TryClaimProbeAsync(key, "s", first, TimeSpan.FromSeconds(60)));
            Assert.False(await worker.TryClaimProbeAsync(key, "s", second, TimeSpan.FromSeconds(60)));
            await worker.ReleaseProbeAsync(key, second);
            Assert.False(await worker.TryClaimProbeAsync(key, "s", second, TimeSpan.FromSeconds(60)));
            await api.ReleaseProbeAsync(key, first);
            Assert.True(await worker.TryClaimProbeAsync(key, "s", second, TimeSpan.FromSeconds(60)));

            // The probe failed: open again, its claim cleared with it; then a later probe succeeds and closes the circuit.
            await worker.OpenedAsync(key, "s", clock.GetUtcNow().AddSeconds(30), false, second);
            Assert.Equal((2, 1, (Guid?)null), await RowAsync(stored));
            clock.Advance(TimeSpan.FromSeconds(31));
            Assert.True(await api.TryClaimProbeAsync(key, "s", first, TimeSpan.FromSeconds(60)));
            await api.ClosedAsync(key, first);
            clock.Advance(PostgresSharedCircuitStore.RefreshInterval);
            Assert.Null(await worker.GetAsync(key, CancellationToken.None));
            Assert.Equal((3, 1, (Guid?)null), await RowAsync(stored));
            // A probe lease that ran out (its process died) no longer keeps the others out.
            Assert.True(await worker.TryClaimProbeAsync(key, "s", second, TimeSpan.FromSeconds(60)));
            clock.Advance(TimeSpan.FromSeconds(61));
            Assert.True(await api.TryClaimProbeAsync(key, "s", first, TimeSpan.FromSeconds(60)));
        }
        finally
        {
            await DeleteAsync(stored);
        }
    }

    // Scan of 1 Dec 2026 (D-4): a probe claimed while the circuit was already closed by another process is given back when
    // its call succeeds, so a circuit that opens again is probed after its break, not after the probe's whole lease.
    [PostgreSqlFact]
    public async Task AProbeClaimedOnAClosedCircuitIsGivenBackOnSuccess()
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString());
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var api = new PostgresSharedCircuitStore(dataSource, clock);
        var worker = new PostgresSharedCircuitStore(dataSource, clock);
        var key = $"phase4.test/release/{Guid.NewGuid():N}";
        var stored = PostgresSharedCircuitStore.StoredKey(key);
        try
        {
            var first = Guid.NewGuid();
            Assert.True(await api.TryClaimProbeAsync(key, "s", first, TimeSpan.FromSeconds(60)));
            await api.ClosedAsync(key, first);
            Assert.Null((await RowAsync(stored)).Item3);
            await worker.OpenedAsync(key, "s", clock.GetUtcNow().AddSeconds(30), forQuota: false, probeOwner: null);
            clock.Advance(TimeSpan.FromSeconds(31));
            Assert.True(await worker.TryClaimProbeAsync(key, "s", Guid.NewGuid(), TimeSpan.FromSeconds(60)));
        }
        finally
        {
            await DeleteAsync(stored);
        }
    }

    [PostgreSqlFact]
    public async Task AQuotaOpenIsKeptUntilItsTimeWhateverSucceedsElsewhere()
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString());
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var store = new PostgresSharedCircuitStore(dataSource, clock);
        var key = $"phase4.test/quota/{Guid.NewGuid():N}";
        try
        {
            var until = clock.GetUtcNow().AddMinutes(10);
            await store.OpenedAsync(key, "s", until, forQuota: true, probeOwner: null);
            // A shorter fault open does not shorten it.
            await store.OpenedAsync(key, "s", clock.GetUtcNow().AddSeconds(30), forQuota: false, probeOwner: null);
            await store.ClosedAsync(key, null);
            clock.Advance(PostgresSharedCircuitStore.RefreshInterval);
            var seen = await new PostgresSharedCircuitStore(dataSource, clock).GetAsync(key, CancellationToken.None);
            Assert.True(seen!.ForQuota);
            Assert.Equal(until.ToUnixTimeMilliseconds(), seen.OpenUntil.ToUnixTimeMilliseconds());
        }
        finally
        {
            await DeleteAsync(PostgresSharedCircuitStore.StoredKey(key));
        }
    }

    [PostgreSqlFact]
    public async Task AnUnreachableStoreFallsBackToTheProcessesOwnCircuits()
    {
        await using var dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1");
        var store = new PostgresSharedCircuitStore(dataSource, TimeProvider.System);
        Assert.Null(await store.GetAsync("x", CancellationToken.None));
        Assert.True(await store.TryClaimProbeAsync("x", "s", Guid.NewGuid(), TimeSpan.FromSeconds(60)));
        await store.OpenedAsync("x", "s", DateTimeOffset.UtcNow.AddSeconds(30), false, null);
    }

    [PostgreSqlFact]
    public async Task AHandedOverWriteWhoseProcessEndedIsRequeuedAtOnceWithoutSpendingAnAttempt()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var (tenant, jobId) = await SeedAsync("phase4-handover");
        try
        {
            var lease = await LeaseAsync(jobId, clock);
            Assert.True(await Leases(clock).MarkShutdownHandoverAsync(jobId, lease.LeaseToken, ShutdownHandover.LeaseAfterMark, CancellationToken.None));
            // A token that is not this run's cannot mark it.
            Assert.False(await Leases(clock).MarkShutdownHandoverAsync(jobId, "not-the-token", ShutdownHandover.LeaseAfterMark, CancellationToken.None));
            await using (var db = fixture.CreateContext())
            {
                var marked = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
                Assert.Equal(JobStatus.Leased, marked.Status);
                Assert.True(marked.LeaseExpiresAt <= clock.GetUtcNow() + ShutdownHandover.LeaseAfterMark);
            }

            // The process is gone; the next worker's reaper re-queues it at once, its attempt not counted.
            clock.Advance(ShutdownHandover.LeaseAfterMark + TimeSpan.FromSeconds(1));
            Assert.True(await Leases(clock).ReapExpiredAsync(CancellationToken.None) >= 1);
            await using (var db = fixture.CreateContext())
            {
                var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
                Assert.Equal(JobStatus.RetryScheduled, job.Status);
                Assert.Equal(1, job.AttemptCount);
                Assert.Equal(JobRetryPolicy.DefaultMaxAttempts + 1, job.MaxAttempts);
                Assert.Equal(ShutdownHandover.Code, job.LastErrorCode);
                Assert.True(job.AvailableAt <= clock.GetUtcNow());
                var attempt = await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == jobId);
                Assert.Equal(ShutdownHandover.Code, attempt.ErrorCode);
                Assert.NotNull(attempt.CompletedAt);
            }

            // The next run dies another way (a crash, no mark): a plain expired lease again, with its attempt spent.
            await LeaseAsync(jobId, clock);
            clock.Advance(JobRetryPolicy.DefaultLeaseDuration + TimeSpan.FromSeconds(1));
            await Leases(clock).ReapExpiredAsync(CancellationToken.None);
            await using (var db = fixture.CreateContext())
            {
                var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
                Assert.Equal("LEASE_EXPIRED", job.LastErrorCode);
                Assert.Equal(2, job.AttemptCount);
                Assert.Equal(JobRetryPolicy.DefaultMaxAttempts + 1, job.MaxAttempts);
            }
        }
        finally
        {
            await CleanupAsync(tenant);
        }
    }

    [PostgreSqlFact]
    public async Task AHandedOverWriteThatFinishesInTimeRecordsItsOwnOutcomeOverTheLeaseWritesOwnPool()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var (tenant, jobId) = await SeedAsync("phase4-finish");
        try
        {
            var lease = await LeaseAsync(jobId, clock);
            var control = new LeaseControlDatabase(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(LeaseControlDatabase.ConnectionStringFor(ConnectionString())).Options, fixture.TokenHasher, clock, JobLeases.Mask());
            await using (var write = control.Open())
            {
                Assert.True(await write.Jobs.HeartbeatAsync(jobId, lease.LeaseToken, JobRetryPolicy.DefaultLeaseDuration, CancellationToken.None));
                Assert.True(await write.Jobs.MarkShutdownHandoverAsync(jobId, lease.LeaseToken, ShutdownHandover.LeaseAfterMark, CancellationToken.None));
            }
            clock.Advance(TimeSpan.FromSeconds(5));
            await using (var write = control.Open())
                Assert.True(await write.Jobs.CompleteAsync(jobId, lease.LeaseToken, JobExecutionResult.Success(), CancellationToken.None));
            await using var db = fixture.CreateContext();
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
            Assert.Equal(JobStatus.Succeeded, job.Status);
            Assert.Equal(JobRetryPolicy.DefaultMaxAttempts, job.MaxAttempts);
            var attempt = await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == jobId);
            Assert.True(attempt.Succeeded);
            Assert.Null(attempt.ErrorCode);
        }
        finally
        {
            await CleanupAsync(tenant);
        }
    }

    [PostgreSqlFact]
    public async Task AJobIsHandedOverFreeAtMostThreeTimesThenSpendsAnAttemptAsBefore()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var (tenant, jobId) = await SeedAsync("phase4-cap");
        try
        {
            for (var handover = 1; handover <= ShutdownHandover.MaximumHandovers + 1; handover++)
            {
                var lease = await LeaseAsync(jobId, clock);
                Assert.True(await Leases(clock).MarkShutdownHandoverAsync(jobId, lease.LeaseToken, ShutdownHandover.LeaseAfterMark, CancellationToken.None));
                clock.Advance(ShutdownHandover.LeaseAfterMark + TimeSpan.FromSeconds(1));
                await Leases(clock).ReapExpiredAsync(CancellationToken.None);
                clock.Advance(TimeSpan.FromMinutes(10));
            }
            await using var db = fixture.CreateContext();
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
            // Three free hand-overs raised the limit by three; the fourth spent its attempt as a plain expired lease.
            Assert.Equal(JobRetryPolicy.DefaultMaxAttempts + ShutdownHandover.MaximumHandovers, job.MaxAttempts);
            Assert.Equal(ShutdownHandover.MaximumHandovers + 1, job.AttemptCount);
            Assert.Equal("LEASE_EXPIRED", job.LastErrorCode);
            var codes = await db.JobAttempts.AsNoTracking().Where(x => x.JobId == jobId).OrderBy(x => x.AttemptNumber).Select(x => x.ErrorCode).ToListAsync();
            Assert.Equal(new string?[] { ShutdownHandover.Code, ShutdownHandover.Code, ShutdownHandover.Code, "LEASE_EXPIRED" }, codes);
        }
        finally
        {
            await CleanupAsync(tenant);
        }
    }

    [PostgreSqlFact]
    public async Task AHeartbeatAfterTheHandOverMarkDoesNotLengthenTheCutLease()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var (tenant, jobId) = await SeedAsync("phase4-heartbeat");
        try
        {
            var lease = await LeaseAsync(jobId, clock);
            Assert.True(await Leases(clock).MarkShutdownHandoverAsync(jobId, lease.LeaseToken, ShutdownHandover.LeaseAfterMark, CancellationToken.None));
            DateTimeOffset? cut;
            await using (var db = fixture.CreateContext())
                cut = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId)).LeaseExpiresAt;
            clock.Advance(TimeSpan.FromSeconds(5));
            // Still this run's valid lease (true: the worker must not cancel a write in flight), but not renewed.
            Assert.True(await Leases(clock).HeartbeatAsync(jobId, lease.LeaseToken, JobRetryPolicy.DefaultLeaseDuration, CancellationToken.None));
            await using (var db = fixture.CreateContext())
                Assert.Equal(cut, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId)).LeaseExpiresAt);
        }
        finally
        {
            await CleanupAsync(tenant);
        }
    }

    [PostgreSqlFact]
    public async Task AParkAndAHandOverNeverMeetOnOneRun()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var (tenant, jobId) = await SeedAsync("phase4-park");
        try
        {
            // Marked for hand-over: the park (queue phase 3) refuses it, so the mark stays for the reaper.
            var marked = await LeaseAsync(jobId, clock);
            Assert.True(await Leases(clock).MarkShutdownHandoverAsync(jobId, marked.LeaseToken, ShutdownHandover.LeaseAfterMark, CancellationToken.None));
            Assert.False(await Leases(clock).ParkForQuotaAsync(jobId, marked.LeaseToken, CancellationToken.None));
            clock.Advance(ShutdownHandover.LeaseAfterMark + TimeSpan.FromSeconds(1));
            await Leases(clock).ReapExpiredAsync(CancellationToken.None);
            await using (var db = fixture.CreateContext())
                Assert.Equal(ShutdownHandover.Code, (await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == jobId)).ErrorCode);

            // Parked: it has no lease left, so it can never be marked.
            var parked = await LeaseAsync(jobId, clock);
            Assert.True(await Leases(clock).ParkForQuotaAsync(jobId, parked.LeaseToken, CancellationToken.None));
            Assert.False(await Leases(clock).MarkShutdownHandoverAsync(jobId, parked.LeaseToken, ShutdownHandover.LeaseAfterMark, CancellationToken.None));
        }
        finally
        {
            await CleanupAsync(tenant);
        }
    }

    // CI of 12 Dec 2026: the reaper collects expired leases of every tenant, and a LEASED row with no attempt counted (a seed of
    // another test; a real lease always counts one) threw in the retry delay, which rolled back the whole pass and threw again on
    // every later pass. Such a row no longer stops the reaper: it is reaped like a first attempt, and the healthy job beside it
    // is reaped exactly as before.
    [PostgreSqlFact]
    public async Task ALeasedRowWithoutAnAttemptDoesNotStopTheReaperForTheOtherJobs()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var (tenant, jobId) = await SeedAsync("phase4-reap-healthy");
        var (otherTenant, zeroId) = await SeedAsync("phase4-reap-zero");
        try
        {
            await LeaseAsync(jobId, clock);
            await using (var db = fixture.CreateContext())
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE integration.jobs SET "Status" = 'LEASED', "AttemptCount" = 0, "LeaseTokenHash" = 'lease', "LeaseExpiresAt" = {clock.GetUtcNow().AddMinutes(-1)}
                    WHERE "Id" = {zeroId}
                    """);
            clock.Advance(JobRetryPolicy.DefaultLeaseDuration + TimeSpan.FromSeconds(1));
            var now = clock.GetUtcNow();

            Assert.True(await Leases(clock).ReapExpiredAsync(CancellationToken.None) >= 2);

            await using (var db = fixture.CreateContext())
            {
                var healthy = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
                Assert.Equal(JobStatus.RetryScheduled, healthy.Status);
                Assert.Equal("LEASE_EXPIRED", healthy.LastErrorCode);
                Assert.Equal(1, healthy.AttemptCount);
                Assert.Null(healthy.LeaseTokenHash);
                Assert.True(Math.Abs((healthy.AvailableAt - now.Add(JobRetryPolicy.DelayAfterAttempt(1, jobId))).TotalMilliseconds) < 1);
                Assert.Equal("LEASE_EXPIRED", (await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == jobId)).ErrorCode);

                var zero = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == zeroId);
                Assert.Equal(JobStatus.RetryScheduled, zero.Status);
                Assert.Equal("LEASE_EXPIRED", zero.LastErrorCode);
                Assert.Equal(0, zero.AttemptCount);
                Assert.Null(zero.LeaseTokenHash);
                Assert.True(Math.Abs((zero.AvailableAt - now.Add(JobRetryPolicy.DelayAfterAttempt(1, zeroId))).TotalMilliseconds) < 1);
            }
        }
        finally
        {
            await CleanupAsync(tenant);
            await CleanupAsync(otherTenant);
        }
    }

    // A row whose state change throws is left out on its own: for fewer than MaximumSkippedReaps passes it stays leased with nothing
    // of it saved (no attempt update, no event), the other expired job of the same pass is reaped, and its error is logged once, not
    // on every pass (retired after that: the test below). The throw is a
    // real one: at the end of the calendar the retry time of a job with attempts left cannot be computed (a job out of attempts
    // goes dead with no retry time).
    [PostgreSqlFact]
    public async Task ARowThatCannotBeReapedStaysLeasedWithNothingSavedAndTheOtherJobIsReaped()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var (tenant, failingId) = await SeedAsync("phase4-reap-throws");
        var (otherTenant, deadId) = await SeedAsync("phase4-reap-dead");
        try
        {
            await LeaseAsync(failingId, clock);
            await LeaseAsync(deadId, clock);
            await using (var db = fixture.CreateContext())
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE integration.jobs SET \"MaxAttempts\" = 1 WHERE \"Id\" = {deadId}");
            DateTimeOffset? leaseExpiresAt;
            await using (var db = fixture.CreateContext())
                leaseExpiresAt = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == failingId)).LeaseExpiresAt;

            var end = new StepClock(new DateTimeOffset(9999, 12, 31, 23, 59, 58, TimeSpan.Zero));
            var logger = new RecordingLogger();
            for (var pass = 0; pass < 2; pass++)
                await new JobLeaseService(fixture.CreateContext(end), fixture.TokenHasher, end, JobLeases.Mask(), logger).ReapExpiredAsync(CancellationToken.None);

            await using (var db = fixture.CreateContext())
            {
                var failing = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == failingId);
                Assert.Equal(JobStatus.Leased, failing.Status);
                Assert.NotNull(failing.LeaseTokenHash);
                Assert.Equal(leaseExpiresAt, failing.LeaseExpiresAt);
                Assert.Null(failing.LastErrorCode);
                var failingAttempt = await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == failingId);
                Assert.Null(failingAttempt.CompletedAt);
                Assert.Null(failingAttempt.ErrorCode);
                Assert.False(await db.IntegrationOutboxEvents.AsNoTracking().AnyAsync(x => x.AggregateId == failingId && x.CreatedAt > clock.GetUtcNow().AddYears(1)));

                var dead = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == deadId);
                Assert.Equal(JobStatus.Dead, dead.Status);
                Assert.Equal("LEASE_EXPIRED", dead.LastErrorCode);
                Assert.Equal("LEASE_EXPIRED", (await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == deadId)).ErrorCode);
                Assert.True(await db.IntegrationOutboxEvents.AsNoTracking().AnyAsync(x => x.AggregateId == deadId && x.CreatedAt > clock.GetUtcNow().AddYears(1)));
            }
            var logged = Assert.Single(logger.Entries, entry => entry.Message.Contains(failingId.ToString(), StringComparison.Ordinal));
            Assert.Equal(LogLevel.Error, logged.Level);
            Assert.IsType<ArgumentOutOfRangeException>(logged.Exception);
        }
        finally
        {
            await CleanupAsync(tenant);
            await CleanupAsync(otherTenant);
        }
    }

    // A row the reaper cannot reap on MaximumSkippedReaps passes in a row does not stay leased for ever: on the last of them it is
    // retired as dead (LEASE_REAP_FAILED), its open attempt closed, its event raised, and the panel's failure rule lists it (the
    // issue sync opens its JOB_FAILED record from there). It is not run again: no retry time, no attempt spent, its lease gone.
    // The job is a product update (an external write). A healthy expired job of the same pass is reaped as before. The other
    // tests' leased rows are held locked for the passes: at the end of the calendar every one of them is expired and throws too,
    // and the reaper skips a locked row, so this test retires only its own.
    [PostgreSqlFact]
    public async Task ARowThatCannotBeReapedOnThreePassesInARowIsRetiredAsDeadWithoutRunningAgain()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var (tenant, failingId) = await SeedAsync("phase4-reap-retire");
        var (otherTenant, neighbourId) = await SeedAsync("phase4-reap-neighbour");
        try
        {
            await LeaseAsync(failingId, clock);
            await LeaseAsync(neighbourId, clock);
            var end = new StepClock(new DateTimeOffset(9999, 12, 31, 23, 59, 58, TimeSpan.Zero));
            // The neighbour's lease ends between the second pass and the third, so it is reaped in the pass that retires the row.
            await using (var db = fixture.CreateContext())
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE integration.jobs SET \"MaxAttempts\" = 1, \"LeaseExpiresAt\" = {end.GetUtcNow().AddMilliseconds(500)} WHERE \"Id\" = {neighbourId}");
            IntegrationJob before;
            await using (var db = fixture.CreateContext())
                before = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == failingId);

            await using var hold = fixture.CreateContext();
            await using var held = await hold.Database.BeginTransactionAsync();
            await hold.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM integration.jobs WHERE \"Status\" = 'LEASED' AND \"TenantId\" NOT IN ({tenant}, {otherTenant}) FOR UPDATE SKIP LOCKED");
            var logger = new RecordingLogger();
            Task ReapAsync() => new JobLeaseService(fixture.CreateContext(end), fixture.TokenHasher, end, JobLeases.Mask(), logger).ReapExpiredAsync(CancellationToken.None);
            for (var pass = 1; pass < JobLeaseService.MaximumSkippedReaps; pass++)
                await ReapAsync();
            await using (var db = fixture.CreateContext())
                Assert.Equal(JobStatus.Leased, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == failingId)).Status);
            end.Advance(TimeSpan.FromSeconds(1));
            await ReapAsync();
            // A later pass leaves the retired job as it is.
            await ReapAsync();
            await held.RollbackAsync();

            await using (var db = fixture.CreateContext())
            {
                var failing = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == failingId);
                Assert.Equal(JobStatus.Dead, failing.Status);
                Assert.Equal(JobLeaseService.ReapFailedCode, failing.LastErrorCode);
                Assert.False(string.IsNullOrWhiteSpace(failing.LastErrorSummary));
                Assert.Equal((DateTimeOffset?)end.GetUtcNow(), failing.CompletedAt);
                Assert.Null(failing.LeaseTokenHash);
                Assert.Null(failing.LeaseExpiresAt);
                Assert.Null(failing.HeartbeatAt);
                Assert.Equal((before.AttemptCount, before.MaxAttempts, before.AvailableAt), (failing.AttemptCount, failing.MaxAttempts, failing.AvailableAt));
                Assert.True(failing.Version > before.Version);
                var attempt = await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == failingId);
                Assert.Equal(((DateTimeOffset?)end.GetUtcNow(), false, (string?)JobLeaseService.ReapFailedCode), (attempt.CompletedAt, attempt.Succeeded, attempt.ErrorCode));
                Assert.True(await db.IntegrationOutboxEvents.AsNoTracking().AnyAsync(x => x.AggregateId == failingId && x.AggregateVersion == failing.Version));
                Assert.Contains(failingId, await OpenJobFailures.Query(db, tenant).Select(x => x.Id).ToListAsync());

                var neighbour = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == neighbourId);
                Assert.Equal((JobStatus.Dead, "LEASE_EXPIRED"), (neighbour.Status, neighbour.LastErrorCode));
                Assert.Equal("LEASE_EXPIRED", (await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == neighbourId)).ErrorCode);
            }
            var logged = logger.Entries.Where(entry => entry.Message.Contains(failingId.ToString(), StringComparison.Ordinal)).ToList();
            Assert.Equal(2, logged.Count);
            Assert.All(logged, entry => Assert.Equal(LogLevel.Error, entry.Level));
            Assert.All(logged, entry => Assert.IsType<ArgumentOutOfRangeException>(entry.Exception));
        }
        finally
        {
            await CleanupAsync(tenant);
            await CleanupAsync(otherTenant);
        }
    }

    private sealed class RecordingLogger : ILogger<JobLeaseService>
    {
        public System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception), exception));
    }

    private JobLeaseService Leases(TimeProvider clock) => new(fixture.CreateContext(clock), fixture.TokenHasher, clock, JobLeases.Mask());

    private async Task<LeasedJob> LeaseAsync(Guid jobId, TimeProvider clock) =>
        await Leases(clock).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, onlyJobId: jobId)
        ?? throw new InvalidOperationException("The seeded job was not leased.");

    private async Task<(Guid TenantId, Guid JobId)> SeedAsync(string name)
    {
        var tenant = ScheduledPolicyIsolationTests.NewTenant(name);
        var jobId = Guid.NewGuid();
        await using var seed = fixture.CreateContext();
        seed.Tenants.Add(tenant);
        JobEnqueuer.Add(seed, new IntegrationJobRequest(tenant.Id, Guid.NewGuid(), MarketplaceJobTypes.ProductUpdate, "{}", $"phase4:{jobId:N}", "test", DateTimeOffset.UtcNow.AddMinutes(-5)) { Id = jobId });
        await seed.SaveChangesAsync();
        return (tenant.Id, jobId);
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.job_attempts WHERE \"TenantId\" = {tenantId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.outbox_events WHERE \"TenantId\" = {tenantId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = {tenantId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM iam.tenants WHERE \"Id\" = {tenantId}");
    }

    private async Task<(int Probes, int Opens, Guid? ProbeOwner)> RowAsync(string storedKey)
    {
        await using var db = fixture.CreateContext();
        var row = await db.Database.SqlQuery<CircuitRow>($"""SELECT "Probes", "Opens", "ProbeOwner" FROM integration.marketplace_circuits WHERE "CircuitKey" = {storedKey}""").SingleAsync();
        return (row.Probes, row.Opens, row.ProbeOwner);
    }

    private sealed record CircuitRow(int Probes, int Opens, Guid? ProbeOwner);

    private async Task DeleteAsync(string storedKey)
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.marketplace_circuits WHERE \"CircuitKey\" = {storedKey}");
    }

    private static string ConnectionString() => Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!;

    private sealed class StepClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public void Advance(TimeSpan delta) => now = now.Add(delta);
        public override DateTimeOffset GetUtcNow() => now;
    }
}
