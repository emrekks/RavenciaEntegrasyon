using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Second worker readiness (15 Dec 2026): what must hold when two worker processes run against one PostgreSQL, beyond what
// MultiWorkerWriteSafetyPostgreSqlTests (one job leased once, an expired write deferred by the execution lock, a stale token, the
// cap races), PostgreSqlInvoicingDeepAuditTests.TwoWorkers* (a fiscal submit sent once) and SchedulerLeadershipPostgreSqlTests
// (scheduled work produced by one leader) already pin. A "process" here is its own connection pool (its own Application Name),
// its own DbContexts and lease service and, where the worker keeps state in memory, its own instance of that state (LaneSlotPool,
// QuotaParking, QuotaPressure, QuotaLines): the two share only the database and the clock. Interleavings are forced with save
// interceptors, never with delays.
//   R*: recovery of one worker's leases by the other.
//   Q*: a marketplace quota bucket across processes.
//   L*: what the lease reads from the database (lock groups) across processes.
//   E*: a write's effect record across processes.
//   C*: work that is not a job running on one worker copy at a time (SingleCopyWork, second worker A1).
//   G*: the gaps the readiness work found, state a worker kept in its own memory that the other did not see. Each asserts what a
//       second worker needs; all are closed (G2 by A3, G4 by A2, G1 and G3 on 21 Dec 2026). None of them ever let a marketplace see
//       more requests than its quota (the bucket is counted in PostgreSQL, Q1) or a write go out twice: they cost slots, order and
//       headroom.
//   O*: with one copy the lease runs exactly the commands it ran before the second-worker work (no lock, no extra query).
[Collection("postgres-integration")]
public sealed class SecondWorkerReadinessPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // (R1) Worker A died holding three leases, one of them a write marked for shutdown hand-over. Before the leases run out
    // worker B's reaper leaves them alone. Once they have, two reapers (B's, and A's after its restart) pass at the same moment:
    // the first holds the rows inside its transaction, the second neither waits for them nor reaps them a second time. Each job
    // is handed back exactly once: one closed attempt, one event, the plain ones with LEASE_EXPIRED and a retry delay, the
    // handed-over one at once and with its attempt given back.
    [PostgreSqlFact]
    public async Task R1_ADeadWorkersLeasesAreRecoveredOnceByTheOther_AndNeverBeforeTheyExpire()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("sw-r1");
        try
        {
            var plain = new[] { await AddJobAsync(seed, seed.JobType, clock), await AddJobAsync(seed, seed.JobType, clock) };
            var handedOver = await AddJobAsync(seed, seed.JobType, clock);
            foreach (var id in plain) Assert.NotNull(await LeaseAsync("a", clock, onlyJobId: id));
            var writing = await LeaseAsync("a", clock, onlyJobId: handedOver) ?? throw new InvalidOperationException("A did not lease the job.");
            Assert.True(await WithLeasesAsync("a", clock, leases => leases.MarkShutdownHandoverAsync(writing.TenantId, handedOver, writing.LeaseToken, TimeSpan.FromSeconds(30), CancellationToken.None)));
            var all = plain.Append(handedOver).ToArray();

            // A is gone, its leases still run: B's reaper takes none of them.
            await WithLeasesAsync("b", clock, leases => leases.ReapExpiredAsync(CancellationToken.None));
            var leased = await JobsAsync(all);
            Assert.All(leased, job => Assert.Equal((JobStatus.Leased, 1), (job.Status, job.AttemptCount)));
            var attemptsAllowed = leased.Single(job => job.Id == handedOver).MaxAttempts;

            clock.Advance(JobRetryPolicy.DefaultLeaseDuration + TimeSpan.FromSeconds(1));
            var expiredAt = clock.GetUtcNow();
            var pause = new PauseBeforeFirstSave();
            var firstReaper = Task.Run(() => WithLeasesAsync("b", clock, leases => leases.ReapExpiredAsync(CancellationToken.None), pause));
            await pause.Reached.Task.WaitAsync(Wait);
            // The other reaper passes while the rows are locked and unsaved: it returns without them.
            await WithLeasesAsync("a", clock, leases => leases.ReapExpiredAsync(CancellationToken.None)).WaitAsync(Wait);
            Assert.All(await JobsAsync(all), job => Assert.Equal(JobStatus.Leased, job.Status));
            pause.Release.TrySetResult();
            Assert.True(await firstReaper.WaitAsync(Wait) >= 3);
            // A later pass of either finds nothing of these left.
            await WithLeasesAsync("a", clock, leases => leases.ReapExpiredAsync(CancellationToken.None));

            await using var db = fixture.CreateContext();
            var jobs = await JobsAsync(all);
            Assert.All(jobs.Where(job => plain.Contains(job.Id)), job =>
            {
                Assert.Equal((JobStatus.RetryScheduled, "LEASE_EXPIRED", 1), (job.Status, job.LastErrorCode, job.AttemptCount));
                Assert.True(job.AvailableAt > expiredAt);
            });
            var handed = jobs.Single(job => job.Id == handedOver);
            Assert.Equal((JobStatus.RetryScheduled, ShutdownHandover.Code, expiredAt), (handed.Status, handed.LastErrorCode, handed.AvailableAt));
            // The interrupted write's attempt is not counted against it.
            Assert.Equal(attemptsAllowed + 1, handed.MaxAttempts);
            var attempts = await db.JobAttempts.AsNoTracking().Where(x => all.Contains(x.JobId)).ToListAsync();
            Assert.Equal(3, attempts.Count);
            Assert.All(attempts, attempt => Assert.Equal((expiredAt, false), (attempt.CompletedAt, attempt.Succeeded)));
            Assert.Equal(["LEASE_EXPIRED", "LEASE_EXPIRED", ShutdownHandover.Code], attempts.Select(x => x.ErrorCode ?? "").Order(StringComparer.Ordinal).ToArray());
            // One "started" event and one "handed back" event per job: a second reap would have written a third.
            foreach (var id in all)
                Assert.Equal(2, await db.IntegrationOutboxEvents.CountAsync(x => x.TenantId == seed.TenantId && x.AggregateId == id));
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // (R2) Worker A is alive but slow: its lease renewal read the job while the lease still ran and is saved only after worker
    // B's reaper handed the job back. The renewal is refused (the row moved on), so A learns that its lease is lost and stops;
    // it never extends a lease that is no longer its own, and its outcome can no longer be written.
    [PostgreSqlFact]
    public async Task R2_ARenewalThatLosesTheRaceToTheOtherWorkersReaper_IsRefused()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("sw-r2");
        try
        {
            var jobId = await AddJobAsync(seed, seed.JobType, clock);
            var leasedByA = await LeaseAsync("a", clock, onlyJobId: jobId) ?? throw new InvalidOperationException("A did not lease the job.");
            // The renewal comes a while into the run (at the moment of the lease it would change nothing and save nothing).
            clock.Advance(TimeSpan.FromSeconds(30));
            var pause = new PauseBeforeFirstSave();
            var renewal = Task.Run(() => WithLeasesAsync("a", clock, leases => leases.HeartbeatAsync(leasedByA.TenantId, jobId, leasedByA.LeaseToken, JobRetryPolicy.DefaultLeaseDuration, CancellationToken.None), pause));
            await pause.Reached.Task.WaitAsync(Wait);

            clock.Advance(JobRetryPolicy.DefaultLeaseDuration + TimeSpan.FromSeconds(1));
            Assert.True(await WithLeasesAsync("b", clock, leases => leases.ReapExpiredAsync(CancellationToken.None)) >= 1);
            pause.Release.TrySetResult();

            Assert.False(await renewal.WaitAsync(Wait));
            Assert.False(await WithLeasesAsync("a", clock, leases => leases.CompleteAsync(jobId, leasedByA.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));
            var job = Assert.Single(await JobsAsync([jobId]));
            Assert.Equal((JobStatus.RetryScheduled, "LEASE_EXPIRED"), (job.Status, job.LastErrorCode));
            Assert.Null(job.LeaseExpiresAt);
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // (Q1) A marketplace's quota bucket is counted in PostgreSQL (integration.take_rate_token), not in a worker: two processes,
    // each with its own limiter and pool, asking for the same bucket at the same time get exactly the bucket's tokens between
    // them. (No refill within the test: one token per 10 000 s.)
    [PostgreSqlFact]
    public async Task Q1_TwoProcessesTakingFromOneQuotaBucket_GetExactlyItsTokensBetweenThem()
    {
        var key = $"sw-q1:{Guid.NewGuid():N}";
        await using var sourceA = NpgsqlDataSource.Create(ConnectionString("a"));
        await using var sourceB = NpgsqlDataSource.Create(ConnectionString("b"));
        var limiters = new[] { new PostgresSharedRateLimiter(sourceA), new PostgresSharedRateLimiter(sourceB) };
        try
        {
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var asks = Enumerable.Range(0, 40).Select(index => Task.Run(async () =>
            {
                await start.Task;
                return (Process: index % 2, Taken: await limiters[index % 2].TryTakeAsync(key, 6, 0.0001, CancellationToken.None) == TimeSpan.Zero);
            })).ToArray();
            start.SetResult();
            var answers = await Task.WhenAll(asks).WaitAsync(Wait);

            Assert.Equal(6, answers.Count(answer => answer.Taken));
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.rate_limit_buckets WHERE \"Key\" = {key}");
        }
    }

    // (L1) A connection's lock group is read from the leased rows, so it holds across processes: while worker A runs a job of a
    // store's group, worker B leases no other job of that group, and does lease the store's job of another group.
    [PostgreSqlFact]
    public async Task L1_AConnectionsLockGroupHeldByOneWorkersJob_KeepsTheOtherWorkerOffThatGroupOnly()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("sw-l1");
        try
        {
            var first = await AddJobAsync(seed, seed.JobType, clock, lockGroup: "sw-orders");
            var sameGroup = await AddJobAsync(seed, seed.JobType, clock, lockGroup: "sw-orders");
            var otherGroup = await AddJobAsync(seed, seed.JobType, clock, lockGroup: "sw-stock");
            var leasedByA = await LeaseAsync("a", clock, onlyJobId: first) ?? throw new InvalidOperationException("A did not lease the job.");

            Assert.Null(await LeaseAsync("b", clock, onlyJobId: sameGroup));
            Assert.Equal(otherGroup, (await LeaseAsync("b", clock, onlyJobType: seed.JobType))?.Id);
            // A's job ends: the group is free for B.
            Assert.True(await WithLeasesAsync("a", clock, leases => leases.CompleteAsync(first, leasedByA.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));
            Assert.Equal(sameGroup, (await LeaseAsync("b", clock, onlyJobType: seed.JobType))?.Id);
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // 07-4: the time a job waited for its connection's earlier job on the other worker is lock wait, not "no free slot". Worker B's
    // own ledger never saw A's run, so it gives the whole wait to the slot; the database's attempts correct it. Another group's run
    // changes nothing, and the correction said twice moves nothing more. The jobs hold their group by name (stored) or, like almost
    // every job on live, by their type alone.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task L2_AWaitForTheOtherWorkersJobOfTheGroup_IsCountedAsLockWait(bool groupStored)
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("sw-l2");
        try
        {
            var first = groupStored ? await AddJobAsync(seed, seed.JobType, clock, lockGroup: "sw-orders") : await AddJobAsync(seed, MarketplaceJobTypes.ListingVerify, clock);
            var second = groupStored ? await AddJobAsync(seed, seed.JobType, clock, lockGroup: "sw-orders") : await AddJobAsync(seed, MarketplaceJobTypes.MarketplaceComparison, clock);
            var unrelated = groupStored ? await AddJobAsync(seed, seed.JobType, clock, lockGroup: "sw-stock") : await AddJobAsync(seed, MarketplaceJobTypes.ListingLookup, clock);
            foreach (var id in new[] { first, unrelated })
            {
                var leasedByA = await LeaseAsync("a", clock, onlyJobId: id) ?? throw new InvalidOperationException("A did not lease the job.");
                clock.Advance(TimeSpan.FromSeconds(40));
                Assert.True(await WithLeasesAsync("a", clock, leases => leases.CompleteAsync(id, leasedByA.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));
            }
            var allSlot = new JobAttemptStart("sw", false, query => new JobWaitBreakdown(0, 0, 0, 0, JobWaitLedger.Milliseconds(query.LeasedAt - query.EligibleAt)));
            var leasedByB = await WithLeasesAsync("b", clock, leases => leases.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, onlyJobId: second, attemptStart: allSlot))
                ?? throw new InvalidOperationException("B did not lease the job.");
            var wait = JobWaitLedger.Milliseconds(leasedByB.QueueWait!.Value);

            await using var db = Context("b", clock);
            await OtherCopyLockWaits.ApplyAsync(db, leasedByB, [], CancellationToken.None);
            await OtherCopyLockWaits.ApplyAsync(db, leasedByB, [], CancellationToken.None);

            var attempt = await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == second);
            // The jobs become runnable a part of a second after the clock's whole second at which A leased the first.
            Assert.InRange(attempt.WaitLockMs!.Value, 38_000, 40_000);
            Assert.Equal(wait, attempt.WaitLockMs + attempt.WaitSlotMs);
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // 07-4: worker A's earlier job of the group stopped half-way and went back to the queue (its attempt row is gone, so when it began
    // is not known), then 20 s passed. B's wait up to the hand-back has no known cause; at most the 20 s after it are "no free slot".
    // A hand-back B's own ledger saw changes nothing.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task L3_AWaitForAJobTheOtherWorkerHandedBack_IsNotCountedAsNoFreeSlot(bool seenByB)
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("sw-l3");
        try
        {
            var first = await AddJobAsync(seed, MarketplaceJobTypes.ListingVerify, clock);
            var second = await AddJobAsync(seed, MarketplaceJobTypes.MarketplaceComparison, clock);
            var leasedAt = clock.GetUtcNow();
            var leasedByA = await LeaseAsync("a", clock, onlyJobId: first) ?? throw new InvalidOperationException("A did not lease the job.");
            clock.Advance(TimeSpan.FromSeconds(40));
            Assert.True(await WithLeasesAsync("a", clock, leases => leases.CompleteAsync(first, leasedByA.LeaseToken, JobExecutionResult.Continue("sürüyor", TimeSpan.FromMinutes(5)), CancellationToken.None)));
            var handedBackAt = clock.GetUtcNow();
            clock.Advance(TimeSpan.FromSeconds(20));
            var leasedByB = await LeaseAllSlotAsync(second, clock);
            var wait = JobWaitLedger.Milliseconds(leasedByB.QueueWait!.Value);

            await using var db = Context("b", clock);
            IReadOnlyList<JobWaitLedger.Span> known = seenByB ? [new JobWaitLedger.Span(leasedAt, handedBackAt)] : [];
            await OtherCopyLockWaits.ApplyAsync(db, leasedByB, known, CancellationToken.None);
            await OtherCopyLockWaits.ApplyAsync(db, leasedByB, known, CancellationToken.None);

            var attempt = await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == second);
            Assert.Equal(0, attempt.WaitLockMs);
            Assert.Equal(seenByB ? wait : 20_000, attempt.WaitSlotMs);
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // 07-4: the job itself was leased and parked for its quota by worker A. Until the park's end its wait is not "no free slot"; when
    // the park's end is no longer recorded, none of the wait is.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task L4_AWaitInAParkOfTheOtherWorker_IsNotCountedAsNoFreeSlot(bool parkKept)
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("sw-l4");
        try
        {
            var jobId = await AddJobAsync(seed, MarketplaceJobTypes.ListingVerify, clock);
            clock.Advance(TimeSpan.FromSeconds(5));
            var leasedByA = await LeaseAsync("a", clock, onlyJobId: jobId) ?? throw new InvalidOperationException("A did not lease the job.");
            Assert.True(await WithLeasesAsync("a", clock, leases => leases.ParkForQuotaAsync(leasedByA.TenantId, jobId, leasedByA.LeaseToken, clock.GetUtcNow().AddSeconds(30), CancellationToken.None)));
            clock.Advance(TimeSpan.FromSeconds(40));
            await using var db = Context("b", clock);
            if (!parkKept) await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.job_quota_parks WHERE \"JobId\" = {jobId}");
            var leasedByB = await LeaseAllSlotAsync(jobId, clock);

            await OtherCopyLockWaits.ApplyAsync(db, leasedByB, [], CancellationToken.None);

            var attempt = await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == jobId);
            Assert.Equal(1, attempt.AttemptNumber);
            Assert.Equal(parkKept ? 10_000 : 0, attempt.WaitSlotMs);
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    private async Task<LeasedJob> LeaseAllSlotAsync(Guid jobId, StepClock clock)
    {
        var allSlot = new JobAttemptStart("sw", false, query => new JobWaitBreakdown(0, 0, 0, 0, JobWaitLedger.Milliseconds(query.LeasedAt - query.EligibleAt)));
        return await WithLeasesAsync("b", clock, leases => leases.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, onlyJobId: jobId, attemptStart: allSlot))
            ?? throw new InvalidOperationException("B did not lease the job.");
    }

    // (E1) A write's effect record is the write's idempotency across processes: it is saved before the request leaves, and
    // (tenant, effect type, idempotency key) is unique. While worker A's request is in flight, worker B (the job leased again
    // after A's lease ran out) reads the record as open, and a B that raced past that read cannot save its own record: its
    // send is never called.
    [PostgreSqlFact]
    public async Task E1_AWriteInFlightOnOneWorker_IsSeenOpenByTheOther_AndASecondRecordOfItCannotBeSaved()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("sw-e1");
        const string effectType = "SW_TEST_WRITE";
        var key = $"sw-e1:{Guid.NewGuid():N}";
        try
        {
            var sent = 0;
            var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sendByA = Task.Run(async () =>
            {
                await using var db = Context("a", clock);
                var guard = new ExternalEffectGuard(db, clock);
                var outcome = await guard.SendAsync(guard.New(seed.TenantId, effectType, key, seed.ConnectionId), async () =>
                {
                    Interlocked.Increment(ref sent);
                    inFlight.TrySetResult();
                    await answer.Task;
                    return AdapterResult<bool>.Success(true);
                }, CancellationToken.None);
                await db.SaveChangesAsync();
                return outcome.Outcome;
            });
            await inFlight.Task.WaitAsync(Wait);

            await using (var processB = Context("b", clock))
            {
                var guard = new ExternalEffectGuard(processB, clock);
                Assert.Equal(ExternalEffectGate.Open, ExternalEffectGuard.Gate(await guard.FindAsync(seed.TenantId, effectType, key, CancellationToken.None)));
            }
            await using (var racingB = Context("b", clock))
            {
                var guard = new ExternalEffectGuard(racingB, clock);
                await Assert.ThrowsAsync<DbUpdateException>(() => guard.SendAsync(guard.New(seed.TenantId, effectType, key, seed.ConnectionId), () =>
                {
                    Interlocked.Increment(ref sent);
                    return Task.FromResult(AdapterResult<bool>.Success(true));
                }, CancellationToken.None));
            }
            answer.TrySetResult();
            Assert.Equal(ExternalEffectSendOutcome.Accepted, await sendByA.WaitAsync(Wait));

            Assert.Equal(1, sent);
            await using var verification = fixture.CreateContext();
            var record = await verification.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.EffectType == effectType && x.IdempotencyKey == key);
            Assert.Equal(ExternalEffectGate.Done, ExternalEffectGuard.Gate(record));
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // (C1) Second worker A1: a start-up pass or periodic rebuild that is not a job (SingleCopyWork) runs on one worker copy at a
    // time. While copy A runs it, copy B's attempt is skipped without running; once A's run ends (also when it throws) the lock
    // is free and B runs it. Each copy takes the lock on its own unpooled connection, as two processes do.
    [PostgreSqlFact]
    public async Task C1_SingleCopyWork_RunsOnOneWorkerAtATime_AndIsFreeAgainWhenTheRunEnds()
    {
        var key = Random.Shared.NextInt64(1L << 40, long.MaxValue);
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        var byA = Task.Run(() => SingleCopyWork.TryRunAsync(ConnectionString("a"), key, async _ =>
        {
            Interlocked.Increment(ref runs);
            inside.TrySetResult();
            await finish.Task;
        }, CancellationToken.None));
        await inside.Task.WaitAsync(Wait);

        Assert.False(await SingleCopyWork.TryRunAsync(ConnectionString("b"), key, _ => { Interlocked.Increment(ref runs); return Task.CompletedTask; }, CancellationToken.None));
        finish.TrySetResult();
        Assert.True(await byA.WaitAsync(Wait));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SingleCopyWork.TryRunAsync(ConnectionString("b"), key, _ => throw new InvalidOperationException("the pass failed"), CancellationToken.None));
        Assert.True(await SingleCopyWork.TryRunAsync(ConnectionString("a"), key, _ => { Interlocked.Increment(ref runs); return Task.CompletedTask; }, CancellationToken.None));
        Assert.Equal(2, runs);
    }

    // (G1, closed 21 Dec 2026) Each copy holds its share of the dispatcher's slots (WorkerReplicas, rounded up, at least one), so
    // a lane of one slot had one slot on each copy. With more than one copy every dispatcher lease now counts the jobs running in
    // each lane on every copy from the leased rows (their current attempt's lane) against the fleet's slots (JobLaneSlots), under
    // the lease lock. A lane of one slot runs one job across both workers, also when B leases while A's lease is still inside its
    // transaction (B waits for A's commit, then counts A's job), and the lane is free again for either once A's job ends. The
    // shared slots hold the same way: one worker's lane beyond its reservation takes the fleet's one shared slot, and the other
    // worker's other lane then finds none, as within one dispatcher (DispatcherCore.HasRoom).
    [PostgreSqlFact]
    public async Task G1_ALanesSlotTargetHoldsAcrossTwoWorkers()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("sw-g1");
        var lane = $"sw-g1-{Guid.NewGuid():N}"[..20];
        var oneSlot = new JobLaneSlots(lane, [lane], [1], [0]);
        try
        {
            for (var i = 0; i < 4; i++) await AddJobAsync(seed, seed.JobType, clock, withConnection: false);

            var first = await LeaseAsync("a", clock, onlyJobType: seed.JobType, laneSlots: oneSlot) ?? throw new InvalidOperationException("A did not lease.");
            Assert.Null(await LeaseAsync("b", clock, onlyJobType: seed.JobType, laneSlots: oneSlot));
            Assert.Equal(1, await LeasedCountAsync(seed));

            // A's job ends; A's next lease stops inside its transaction (its job row locked, the lease lock held). B's lease waits
            // for A's commit and then counts A's new job: it gets nothing.
            Assert.True(await WithLeasesAsync("a", clock, leases => leases.CompleteAsync(first.Id, first.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));
            var pause = new PauseBeforeFirstSave();
            var leaseA = Task.Run(() => LeaseAsync("a", clock, onlyJobType: seed.JobType, laneSlots: oneSlot, interceptor: pause));
            await pause.Reached.Task.WaitAsync(Wait);
            var leaseB = Task.Run(() => LeaseAsync("b", clock, onlyJobType: seed.JobType, laneSlots: oneSlot));
            try { await WaitUntilBlockedAsync("b", leaseB); }
            finally
            {
                pause.Release.TrySetResult();
                // Ended before the clean-up also when the wait failed (WhenAny does not throw).
                await Task.WhenAny(leaseA);
            }
            var second = await leaseA.WaitAsync(Wait) ?? throw new InvalidOperationException("A did not lease again.");
            Assert.Null(await leaseB.WaitAsync(Wait));
            Assert.Equal(1, await LeasedCountAsync(seed));

            // A's job ends: the lane's slot is B's now.
            Assert.True(await WithLeasesAsync("a", clock, leases => leases.CompleteAsync(second.Id, second.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));
            var third = await LeaseAsync("b", clock, onlyJobType: seed.JobType, laneSlots: oneSlot) ?? throw new InvalidOperationException("B did not lease.");
            Assert.True(await WithLeasesAsync("b", clock, leases => leases.CompleteAsync(third.Id, third.LeaseToken, JobExecutionResult.Success(), CancellationToken.None)));

            // Shared slots: lanes x (nothing reserved, the one shared slot its share) and y (nothing of its own). A's lane x takes the
            // shared slot; B's lane y finds the fleet's shared slots used.
            string[] lanes = [$"{lane}x", $"{lane}y"];
            JobLaneSlots Shared(string name) => new(name, lanes, [0, 0], [1, 0]);
            Assert.NotNull(await LeaseAsync("a", clock, onlyJobType: seed.JobType, laneSlots: Shared(lanes[0])));
            Assert.Null(await LeaseAsync("b", clock, onlyJobType: seed.JobType, laneSlots: Shared(lanes[1])));
            Assert.Equal(1, await LeasedCountAsync(seed));
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // Returns once a session of the process waits for a lock another session holds; a run that ends first did not wait.
    private async Task WaitUntilBlockedAsync(string process, Task run)
    {
        var name = new NpgsqlConnectionStringBuilder(ConnectionString(process)).ApplicationName;
        await using var db = fixture.CreateContext();
        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            if (await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE application_name = {name} AND cardinality(pg_blocking_pids(pid)) > 0").SingleAsync() > 0) return;
            Assert.False(run.IsCompleted, $"worker {process} ended without waiting for the other's lock");
            await Task.Delay(20);
        }
        throw new TimeoutException($"Worker {process} neither waited for the other's lock nor ended.");
    }

    private async Task<int> LeasedCountAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId && x.Status == JobStatus.Leased);
    }

    // (O1) One copy: the dispatcher's lease passes no JobLaneSlots and no AcrossProcesses (WorkerReplicas.FleetSlots is null, the
    // cap and bulkheads stay as they are), and the lease sends exactly the commands it sent before the second-worker work: the
    // lease query and the lease's save, no advisory lock and no count of the lanes. The same lease with JobLaneSlots (more than
    // one copy) sends the lock and the count first, then the same two.
    [PostgreSqlFact]
    public async Task O1_WithOneCopy_TheLeaseSendsNoLockAndNoExtraQuery()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("sw-o1");
        var lane = $"sw-o1-{Guid.NewGuid():N}"[..20];
        try
        {
            for (var i = 0; i < 2; i++) await AddJobAsync(seed, seed.JobType, clock, withConnection: false);
            Assert.Null(WorkerReplicas.FleetSlots(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()));

            var oneCopy = new CommandRecorder();
            Assert.NotNull(await LeaseAsync("a", clock, onlyJobType: seed.JobType, interceptor: oneCopy));
            Assert.Equal(2, oneCopy.Commands.Count);
            Assert.Contains("FOR UPDATE OF job SKIP LOCKED", oneCopy.Commands[0], StringComparison.Ordinal);
            Assert.DoesNotContain(oneCopy.Commands, command => command.Contains("pg_advisory", StringComparison.Ordinal) || command.Contains("job_attempts attempt", StringComparison.Ordinal));

            var copies = new CommandRecorder();
            Assert.NotNull(await LeaseAsync("a", clock, onlyJobType: seed.JobType, laneSlots: new JobLaneSlots(lane, [lane], [2], [0]), interceptor: copies));
            Assert.Equal(4, copies.Commands.Count);
            Assert.Contains("pg_advisory_xact_lock", copies.Commands[0], StringComparison.Ordinal);
            Assert.Contains("job_attempts attempt", copies.Commands[1], StringComparison.Ordinal);
            Assert.Equal(oneCopy.Commands[0], copies.Commands[2]);
        }
        finally
        {
            await CleanupAsync(seed);
        }
    }

    // Keeps the text of every command the context sends.
    private sealed class CommandRecorder : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    // (G2, closed by A3) A job handed back for its quota is parked in the parking worker's memory (QuotaParking) and, with more
    // than one copy, recorded in integration.job_quota_parks in the hand-back's transaction. Every copy's lease then reads that
    // table (JobQuotaPark.Shared): worker B, which knows nothing of A's park, keeps off the job and off a job behind it in its lock
    // group until the park ends, then leases it. Without Shared (one copy) the lease is the earlier one: only the process's own
    // park counts, and the plain hand-back records nothing.
    [PostgreSqlFact]
    public async Task G2_AJobOneWorkerParkedForItsQuota_IsNotLeasedByTheOtherBeforeTheParkEnds()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("sw-g2");
        try
        {
            var jobId = await AddJobAsync(seed, seed.JobType, clock, priority: JobPriorityPolicy.Default, lockGroup: "sw-g2");
            var behind = await AddJobAsync(seed, seed.JobType, clock, priority: JobPriorityPolicy.Default + 1, lockGroup: "sw-g2");
            var (parkingA, parkingB) = (new QuotaParking(clock), new QuotaParking(clock));
            var leasedByA = await LeaseAsync("a", clock, onlyJobId: jobId) ?? throw new InvalidOperationException("A did not lease the job.");
            var until = clock.GetUtcNow().AddMinutes(5);
            Assert.True(parkingA.Park(jobId, until));
            Assert.True(await WithLeasesAsync("a", clock, leases => leases.ParkForQuotaAsync(leasedByA.TenantId, jobId, leasedByA.LeaseToken, until, CancellationToken.None)));
            Assert.Equal([until], await ParkedUntilAsync(jobId));

            // The parking worker itself keeps off it, and so does the other copy through the recorded park.
            Assert.Null(await LeaseAsync("a", clock, onlyJobId: jobId, quotaPark: parkingA.Now(clock.GetUtcNow()) with { Shared = true }));
            Assert.Null(await LeaseAsync("b", clock, onlyJobId: jobId, quotaPark: parkingB.Now(clock.GetUtcNow()) with { Shared = true }));
            Assert.Null(await LeaseAsync("b", clock, onlyJobId: behind, quotaPark: JobQuotaPark.SharedOnly));
            // One copy (no Shared): the recorded park is not read, as before the slice (the job behind is leased, then handed back).
            var oneCopy = await LeaseAsync("b", clock, onlyJobId: behind, quotaPark: parkingB.Now(clock.GetUtcNow()));
            Assert.NotNull(oneCopy);
            Assert.True(await WithLeasesAsync("b", clock, leases => leases.ReleaseAsync(oneCopy.TenantId, behind, oneCopy.LeaseToken, CancellationToken.None)));

            clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
            var leasedByB = await LeaseAsync("b", clock, onlyJobId: jobId, quotaPark: JobQuotaPark.SharedOnly);
            Assert.NotNull(leasedByB);
            // The plain hand-back (one copy) records no park; the next recorded park deletes the ended one.
            Assert.True(await WithLeasesAsync("b", clock, leases => leases.ParkForQuotaAsync(leasedByB.TenantId, jobId, leasedByB.LeaseToken, CancellationToken.None)));
            Assert.Equal([until], await ParkedUntilAsync(jobId));
            var behindLease = await LeaseAsync("b", clock, onlyJobId: behind) ?? throw new InvalidOperationException("B did not lease the job behind.");
            var later = clock.GetUtcNow().AddMinutes(1);
            Assert.True(await WithLeasesAsync("b", clock, leases => leases.ParkForQuotaAsync(behindLease.TenantId, behind, behindLease.LeaseToken, later, CancellationToken.None)));
            Assert.Empty(await ParkedUntilAsync(jobId));
            Assert.Equal([later], await ParkedUntilAsync(behind));
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.job_quota_parks WHERE \"JobId\" IN (SELECT \"Id\" FROM integration.jobs WHERE \"TenantId\" = {seed.TenantId})");
            await CleanupAsync(seed);
        }
    }

    // (G2b) The job retention removes recorded parks that ended more than a day ago (rows left after going back to one copy,
    // when nothing parks into the table any more); a running park and one that ended within the day stay.
    [PostgreSqlFact]
    public async Task G2b_TheJobRetentionRemovesParksThatEndedADayAgo()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var (old, recent, running) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = fixture.CreateContext();
        try
        {
            foreach (var (id, until) in new[] { (old, clock.GetUtcNow().AddDays(-2)), (recent, clock.GetUtcNow().AddHours(-1)), (running, clock.GetUtcNow().AddMinutes(5)) })
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO integration.job_quota_parks (\"JobId\", \"ParkedUntil\") VALUES ({id}, {until})");
            await new JobRetentionService(db, clock).PurgeAsync(TimeSpan.FromDays(30), TimeSpan.FromDays(30), TimeSpan.FromDays(30), 1, CancellationToken.None);
            Assert.Empty(await ParkedUntilAsync(old));
            Assert.Single(await ParkedUntilAsync(recent));
            Assert.Single(await ParkedUntilAsync(running));
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.job_quota_parks WHERE \"JobId\" IN ({old}, {recent}, {running})");
        }
    }

    private async Task<List<DateTimeOffset>> ParkedUntilAsync(Guid jobId)
    {
        await using var db = fixture.CreateContext();
        return await db.Database.SqlQuery<DateTimeOffset>($"SELECT \"ParkedUntil\" AS \"Value\" FROM integration.job_quota_parks WHERE \"JobId\" = {jobId}").ToListAsync();
    }

    // (G3, closed 21 Dec 2026) Which quota buckets are full is found by a request of the worker that waits for its token
    // (QuotaPressure). With more than one copy each copy records the buckets it finds full, with the connection + job type pairs it
    // learned to use them, and reads the others' every pass (QuotaFullBuckets, integration.quota_full_buckets). Worker B, which has
    // no request waiting and never ran the job type, holds the background job as A does; once A's last waiter ends, A's next pass
    // deletes the record and B's next pass reports the bucket open, and B leases the job. A copy that stops renewing its record
    // (it died) holds nothing past the record's end (QuotaFullBuckets.Lifetime), even before B passes again.
    [PostgreSqlFact]
    public async Task G3_ABackgroundJobOfABucketOneWorkerFoundFull_IsHeldByTheOtherWorkerToo()
    {
        var clock = new StepClock(DateTimeOffset.UtcNow);
        var seed = await SeedAsync("sw-g3");
        var (copyA, copyB) = ($"sw-g3-a-{Guid.NewGuid():N}", $"sw-g3-b-{Guid.NewGuid():N}");
        try
        {
            var jobId = await AddJobAsync(seed, seed.JobType, clock, priority: JobPriorityPolicy.Default);
            var key = $"sw-g3:{seed.ConnectionId:N}";
            var (pressureA, pressureB) = (new QuotaPressure(), new QuotaPressure());
            var (shareA, shareB) = (new QuotaFullBuckets(pressureA, copyA), new QuotaFullBuckets(pressureB, copyB));
            Task<bool> SyncAsync(string process, QuotaFullBuckets share) => WithContextAsync(process, clock, db => share.SyncAsync(db, clock.GetUtcNow(), CancellationToken.None));
            var maximumHold = TimeSpan.FromMinutes(30);
            Task<LeasedJob?> LeaseHeldAsync(string process, QuotaPressure pressure) => LeaseAsync(process, clock, onlyJobId: jobId, quotaHold: pressure.Held(clock.GetUtcNow(), maximumHold));
            // Only A ran the job type and only A has a request waiting for the bucket now.
            pressureA.Learn(seed.ConnectionId, seed.JobType, [key]);
            var waiting = pressureA.BeginWait(key, clock.GetUtcNow() - pressureA.Saturation - TimeSpan.FromSeconds(1));

            Assert.False(await SyncAsync("a", shareA));
            Assert.False(await SyncAsync("b", shareB));
            Assert.True(pressureB.IsFull(key, clock.GetUtcNow()));
            Assert.Null(await LeaseHeldAsync("a", pressureA));
            Assert.Null(await LeaseHeldAsync("b", pressureB));

            // A's last waiter ends: A's record goes at its next pass, B's next pass reports the bucket open and B leases the job.
            waiting.End(clock.GetUtcNow());
            Assert.False(await SyncAsync("a", shareA));
            Assert.True(await SyncAsync("b", shareB));
            var leased = await LeaseHeldAsync("b", pressureB) ?? throw new InvalidOperationException("B did not lease the job once the bucket opened.");
            Assert.Equal(jobId, leased.Id);
            Assert.True(await WithLeasesAsync("b", clock, leases => leases.ReleaseAsync(leased.TenantId, jobId, leased.LeaseToken, CancellationToken.None)));

            // Full again on A; then A stops passing. B holds the job until A's record runs out, then leases it.
            using var again = pressureA.BeginWait(key, clock.GetUtcNow() - pressureA.Saturation - TimeSpan.FromSeconds(1));
            await SyncAsync("a", shareA);
            await SyncAsync("b", shareB);
            Assert.Null(await LeaseHeldAsync("b", pressureB));
            clock.Advance(QuotaFullBuckets.Lifetime + TimeSpan.FromSeconds(1));
            Assert.Equal(jobId, (await LeaseHeldAsync("b", pressureB))?.Id);
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.quota_full_buckets WHERE \"Copy\" IN ({copyA}, {copyB})");
            await CleanupAsync(seed);
        }
    }

    private async Task<T> WithContextAsync<T>(string process, StepClock clock, Func<AppDbContext, Task<T>> action)
    {
        await using var db = Context(process, clock);
        return await action(db);
    }

    // (G4, closed by A2; one account since 22 Dec 2026) The headroom a near-limit bucket keeps for foreground work
    // (QuotaAwareWorkSettings.BackgroundShares) is a bucket in front of the shared one (QuotaLines). With two copies
    // (Worker:Replicas 2) both take it from one PostgreSQL bucket: their background requests together use the share (0.8) once,
    // whichever copy sends them (an idle copy strands nothing), and the rest of the bucket stays for a new-order read on either.
    // The marketplace's limit itself holds either way (Q1).
    [PostgreSqlFact]
    public async Task G4_BackgroundRequestsOfTwoWorkers_LeaveTheForegroundHeadroomOfABucket()
    {
        var key = $"pazarama:sw-g4-{Guid.NewGuid():N}:reads";
        var settings = new QuotaAwareWorkSettings(true, QuotaAwareWorkSettings.DefaultReleaseAfter, QuotaAwareWorkSettings.DefaultMaximumPark, JobQuotaHold.DefaultHeldAbovePriority, QuotaAwareWorkSettings.DefaultShares) { Replicas = 2 };
        Assert.Equal(0.8, settings.BackgroundShareFor(key));
        (double Capacity, double TokensPerSecond) bucket = (10, 0.0001);
        await using var sourceA = NpgsqlDataSource.Create(ConnectionString("a"));
        await using var sourceB = NpgsqlDataSource.Create(ConnectionString("b"));
        using var giveUp = new CancellationTokenSource();
        try
        {
            var taken = 0;
            // What the bucket itself gave and refused, seen where each copy asks PostgreSQL. The buckets do not refill within the
            // test, so once a copy's first in line is refused, nothing more goes through on that copy: no waiting to see.
            var limiterA = new RecordingLimiter(new PostgresSharedRateLimiter(sourceA));
            var limiterB = new RecordingLimiter(new PostgresSharedRateLimiter(sourceB));
            int Granted() => limiterA.Granted(key) + limiterB.Granted(key);
            async Task RefusedAsync(string process, RecordingLimiter limiter, string bucketKey)
            {
                await Task.WhenAny(limiter.Refused(bucketKey), Task.Delay(Wait));
                Assert.True(limiter.Refused(bucketKey).IsCompleted, $"worker {process} was never refused by {bucketKey}; the marketplace bucket gave {Granted()} tokens");
            }
            Task[] Requests(RecordingLimiter limiter, int count, bool background)
            {
                var lines = new QuotaLines { Settings = settings };
                var pressure = new QuotaPressure();
                return [.. Enumerable.Range(0, count).Select(_ => Task.Run(async () =>
                {
                    using var scope = JobQuotaScope.Enter(Guid.NewGuid(), background);
                    try
                    {
                        await SharedRateLimits.WaitAsync(limiter, key, bucket, TimeProvider.System, pressure, giveUp.Token, lines);
                        Interlocked.Increment(ref taken);
                    }
                    catch (OperationCanceledException) { }
                }))];
            }

            // Worker B is idle: worker A's six background requests all find leave in the share (eight of the ten tokens).
            var byA = Requests(limiterA, 6, background: true);
            await Task.WhenAll(byA).WaitAsync(Wait);
            Assert.Equal(6, Granted());
            // Both busy: only the share's last two go through, whichever copy asks.
            var share = QuotaAwareWorkSettings.BackgroundKey(key);
            byA = [.. byA, .. Requests(limiterA, 4, background: true)];
            var byB = Requests(limiterB, 4, background: true);
            await RefusedAsync("a", limiterA, share);
            await RefusedAsync("b", limiterB, share);
            Assert.Equal(8, Granted());
            // The two tokens left are the foreground's, on either copy; a third request finds the bucket empty.
            var foreground = Requests(limiterB, 3, background: false);
            await RefusedAsync("b", limiterB, key);
            Assert.Equal(10, Granted());
            giveUp.Cancel();
            await Task.WhenAll(byA.Concat(byB).Concat(foreground)).WaitAsync(Wait);

            Assert.Equal(10, Volatile.Read(ref taken));
        }
        finally
        {
            giveUp.Cancel();
            await using var db = fixture.CreateContext();
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.rate_limit_buckets WHERE \"Key\" IN ({key}, {QuotaAwareWorkSettings.BackgroundKey(key)})");
        }
    }

    // The shared limiter, with its answers per bucket: how many tokens it gave, and a task that ends at the first refusal.
    private sealed class RecordingLimiter(ISharedRateLimiter inner) : ISharedRateLimiter
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> granted = new(StringComparer.Ordinal);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource> refused = new(StringComparer.Ordinal);

        public int Granted(string key) => granted.GetValueOrDefault(key);
        public Task Refused(string key) => RefusalOf(key).Task;

        public async ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken)
        {
            var wait = await inner.TryTakeAsync(key, capacity, tokensPerSecond, cancellationToken);
            if (wait <= TimeSpan.Zero) granted.AddOrUpdate(key, 1, (_, count) => count + 1);
            else RefusalOf(key).TrySetResult();
            return wait;
        }

        private TaskCompletionSource RefusalOf(string key) => refused.GetOrAdd(key, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    private async Task<List<IntegrationJob>> JobsAsync(IReadOnlyCollection<Guid> ids)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync();
    }

    // With laneSlots the attempt is leased for its lane (as the dispatcher's AttemptStart writes it), so the next count sees it.
    private Task<LeasedJob?> LeaseAsync(string process, StepClock clock, Guid? onlyJobId = null, string? onlyJobType = null, JobQuotaHold? quotaHold = null, JobQuotaPark? quotaPark = null,
        JobLaneSlots? laneSlots = null, IInterceptor? interceptor = null) =>
        WithLeasesAsync(process, clock, leases => leases.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None,
            onlyJobType: onlyJobType, onlyJobId: onlyJobId, quotaHold: quotaHold, quotaPark: quotaPark,
            attemptStart: laneSlots is null ? null : new JobAttemptStart(laneSlots.Lane, false), laneSlots: laneSlots), interceptor);

    private async Task<T> WithLeasesAsync<T>(string process, StepClock clock, Func<JobLeaseService, Task<T>> action, IInterceptor? interceptor = null)
    {
        await using var db = Context(process, clock, interceptor);
        return await action(JobLeases.For(db, fixture.TokenHasher, clock));
    }

    // One "process": its own pool (Npgsql pools by connection string), its own context.
    private static string ConnectionString(string process) =>
        new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")) { ApplicationName = $"sw-worker-{process}" }.ConnectionString;

    private static AppDbContext Context(string process, TimeProvider clock, IInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString(process));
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
        return new(tenant.Id, connection.Id, $"SW_TEST_{Guid.NewGuid():N}"[..20].ToUpperInvariant());
    }

    private async Task<Guid> AddJobAsync(Seed seed, string jobType, StepClock clock, int priority = 1, string? lockGroup = null, bool withConnection = true)
    {
        var id = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        JobEnqueuer.Add(db, new IntegrationJobRequest(seed.TenantId, withConnection ? seed.ConnectionId : null, jobType, "{}", $"sw:{id:N}", "sw-test", clock.GetUtcNow().AddMinutes(-5))
        {
            Id = id,
            Priority = priority,
            LockGroup = lockGroup
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task CleanupAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.job_attempts WHERE \"TenantId\" = {seed.TenantId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.outbox_events WHERE \"TenantId\" = {seed.TenantId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = {seed.TenantId}");
        await db.ExternalEffectRecords.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.connection_backoffs WHERE \"ConnectionId\" = {seed.ConnectionId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.platform_connections WHERE \"TenantId\" = {seed.TenantId}");
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM iam.tenants WHERE \"Id\" = {seed.TenantId}");
    }

    // Holds the context's first save (inside its transaction when it has one: the rows it read FOR UPDATE stay locked, nothing
    // is committed) until released.
    private sealed class PauseBeforeFirstSave : SaveChangesInterceptor
    {
        private int fired;
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref fired, 1) == 0)
            {
                Reached.TrySetResult();
                await Release.Task;
            }
            return result;
        }
    }

    // Whole seconds: PostgreSQL keeps microseconds, and the tests compare moments read back with the clock's.
    private sealed class StepClock(DateTimeOffset start) : TimeProvider
    {
        private long ticks = start.UtcTicks - (start.UtcTicks % TimeSpan.TicksPerSecond);
        public void Advance(TimeSpan delta) => Interlocked.Add(ref ticks, delta.Ticks);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
    }
}
