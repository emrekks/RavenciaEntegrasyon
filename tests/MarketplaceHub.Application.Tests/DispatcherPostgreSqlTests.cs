using System.Collections.Concurrent;
using System.Text.Json;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using MarketplaceHub.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// Queue phase 2 (27 Nov 2026), the dispatcher against PostgreSQL: the per-store cap in the lease query, the census query,
// and the real Worker with Worker:LaneModel=dispatcher over a mixed stream, against the same stream on today's flexible lanes.
// The end-to-end test runs each model in a database of its own (created and dropped here), so no other test's job is leased.
[Collection("postgres-integration")]
public sealed class DispatcherPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture, ITestOutputHelper output) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task TheLeaseHoldsAStoresCappedJobsAtTheCapAndNeverItsOrderReadsOrUserWork()
    {
        var tenant = ScheduledPolicyIsolationTests.NewTenant("dispatcher-cap");
        var store = Guid.NewGuid();
        var other = Guid.NewGuid();
        var cap = DispatcherLanes.ConnectionCap(DispatcherSettings.Default);
        var background = DispatcherLanes.All().First(lane => lane.Name == DispatcherLanes.Background);
        var orders = DispatcherLanes.All().First(lane => lane.Name == DispatcherLanes.OrderReads);
        var user = DispatcherLanes.All().First(lane => lane.Name == DispatcherLanes.User);
        await using var seed = fixture.CreateContext();
        try
        {
            seed.Tenants.Add(tenant);
            var past = DateTimeOffset.UtcNow.AddMinutes(-1);
            // Background reads of four lock groups for one store, one for another store, an order read and a user action.
            string[] types = [MarketplaceJobTypes.ReturnReconciliation, MarketplaceJobTypes.StockReconciliation, MarketplaceJobTypes.TrendyolFinanceSync, MarketplaceJobTypes.ReferenceSync];
            Guid Add(Guid connection, string type, int priority, string key)
            {
                var id = Guid.NewGuid();
                JobEnqueuer.Add(seed, new IntegrationJobRequest(tenant.Id, connection, type, "{}", $"cap:{key}", "test", past) { Priority = priority, Id = id });
                return id;
            }
            var storeReads = types.Select(type => Add(store, type, 4, type)).ToArray();
            var otherRead = Add(other, MarketplaceJobTypes.StockReconciliation, 4, "other");
            var orderRead = Add(store, MarketplaceJobTypes.N11OrderSync, 0, "orders");
            var userAction = Add(store, MarketplaceJobTypes.ShipmentAction, JobPriorityPolicy.UserAction, "user");
            await seed.SaveChangesAsync();

            // Each lease names its job (onlyJobId): other tests' jobs in the shared database are never leased.
            // Three of the store's background reads (the default cap), then the cap holds the fourth; the other store's read still goes.
            Assert.Equal(3, cap.Cap);
            Assert.NotNull(await Lease(storeReads[0], background, cap));
            Assert.NotNull(await Lease(storeReads[1], background, cap));
            Assert.NotNull(await Lease(storeReads[2], background, cap));
            Assert.Null(await Lease(storeReads[3], background, cap));
            Assert.NotNull(await Lease(otherRead, background, cap));
            // Order reads and user work are not capped (and do not count).
            Assert.NotNull(await Lease(orderRead, orders, cap));
            Assert.NotNull(await Lease(userAction, user, cap));
            // Without the cap (the earlier lane models) the store's fourth read is leased.
            Assert.NotNull(await Lease(storeReads[3], background, null));

            async Task<LeasedJob?> Lease(Guid jobId, WorkerLane lane, JobConnectionCap? connectionCap)
            {
                await using var db = fixture.CreateContext();
                return await JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider).TryLeaseAsync(TimeSpan.FromMinutes(2), lane.MaximumPriority, lane.MinimumPriority, CancellationToken.None,
                    includedJobTypes: [.. lane.IncludedJobTypes], excludedJobTypes: [.. lane.ExcludedJobTypes], connectionCap: connectionCap, onlyJobId: jobId);
            }
        }
        finally
        {
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.job_attempts WHERE \"TenantId\" = {tenant.Id}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.outbox_events WHERE \"TenantId\" = {tenant.Id}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = {tenant.Id}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM iam.tenants WHERE \"Id\" = {tenant.Id}");
        }
    }

    [PostgreSqlFact]
    public async Task TheCensusListsRunnableJobsAndLeavesOutABackedOffConnection()
    {
        var prefix = $"TEST_CENSUS_{Guid.NewGuid():N}"[..30];
        var tenant = ScheduledPolicyIsolationTests.NewTenant("dispatcher-census");
        var backedOff = Guid.NewGuid();
        await using var seed = fixture.CreateContext();
        try
        {
            seed.Tenants.Add(tenant);
            var now = DateTimeOffset.UtcNow;
            void Add(string name, DateTimeOffset availableAt, int priority = 4, Guid? connection = null, string? lockGroup = null) =>
                JobEnqueuer.Add(seed, new IntegrationJobRequest(tenant.Id, connection, $"{prefix}_{name}", "{}", $"census:{name}", "test", availableAt) { Priority = priority, LockGroup = lockGroup });
            Add("NOW", now.AddMinutes(-1));
            Add("USER", now.AddMinutes(-1), priority: -3);
            Add("LATER", now.AddMinutes(5));
            Add("BACKOFF", now.AddMinutes(-1), connection: backedOff, lockGroup: "test");
            Add("OTHERGROUP", now.AddMinutes(-1), connection: backedOff, lockGroup: "other");
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.connection_backoffs ("ConnectionId", "LockGroup", "Until", "Reason") VALUES ({backedOff}, 'test', {now.AddMinutes(2)}, 'test')
                """);
            await using var db = fixture.CreateContext();
            var kinds = (await QueueHealthService.RunnableJobKindsAsync(db, now, CancellationToken.None))
                .Where(kind => kind.JobType.StartsWith(prefix, StringComparison.Ordinal))
                .Select(kind => $"{kind.JobType[(prefix.Length + 1)..]}:{kind.Priority}").Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(["NOW:4", "OTHERGROUP:4", "USER:-3"], kinds);
        }
        finally
        {
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.connection_backoffs WHERE \"ConnectionId\" = {backedOff}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.outbox_events WHERE \"TenantId\" = {tenant.Id}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = {tenant.Id}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM iam.tenants WHERE \"Id\" = {tenant.Id}");
        }
    }

    // Review of 27 Nov (C1): the census names the store that alone holds a kind (a running job in its lock group, an order read
    // queued ahead of a status scan or a reconciliation in the same lock group), and the lease refuses the deferred job for the
    // same reason; a kind nothing holds is free (HeldBy null).
    [PostgreSqlFact]
    public async Task TheCensusNamesTheStoreThatHoldsAKindAndTheLeaseDefersForTheSameReason()
    {
        var tenant = ScheduledPolicyIsolationTests.NewTenant("dispatcher-held");
        Guid busyStore = Guid.NewGuid(), orderStore = Guid.NewGuid(), freeStore = Guid.NewGuid();
        Assert.Equal(MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.N11OrderSync), MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.OrderReconciliation));
        Assert.Equal(MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.N11OrderSync), MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.OrderStatusSync));
        var settings = DispatcherSettings.Default;
        await using var seed = fixture.CreateContext();
        try
        {
            seed.Tenants.Add(tenant);
            var now = DateTimeOffset.UtcNow;
            Guid Add(Guid connection, string type, int priority, string key)
            {
                var id = Guid.NewGuid();
                JobEnqueuer.Add(seed, new IntegrationJobRequest(tenant.Id, connection, type, "{}", $"held:{key}", "test", now.AddMinutes(-1)) { Priority = priority, Id = id });
                return id;
            }
            var running = Add(busyStore, MarketplaceJobTypes.N11OrderSync, 0, "running");
            Add(busyStore, MarketplaceJobTypes.OrderStatusSync, 0, "busy-scan");
            var orderRead = Add(orderStore, MarketplaceJobTypes.N11OrderSync, 0, "order-read");
            Add(orderStore, MarketplaceJobTypes.OrderStatusSync, 0, "deferred-scan");
            var reconciliation = Add(orderStore, MarketplaceJobTypes.OrderReconciliation, 4, "deferred-reconciliation");
            Add(freeStore, MarketplaceJobTypes.StockReconciliation, 4, "free");
            await seed.SaveChangesAsync();
            await seed.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE integration.jobs SET "Status" = 'LEASED', "LeaseExpiresAt" = {now.AddMinutes(2)} WHERE "Id" = {running}
                """);

            await using var db = fixture.CreateContext();
            var bulkhead = BulkheadSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Worker:LaneModel"] = "dispatcher" }).Build(), true)
                .For(DispatcherLanes.OrderReads, WorkerLanes.DefaultHotPriorityCeiling);
            var rows = await QueueHealthService.RunnableJobKindsAsync(db, now, CancellationToken.None, DispatcherLanes.ConnectionCap(settings),
                DispatcherLanes.DeferredRules(settings), DispatcherLanes.DeferralFor(DispatcherLanes.StatusScans, settings), bulkhead);
            var mine = rows.Where(row => row.ConnectionId is { } id && (id == busyStore || id == orderStore || id == freeStore))
                .Select(row => $"{Name(row.ConnectionId)}:{row.JobType}:{Name(row.HeldBy)}").Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(new[]
            {
                $"busy:{MarketplaceJobTypes.OrderStatusSync}:busy",
                $"free:{MarketplaceJobTypes.StockReconciliation}:-",
                $"orders:{MarketplaceJobTypes.N11OrderSync}:-",
                $"orders:{MarketplaceJobTypes.OrderReconciliation}:orders",
                $"orders:{MarketplaceJobTypes.OrderStatusSync}:orders"
            }.Order(StringComparer.Ordinal), mine);

            // The lease defers the reconciliation for the store's queued order read, and takes it without the deferral.
            var background = DispatcherLanes.All().First(lane => lane.Name == DispatcherLanes.Background);
            Assert.Null(await Lease(reconciliation, background, DispatcherLanes.DeferralFor(DispatcherLanes.Background, settings)));
            Assert.NotNull(await Lease(reconciliation, background, null));
            // The order read now waits for the reconciliation's lock group (the lease's own busy rule), not for a deferral.
            Assert.Null(await Lease(orderRead, DispatcherLanes.All().First(lane => lane.Name == DispatcherLanes.OrderReads), null));

            string Name(Guid? id) => id == busyStore ? "busy" : id == orderStore ? "orders" : id == freeStore ? "free" : id is null ? "-" : "other";
            async Task<LeasedJob?> Lease(Guid jobId, WorkerLane lane, JobDeferral? deferral)
            {
                await using var leaseDb = fixture.CreateContext();
                return await JobLeases.For(leaseDb, fixture.TokenHasher, fixture.TimeProvider).TryLeaseAsync(TimeSpan.FromMinutes(2), lane.MaximumPriority, lane.MinimumPriority, CancellationToken.None,
                    includedJobTypes: [.. lane.IncludedJobTypes], excludedJobTypes: [.. lane.ExcludedJobTypes], onlyJobId: jobId, deferral: deferral);
            }
        }
        finally
        {
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.job_attempts WHERE \"TenantId\" = {tenant.Id}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.outbox_events WHERE \"TenantId\" = {tenant.Id}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = {tenant.Id}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM iam.tenants WHERE \"Id\" = {tenant.Id}");
        }
    }

    // Second correctness review (28 Nov, M1): only a new-order read the lease could take now defers a status scan. A recovery
    // read (priority 6, the kind the quota hold holds) or a first-import read (priority -1) of the store does not; a runnable
    // new-order read does, the census says so too (HeldBy), and once that read has run the status scan is leased.
    [PostgreSqlFact]
    public async Task OnlyARunnableNewOrderReadDefersAStatusScan()
    {
        var tenant = ScheduledPolicyIsolationTests.NewTenant("dispatcher-defer");
        Guid recoveryStore = Guid.NewGuid(), initialStore = Guid.NewGuid(), orderStore = Guid.NewGuid();
        var settings = DispatcherSettings.Default;
        var statusLane = DispatcherLanes.All().First(lane => lane.Name == DispatcherLanes.StatusScans);
        var ordersLane = DispatcherLanes.All().First(lane => lane.Name == DispatcherLanes.OrderReads);
        var deferral = DispatcherLanes.DeferralFor(DispatcherLanes.StatusScans, settings);
        Assert.NotNull(deferral);
        // Each status scan shares its lock group with the read next to it: only the rule decides.
        Assert.Equal(MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.PttAvmOrderRecoverySync), MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.PttAvmOrderStatusSync));
        Assert.Equal(MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.N11OrderSync), MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.OrderStatusSync));
        await using var seed = fixture.CreateContext();
        try
        {
            seed.Tenants.Add(tenant);
            var now = DateTimeOffset.UtcNow;
            Guid Add(Guid connection, string type, int priority, string key)
            {
                var id = Guid.NewGuid();
                JobEnqueuer.Add(seed, new IntegrationJobRequest(tenant.Id, connection, type, "{}", $"defer:{key}", "test", now.AddMinutes(-1)) { Priority = priority, Id = id });
                return id;
            }
            Add(recoveryStore, MarketplaceJobTypes.PttAvmOrderRecoverySync, JobPriorityPolicy.Recovery, "recovery");
            var recoveryScan = Add(recoveryStore, MarketplaceJobTypes.PttAvmOrderStatusSync, 0, "recovery-scan");
            Add(initialStore, MarketplaceJobTypes.N11OrderSync, JobPriorityPolicy.InitialDataSync, "initial");
            var initialScan = Add(initialStore, MarketplaceJobTypes.OrderStatusSync, 0, "initial-scan");
            var orderRead = Add(orderStore, MarketplaceJobTypes.N11OrderSync, 0, "order-read");
            var orderScan = Add(orderStore, MarketplaceJobTypes.OrderStatusSync, 0, "order-scan");
            await seed.SaveChangesAsync();

            await using (var db = fixture.CreateContext())
            {
                var rows = await QueueHealthService.RunnableJobKindsAsync(db, now, CancellationToken.None, DispatcherLanes.ConnectionCap(settings),
                    DispatcherLanes.DeferredRules(settings), deferral, null);
                Guid? HeldBy(Guid store, string type) => rows.Single(row => row.ConnectionId == store && row.JobType == type).HeldBy;
                Assert.Null(HeldBy(recoveryStore, MarketplaceJobTypes.PttAvmOrderStatusSync));
                Assert.Null(HeldBy(initialStore, MarketplaceJobTypes.OrderStatusSync));
                Assert.Equal(orderStore, HeldBy(orderStore, MarketplaceJobTypes.OrderStatusSync));
            }
            // The lease agrees with the census.
            Assert.NotNull(await Lease(recoveryScan, statusLane, deferral));
            Assert.NotNull(await Lease(initialScan, statusLane, deferral));
            Assert.Null(await Lease(orderScan, statusLane, deferral));
            // The order read runs and ends; the status scan goes next.
            Assert.NotNull(await Lease(orderRead, ordersLane, null));
            await seed.Database.ExecuteSqlInterpolatedAsync($"UPDATE integration.jobs SET \"Status\" = 'SUCCEEDED', \"LeaseExpiresAt\" = NULL WHERE \"Id\" = {orderRead}");
            Assert.NotNull(await Lease(orderScan, statusLane, deferral));

            async Task<LeasedJob?> Lease(Guid jobId, WorkerLane lane, JobDeferral? jobDeferral)
            {
                await using var leaseDb = fixture.CreateContext();
                return await JobLeases.For(leaseDb, fixture.TokenHasher, fixture.TimeProvider).TryLeaseAsync(TimeSpan.FromMinutes(2), lane.MaximumPriority, lane.MinimumPriority, CancellationToken.None,
                    includedJobTypes: [.. lane.IncludedJobTypes], excludedJobTypes: [.. lane.ExcludedJobTypes], onlyJobId: jobId,
                    connectionCap: DispatcherLanes.ConnectionCap(settings), deferral: jobDeferral);
            }
        }
        finally
        {
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.job_attempts WHERE \"TenantId\" = {tenant.Id}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.outbox_events WHERE \"TenantId\" = {tenant.Id}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = {tenant.Id}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM iam.tenants WHERE \"Id\" = {tenant.Id}");
        }
    }

    // CI failures of 11 Dec 2026 (lane main-4, Validate runs 48822724086 and 48855905096, the lease EXPLAIN in both): the plan
    // test below timed out in EXPLAIN ANALYZE of the lease query (30 s command timeout; the test took 52 s and 1 m 28 s) and passed
    // on a rerun. Its plan costs 14 000 to 32 000 on stale statistics and 122 000 to 130 000 after ANALYZE, which straddles
    // PostgreSQL's jit_above_cost (100 000); CI's PostgreSQL image has JIT, and compiling this 95-parameter statement is the likely
    // cost of those seconds (inferred from the plan costs and the same symptom in the dashboard equivalence tests of 13 Nov; JIT
    // could not be run on the local PostgreSQL, which has no LLVM). The panel's own connections send jit=off
    // (DependencyInjection.WithoutJit); the test connections now do too, both the fixture's and the ones this class opens, and
    // Validate's PostgreSQL lanes add it to their connection string. This pins it, on any PostgreSQL.
    [PostgreSqlFact]
    public async Task TheTestConnectionsRunWithoutJit()
    {
        await using var db = fixture.CreateContext();
        Assert.Equal("off", await db.Database.SqlQuery<string>($"SELECT current_setting('jit') AS \"Value\"").SingleAsync());
        await using var connection = new Npgsql.NpgsqlConnection(PostgreSqlTenantIsolationFixture.ConnectionString());
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT current_setting('jit')", connection);
        Assert.Equal("off", (string?)await command.ExecuteScalarAsync());
    }

    // Load-lane check of 28 Nov and the CI failure of 690e46b20: the deferral's "a job ahead" set must be read once per query,
    // never once per candidate or census row. A per-candidate EXISTS over integration.jobs ran a lease on a 200 000-job queue
    // past the 30 s command timeout; the first fix was a CTE referenced once, which PostgreSQL inlines back into the
    // per-candidate EXISTS (and the census's into a per-row scan of its runnable rows). The plans are asserted, not the clock
    // (project rule since 28 Nov: no timing assertions outside the Load lane): on a 40 000-job queue, with stale statistics and after ANALYZE,
    // the deferral set is a materialized step the lease and the census each scan once, the lease with the cap and the deferral reads
    // at most a few times the buffers of the lease without them, and the census reads its runnable rows and the bulkhead holders
    // once. Loop counts over integration.jobs and times are printed only (the base lease checks every visited candidate, and the
    // number visited depends on the other jobs in the database).
    [PostgreSqlFact]
    public async Task TheDeferralIsReadOnceNotPerCandidateInTheLeaseAndTheCensusPlans()
    {
        var tenants = Enumerable.Range(0, 60).Select(index => ScheduledPolicyIsolationTests.NewTenant($"dispatcher-plan-{index}")).ToList();
        var tenantIds = tenants.Select(tenant => tenant.Id).ToArray();
        var correlation = $"plan-{Guid.NewGuid():N}";
        await using var seed = fixture.CreateContext();
        try
        {
            seed.Tenants.AddRange(tenants);
            await seed.SaveChangesAsync();
            string[] types = [MarketplaceJobTypes.StockReconciliation, MarketplaceJobTypes.OrderReconciliation, MarketplaceJobTypes.TrendyolFinanceSync, MarketplaceJobTypes.OrderStatusSync, MarketplaceJobTypes.ReferenceSync];
            // CI of 8 Dec 2026: "as inserted" took whatever statistics the earlier tests and autovacuum had left, so the census
            // plan changed from run to run (the inlined busy step scanned integration.jobs once per runnable row: 39 958 loops).
            // The statistics are now set by the test, and stale the way a late autovacuum leaves them on live: analyzed while
            // many jobs were running, which have ended since.
            await seed.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.jobs ("Id", "TenantId", "ConnectionId", "JobType", "PayloadJson", "PayloadVersion", "PayloadHash", "JobDedupKey", "EffectIdempotencyKey", "Priority", "Status", "AvailableAt", "AttemptCount", "CorrelationId", "Version", "CreatedAt", "LeaseExpiresAt")
                SELECT gen_random_uuid(), ({tenantIds}::uuid[])[1 + (n % 60)], md5({correlation} || 'stale' || (n % 600))::uuid, {MarketplaceJobTypes.StockReconciliation}, chr(123) || chr(125), 1, 'h',
                       {correlation} || ':stale:' || n, {correlation} || ':stale:' || n, 4, 'LEASED', now(), 1, {correlation} || ':stale', 0, now(), now() + interval '10 minutes'
                FROM generate_series(1, {StaleRunningJobs}) AS n
                """);
            await seed.Database.ExecuteSqlRawAsync("ANALYZE integration.jobs");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"CorrelationId\" = {correlation + ":stale"}");
            // 40 000 runnable jobs over 60 tenants and 600 stores, a new-order read on every tenth store, a few running (each with its attempt counted, as a real lease has).
            await seed.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.jobs ("Id", "TenantId", "ConnectionId", "JobType", "PayloadJson", "PayloadVersion", "PayloadHash", "JobDedupKey", "EffectIdempotencyKey", "Priority", "Status", "AvailableAt", "AttemptCount", "CorrelationId", "Version", "CreatedAt")
                SELECT gen_random_uuid(), ({tenantIds}::uuid[])[1 + (n % 60)], md5({correlation} || (n % 600))::uuid,
                       CASE WHEN n % 6000 < 60 THEN {MarketplaceJobTypes.OrderSync} ELSE ({types}::text[])[1 + (n % 5)] END, chr(123) || chr(125), 1, 'h', {correlation} || ':' || n, {correlation} || ':' || n,
                       CASE WHEN n % 6000 < 60 OR n % 5 = 3 THEN 0 ELSE 4 END, CASE WHEN n % 997 = 0 THEN 'LEASED' ELSE 'PENDING' END,
                       now() - (n || ' seconds')::interval, CASE WHEN n % 997 = 0 THEN 1 ELSE 0 END, {correlation}, 0, now() - (n || ' seconds')::interval
                FROM generate_series(1, 40000) AS n
                """);
            await seed.Database.ExecuteSqlInterpolatedAsync($"UPDATE integration.jobs SET \"LeaseExpiresAt\" = now() + interval '10 minutes' WHERE \"CorrelationId\" = {correlation} AND \"Status\" = 'LEASED'");
            var settings = DispatcherSettings.Default;
            var background = DispatcherLanes.All().First(lane => lane.Name == DispatcherLanes.Background);
            var bulkhead = BulkheadSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Worker:LaneModel"] = "dispatcher" }).Build(), true)
                .For(DispatcherLanes.OrderReads, WorkerLanes.DefaultHotPriorityCeiling);
            foreach (var state in new[] { "as inserted (statistics stale: analyzed while many jobs ran)", "after ANALYZE" })
            {
                if (state == "after ANALYZE") await seed.Database.ExecuteSqlRawAsync("ANALYZE integration.jobs");
                var plain = await LeasePlanAsync(withDeferral: false);
                var deferred = await LeasePlanAsync(withDeferral: true);
                var census = await PlanOfAsync("held_by", async db => await QueueHealthService.RunnableJobKindsAsync(db, DateTimeOffset.UtcNow, CancellationToken.None, DispatcherLanes.ConnectionCap(settings),
                    DispatcherLanes.DeferredRules(settings), DispatcherLanes.DeferralFor(DispatcherLanes.StatusScans, settings), bulkhead));
                output.WriteLine($"{state}: lease without {plain.Buffers} buffers, jobs scans in up to {plain.JobsLoops} loops, {plain.Milliseconds:0} ms; " +
                    $"with the cap and the deferral {deferred.Buffers} buffers, up to {deferred.JobsLoops} loops, {deferred.Milliseconds:0} ms; " +
                    $"census {census.Buffers} buffers, runnable scanned in up to {census.CteLoops.GetValueOrDefault("runnable")} loops, deferral set in up to {census.CteLoops.GetValueOrDefault("deferring_pairs")}, {census.Milliseconds:0} ms");
                Assert.True(deferred.Buffers <= (plain.Buffers * 3) + 2_000, $"{state}: the lease with the deferral read {deferred.Buffers} buffers, without it {plain.Buffers}");
                // The lane's due jobs are read from the table in one pass, then only from that step, however many stores wait.
                Assert.True(plain.CteLoops.ContainsKey("due") && deferred.CteLoops.ContainsKey("due"), $"{state}: the lease read the due jobs again for every store");
                // The deferral set is its own materialized step, scanned once (an inlined copy runs once per candidate or row).
                Assert.True(deferred.CteLoops.TryGetValue("deferring_pairs", out var leaseLoops) && leaseLoops <= 1, $"{state}: the lease scanned the deferral set in {leaseLoops} loops (none: inlined)");
                Assert.True(census.CteLoops.TryGetValue("deferring_pairs", out var censusLoops) && censusLoops <= 1, $"{state}: the census scanned the deferral set in {censusLoops} loops (none: inlined)");
                Assert.True(census.CteLoops.GetValueOrDefault("runnable") <= 1, $"{state}: the census scanned its runnable rows in {census.CteLoops.GetValueOrDefault("runnable")} loops");
                // The bulkhead holders are read once, not joined to the running jobs for every runnable row.
                Assert.True(census.JobsLoops <= 1, $"{state}: the census scanned integration.jobs in {census.JobsLoops} loops");
                // The queue depth (RunnableDepthAsync) and /health/queues (OldestRunnableAvailableAtAsync) have the same busy step: read once too.
                var depth = await PlanOfAsync("AS \"Count\"", db => QueueHealthService.RunnableDepthAsync(db, tenantIds[0], DateTimeOffset.UtcNow, CancellationToken.None));
                var oldest = await PlanOfAsync("\"OldestAvailableAt\"", async db => await QueueHealthService.OldestRunnableAvailableAtAsync(db, (_, _) => DispatcherLanes.Background, DateTimeOffset.UtcNow, CancellationToken.None));
                output.WriteLine($"{state}: runnable depth {depth.Buffers} buffers, jobs scans in up to {depth.JobsLoops} loops, {depth.Milliseconds:0} ms; " +
                    $"oldest runnable {oldest.Buffers} buffers, up to {oldest.JobsLoops} loops, {oldest.Milliseconds:0} ms");
                Assert.True(depth.JobsLoops <= 1, $"{state}: the runnable depth scanned integration.jobs in {depth.JobsLoops} loops");
                Assert.True(oldest.JobsLoops <= 1, $"{state}: the oldest runnable scanned integration.jobs in {oldest.JobsLoops} loops");
            }

            Task<PlanFacts> LeasePlanAsync(bool withDeferral) => PlanOfAsync("FOR UPDATE OF job SKIP LOCKED", async db =>
                await JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider).TryLeaseAsync(TimeSpan.FromMinutes(2), background.MaximumPriority, background.MinimumPriority, CancellationToken.None,
                    includedJobTypes: [.. background.IncludedJobTypes], excludedJobTypes: [.. background.ExcludedJobTypes],
                    connectionCap: withDeferral ? DispatcherLanes.ConnectionCap(settings) : null, deferral: withDeferral ? DispatcherLanes.DeferralFor(DispatcherLanes.Background, settings) : null));
        }
        finally
        {
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.job_attempts WHERE \"TenantId\" = ANY({tenantIds})");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.outbox_events WHERE \"TenantId\" = ANY({tenantIds})");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = ANY({tenantIds})");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM iam.tenants WHERE \"Id\" = ANY({tenantIds})");
        }
    }

    // The lane wait monitor's waiting jobs (LaneWaitMonitor.WaitingAsync, every minute in the worker) have the same busy step as
    // the census, and the open panel resets as a per-row subquery over integration.jobs: with the stale statistics above the
    // earlier SQL scanned integration.jobs in 37 192 loops. On the same 40 000-job queue, with a quota backoff, parked jobs and
    // an open panel reset, the plan reads integration.jobs once per step and keeps busy, parked and panel_resets as their own
    // steps (structure asserted, times printed only), and the query returns exactly the rows of the earlier SQL (a verbatim
    // copy) on the same data, clock and parked jobs.
    [PostgreSqlFact]
    public async Task TheLaneWaitMonitorReadsItsStepsOnceAndReturnsTheSameRowsAsBefore()
    {
        var tenants = Enumerable.Range(0, 60).Select(index => ScheduledPolicyIsolationTests.NewTenant($"lane-wait-plan-{index}")).ToList();
        var tenantIds = tenants.Select(tenant => tenant.Id).ToArray();
        var correlation = $"lane-wait-{Guid.NewGuid():N}";
        var backedOff = Guid.Parse(Convert.ToHexString(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(correlation + 7))));
        await using var seed = fixture.CreateContext();
        try
        {
            seed.Tenants.AddRange(tenants);
            await seed.SaveChangesAsync();
            string[] types = [MarketplaceJobTypes.StockReconciliation, MarketplaceJobTypes.OrderReconciliation, MarketplaceJobTypes.TrendyolFinanceSync, MarketplaceJobTypes.OrderStatusSync, MarketplaceJobTypes.ReferenceSync];
            await seed.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.jobs ("Id", "TenantId", "ConnectionId", "JobType", "PayloadJson", "PayloadVersion", "PayloadHash", "JobDedupKey", "EffectIdempotencyKey", "Priority", "Status", "AvailableAt", "AttemptCount", "CorrelationId", "Version", "CreatedAt", "LeaseExpiresAt")
                SELECT gen_random_uuid(), ({tenantIds}::uuid[])[1 + (n % 60)], md5({correlation} || 'stale' || (n % 600))::uuid, {MarketplaceJobTypes.StockReconciliation}, chr(123) || chr(125), 1, 'h',
                       {correlation} || ':stale:' || n, {correlation} || ':stale:' || n, 4, 'LEASED', now(), 1, {correlation} || ':stale', 0, now(), now() + interval '10 minutes'
                FROM generate_series(1, {StaleRunningJobs}) AS n
                """);
            await seed.Database.ExecuteSqlRawAsync("ANALYZE integration.jobs");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"CorrelationId\" = {correlation + ":stale"}");
            // 40 000 waiting jobs over 60 tenants and 600 stores, a few running (their store's lock group is busy), and a panel
            // reset queued for the first tenant (everything else of that tenant waits for it). A running row counts its attempt.
            await seed.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.jobs ("Id", "TenantId", "ConnectionId", "JobType", "PayloadJson", "PayloadVersion", "PayloadHash", "JobDedupKey", "EffectIdempotencyKey", "Priority", "Status", "AvailableAt", "AttemptCount", "CorrelationId", "Version", "CreatedAt", "LeaseExpiresAt")
                SELECT gen_random_uuid(), ({tenantIds}::uuid[])[1 + (n % 60)], md5({correlation} || (n % 600))::uuid,
                       CASE WHEN n = 60 THEN {PanelJobTypes.FactoryReset} WHEN n % 6000 < 60 THEN {MarketplaceJobTypes.OrderSync} ELSE ({types}::text[])[1 + (n % 5)] END,
                       chr(123) || chr(125), 1, 'h', {correlation} || ':' || n, {correlation} || ':' || n,
                       CASE WHEN n % 6000 < 60 OR n % 5 = 3 THEN 0 ELSE 4 END, CASE WHEN n % 997 = 0 THEN 'LEASED' ELSE 'PENDING' END,
                       now() - (n || ' seconds')::interval, CASE WHEN n % 997 = 0 THEN 1 ELSE 0 END, {correlation}, 0, now() - (n || ' seconds')::interval,
                       CASE WHEN n % 997 = 0 THEN now() + interval '10 minutes' END
                FROM generate_series(1, 40000) AS n
                """);
            await seed.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO integration.connection_backoffs ("ConnectionId", "LockGroup", "Until", "Reason")
                VALUES ({backedOff}, {MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.StockReconciliation)}, now() + interval '5 minutes', 'test')
                """);
            var parkedIds = await seed.Database.SqlQuery<Guid>($"""
                SELECT "Id" AS "Value" FROM integration.jobs WHERE "CorrelationId" = {correlation} AND "Status" = 'PENDING' AND "TenantId" <> {tenantIds[0]} ORDER BY "JobDedupKey" LIMIT 3
                """).ToListAsync();
            var parked = new JobQuotaPark(parkedIds);

            foreach (var state in new[] { "as inserted (statistics stale: analyzed while many jobs ran)", "after ANALYZE" })
            {
                if (state == "after ANALYZE") await seed.Database.ExecuteSqlRawAsync("ANALYZE integration.jobs");
                var now = DateTimeOffset.UtcNow;
                var (plan, sql, parameters) = await PlanAndSqlOfAsync("\"RunnableSince\"", async db =>
                    await new LaneWaitMonitor(db, new Contracts.FrozenClock(now)).SnapshotAsync(null, LaneWaitMonitor.DefaultWindow, CancellationToken.None, parked));
                var earlierPlan = await ExplainAsync(EarlierLaneWaitingSql, EarlierLaneWaitingParameters(now, parkedIds));
                output.WriteLine($"{state}: lane wait monitor {plan.Buffers} buffers, jobs scans in up to {plan.JobsLoops} loops, {plan.Milliseconds:0} ms; " +
                    $"the earlier SQL {earlierPlan.Buffers} buffers, up to {earlierPlan.JobsLoops} loops, {earlierPlan.Milliseconds:0} ms");
                Assert.True(plan.JobsLoops <= 1, $"{state}: the lane wait monitor scanned integration.jobs in {plan.JobsLoops} loops");
                // Each job-independent step is its own materialized step (none: inlined into the per-row check).
                foreach (var step in new[] { "busy", "parked", "panel_resets" })
                    Assert.True(plan.CteLoops.ContainsKey(step), $"{state}: the lane wait monitor inlined {step}");

                // The same rows as the earlier SQL (a verbatim copy below) on the same data, clock and parked jobs.
                var before = await RowsOfAsync(EarlierLaneWaitingSql, EarlierLaneWaitingParameters(now, parkedIds));
                var after = await RowsOfAsync(sql, parameters);
                output.WriteLine($"{state}: {after.Count} waiting groups now, {before.Count} with the earlier SQL");
                Assert.Equal(before, after);
                var ours = after.Where(row => tenantIds.Any(tenant => row.StartsWith(tenant.ToString(), StringComparison.Ordinal))).ToList();
                Assert.NotEmpty(ours);
                // The filters are exercised: the reset's tenant waits for the reset only, the backed-off store's group is left out.
                Assert.Single(ours, row => row.StartsWith(tenantIds[0].ToString(), StringComparison.Ordinal));
                Assert.DoesNotContain(ours, row => row.Contains($"|{MarketplaceJobTypes.StockReconciliation}|", StringComparison.Ordinal) && row.Contains(backedOff.ToString(), StringComparison.Ordinal));
            }
        }
        finally
        {
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.connection_backoffs WHERE \"ConnectionId\" = {backedOff}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = ANY({tenantIds})");
            await seed.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM iam.tenants WHERE \"Id\" = ANY({tenantIds})");
        }
    }

    // LaneWaitMonitor.WaitingAsync before the busy, parked and panel_resets steps were materialized (main at 747e667d3), with
    // named parameters for its interpolated values and the tenant filter off (the worker's call); the equivalence baseline.
    private const string EarlierLaneWaitingSql = """
        WITH busy AS (
            SELECT DISTINCT running."ConnectionId", coalesce(running."LockGroup", running_group.lock_group) AS lock_group
            FROM integration.jobs running
            LEFT JOIN unnest(@types::text[], @groups::text[]) AS running_group(job_type, lock_group)
              ON running_group.job_type = running."JobType"
            WHERE running."Status" = 'LEASED' AND running."LeaseExpiresAt" > @now AND running."ConnectionId" IS NOT NULL)
        SELECT job."TenantId" AS "TenantId", job."JobType" AS "JobType", job."Priority" AS "Priority", job."ConnectionId" AS "ConnectionId",
               min(greatest(job."AvailableAt", job."CreatedAt")) AS "RunnableSince"
        FROM integration.jobs job
        LEFT JOIN unnest(@types::text[], @groups::text[]) AS job_group(job_type, lock_group)
          ON job_group.job_type = job."JobType"
        WHERE (@tenant::uuid IS NULL OR job."TenantId" = @tenant::uuid)
          AND job."Status" IN ('PENDING', 'RETRY_SCHEDULED') AND job."AvailableAt" <= @now AND job."AttemptCount" < job."MaxAttempts"
          AND NOT EXISTS (SELECT 1 FROM busy WHERE busy."ConnectionId" = job."ConnectionId" AND busy.lock_group = coalesce(job."LockGroup", job_group.lock_group))
          AND NOT EXISTS (SELECT 1 FROM integration.connection_backoffs backoff
              WHERE backoff."ConnectionId" = job."ConnectionId" AND backoff."LockGroup" = coalesce(job."LockGroup", job_group.lock_group) AND backoff."Until" > @now)
          AND NOT EXISTS (
              SELECT 1 FROM integration.jobs parked
              LEFT JOIN unnest(@types::text[], @groups::text[]) AS parked_group(job_type, lock_group) ON parked_group.job_type = parked."JobType"
              WHERE parked."Id" = ANY(@parked::uuid[])
                AND (parked."Id" = job."Id" OR (parked."ConnectionId" = job."ConnectionId"
                  AND coalesce(parked."LockGroup", parked_group.lock_group) = coalesce(job."LockGroup", job_group.lock_group))))
          AND NOT EXISTS (
              SELECT 1 FROM integration.jobs panel_reset
              WHERE panel_reset."TenantId" = job."TenantId"
                AND panel_reset."JobType" = @reset
                AND panel_reset."Status" IN ('PENDING', 'LEASED', 'RETRY_SCHEDULED')
                AND panel_reset."Id" <> job."Id"
                AND (job."JobType" <> @reset
                  OR (panel_reset."CreatedAt", panel_reset."Id") < (job."CreatedAt", job."Id")))
        GROUP BY 1, 2, 3, 4
        """;

    private static List<Npgsql.NpgsqlParameter> EarlierLaneWaitingParameters(DateTimeOffset now, IReadOnlyList<Guid> parkedIds) =>
    [
        new("types", MarketplaceJobTypes.ProcessorJobTypes.ToArray()),
        new("groups", MarketplaceJobTypes.ProcessorJobTypes.Select(MarketplaceSyncExecutionLock.GroupFor).ToArray()),
        new("now", now),
        new("tenant", DBNull.Value) { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid },
        new("parked", parkedIds.ToArray()),
        new("reset", PanelJobTypes.FactoryReset)
    ];

    // Runs sql with the captured parameters in one read-only transaction and returns its rows as sorted text lines.
    private static async Task<List<string>> RowsOfAsync(string sql, IReadOnlyList<Npgsql.NpgsqlParameter> parameters)
    {
        await using var connection = new Npgsql.NpgsqlConnection(PostgreSqlTenantIsolationFixture.ConnectionString());
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters) command.Parameters.Add(parameter.Clone());
        var rows = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(index => reader.IsDBNull(index) ? "" : Convert.ToString(reader.GetValue(index), System.Globalization.CultureInfo.InvariantCulture))));
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    private const int StaleRunningJobs = 50_000;

    private sealed record PlanFacts(long Buffers, long JobsLoops, Dictionary<string, long> CteLoops, double Milliseconds);

    // Runs the query once through a context whose command interceptor keeps the SQL that contains marker, then runs
    // EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) of that SQL with the same parameters in a transaction it rolls back.
    private async Task<PlanFacts> PlanOfAsync(string marker, Func<AppDbContext, Task> run) => (await PlanAndSqlOfAsync(marker, run)).Plan;

    private async Task<(PlanFacts Plan, string Sql, IReadOnlyList<Npgsql.NpgsqlParameter> Parameters)> PlanAndSqlOfAsync(string marker, Func<AppDbContext, Task> run)
    {
        var capture = new CapturingInterceptor(marker);
        await using (var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(PostgreSqlTenantIsolationFixture.ConnectionString()).AddInterceptors(capture).Options))
            await run(db);
        Assert.NotNull(capture.Text);
        return (await ExplainAsync(capture.Text, capture.Parameters, marker.StartsWith("FOR", StringComparison.Ordinal) ? "lease" : "census"), capture.Text, capture.Parameters);
    }

    private static async Task<PlanFacts> ExplainAsync(string sql, IReadOnlyList<Npgsql.NpgsqlParameter> parameters, string dumpName = "query")
    {
        await using var connection = new Npgsql.NpgsqlConnection(PostgreSqlTenantIsolationFixture.ConnectionString());
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var explain = new Npgsql.NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + sql, connection, transaction);
        foreach (var parameter in parameters) explain.Parameters.Add(parameter.Clone());
        var json = (string)(await explain.ExecuteScalarAsync())!;
        await transaction.RollbackAsync();
        if (Environment.GetEnvironmentVariable("MARKETPLACEHUB_PLAN_DUMP_DIR") is { Length: > 0 } dumpDirectory)
            await File.WriteAllTextAsync(Path.Combine(dumpDirectory, $"plan-{DateTime.UtcNow:HHmmssfff}-{dumpName}.json"), json);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement[0];
        var plan = root.GetProperty("Plan");
        long jobsLoops = 0;
        var cteLoops = new Dictionary<string, long>(StringComparer.Ordinal);
        // Under a Gather the loops are summed over the leader and its workers: a parallel scan run once reports one loop per
        // process, so the loops are counted per process (a per-row scan still shows its thousands of loops).
        void Walk(JsonElement node, long processes)
        {
            var loops = node.TryGetProperty("Actual Loops", out var value) ? (value.GetInt64() + processes - 1) / processes : 0;
            if (node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == "jobs") jobsLoops = Math.Max(jobsLoops, loops);
            if (node.TryGetProperty("CTE Name", out var cte) && cte.GetString() is { } name) cteLoops[name] = Math.Max(cteLoops.GetValueOrDefault(name), loops);
            if (node.GetProperty("Node Type").GetString() is "Gather" or "Gather Merge" && node.TryGetProperty("Workers Launched", out var workers))
                processes = workers.GetInt64() + 1;
            if (node.TryGetProperty("Plans", out var children)) foreach (var child in children.EnumerateArray()) Walk(child, processes);
        }
        Walk(plan, 1);
        var buffers = plan.GetProperty("Shared Hit Blocks").GetInt64() + plan.GetProperty("Shared Read Blocks").GetInt64();
        return new PlanFacts(buffers, jobsLoops, cteLoops, root.GetProperty("Execution Time").GetDouble());
    }

    private sealed class CapturingInterceptor(string marker) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public string? Text { get; private set; }
        public List<Npgsql.NpgsqlParameter> Parameters { get; } = [];

        private void Keep(System.Data.Common.DbCommand command)
        {
            if (Text is not null || !command.CommandText.Contains(marker, StringComparison.Ordinal)) return;
            Text = command.CommandText;
            Parameters.AddRange(command.Parameters.Cast<Npgsql.NpgsqlParameter>().Select(parameter => parameter.Clone()));
        }

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result)
        {
            Keep(command);
            return result;
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Keep(command);
            return ValueTask.FromResult(result);
        }
    }

    // Last review before the flip (28 Nov): the flip runbook's work-type CASE (docs/RUNBOOK-KUYRUK-DAGITICI.md, the first SQL
    // block) classifies pre-flip attempts for the thresholds, so it must put every job where DispatcherLanes.LaneFor does
    // (a -3 price write or read-back in yazma, a reset in toplu, not in kullanici). It is run here in PostgreSQL for every job
    // type at every priority, with no recorded lane, and compared with LaneFor.
    [PostgreSqlFact]
    public async Task TheRunbookWorkTypeCaseMatchesLaneFor()
    {
        var runbook = (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "ShippedDocs", "RUNBOOK-KUYRUK-DAGITICI.md"))).Replace("\r\n", "\n", StringComparison.Ordinal);
        var start = runbook.IndexOf("```sql\n", StringComparison.Ordinal) + "```sql\n".Length;
        var end = runbook.IndexOf("```", start, StringComparison.Ordinal);
        var workType = string.Join('\n', runbook[start..end].Split('\n').Where(line => !line.TrimStart().StartsWith("--", StringComparison.Ordinal)));
        Assert.Contains("CASE WHEN a.\"Lane\"", workType, StringComparison.Ordinal);
        string[] types = [.. MarketplaceJobTypes.ProcessorJobTypes, InvoicingJobTypes.InvoiceSubmit, InvoicingJobTypes.InvoiceReconcile, InvoicingJobTypes.InvoiceDocumentFetch,
            InvoicingJobTypes.MarketplaceDelivery, InvoicingJobTypes.InvoiceCancellation, InvoicingJobTypes.ManualOrderInvoiceDelivery, InvoicingJobTypes.StageCapabilityProbe,
            PanelJobTypes.FactoryReset, "UNKNOWN_TYPE"];
        var pairs = types.Distinct(StringComparer.Ordinal).SelectMany(type => Enumerable.Range(-4, 12).Select(priority => (Type: type, Priority: priority))).ToList();
        await using var connection = new Npgsql.NpgsqlConnection(PostgreSqlTenantIsolationFixture.ConnectionString());
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand($"""
            SELECT j."JobType", j."Priority", ({workType}) AS work_type
            FROM unnest(@types::text[], @priorities::int[]) AS j("JobType", "Priority")
            CROSS JOIN (SELECT NULL::text AS "Lane") a
            """, connection);
        command.Parameters.AddWithValue("types", pairs.Select(pair => pair.Type).ToArray());
        command.Parameters.AddWithValue("priorities", pairs.Select(pair => pair.Priority).ToArray());
        var mismatches = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
            {
                var (type, priority, sql) = (reader.GetString(0), reader.GetInt32(1), reader.GetString(2));
                var expected = DispatcherLanes.LaneFor(type, priority);
                if (sql != expected) mismatches.Add($"{type}:{priority} runbook {sql}, LaneFor {expected}");
            }
        Assert.True(mismatches.Count == 0, string.Join("; ", mismatches.Take(20)));
    }

    // The real Worker (ExecuteAsync: the dispatcher or today's lane loops, the notification listener, the due-time wake, the
    // reaper) over a mixed stream of 48 jobs on four stores: user actions, webhooks, writes, order reads, status scans, return
    // reads, catalogue reads and background reads; some fail once and are retried, some stop as blocked. The job processor is
    // a recorder (nothing is sent anywhere). Both models must end every job the same way, run each job as often (a write
    // exactly once), and the dispatcher must never run more than two capped jobs of a store at once.
    [PostgreSqlFact]
    public async Task TheRealWorkerEndsAMixedStreamTheSameWayWithTheDispatcherAsWithTodaysLanes()
    {
        var flexible = await RunWorkerAsync(WorkerLaneModel.Flexible);
        var dispatcher = await RunWorkerAsync(WorkerLaneModel.Dispatcher);
        output.WriteLine($"flexible: {flexible.Elapsed}, dispatcher: {dispatcher.Elapsed}; dispatcher max capped per store {dispatcher.MaxCappedPerStore}, flexible {flexible.MaxCappedPerStore}");
        Assert.Equal(flexible.Statuses, dispatcher.Statuses);
        Assert.Equal(flexible.Runs, dispatcher.Runs);
        Assert.All(dispatcher.Statuses.Values, status => Assert.Contains(status, new[] { "SUCCEEDED", "BLOCKED" }));
        Assert.True(dispatcher.MaxCappedPerStore <= DispatcherSettings.DefaultConnectionCap, $"a store ran {dispatcher.MaxCappedPerStore} capped jobs at once");
        // The attempts name the dispatcher's lanes.
        Assert.All(dispatcher.Lanes, lane => Assert.True(DispatcherLanes.IsDispatcherLane(lane), lane));
        Assert.DoesNotContain(flexible.Lanes, DispatcherLanes.IsDispatcherLane);
    }

    private sealed record WorkerRun(Dictionary<string, string> Statuses, Dictionary<string, int> Runs, int MaxCappedPerStore, TimeSpan Elapsed, IReadOnlyList<string> Lanes);

    private static async Task<WorkerRun> RunWorkerAsync(string model)
    {
        var baseConnection = new Npgsql.NpgsqlConnectionStringBuilder(PostgreSqlTenantIsolationFixture.ConnectionString());
        var database = $"mh_dispatch_{model}_{Guid.NewGuid():N}"[..40];
        var admin = new Npgsql.NpgsqlConnectionStringBuilder(baseConnection.ConnectionString) { Database = "postgres", Pooling = false };
        await using (var connection = new Npgsql.NpgsqlConnection(admin.ConnectionString))
        {
            await connection.OpenAsync();
            await using var create = new Npgsql.NpgsqlCommand($"CREATE DATABASE \"{database}\"", connection);
            await create.ExecuteNonQueryAsync();
        }
        var connectionString = new Npgsql.NpgsqlConnectionStringBuilder(baseConnection.ConnectionString) { Database = database, MaxPoolSize = 60 }.ConnectionString;
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options;
        try
        {
            await using (var db = TestDb.New(options)) await db.Database.MigrateAsync();
            var tenant = ScheduledPolicyIsolationTests.NewTenant("dispatcher-e2e");
            var stores = Enumerable.Range(0, 4).Select(index => new Guid($"00000000-0000-0000-0000-00000000000{index + 1}")).ToArray();
            var plan = Stream(stores);
            await using (var seed = TestDb.New(options))
            {
                seed.Tenants.Add(tenant);
                foreach (var job in plan)
                    JobEnqueuer.Add(seed, new IntegrationJobRequest(tenant.Id, job.Store, job.JobType, JsonSerializer.Serialize(new { job.Name, job.Outcome, job.Milliseconds }), $"e2e:{job.Name}", "test", DateTimeOffset.UtcNow.AddSeconds(-1)) { Priority = job.Priority });
                await seed.SaveChangesAsync();
            }

            var processor = new RecordingProcessor();
            var services = new ServiceCollection()
                .AddTestDb(options)
                .AddSingleton(new TokenHasher(System.Text.Encoding.UTF8.GetBytes("dispatcher-e2e-test-key-32-bytes!!!")))
                .AddSingleton(TimeProvider.System)
                .AddScoped<IJobLeaseService>(provider => JobLeases.For(provider.GetRequiredService<AppDbContext>(), provider.GetRequiredService<TokenHasher>(), TimeProvider.System))
                .AddSingleton<IMarketplaceJobProcessor>(processor)
                .BuildServiceProvider();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Worker:LaneModel"] = model,
                ["Worker:EnableScheduler"] = "false",
                ["Worker:HealthFile"] = Path.Combine(Path.GetTempPath(), $"mh-dispatch-e2e-{Guid.NewGuid():N}")
            }).Build();
            var worker = WorkerGraph.Create(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkerService>.Instance, configuration, new Lifetime());
            var started = System.Diagnostics.Stopwatch.StartNew();
            await worker.StartAsync(CancellationToken.None);
            try
            {
                var until = DateTime.UtcNow.AddSeconds(90);
                while (DateTime.UtcNow < until)
                {
                    await using var db = TestDb.New(options);
                    var open = await db.IntegrationJobs.CountAsync(job => job.Status != Domain.JobStatus.Succeeded && job.Status != Domain.JobStatus.Blocked);
                    if (open == 0) break;
                    await Task.Delay(200);
                }
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
            await using (var db = TestDb.New(options))
            {
                var statuses = await db.IntegrationJobs.AsNoTracking().Select(job => new { job.JobDedupKey, job.Status }).ToListAsync();
                var lanes = await db.JobAttempts.AsNoTracking().Where(attempt => attempt.Lane != null).Select(attempt => attempt.Lane!).Distinct().ToListAsync();
                return new WorkerRun(statuses.ToDictionary(job => job.JobDedupKey, job => job.Status.ToString().ToUpperInvariant()),
                    processor.Runs.ToDictionary(item => $"e2e:{item.Key}", item => item.Value), processor.MaxCappedPerStore, started.Elapsed, lanes);
            }
        }
        finally
        {
            Npgsql.NpgsqlConnection.ClearAllPools();
            await using var connection = new Npgsql.NpgsqlConnection(admin.ConnectionString);
            await connection.OpenAsync();
            await using var drop = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed record PlannedJob(string Name, Guid Store, string JobType, int Priority, string Outcome, int Milliseconds);

    private static List<PlannedJob> Stream(Guid[] stores)
    {
        var jobs = new List<PlannedJob>();
        for (var index = 0; index < stores.Length; index++)
        {
            var store = stores[index];
            void Add(string type, int priority, string outcome = "success", int milliseconds = 150) => jobs.Add(new PlannedJob($"{index}:{type}:{jobs.Count}", store, type, priority, outcome, milliseconds));
            Add(MarketplaceJobTypes.ShipmentAction, JobPriorityPolicy.UserAction);
            Add(MarketplaceJobTypes.WebhookIngest, 0, milliseconds: 30);
            Add(MarketplaceJobTypes.ProductUpdate, 1);
            Add(MarketplaceJobTypes.N11OrderSync, 0, index == 1 ? "retry-once" : "success");
            Add(MarketplaceJobTypes.OrderStatusSync, 0);
            Add(MarketplaceJobTypes.ReturnSync, 2);
            Add(MarketplaceJobTypes.ProductSync, 5, milliseconds: 800);
            Add(MarketplaceJobTypes.QuestionSync, 3, index == 2 ? "blocked" : "success");
            Add(MarketplaceJobTypes.OrderReconciliation, 4, milliseconds: 600);
            Add(MarketplaceJobTypes.StockReconciliation, 4, milliseconds: 600);
            Add(MarketplaceJobTypes.TrendyolFinanceSync, 4, index == 3 ? "retry-once" : "success", 600);
            Add(MarketplaceJobTypes.ReferenceSync, 5, milliseconds: 600);
        }
        return jobs;
    }

    // Records each run; succeeds, fails once (retried after its delay), or stops as blocked, as the job's payload says.
    private sealed class RecordingProcessor : IMarketplaceJobProcessor
    {
        private readonly ConcurrentDictionary<Guid, int> runningPerStore = new();
        private readonly object gate = new();
        public ConcurrentDictionary<string, int> Runs { get; } = new();
        public int MaxCappedPerStore { get; private set; }

        public async Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken, Guid? jobId = null)
        {
            var payload = JsonSerializer.Deserialize<JsonElement>(payloadJson);
            var name = payload.GetProperty("Name").GetString()!;
            var outcome = payload.GetProperty("Outcome").GetString();
            var run = Runs.AddOrUpdate(name, 1, (_, count) => count + 1);
            var capped = DispatcherSettings.Default.IsCapped(DispatcherLanes.LaneFor(jobType, JobPriorityPolicy.For(jobType, false)));
            if (capped && connectionId is { } store)
                lock (gate) MaxCappedPerStore = Math.Max(MaxCappedPerStore, runningPerStore.AddOrUpdate(store, 1, (_, count) => count + 1));
            try
            {
                await Task.Delay(payload.GetProperty("Milliseconds").GetInt32(), cancellationToken);
            }
            finally
            {
                if (capped && connectionId is { } ended) runningPerStore.AddOrUpdate(ended, 0, (_, count) => count - 1);
            }
            return outcome switch
            {
                "retry-once" when run == 1 => JobExecutionResult.Retry("TEST_RETRY_ONCE", "test", TimeSpan.FromSeconds(1)),
                "blocked" => JobExecutionResult.Blocked("TEST_BLOCKED", "test"),
                _ => JobExecutionResult.Success()
            };
        }
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
