using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;
using Running = MarketplaceHub.Infrastructure.Persistence.TenantJobShare.Running;

namespace MarketplaceHub.Application.Tests;

// Which workspaces' jobs a lane's lease leaves waiting (tenant plan 5.1, TenantJobShare).
public sealed class TenantJobShareTests
{
    private static readonly Guid Host = Guid.CreateVersion7();
    private static readonly Guid[] Others = [.. Enumerable.Range(0, 6).Select(_ => Guid.CreateVersion7())];

    // Whatever the other workspaces queue, and however their jobs end, the slots left are enough for the installation's own eight: the
    // dispatcher's own reserved slots stay, and of the shared ones the others never hold more than six.
    [Fact]
    public void TheOthersNeverHoldMoreThanTwelveSlots()
    {
        var random = new Random(5);
        var settings = DispatcherSettings.Default;
        var most = 0;
        for (var round = 0; round < 300; round++)
        {
            var running = new List<(Guid Tenant, string Lane)>();
            var limits = Others.ToDictionary(id => id, _ => random.Next(1, 13));
            for (var step = 0; step < 120; step++)
            {
                if (running.Count > 0 && random.Next(4) == 0) { running.RemoveAt(random.Next(running.Count)); continue; }
                var (tenant, lane) = (Others[random.Next(Others.Length)], DispatcherLanes.Names[random.Next(DispatcherLanes.Names.Count)]);
                var share = TenantJobShare.Decide(lane, Host, Rows(running), limits);
                Assert.False(share.Holds(Host));
                if (share.Holds(tenant)) continue;
                running.Add((tenant, lane));
                most = Math.Max(most, running.Count);
                Assert.True(running.Count <= 12);
                var shared = running.GroupBy(row => row.Lane).Sum(rows => Math.Max(0, rows.Count() - settings.ReservedOf(rows.Key)));
                Assert.True(shared <= TenantJobShare.SharedSlots);
                Assert.True(running.Count(row => row.Lane == DispatcherLanes.InitialSync) == 0 || running.Where(row => row.Lane == DispatcherLanes.InitialSync).Select(row => row.Tenant).Distinct().Count() == 1);
            }
        }
        Assert.Equal(12, most);
        Assert.Equal(20, settings.Total);
    }

    // Its own limit: its long jobs never take the last place, and what a person waits for does not wait for it.
    [Fact]
    public void AWorkspaceAtItsLimitWaits_ItsLongJobsLeaveOnePlace_ItsPeopleNever()
    {
        var (one, two) = (Others[0], Others[1]);
        List<(Guid, string)> running = [(one, DispatcherLanes.OrderReads), (one, DispatcherLanes.Catalog), (two, DispatcherLanes.Returns)];
        var limits = new Dictionary<Guid, int> { [one] = 3, [two] = 3 };
        Assert.False(Decide(DispatcherLanes.OrderReads).Holds(one));
        Assert.False(Decide(DispatcherLanes.Catalog).Holds(one));
        limits[one] = 2;
        Assert.True(Decide(DispatcherLanes.Background).Holds(one));
        // Short jobs alone keep no long one waiting while a place is free, also with the smallest package's two.
        limits[two] = 2;
        Assert.False(Decide(DispatcherLanes.Catalog).Holds(two));
        limits[one] = 3;
        running.Add((one, DispatcherLanes.Background));
        Assert.True(Decide(DispatcherLanes.Catalog).Holds(one));
        Assert.True(Decide(DispatcherLanes.OrderReads).Holds(one));
        Assert.False(Decide(DispatcherLanes.User).Holds(one));
        // A workspace whose package could not be read has no limit of its own; the installation's share still holds.
        limits.Remove(one);
        Assert.False(Decide(DispatcherLanes.OrderReads).Holds(one));

        TenantJobShare Decide(string lane) => TenantJobShare.Decide(lane, Host, Rows(running), limits);
    }

    // The smallest package runs one long job at a time: while a list is read for an hour, the customers' questions are still read.
    [Fact]
    public void CustomerQuestionsAreReadBesideTheOneLongJob()
    {
        string Lane(string type) => DispatcherLanes.LaneFor(type, JobPriorityPolicy.ForRead(type, otherWorkspace: true));
        var limits = new Dictionary<Guid, int> { [Others[0]] = 2 };
        var reading = TenantJobShare.Decide(Lane(MarketplaceJobTypes.QuestionSync), Host, Rows([(Others[0], Lane(MarketplaceJobTypes.ReferenceSync))]), limits);
        Assert.False(reading.Holds(Others[0]));
        Assert.Equal(DispatcherLanes.Background, DispatcherLanes.LaneFor(MarketplaceJobTypes.QuestionSync, JobPriorityPolicy.ForRead(MarketplaceJobTypes.QuestionSync, otherWorkspace: false)));
        Assert.True(TenantJobShare.Decide(Lane(MarketplaceJobTypes.TrendyolFinanceSync), Host, Rows([(Others[0], Lane(MarketplaceJobTypes.ReferenceSync))]), limits).Holds(Others[0]));
    }

    // The list of a store just opened may take an hour: the smallest package's one long job and its short ones run beside it.
    [Fact]
    public void AFirstImportTakesNoneOfTheWorkspacesOwnPlaces()
    {
        var limits = new Dictionary<Guid, int> { [Others[0]] = 2 };
        List<(Guid, string)> running = [(Others[0], DispatcherLanes.InitialSync)];
        Assert.False(Holds(DispatcherLanes.Catalog));
        running.Add((Others[0], DispatcherLanes.Catalog));
        Assert.Equal((true, false, true), (Holds(DispatcherLanes.Background), Holds(DispatcherLanes.OrderReads), Holds(DispatcherLanes.InitialSync)));

        bool Holds(string lane) => TenantJobShare.Decide(lane, Host, Rows(running), limits).Holds(Others[0]);
    }

    // A held job is tried again when one of these stores' jobs ends: only those that can let it start.
    [Fact]
    public void AHeldJobWaitsForTheStoresThatHoldIt()
    {
        var (one, two, storeOne, storeTwo, storeImport) = (Others[0], Others[1], Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        List<Running> running = [new(one, DispatcherLanes.OrderReads, 1, [storeOne]), new(two, DispatcherLanes.Writes, 1, [storeTwo]), new(two, DispatcherLanes.InitialSync, 1, [storeImport])];
        var limits = new Dictionary<Guid, int> { [one] = 1, [two] = 8 };
        Assert.Equal([storeOne], TenantJobShare.Blockers(DispatcherLanes.Returns, Host, one, running, limits));
        Assert.Equal([storeImport], TenantJobShare.Blockers(DispatcherLanes.InitialSync, Host, Others[2], running, limits));
        Assert.Equal([storeOne, storeTwo, storeImport], TenantJobShare.Blockers(DispatcherLanes.Returns, Host, Others[2], running, limits));
    }

    // Its product import waits for a shared slot, not for its first import's end: any of the shared slots' jobs frees it.
    [Fact]
    public void AStoreWhoseEndFreesTheHeldJobIsAlwaysListed()
    {
        var (one, two, import, reading, returns) = (Others[0], Others[1], Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        List<Running> running = [new(one, DispatcherLanes.InitialSync, 1, [import]), new(two, DispatcherLanes.OrderReads, 2, [reading]), new(two, DispatcherLanes.Returns, 5, [returns])];
        var limits = new Dictionary<Guid, int> { [one] = 5, [two] = 9 };
        Assert.True(TenantJobShare.Decide(DispatcherLanes.Catalog, Host, running, limits).Holds(one));
        // The order reads stand in their lane's own slots: their end frees nothing here.
        Assert.Equal([import, returns], TenantJobShare.Blockers(DispatcherLanes.Catalog, Host, one, running, limits));
        // Held for two reasons at once: no single end frees it, so everybody is listed.
        limits[one] = 1;
        Assert.Equal([import, reading, returns], TenantJobShare.Blockers(DispatcherLanes.Returns, Host, one, [.. running, new(one, DispatcherLanes.Webhooks, 1, [reading]), new(two, DispatcherLanes.Writes, 2, [returns])], limits));
    }

    [Fact]
    public void OneWorkspaceAtATimeMakesItsFirstImport()
    {
        var share = TenantJobShare.Decide(DispatcherLanes.InitialSync, Host, Rows([(Others[0], DispatcherLanes.InitialSync)]), new Dictionary<Guid, int>());
        Assert.Equal((false, false, true), (share.Holds(Host), share.Holds(Others[0]), share.Holds(Others[1])));
    }

    // Counting only the lease holds nobody, and still says whom it would have held.
    [Fact]
    public void CountingOnly_TheLeaseHoldsNobody()
    {
        var share = new TenantJobShare([Host], [Others[0]]);
        Assert.Equal((0, 0, true), (share.Only.Length, share.Waits.Length, share.Holds(Others[0])));
        share = share with { Enforced = true };
        Assert.Equal((Host, Others[0]), (Assert.Single(share.Only), Assert.Single(share.Waits)));
    }

    private static List<Running> Rows(IEnumerable<(Guid Tenant, string Lane)> running) => [.. running.GroupBy(row => row).Select(rows => new Running(rows.Key.Tenant, rows.Key.Lane, rows.Count(), []))];
}

// The same through the lease itself: two workspaces beside the installation's own.
[Collection("postgres-integration")]
public sealed class TenantJobSharePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Its own time, years ahead: what other tests left leased has run out by then and does not count.
    private readonly PushClock clock = new(DateTimeOffset.UtcNow.AddYears(5));
    private readonly string jobType = $"SHARE_{Guid.NewGuid():N}"[..20].ToUpperInvariant();

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWorkspaceAtItsLimitWaits_AndTheInstallationsOwnNever_OnlyOnceEnforced(bool enforced)
    {
        var (host, one, two) = (await SeedAsync(null), await SeedAsync(2), await SeedAsync(8));
        try
        {
            await MarkAsync(host);
            var quotas = new TenantQuotas(enforced, clock);
            for (var i = 0; i < 3; i++) await AddAsync(one);
            // The long job leaves the last place of the two free; the next lane takes it.
            Assert.Equal(one, await LeaseAsync(quotas, DispatcherLanes.Catalog));
            Assert.Equal(enforced ? null : one, await LeaseAsync(quotas, DispatcherLanes.Catalog));
            Assert.Equal(one, await LeaseAsync(quotas, DispatcherLanes.OrderReads));
            if (!enforced) return;
            Assert.Null(await LeaseAsync(quotas, DispatcherLanes.OrderReads));
            // A lease that is not the dispatcher's asks nothing (a job run inside a request).
            await AddAsync(two);
            Assert.Equal(two, await LeaseAsync(quotas, DispatcherLanes.OrderReads));
            Assert.Equal(one, await LeaseAsync(quotas, null));
            await AddAsync(one);
            Assert.Equal(one, await LeaseAsync(quotas, DispatcherLanes.User));
        }
        finally { await CleanupAsync(host, one, two); }
    }

    [PostgreSqlFact]
    public async Task TheOthersFullShareLeavesTheRestToTheInstallation()
    {
        var (host, one, two) = (await SeedAsync(null), await SeedAsync(12), await SeedAsync(12));
        try
        {
            await MarkAsync(host);
            var quotas = new TenantQuotas(enforces: true, clock);
            for (var i = 0; i < 5; i++) { await AddAsync(one); await AddAsync(two); }
            for (var i = 0; i < TenantJobShare.SharedSlots; i++) Assert.NotNull(await LeaseAsync(quotas, DispatcherLanes.Returns));
            Assert.Null(await LeaseAsync(quotas, DispatcherLanes.Returns));
            Assert.Null(await LeaseAsync(quotas, DispatcherLanes.Urgent));
            Assert.NotNull(await LeaseAsync(quotas, DispatcherLanes.Writes));
            Assert.Null(await LeaseAsync(quotas, DispatcherLanes.Writes));
            await AddAsync(host);
            Assert.Equal(host, await LeaseAsync(quotas, DispatcherLanes.Returns));

            // Without the marker nobody can tell which workspace is the installation's: nobody is held.
            await using (var db = fixture.CreateContext()) await HostMarker.ForgetAsync(db, host);
            Assert.NotNull(await LeaseAsync(new TenantQuotas(enforces: true, clock), DispatcherLanes.Returns));
        }
        finally { await CleanupAsync(host, one, two); }
    }

    // The queue alarm speaks of slots: a workspace that waits for its own limit is none of it.
    [PostgreSqlFact]
    public async Task TheQueueAlarmKnowsWhoWaitsForItsOwnLimit()
    {
        var (host, one) = (await SeedAsync(null), await SeedAsync(1));
        try
        {
            await MarkAsync(host);
            var quotas = new TenantQuotas(enforces: true, clock);
            await AddAsync(one);
            Assert.Equal(one, await LeaseAsync(quotas, DispatcherLanes.OrderReads));
            await using var db = Context(quotas);
            var waits = (await TenantJobShare.WaitsByRuleAsync(db, clock.Now, CancellationToken.None))!;
            Assert.Equal((true, false, false), (waits(one, DispatcherLanes.OrderReads), waits(one, DispatcherLanes.User), waits(host, DispatcherLanes.OrderReads)));
            await using var counting = Context(new TenantQuotas(enforces: false, clock));
            Assert.Null(await TenantJobShare.WaitsByRuleAsync(counting, clock.Now, CancellationToken.None));

            // The Admin Paneli asks inside a signed-in request, which serves the installation's own workspace: the other's limits are read all the same.
            await using var request = Context(new TenantQuotas(enforces: true, clock));
            using var served = request.ServeTenant(host);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Worker:LaneModel"] = "dispatcher" }).Build();
            var lanes = await new QueueHealthService(request, Options.Create(new TrendyolOptions()), clock, configuration).LanesAsync(null, TimeSpan.FromHours(1), CancellationToken.None);
            Assert.Contains(lanes, lane => lane.Running > 0);

            // Another read of the workspace at its limit waits for the one that runs, not for a slot: the page counts no slot waiter.
            static int Waiting(IEnumerable<LaneMetricView> rows) => rows.Sum(lane => lane.Queued);
            var before = Waiting(lanes);
            await AddAsync(one);
            Assert.Equal(before, Waiting(await new QueueHealthService(request, Options.Create(new TrendyolOptions()), clock, configuration).LanesAsync(null, TimeSpan.FromHours(1), CancellationToken.None)));
            await AddAsync(host);
            Assert.Equal(before + 1, Waiting(await new QueueHealthService(request, Options.Create(new TrendyolOptions()), clock, configuration).LanesAsync(null, TimeSpan.FromHours(1), CancellationToken.None)));
        }
        finally { await CleanupAsync(host, one); }
    }

    // The server's queue alert (/health/queues) tells the job a workspace's own limit holds from one nothing holds: a new store's first reads
    // sent the owner "the queue is stuck" (30 Dec 2026). The installation's own job, and everybody's once nobody is held, stays an alert.
    [PostgreSqlFact]
    public async Task TheQueueAlertTellsAHeldJobFromAFreeOne()
    {
        var (host, one) = (await SeedAsync(null), await SeedAsync(1));
        // Older than anything another test left in the queue.
        var (heldSince, freeSince) = (DateTimeOffset.UnixEpoch.AddDays(1), DateTimeOffset.UnixEpoch.AddDays(2));
        try
        {
            await MarkAsync(host);
            var quotas = new TenantQuotas(enforces: true, clock);
            await AddAsync(one, since: heldSince);
            // Nothing of the workspace runs yet: its job is free, and waiting this long is a stuck queue.
            Assert.Equal((heldSince, (DateTimeOffset?)null), await WaitsAsync(quotas));
            Assert.Equal(one, await LeaseAsync(quotas, DispatcherLanes.OrderReads));
            await AddAsync(one, since: heldSince);
            await AddAsync(host, since: freeSince);
            Assert.Equal((freeSince, (DateTimeOffset?)heldSince), await WaitsAsync(quotas));
            Assert.Equal((heldSince, (DateTimeOffset?)null), await WaitsAsync(new TenantQuotas(enforces: false, clock)));
        }
        finally { await CleanupAsync(host, one); }

        async Task<(DateTimeOffset?, DateTimeOffset?)> WaitsAsync(TenantQuotas quotas)
        {
            await using var db = Context(quotas);
            var settings = new ConfigurationBuilder().AddInMemoryCollection([new("Worker:LaneModel", WorkerLaneModel.Dispatcher)]).Build();
            var ((free, held), _) = await new ApiHealthProbes(db, settings).JobQueueAsync(clock.Now, CancellationToken.None);
            return (free, held);
        }
    }

    // The dispatcher's census: a job the share holds waits for the stores of those that hold it, the installation's own stays free. Only
    // counted, the census says what it said.
    [PostgreSqlFact]
    public async Task TheCensusListsAHeldJobAsHeldByTheStoresThatHoldIt()
    {
        var (host, one) = (await SeedAsync(null), await SeedAsync(1));
        try
        {
            await MarkAsync(host);
            var store = Guid.CreateVersion7();
            await using (var seed = fixture.CreateContext())
            {
                seed.PlatformConnections.Add(new PlatformConnection { Id = store, TenantId = one, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Pay", ExternalStoreId = store.ToString("N"), Status = "ACTIVE", ApiVersion = "V1" });
                await seed.SaveChangesAsync();
            }
            var quotas = new TenantQuotas(enforces: true, clock);
            await AddAsync(one, store);
            Assert.Equal(one, await LeaseAsync(quotas, DispatcherLanes.OrderReads));
            await AddAsync(one);
            await AddAsync(host);
            Assert.Equal([(host, null), (one, store)], await CensusAsync(quotas));
            Assert.Equal([(host, null), (one, (Guid?)null)], await CensusAsync(new TenantQuotas(enforces: false, clock)));
        }
        finally { await CleanupAsync(host, one); }

        async Task<List<(Guid, Guid?)>> CensusAsync(TenantQuotas quotas)
        {
            await using var db = Context(quotas);
            var rows = await TenantJobShare.WithBlockersAsync(db, await QueueHealthService.RunnableJobKindsAsync(db, clock.Now, CancellationToken.None), (_, _) => DispatcherLanes.OrderReads, clock.Now, CancellationToken.None);
            return [.. rows.Where(row => row.JobType == jobType).Select(row => (row.TenantId, row.HeldBy)).OrderBy(row => row.TenantId == host ? 0 : 1)];
        }
    }

    private async Task<Guid?> LeaseAsync(TenantQuotas quotas, string? lane)
    {
        await using var db = Context(quotas);
        var leased = await JobLeases.For(db, fixture.TokenHasher, clock).TryLeaseAsync(TimeSpan.FromMinutes(5), null, null, CancellationToken.None, onlyJobType: jobType,
            attemptStart: lane is null ? null : new JobAttemptStart(lane, false));
        return leased?.TenantId;
    }

    // As the worker's dispatcher: no workspace of its own, and a query that names none is refused.
    private AppDbContext Context(TenantQuotas quotas) => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(PostgreSqlTenantIsolationFixture.ConnectionString()).Options,
        clock, new TenantQueryScope(TestDb.TenantFilterOn, checks: new TenantIsolationChecks(enforceWrites: true, enforceScope: true), quotas: quotas));

    // A workspace; with a number, one that may run so many jobs at once.
    private async Task<Guid> SeedAsync(int? jobs)
    {
        await using var db = fixture.CreateContext();
        var tenant = ScheduledPolicyIsolationTests.NewTenant($"share-{Guid.NewGuid():N}"[..20]);
        db.Tenants.Add(tenant);
        if (jobs is not null) db.TenantQuotas.Add(new TenantQuota { TenantId = tenant.Id, Overrides = WorkspaceLimitOverrides.None with { Jobs = jobs }, UpdatedAt = clock.Now });
        await db.SaveChangesAsync();
        return tenant.Id;
    }

    private async Task MarkAsync(Guid host)
    {
        await using var db = fixture.CreateContext();
        await HostMarker.SetAsync(db, host);
    }

    private async Task AddAsync(Guid tenantId, Guid? store = null, DateTimeOffset? since = null)
    {
        await using var db = fixture.CreateContext();
        var id = Guid.CreateVersion7();
        JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, store, jobType, "{}", $"share:{id:N}", "share-test", since ?? clock.Now.AddMinutes(-5)) { Id = id, Priority = 1 });
        await db.SaveChangesAsync();
    }

    private async Task CleanupAsync(params Guid[] tenants)
    {
        await using var db = fixture.CreateContext();
        foreach (var tenant in tenants)
        {
            await HostMarker.ForgetAsync(db, tenant);
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.job_attempts WHERE \"TenantId\" = {tenant}");
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.outbox_events WHERE \"TenantId\" = {tenant}");
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = {tenant}");
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM iam.tenant_quotas WHERE \"TenantId\" = {tenant}");
            await db.PlatformConnections.Where(row => row.TenantId == tenant).ExecuteDeleteAsync();
            await db.Tenants.Where(row => row.Id == tenant).ExecuteDeleteAsync();
        }
    }
}
