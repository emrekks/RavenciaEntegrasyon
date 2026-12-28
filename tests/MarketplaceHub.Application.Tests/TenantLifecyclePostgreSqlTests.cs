using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Closing a tenant (TenantLifecycleService.CloseAsync, TenantGate): tenant A is closed, B goes on. A's jobs are neither leased nor counted, a
// running one stops at its next heartbeat and waits unspent, nothing new is queued for A and no request can be made in its name; its stores
// go passive with their earlier status kept and its sessions end. Every test cleans up what it adds.
[Collection("postgres-integration")]
public sealed class TenantLifecyclePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Correlation = "tenant-lifecycle-test";

    [PostgreSqlFact]
    public async Task Closing_makes_the_stores_passive_keeps_their_status_and_ends_the_sessions_of_that_tenant_only()
    {
        var (a, b) = (await SeedAsync("tl-close-a"), await SeedAsync("tl-close-b"));
        var user = Guid.Empty;
        try
        {
            var passiveSince = fixture.Now.AddDays(-9);
            var (verified, passive) = (await AddConnectionAsync(a.TenantId, "N11", ConnectionStatus.Verified), await AddConnectionAsync(a.TenantId, "SHOPIFY", ConnectionStatus.Disabled, passiveSince));
            (user, var sessionOfA, var sessionOfB) = await AddSessionsAsync(a.TenantId, b.TenantId);

            Assert.True(await CloseAsync(a.TenantId));

            await using var db = fixture.CreateContext();
            var tenant = await db.Tenants.AsNoTracking().SingleAsync(x => x.Id == a.TenantId);
            Assert.Equal(RecordStatus.Disabled, tenant.Status);
            Assert.NotNull(tenant.ClosedAt);
            var stores = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == a.TenantId).ToDictionaryAsync(x => x.Id);
            Assert.All(stores.Values, store => Assert.Equal(ConnectionStatus.Disabled, store.Status));
            Assert.Equal((ConnectionStatus.Active, ConnectionStatus.Verified), (stores[a.ConnectionId].StatusBeforeTenantClose, stores[verified].StatusBeforeTenantClose));
            Assert.Equal(tenant.ClosedAt, stores[a.ConnectionId].DisabledAt);
            // The store that was passive before is not touched: the reopening leaves it passive.
            Assert.Null(stores[passive].StatusBeforeTenantClose);
            Assert.True(stores[passive].DisabledAt < tenant.ClosedAt);
            Assert.Equal((SessionState.Revoked, SessionState.Active), ((await db.UserSessions.AsNoTracking().SingleAsync(x => x.Id == sessionOfA)).State, (await db.UserSessions.AsNoTracking().SingleAsync(x => x.Id == sessionOfB)).State));
            Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.TenantId == a.TenantId && x.Action == TenantLifecycleService.ClosedAction));

            Assert.Equal((RecordStatus.Active, ConnectionStatus.Active), ((await db.Tenants.AsNoTracking().SingleAsync(x => x.Id == b.TenantId)).Status, (await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == b.ConnectionId)).Status));
            // A second Kapat changes nothing: the statuses kept for the reopening stay.
            Assert.False(await CloseAsync(a.TenantId));
            Assert.Equal(ConnectionStatus.Active, (await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == a.ConnectionId)).StatusBeforeTenantClose);
        }
        finally { await CleanupAsync(user, a, b); }
    }

    [PostgreSqlFact]
    public async Task A_closed_tenants_job_is_neither_leased_nor_counted_while_the_other_tenants_is_and_runs_after_the_reopening()
    {
        var (a, b) = (await SeedAsync("tl-lease-a"), await SeedAsync("tl-lease-b"));
        try
        {
            var (jobOfA, jobOfB) = (await AddJobAsync(a), await AddJobAsync(b));
            await CloseAsync(a.TenantId);

            Assert.Null(await LeaseAsync(jobOfA));
            Assert.NotNull(await LeaseAsync(jobOfB));
            Assert.All(await WaitsAsync(a.TenantId), wait => Assert.Null(wait.OldestWaitSeconds));

            // Only the tenant's status is what holds it: the job kept its place and its tries.
            await SetTenantStatusAsync(a.TenantId, RecordStatus.Active);
            Assert.Contains(await WaitsAsync(a.TenantId), wait => wait.OldestWaitSeconds > 0);
            Assert.NotNull(await LeaseAsync(jobOfA));
            Assert.Equal(1, (await JobAsync(jobOfA)).AttemptCount);
        }
        finally { await CleanupAsync(Guid.Empty, a, b); }
    }

    [PostgreSqlFact]
    public async Task A_job_running_when_its_tenant_closes_loses_its_lease_at_the_next_heartbeat_and_waits_without_spending_a_try()
    {
        var (a, b) = (await SeedAsync("tl-run-a"), await SeedAsync("tl-run-b"));
        try
        {
            var (jobOfA, jobOfB) = (await AddJobAsync(a), await AddJobAsync(b));
            var (runOfA, runOfB) = (await LeaseAsync(jobOfA) ?? throw new InvalidOperationException("A's job was not leased."), await LeaseAsync(jobOfB) ?? throw new InvalidOperationException("B's job was not leased."));
            var allowed = (await JobAsync(jobOfA)).MaxAttempts;
            await CloseAsync(a.TenantId);

            Assert.False(await WithLeasesAsync(leases => leases.HeartbeatAsync(a.TenantId, jobOfA, runOfA.LeaseToken, JobRetryPolicy.DefaultLeaseDuration, CancellationToken.None)));
            Assert.True(await WithLeasesAsync(leases => leases.HeartbeatAsync(b.TenantId, jobOfB, runOfB.LeaseToken, JobRetryPolicy.DefaultLeaseDuration, CancellationToken.None)));

            // The lease runs out unrenewed; the reaper puts the job back.
            await ExecuteAsync($"UPDATE integration.jobs SET \"LeaseExpiresAt\" = now() - interval '1 minute' WHERE \"Id\" = {jobOfA}");
            await WithLeasesAsync(leases => leases.ReapExpiredAsync(CancellationToken.None));
            var job = await JobAsync(jobOfA);
            Assert.Equal((JobStatus.RetryScheduled, TenantGate.ClosedCode, allowed + 1), (job.Status, job.LastErrorCode, job.MaxAttempts));
            Assert.Null(await LeaseAsync(jobOfA));
            Assert.Equal(JobStatus.Leased, (await JobAsync(jobOfB)).Status);
        }
        finally { await CleanupAsync(Guid.Empty, a, b); }
    }

    // The closing makes the stores passive too, so a run caught by it can end "the store is passive" before any request of it is refused.
    [PostgreSqlFact]
    public async Task What_a_run_could_not_do_because_its_tenant_closed_is_no_outcome_of_its_job()
    {
        var (a, b) = (await SeedAsync("tl-end-a"), await SeedAsync("tl-end-b"));
        var passive = JobExecutionResult.Blocked("CONNECTION_INACTIVE", "test");
        try
        {
            var (blocked, switchedOff, refused, retried, unclear, done, ofB) = (await AddJobAsync(a), await AddJobAsync(a), await AddJobAsync(a), await AddJobAsync(a), await AddJobAsync(a), await AddJobAsync(a), await AddJobAsync(b));
            var runs = new Dictionary<Guid, LeasedJob>();
            foreach (var id in new[] { blocked, switchedOff, refused, retried, unclear, done, ofB }) runs[id] = await LeaseAsync(id) ?? throw new InvalidOperationException("A job was not leased.");
            await CloseAsync(a.TenantId);
            Task<bool> EndAsync(Guid id, JobExecutionResult result) => WithLeasesAsync(leases => leases.CompleteAsync(id, runs[id].LeaseToken, result, CancellationToken.None));

            Assert.True(await EndAsync(blocked, passive));
            Assert.True(await EndAsync(switchedOff, JobExecutionResult.Blocked("EXTERNAL_WRITE_POLICY_DISABLED", "test")));
            Assert.True(await EndAsync(refused, JobExecutionResult.Blocked("REMOTE_REFUSED", "test")));
            Assert.True(await EndAsync(retried, JobExecutionResult.Retry("REMOTE_5XX", "test")));
            Assert.True(await EndAsync(unclear, JobExecutionResult.ManualReview("OUTCOME_UNKNOWN", "test")));
            Assert.True(await EndAsync(done, JobExecutionResult.Success()));
            Assert.True(await EndAsync(ofB, passive));

            foreach (var id in new[] { blocked, switchedOff })
            {
                var job = await JobAsync(id);
                Assert.Equal((JobStatus.RetryScheduled, TenantGate.ClosedCode, 0), (job.Status, job.LastErrorCode, job.AttemptCount));
            }
            // What the marketplace answered stands: put back, a refused request would go out again after the reopening.
            Assert.Equal((JobStatus.Blocked, "REMOTE_REFUSED"), ((await JobAsync(refused)).Status, (await JobAsync(refused)).LastErrorCode));
            Assert.Equal((JobStatus.RetryScheduled, "REMOTE_5XX", 1), ((await JobAsync(retried)).Status, (await JobAsync(retried)).LastErrorCode, (await JobAsync(retried)).AttemptCount));
            // What the run did, or may have done, stands; an open tenant's job ends as before.
            Assert.Equal((JobStatus.ManualReview, JobStatus.Succeeded, JobStatus.Blocked), ((await JobAsync(unclear)).Status, (await JobAsync(done)).Status, (await JobAsync(ofB)).Status));
        }
        finally { await CleanupAsync(Guid.Empty, a, b); }
    }

    [PostgreSqlFact]
    public async Task A_running_write_is_not_cut_off_by_the_closing()
    {
        var a = await SeedAsync("tl-write-a") with { JobType = MarketplaceJobTypes.ProductUpdate };
        try
        {
            var id = await AddJobAsync(a);
            var run = await LeaseAsync(id) ?? throw new InvalidOperationException("The job was not leased.");
            await CloseAsync(a.TenantId);
            Assert.True(await WithLeasesAsync(leases => leases.HeartbeatAsync(a.TenantId, id, run.LeaseToken, JobRetryPolicy.DefaultLeaseDuration, CancellationToken.None)));

            // Its process dies: the job goes back with its try all the same.
            var allowed = (await JobAsync(id)).MaxAttempts;
            await ExecuteAsync($"UPDATE integration.jobs SET \"LeaseExpiresAt\" = now() - interval '1 minute' WHERE \"Id\" = {id}");
            await WithLeasesAsync(leases => leases.ReapExpiredAsync(CancellationToken.None));
            var job = await JobAsync(id);
            Assert.Equal((JobStatus.RetryScheduled, TenantGate.ClosedCode, allowed + 1), (job.Status, job.LastErrorCode, job.MaxAttempts));
        }
        finally { await CleanupAsync(Guid.Empty, a); }
    }

    [PostgreSqlFact]
    public async Task A_write_that_never_left_keeps_no_record_of_a_send()
    {
        var a = await SeedAsync("tl-effect-a");
        try
        {
            await CloseAsync(a.TenantId);
            await using var db = fixture.CreateContext();
            var (guard, sent) = (new ExternalEffectGuard(db, TimeProvider.System), false);
            await Assert.ThrowsAsync<TenantClosedException>(() => guard.SendAsync(guard.New(a.TenantId, "TL_TEST", "tl-1", a.ConnectionId), () =>
            {
                sent = true;
                return Task.FromResult(AdapterResult<int>.Success(1));
            }, CancellationToken.None));
            Assert.False(sent);
            Assert.False(await guard.ExistsAsync(a.TenantId, "TL_TEST", "tl-1", CancellationToken.None));
        }
        finally { await CleanupAsync(Guid.Empty, a); }
    }

    // Closed between the record and the request: the request goes and its answer is kept, with the reads that belong to it.
    [PostgreSqlFact]
    public async Task A_write_under_way_runs_to_its_end_and_the_next_one_is_refused()
    {
        var a = await SeedAsync("tl-under-way", "N11");
        try
        {
            await using var db = fixture.CreateContext();
            var guard = new ExternalEffectGuard(db, TimeProvider.System);
            var authentication = new N11AuthenticationHandler(db, new EphemeralDataProtectionProvider(), NullLogger<N11AuthenticationHandler>.Instance);
            var sent = await guard.SendAsync(guard.New(a.TenantId, "TL_TEST", "tl-2", a.ConnectionId), async () =>
            {
                await CloseAsync(a.TenantId);
                await authentication.LoadAsync(a.TenantId, a.ConnectionId, CancellationToken.None);
                return AdapterResult<int>.Success(1);
            }, CancellationToken.None);
            Assert.True(sent.Accepted);
            await Assert.ThrowsAsync<TenantClosedException>(() => authentication.LoadAsync(a.TenantId, a.ConnectionId, CancellationToken.None));
            await Assert.ThrowsAsync<TenantClosedException>(() => guard.SendAsync(guard.New(a.TenantId, "TL_TEST", "tl-3", a.ConnectionId), () => Task.FromResult(AdapterResult<int>.Success(1)), CancellationToken.None));
        }
        finally { await CleanupAsync(Guid.Empty, a); }
    }

    // A send whose second run could send twice keeps the rule of an open tenant when its process dies: its try is spent.
    [PostgreSqlFact]
    public async Task A_dead_send_that_may_have_left_is_not_given_a_free_run_by_the_closing()
    {
        var a = await SeedAsync("tl-dead-a") with { JobType = MarketplaceJobTypes.PriceInventorySync };
        try
        {
            var id = await AddJobAsync(a);
            _ = await LeaseAsync(id) ?? throw new InvalidOperationException("The job was not leased.");
            await CloseAsync(a.TenantId);
            await ExecuteAsync($"UPDATE integration.jobs SET \"LeaseExpiresAt\" = now() - interval '1 minute', \"MaxAttempts\" = \"AttemptCount\" WHERE \"Id\" = {id}");
            await WithLeasesAsync(leases => leases.ReapExpiredAsync(CancellationToken.None));
            var job = await JobAsync(id);
            Assert.Equal((JobStatus.Dead, "LEASE_EXPIRED"), (job.Status, job.LastErrorCode));
        }
        finally { await CleanupAsync(Guid.Empty, a); }
    }

    // The worker hands a run the main lock stopped back itself (LeasedJobRunner): the same end, at once.
    [PostgreSqlFact]
    public async Task A_run_handed_back_for_a_closed_tenant_says_so_and_keeps_its_try()
    {
        var a = await SeedAsync("tl-release-a");
        try
        {
            var id = await AddJobAsync(a);
            var before = await JobAsync(id);
            var run = await LeaseAsync(id) ?? throw new InvalidOperationException("The job was not leased.");
            await CloseAsync(a.TenantId);
            Assert.True(await WithLeasesAsync(leases => leases.ReleaseAsync(a.TenantId, id, run.LeaseToken, CancellationToken.None)));
            var job = await JobAsync(id);
            Assert.Equal((JobStatus.RetryScheduled, TenantGate.ClosedCode), (job.Status, job.LastErrorCode));
            Assert.Equal(before.MaxAttempts - before.AttemptCount, job.MaxAttempts - job.AttemptCount);
        }
        finally { await CleanupAsync(Guid.Empty, a); }
    }

    // Even with its stores still active in the database: the scheduler asks the tenant, not only the store.
    [PostgreSqlFact]
    public async Task The_scheduler_queues_nothing_for_a_closed_tenant()
    {
        var (a, b) = (await SeedAsync("tl-plan-a"), await SeedAsync("tl-plan-b"));
        try
        {
            await SetTenantStatusAsync(a.TenantId, RecordStatus.Disabled);
            await using (var db = fixture.CreateContext())
                await new ScheduledJobProducer(db, TimeProvider.System, new ConfigurationBuilder().Build()).EnqueueDueAsync(CancellationToken.None);
            await using var check = fixture.CreateContext();
            Assert.Equal(0, await check.IntegrationJobs.CountAsync(x => x.TenantId == a.TenantId));
            Assert.NotEqual(0, await check.IntegrationJobs.CountAsync(x => x.TenantId == b.TenantId));
        }
        finally { await CleanupAsync(Guid.Empty, a, b); }
    }

    [PostgreSqlFact]
    public async Task No_credential_is_loaded_and_no_work_starts_in_a_request_for_a_closed_tenant()
    {
        var (a, b) = (await SeedAsync("tl-lock-a", "N11"), await SeedAsync("tl-lock-b", "N11"));
        try
        {
            await CloseAsync(a.TenantId);
            await using var db = fixture.CreateContext();
            var authentication = new N11AuthenticationHandler(db, new EphemeralDataProtectionProvider(), NullLogger<N11AuthenticationHandler>.Instance);
            Assert.Equal(a.TenantId, (await Assert.ThrowsAsync<TenantClosedException>(() => authentication.LoadAsync(a.TenantId, a.ConnectionId, CancellationToken.None))).TenantId);
            // The other tenant is asked for its credential as before (it has none here).
            Assert.Null(await authentication.LoadAsync(b.TenantId, b.ConnectionId, CancellationToken.None));

            var ran = false;
            var result = await new InlineJobRunner(db, JobLeases.For(db, fixture.TokenHasher, TimeProvider.System), TimeProvider.System).RunAsync(Request(a, Guid.CreateVersion7()), _ =>
            {
                ran = true;
                return Task.FromResult(JobExecutionResult.Success());
            }, CancellationToken.None);
            Assert.Equal((JobCompletionKind.Blocked, TenantGate.ClosedCode, false), (result.Kind, result.ErrorCode, ran));
            Assert.Equal(0, await db.IntegrationJobs.CountAsync(x => x.TenantId == a.TenantId));
        }
        finally { await CleanupAsync(Guid.Empty, a, b); }
    }

    // The loops' filter: a closed tenant's rows go, the installation's own (no tenant) and the open tenants' stay.
    [PostgreSqlFact]
    public async Task Rows_of_open_tenants_and_of_no_tenant_pass_the_filter()
    {
        var (a, b) = (await SeedAsync("tl-filter-a"), await SeedAsync("tl-filter-b"));
        var key = $"tl-filter:{Guid.NewGuid():N}";
        try
        {
            await using var db = fixture.CreateContext();
            foreach (var tenantId in new Guid?[] { a.TenantId, b.TenantId, null })
                db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenantId, DedupeKey = key, Code = "TEST", Summary = "test", Status = IssueStatus.Open, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now, OccurrenceCount = 1 });
            await db.SaveChangesAsync();
            await CloseAsync(a.TenantId);
            var seen = await db.OperationalIssues.AsNoTracking().OfOpenTenants(db).Where(x => x.DedupeKey == key).Select(x => x.TenantId).ToListAsync();
            Assert.Equal(new Guid?[] { null, b.TenantId }.ToHashSet(), seen.ToHashSet());
            var stores = await db.PlatformConnections.AsNoTracking().OfOpenTenants(db).Where(x => x.Id == a.ConnectionId || x.Id == b.ConnectionId).Select(x => x.Id).ToListAsync();
            Assert.Equal([b.ConnectionId], stores);
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM ops.operational_issues WHERE \"DedupeKey\" = {key}");
            await CleanupAsync(Guid.Empty, a, b);
        }
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, string JobType);

    private async Task<Seed> SeedAsync(string code, string platform = "TRENDYOL")
    {
        var tenant = ScheduledPolicyIsolationTests.NewTenant(code);
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
        }
        return new(tenant.Id, await AddConnectionAsync(tenant.Id, platform, ConnectionStatus.Active), $"TL_TEST_{Guid.NewGuid():N}"[..20].ToUpperInvariant());
    }

    private async Task<Guid> AddConnectionAsync(Guid tenantId, string platform, string status, DateTimeOffset? disabledAt = null)
    {
        var id = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        db.PlatformConnections.Add(new PlatformConnection
        {
            Id = id,
            TenantId = tenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = $"{platform} test",
            ExternalStoreId = $"tl-{id:N}",
            Status = status,
            ApiVersion = "V1",
            DisabledAt = disabledAt
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<(Guid User, Guid SessionOfA, Guid SessionOfB)> AddSessionsAsync(Guid a, Guid b)
    {
        var user = Guid.CreateVersion7();
        var name = $"tl-{user:N}@example.invalid";
        UserSession Session(Guid tenant) => new()
        {
            Id = Guid.CreateVersion7(),
            UserId = user,
            TenantId = tenant,
            State = SessionState.Active,
            TokenHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
            IssuedAt = fixture.Now,
            ExpiresAt = fixture.Now.AddDays(1),
            AbsoluteExpiresAt = fixture.Now.AddDays(2)
        };
        var (sessionOfA, sessionOfB) = (Session(a), Session(b));
        await using var db = fixture.CreateContext();
        db.Users.Add(new ApplicationUser { Id = user, UserName = name, NormalizedUserName = name.ToUpperInvariant(), Email = name, NormalizedEmail = name.ToUpperInvariant(), DisplayName = "Test", SecurityStamp = Guid.NewGuid().ToString("N") });
        db.UserSessions.AddRange(sessionOfA, sessionOfB);
        await db.SaveChangesAsync();
        return (user, sessionOfA.Id, sessionOfB.Id);
    }

    private static IntegrationJobRequest Request(Seed seed, Guid id) =>
        new(seed.TenantId, seed.ConnectionId, seed.JobType, "{}", $"tl:{id:N}", Correlation, DateTimeOffset.UtcNow.AddMinutes(-5)) { Id = id, Priority = 1, CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5) };

    private async Task<Guid> AddJobAsync(Seed seed)
    {
        var id = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        JobEnqueuer.Add(db, Request(seed, id));
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<bool> CloseAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await new TenantLifecycleService(db, TimeProvider.System).CloseAsync(tenantId, Guid.CreateVersion7(), "test", Correlation, CancellationToken.None);
    }

    private async Task SetTenantStatusAsync(Guid tenantId, RecordStatus status)
    {
        await using var db = fixture.CreateContext();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, status));
    }

    private async Task<IReadOnlyList<LaneWaitMonitor.LaneWait>> WaitsAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await new LaneWaitMonitor(db, TimeProvider.System).SnapshotAsync(tenantId, LaneWaitMonitor.DefaultWindow, CancellationToken.None);
    }

    private Task<LeasedJob?> LeaseAsync(Guid id) =>
        WithLeasesAsync(leases => leases.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, onlyJobId: id));

    private async Task<T> WithLeasesAsync<T>(Func<JobLeaseService, Task<T>> action)
    {
        await using var db = fixture.CreateContext();
        return await action(JobLeases.For(db, fixture.TokenHasher, TimeProvider.System));
    }

    private async Task<IntegrationJob> JobAsync(Guid id)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    private async Task ExecuteAsync(FormattableString sql)
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(sql);
    }

    private async Task CleanupAsync(Guid user, params Seed[] seeds)
    {
        var tenants = seeds.Select(seed => seed.TenantId).ToArray();
        await ExecuteAsync($"DELETE FROM iam.user_sessions WHERE \"TenantId\" = ANY({tenants})");
        await ExecuteAsync($"DELETE FROM iam.users WHERE \"Id\" = {user}");
        await ExecuteAsync($"DELETE FROM integration.job_attempts WHERE \"TenantId\" = ANY({tenants})");
        await ExecuteAsync($"DELETE FROM integration.outbox_events WHERE \"TenantId\" = ANY({tenants})");
        await ExecuteAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = ANY({tenants})");
        await ExecuteAsync($"DELETE FROM integration.connection_sync_policies WHERE \"TenantId\" = ANY({tenants})");
        await ExecuteAsync($"DELETE FROM integration.platform_connections WHERE \"TenantId\" = ANY({tenants})");
    }
}
