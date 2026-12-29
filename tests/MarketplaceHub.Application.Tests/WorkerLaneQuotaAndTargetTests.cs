using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Worker lanes step 1 (19 Nov 2026): quota-aware leasing (QuotaPressure, JobQuotaHold) and lane wait targets with their alert
// (LaneWaitTargets, LaneWaitAlarm). No test reads the wall clock for its outcome: time is stepped by hand.
public sealed class WorkerLaneQuotaAndTargetTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ABucketIsFullOnlyOnceARequestHasWaitedTheSaturationTime()
    {
        var pressure = new QuotaPressure();
        using var waiter = pressure.BeginWait("trendyol:orders:x:bg", Start);
        Assert.False(pressure.IsFull("trendyol:orders:x:bg", Start.AddSeconds(9)));
        Assert.True(pressure.IsFull("trendyol:orders:x:bg", Start.AddSeconds(10)));
        Assert.False(pressure.IsFull("pazarama:y:orders", Start.AddSeconds(30)));
    }

    [Fact]
    public void HeldListsOnlyThePairsThatUseAFullBucket()
    {
        var pressure = new QuotaPressure();
        var throttled = Guid.NewGuid();
        var other = Guid.NewGuid();
        pressure.Learn(throttled, MarketplaceJobTypes.OrderStatusSync, ["trendyol:orders:x:bg", "trendyol:global"]);
        pressure.Learn(throttled, MarketplaceJobTypes.OrderSync, ["trendyol:orders:x:fg", "trendyol:global"]);
        pressure.Learn(other, MarketplaceJobTypes.PazaramaOrderSync, ["pazarama:y:orders"]);

        Assert.True(pressure.Held(Start, TimeSpan.FromMinutes(15)).IsEmpty);
        using var waiter = pressure.BeginWait("trendyol:orders:x:bg", Start);
        var held = pressure.Held(Start.AddSeconds(11), TimeSpan.FromMinutes(15));

        // Only the background order scan of the throttled store: its new-order read draws from another bucket.
        Assert.Equal([throttled], held.ConnectionIds);
        Assert.Equal([MarketplaceJobTypes.OrderStatusSync], held.JobTypes);
        Assert.Equal(TimeSpan.FromMinutes(15), held.MaximumHold);
    }

    [Fact]
    public void TheLastWaiterOfAFullBucketReleasesTheHeldJobsAndAShortWaitDoesNot()
    {
        var pressure = new QuotaPressure();
        var released = 0;
        pressure.Released += () => released++;

        var spacing = pressure.BeginWait("trendyol:orders:x:spacing", Start);
        spacing.End(Start.AddSeconds(5));
        Assert.Equal(0, released);

        var first = pressure.BeginWait("hepsiburada:catalog", Start);
        var second = pressure.BeginWait("hepsiburada:catalog", Start.AddSeconds(3));
        first.End(Start.AddSeconds(20));
        Assert.Equal(0, released);
        second.End(Start.AddSeconds(25));
        second.End(Start.AddSeconds(26));
        Assert.Equal(1, released);
        Assert.False(pressure.IsFull("hepsiburada:catalog", Start.AddSeconds(30)));
    }

    [Fact]
    public void ABucketThatWasFullReleasesWhenItEmptiesEvenIfItsLastWaiterWasShort()
    {
        var pressure = new QuotaPressure();
        var released = 0;
        pressure.Released += () => released++;
        var full = pressure.BeginWait("trendyol:x:fg", Start);
        var late = pressure.BeginWait("trendyol:x:fg", Start.AddSeconds(18));
        full.End(Start.AddSeconds(20));
        Assert.Equal(0, released);
        late.End(Start.AddSeconds(22));
        Assert.Equal(1, released);
        // A new busy spell starts clean: a short wait alone releases nothing.
        pressure.BeginWait("trendyol:x:fg", Start.AddSeconds(30)).End(Start.AddSeconds(31));
        Assert.Equal(1, released);
    }

    [Fact]
    public void LearnedPairsPastTheLimitDropTheLeastRecentlyLearnedAndSaySo()
    {
        var pressure = new QuotaPressure();
        var trimmed = 0;
        pressure.PairsTrimmed += dropped => trimmed += dropped;
        var first = Guid.NewGuid();
        pressure.Learn(first, MarketplaceJobTypes.OrderStatusSync, ["k:first"]);
        for (var index = 0; index < QuotaPressure.MaximumLearnedPairs; index++)
            pressure.Learn(Guid.NewGuid(), MarketplaceJobTypes.OrderStatusSync, ["k:other"]);
        Assert.Equal(QuotaPressure.MaximumLearnedPairs / 10, trimmed);
        Assert.True(pressure.LearnedPairs <= QuotaPressure.MaximumLearnedPairs);
        using var waiter = pressure.BeginWait("k:first", Start);
        Assert.True(pressure.Held(Start.AddSeconds(11), TimeSpan.FromMinutes(15)).IsEmpty);
    }

    [Fact]
    public void TheHoldCarriesTheHotPriorityCeiling()
    {
        var pressure = new QuotaPressure();
        var connection = Guid.NewGuid();
        pressure.Learn(connection, MarketplaceJobTypes.OrderSync, ["trendyol:x:fg"]);
        using var waiter = pressure.BeginWait("trendyol:x:fg", Start);
        Assert.Equal(2, pressure.Held(Start.AddSeconds(11), TimeSpan.FromMinutes(15)).HeldAbovePriority);
        Assert.Equal(4, pressure.Held(Start.AddSeconds(11), TimeSpan.FromMinutes(15), 4).HeldAbovePriority);
    }

    [Fact]
    public void AStaleBreachDoesNotOpenAnAlertAtOneLateLook()
    {
        var alarm = new LaneWaitAlarm(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2));
        var tenant = Guid.NewGuid();
        for (var minute = 0; minute < 6; minute++)
            Assert.Equal(LaneAlarmTransition.None, alarm.Observe(tenant, "hot", breached: true, open: false, Start.AddMinutes(minute)));
        // The tenant had no work for hours (not looked at), then one late look: the count starts again.
        Assert.Equal(LaneAlarmTransition.None, alarm.Observe(tenant, "hot", breached: true, open: false, Start.AddHours(3)));
        alarm.ForgetStale(Start.AddHours(6));
        Assert.Equal(0, alarm.Tracked);
    }

    [Fact]
    public void BulkUserWorkStaysOutOfTheUserLaneTarget()
    {
        Assert.True(LaneWaitTargets.CountsTowardTarget("user", JobPriorityPolicy.UserAction));
        Assert.False(LaneWaitTargets.CountsTowardTarget("user", JobPriorityPolicy.BulkUserAction));
        Assert.True(LaneWaitTargets.CountsTowardTarget("background", 4));
        Assert.Equal(TimeSpan.FromMinutes(7), LaneWaitTargets.Window(Config(("LaneAlerts:WindowMinutes", "7"))));
    }

    [Fact]
    public async Task TheSharedLimiterWaitMarksItsBucketFullWhileItWaitsAndRecordsItForTheJob()
    {
        var pressure = new QuotaPressure();
        var released = 0;
        pressure.Released += () => released++;
        var clock = new SteppingTime(Start);
        var fullDuringWait = false;
        var limiter = new ScriptedLimiter([TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.Zero],
            onCall: call => { if (call == 2) fullDuringWait = pressure.IsFull("pazarama:y:orders", clock.GetUtcNow()); });

        using var scope = JobQuotaScope.Enter();
        await SharedRateLimits.WaitAsync(limiter, "pazarama:y:orders", (1, 0.1), clock, pressure, CancellationToken.None);

        Assert.True(fullDuringWait);
        Assert.False(pressure.IsFull("pazarama:y:orders", clock.GetUtcNow()));
        Assert.Equal(1, released);
        Assert.Equal(["pazarama:y:orders"], scope.Keys);
    }

    [Fact]
    public async Task ATokenTakenAtOnceLeavesNoWaiterBehind()
    {
        var pressure = new QuotaPressure();
        var clock = new SteppingTime(Start);
        await SharedRateLimits.WaitAsync(new ScriptedLimiter([TimeSpan.Zero]), "n11:a:orders", (1, 1), clock, pressure, CancellationToken.None);
        Assert.True(pressure.Held(clock.GetUtcNow().AddMinutes(5), TimeSpan.FromMinutes(15)).IsEmpty);
        Assert.Null(JobQuotaScope.Current);
    }

    [Fact]
    public void QuotaAwareLeasingSettingsDefaultToTheReplayWinnerAndSwitchOff()
    {
        var defaults = MarketplaceHub.Worker.QuotaAwareLeasingSettings.From(new ConfigurationBuilder().Build());
        Assert.True(defaults.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(10), defaults.Saturation);
        Assert.Equal(TimeSpan.FromMinutes(15), defaults.MaximumHold);
        var off = MarketplaceHub.Worker.QuotaAwareLeasingSettings.From(Config(("Worker:QuotaAwareLeasing:Enabled", "false"), ("Worker:QuotaAwareLeasing:MaximumHoldMinutes", "500")));
        Assert.False(off.Enabled);
        Assert.Equal(TimeSpan.FromMinutes(60), off.MaximumHold);
    }

    [Fact]
    public void EveryLaneHasATargetAndASettingChangesOne()
    {
        foreach (var lane in WorkerLanes.All())
            Assert.True(LaneWaitTargets.DefaultFor(lane.Name) > TimeSpan.Zero, lane.Name);
        Assert.Equal(TimeSpan.FromSeconds(5), LaneWaitTargets.For(null, "user"));
        Assert.Equal(TimeSpan.FromSeconds(60), LaneWaitTargets.For(null, "hot"));
        Assert.Equal(TimeSpan.FromSeconds(60), LaneWaitTargets.For(null, "product-catalog"));
        Assert.Equal(TimeSpan.FromSeconds(120), LaneWaitTargets.For(null, "initial-data-sync"));
        Assert.Equal(TimeSpan.FromSeconds(600), LaneWaitTargets.For(null, "background"));
        Assert.Equal(TimeSpan.FromSeconds(90), LaneWaitTargets.For(Config(("LaneTargets:hot", "90")), "hot"));
    }

    [Fact]
    public void OneLateJobDoesNotOpenAnAlertButASustainedMissDoesAndItClosesItself()
    {
        var alarm = new LaneWaitAlarm(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1));
        var tenant = Guid.NewGuid();
        // A single late job is in the five-minute window for five looks, then gone.
        for (var minute = 0; minute < 5; minute++)
            Assert.Equal(LaneAlarmTransition.None, alarm.Observe(tenant, "hot", breached: true, open: false, Start.AddMinutes(minute)));
        Assert.Equal(LaneAlarmTransition.None, alarm.Observe(tenant, "hot", breached: false, open: false, Start.AddMinutes(5)));

        // Missed at every look for ten minutes: opened once.
        var opened = 0;
        for (var minute = 6; minute <= 20; minute++)
            if (alarm.Observe(tenant, "hot", breached: true, open: opened > 0, Start.AddMinutes(minute)) == LaneAlarmTransition.Open) opened++;
        Assert.Equal(1, opened);

        // Back within target: the alert stays until ten minutes have passed, a relapse starts the count again.
        Assert.Equal(LaneAlarmTransition.None, alarm.Observe(tenant, "hot", breached: false, open: true, Start.AddMinutes(21)));
        Assert.Equal(LaneAlarmTransition.None, alarm.Observe(tenant, "hot", breached: true, open: true, Start.AddMinutes(25)));
        Assert.Equal(LaneAlarmTransition.None, alarm.Observe(tenant, "hot", breached: false, open: true, Start.AddMinutes(26)));
        Assert.Equal(LaneAlarmTransition.None, alarm.Observe(tenant, "hot", breached: false, open: true, Start.AddMinutes(35)));
        Assert.Equal(LaneAlarmTransition.Resolve, alarm.Observe(tenant, "hot", breached: false, open: true, Start.AddMinutes(36)));
    }

    [Fact]
    public void AnAlertLeftOpenByTheLastWorkerClosesAfterTheClearTime()
    {
        var alarm = new LaneWaitAlarm(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1));
        var tenant = Guid.NewGuid();
        Assert.Equal(LaneAlarmTransition.None, alarm.Observe(tenant, "background", breached: false, open: true, Start));
        Assert.Equal(LaneAlarmTransition.Resolve, alarm.Observe(tenant, "background", breached: false, open: true, Start.AddMinutes(10)));
        // An open alert that is still missed is not opened a second time.
        Assert.Equal(LaneAlarmTransition.None, alarm.Observe(tenant, "user", breached: true, open: true, Start));
        Assert.Equal(LaneAlarmTransition.None, alarm.Observe(tenant, "user", breached: true, open: true, Start.AddMinutes(30)));
    }

    [Fact]
    public void ALaneIsBreachedByItsRecentP95OrByAJobWaitingLongerThanTheTarget()
    {
        var tenant = Guid.NewGuid();
        Assert.False(new LaneWaitMonitor.LaneWait(tenant, "hot", TimeSpan.FromSeconds(60), 0, null, null).Breached);
        Assert.False(new LaneWaitMonitor.LaneWait(tenant, "hot", TimeSpan.FromSeconds(60), 12, 60, 59).Breached);
        Assert.True(new LaneWaitMonitor.LaneWait(tenant, "hot", TimeSpan.FromSeconds(60), 12, 61, null).Breached);
        Assert.True(new LaneWaitMonitor.LaneWait(tenant, "hot", TimeSpan.FromSeconds(60), 0, null, 61).Breached);
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(item => item.Key, item => (string?)item.Value)).Build();

    private sealed class ScriptedLimiter(TimeSpan[] answers, Action<int>? onCall = null) : ISharedRateLimiter
    {
        private int calls;

        public ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken)
        {
            var call = ++calls;
            onCall?.Invoke(call);
            return ValueTask.FromResult(answers[Math.Min(call, answers.Length) - 1]);
        }
    }

    // Every timer fires at once and moves the clock by its due time, so a Task.Delay on it ends without waiting.
    internal sealed class SteppingTime(DateTimeOffset start) : TimeProvider
    {
        private long ticks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero) Advance(dueTime);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new FiredTimer();
        }

        private sealed class FiredTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}

// The lease and the alert against the real schema.
[Collection("postgres-integration")]
public sealed class WorkerLaneQuotaAndTargetPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task AJobOfAFullQuotaIsNotLeasedUntilItOpensWhileOthersAndUserActionsAre()
    {
        var tenant = NewTenant("quota-hold");
        var throttled = NewConnection(tenant);
        var other = NewConnection(tenant);
        var scan = NewJob(tenant.Id, throttled.Id, MarketplaceJobTypes.OrderStatusSync, priority: JobPriorityPolicy.Default);
        var otherScan = NewJob(tenant.Id, other.Id, MarketplaceJobTypes.OrderStatusSync, priority: JobPriorityPolicy.Default);
        var user = NewJob(tenant.Id, throttled.Id, MarketplaceJobTypes.OrderStatusSync, priority: JobPriorityPolicy.UserAction);
        user.LockGroup = "user-test";
        // A new-order read of the same store: hot work is never held, a bulk user action can keep its bucket busy for minutes.
        var newOrders = NewJob(tenant.Id, throttled.Id, MarketplaceJobTypes.OrderSync, priority: JobPriorityPolicy.Realtime);
        newOrders.LockGroup = "new-orders-test";
        var interactive = NewJob(tenant.Id, throttled.Id, MarketplaceJobTypes.OrderStatusSync, priority: JobPriorityPolicy.Interactive);
        interactive.LockGroup = "interactive-test";
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.PlatformConnections.AddRange(throttled, other);
            setup.IntegrationJobs.AddRange(scan, otherScan, user, newOrders, interactive);
            await setup.SaveChangesAsync();
        }

        try
        {
            var hold = new JobQuotaHold([throttled.Id, throttled.Id], [MarketplaceJobTypes.OrderStatusSync, MarketplaceJobTypes.OrderSync], TimeSpan.FromMinutes(15));
            await using (var db = fixture.CreateContext())
            {
                var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
                // The quota is full: the throttled store's background scan stays queued; the other store's scan, the user's
                // action and the throttled store's hot work (priority 0..2) go.
                Assert.Null(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: scan.Id, quotaHold: hold));
                Assert.NotNull(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: otherScan.Id, quotaHold: hold));
                Assert.NotNull(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: user.Id, quotaHold: hold));
                Assert.NotNull(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: newOrders.Id, quotaHold: hold));
                Assert.NotNull(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: interactive.Id, quotaHold: hold));
            }
            await using (var db = fixture.CreateContext())
            {
                // The quota opened (nothing held any more): leased at once.
                var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
                Assert.NotNull(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: scan.Id, quotaHold: JobQuotaHold.None));
            }
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task AHeldJobIsLeasedOnceItHasWaitedTheMaximumHold()
    {
        var tenant = NewTenant("quota-starve");
        var connection = NewConnection(tenant);
        var scan = NewJob(tenant.Id, connection.Id, MarketplaceJobTypes.OrderStatusSync, priority: JobPriorityPolicy.Default);
        scan.AvailableAt = DateTimeOffset.UtcNow.AddMinutes(-16);
        scan.CreatedAt = scan.AvailableAt;
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.PlatformConnections.Add(connection);
            setup.IntegrationJobs.Add(scan);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
            var hold = new JobQuotaHold([connection.Id], [MarketplaceJobTypes.OrderStatusSync], TimeSpan.FromMinutes(15));
            Assert.NotNull(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: scan.Id, quotaHold: hold));
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TheWorkerPassesItsQuotaHoldToTheLeaseAndHotWorkStillGoes()
    {
        var tenant = NewTenant("quota-worker");
        var connection = NewConnection(tenant);
        var scan = NewJob(tenant.Id, connection.Id, MarketplaceJobTypes.OrderStatusSync, priority: JobPriorityPolicy.Default);
        var newOrders = NewJob(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync, priority: JobPriorityPolicy.Realtime);
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.PlatformConnections.Add(connection);
            setup.IntegrationJobs.AddRange(scan, newOrders);
            await setup.SaveChangesAsync();
        }

        // The worker's own pressure registry: both job types of the store learned the store's foreground bucket, which a
        // request has been waiting on for twenty seconds (a bulk shipment action, say).
        var bucket = $"trendyol:{connection.Id:N}:fg";
        QuotaPressure.Shared.Learn(connection.Id, MarketplaceJobTypes.OrderStatusSync, [bucket]);
        QuotaPressure.Shared.Learn(connection.Id, MarketplaceJobTypes.OrderSync, [bucket]);
        var waiter = QuotaPressure.Shared.BeginWait(bucket, DateTimeOffset.UtcNow.AddSeconds(-20));
        try
        {
            var worker = WorkerGraph.CreateParts(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<MarketplaceHub.Worker.Worker>.Instance, new ConfigurationBuilder().Build(), null!);
            var hold = worker.Lanes.QuotaHoldNow(DateTimeOffset.UtcNow);
            Assert.NotNull(hold);
            Assert.Equal(WorkerLanes.DefaultHotPriorityCeiling, hold.HeldAbovePriority);
            await using var db = fixture.CreateContext();
            var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
            Assert.Null(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: scan.Id, quotaHold: hold));
            Assert.NotNull(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: newOrders.Id, quotaHold: hold));

            // Switched off, the worker passes no hold.
            var off = WorkerGraph.CreateParts(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<MarketplaceHub.Worker.Worker>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Worker:QuotaAwareLeasing:Enabled"] = "false" }).Build(), null!);
            Assert.Null(off.Lanes.QuotaHoldNow(DateTimeOffset.UtcNow));
        }
        finally
        {
            waiter.End(DateTimeOffset.UtcNow);
            await CleanupAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ASustainedWaitOpensTheLaneAlertTheLaneMetricsShowItAndItClosesWhenTheWaitEnds()
    {
        var tenant = NewTenant("lane-alert");
        var connection = NewConnection(tenant);
        var start = DateTimeOffset.UtcNow;
        // A hot-lane job (target 60 s) that has been runnable for two minutes.
        var late = NewJob(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync, priority: 0);
        late.AvailableAt = start.AddMinutes(-2);
        late.CreatedAt = late.AvailableAt;
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.PlatformConnections.Add(connection);
            setup.IntegrationJobs.Add(late);
            await setup.SaveChangesAsync();
        }

        try
        {
            var clock = new WorkerLaneQuotaAndTargetTests.SteppingTime(start);
            var alarm = new LaneWaitAlarm(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2));
            async Task<OperationalIssue?> EvaluateAsync()
            {
                await using var db = fixture.CreateContext();
                await new LaneWaitMonitor(db, clock).EvaluateAsync(alarm, LaneWaitMonitor.DefaultWindow, CancellationToken.None);
                return await db.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(issue => issue.TenantId == tenant.Id && issue.DedupeKey == LaneWaitTargets.IssueKey("hot"));
            }

            // Missed at every look (one a minute): no alert for ten minutes, then one.
            for (var minute = 0; minute < 10; minute++)
            {
                Assert.Null(await EvaluateAsync());
                clock.Advance(TimeSpan.FromMinutes(1));
            }
            var opened = await EvaluateAsync();
            Assert.NotNull(opened);
            Assert.Equal(IssueStatus.Open, opened.Status);
            Assert.Equal(LaneWaitTargets.IssueCode, opened.Code);
            Assert.Contains("Öncelikli İşler", opened.Summary, StringComparison.Ordinal);

            await using (var db = fixture.CreateContext())
            {
                var lanes = await new QueueHealthService(db, Microsoft.Extensions.Options.Options.Create(new MarketplaceHub.Infrastructure.Adapters.Trendyol.TrendyolOptions()), clock)
                    .LanesAsync(tenant.Id, TimeSpan.FromHours(1), CancellationToken.None);
                var hot = Assert.Single(lanes, lane => lane.Lane == "HOT");
                Assert.Equal(60, hot.TargetSeconds);
                // The count of borrowed slots looks at every workspace: this one is not the installation's own.
                Assert.Null(hot.Borrowed);
                Assert.Equal(LaneWaitStatus.Alert, hot.WaitStatus);
                Assert.NotNull(hot.AlertSince);
                Assert.True(hot.OldestWaitSeconds > 60);
                Assert.All(lanes.Where(lane => lane.Lane != "HOT"), lane => Assert.Equal(LaneWaitStatus.Ok, lane.WaitStatus));
            }

            // The job ran; ten minutes within target close the alert.
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(job => job.Id == late.Id).ExecuteUpdateAsync(setters => setters.SetProperty(job => job.Status, JobStatus.Succeeded));
            for (var minute = 0; minute < 10; minute++)
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                Assert.Equal(IssueStatus.Open, (await EvaluateAsync())!.Status);
            }
            clock.Advance(TimeSpan.FromMinutes(1));
            var closed = await EvaluateAsync();
            Assert.Equal(IssueStatus.Resolved, closed!.Status);
            Assert.NotNull(closed.ResolvedAt);
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task HeldWorkCountsAsWaitingWhileBulkUserWorkAndJobsBehindAPanelResetDoNot()
    {
        var tenant = NewTenant("lane-waiting");
        var connection = NewConnection(tenant);
        var resetTenant = NewTenant("lane-reset");
        var resetConnection = NewConnection(resetTenant);
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset Ago(int minutes) => now.AddMinutes(-minutes);
        // A background scan held for a full quota for twenty minutes (target 600 s), and a bulk user action queued for ten.
        var held = NewJob(tenant.Id, connection.Id, MarketplaceJobTypes.OrderStatusSync, priority: JobPriorityPolicy.Default);
        held.AvailableAt = held.CreatedAt = Ago(20);
        var bulk = NewJob(tenant.Id, connection.Id, MarketplaceJobTypes.ShipmentAction, priority: JobPriorityPolicy.BulkUserAction);
        bulk.LockGroup = "bulk-test";
        bulk.AvailableAt = bulk.CreatedAt = Ago(10);
        // Another tenant's new-order read waits behind its Paneli Tamamen Sıfırla.
        var behindReset = NewJob(resetTenant.Id, resetConnection.Id, MarketplaceJobTypes.OrderSync, priority: JobPriorityPolicy.Realtime);
        behindReset.AvailableAt = behindReset.CreatedAt = Ago(10);
        var reset = NewJob(resetTenant.Id, resetConnection.Id, PanelJobTypes.FactoryReset, priority: JobPriorityPolicy.UserAction);
        reset.ConnectionId = null;
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.AddRange(tenant, resetTenant);
            setup.PlatformConnections.AddRange(connection, resetConnection);
            setup.IntegrationJobs.AddRange(held, bulk, behindReset, reset);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var monitor = new LaneWaitMonitor(db, TimeProvider.System);
            var waits = await monitor.SnapshotAsync(tenant.Id, LaneWaitMonitor.DefaultWindow, CancellationToken.None);
            Assert.True(Assert.Single(waits, wait => wait.Lane == "background").Breached);
            Assert.Null(Assert.Single(waits, wait => wait.Lane == "user").OldestWaitSeconds);
            var resetWaits = await monitor.SnapshotAsync(resetTenant.Id, LaneWaitMonitor.DefaultWindow, CancellationToken.None);
            Assert.Null(Assert.Single(resetWaits, wait => wait.Lane == "hot").OldestWaitSeconds);
        }
        finally
        {
            await CleanupAsync(tenant.Id);
            await CleanupAsync(resetTenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task WithFlexibleLanesTheLaneMetricsCountTheSlotsALaneRunsBeyondItsOwn()
    {
        var tenant = NewTenant("lane-borrowed");
        var connection = NewConnection(tenant);
        // Four product catalog reads run (three own slots): one is on a borrowed slot.
        var running = Enumerable.Range(0, 4).Select(index =>
        {
            var job = NewJob(tenant.Id, connection.Id, MarketplaceJobTypes.ProductSync, priority: 5);
            job.LockGroup = $"borrowed-{index}";
            job.Status = JobStatus.Leased;
            job.AttemptCount = 1;
            job.LeaseTokenHash = "running";
            job.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30);
            return job;
        }).ToList();
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.PlatformConnections.Add(connection);
            setup.IntegrationJobs.AddRange(running);
            await setup.SaveChangesAsync();
        }

        try
        {
            async Task<LaneMetricView> CatalogAsync(IConfiguration configuration)
            {
                await using var db = fixture.CreateContext();
                var lanes = await new QueueHealthService(db, Microsoft.Extensions.Options.Options.Create(new MarketplaceHub.Infrastructure.Adapters.Trendyol.TrendyolOptions()), TimeProvider.System, configuration)
                    .LanesAsync(tenant.Id, TimeSpan.FromHours(1), CancellationToken.None);
                return Assert.Single(lanes, lane => lane.Lane == "PRODUCT_CATALOG");
            }
            // How busy the other workspaces are is the installation's own to read, no firm's.
            Assert.Null((await CatalogAsync(new ConfigurationBuilder().Build())).Borrowed);
            await using (var db = fixture.CreateContext()) await HostMarker.SetAsync(db, tenant.Id);
            var flexible = await CatalogAsync(new ConfigurationBuilder().Build());
            Assert.True(flexible.Borrowed >= 1);
            Assert.Null((await CatalogAsync(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Worker:LaneModel"] = "legacy" }).Build())).Borrowed);
        }
        finally
        {
            await using (var db = fixture.CreateContext()) await HostMarker.ForgetAsync(db, tenant.Id);
            await CleanupAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task SwitchingTheAlertsOffResolvesTheOpenOnes()
    {
        var tenant = NewTenant("lane-off");
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            await setup.SaveChangesAsync();
            await new IssueRecorder(setup).RecordAsync(tenant.Id, LaneWaitTargets.IssueKey("hot"), LaneWaitTargets.IssueCode, "test", DateTimeOffset.UtcNow, CancellationToken.None);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True(await new LaneWaitMonitor(db, TimeProvider.System).ResolveAllAsync(CancellationToken.None) >= 1);
            await using (var db = fixture.CreateContext())
            {
                var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(item => item.TenantId == tenant.Id && item.Code == LaneWaitTargets.IssueCode);
                Assert.Equal(IssueStatus.Resolved, issue.Status);
            }
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var cleanup = fixture.CreateContext();
        await cleanup.JobAttempts.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.OperationalIssues.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.PlatformConnections.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }

    private static Tenant NewTenant(string code) => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"{code}-{Guid.NewGuid():N}",
        DisplayName = code,
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Version = 1
    };

    private static PlatformConnection NewConnection(Tenant tenant) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = "TRENDYOL",
        Environment = "PRODUCTION",
        DisplayName = "Şerit testi",
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{}"
    };

    private static IntegrationJob NewJob(Guid tenantId, Guid connectionId, string jobType, int priority)
    {
        var now = DateTimeOffset.UtcNow;
        var suffix = Guid.NewGuid().ToString("N");
        return new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            JobType = jobType,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "lane-payload-hash",
            JobDedupKey = $"lane-{suffix}",
            EffectIdempotencyKey = $"lane-{suffix}",
            Priority = priority,
            Status = JobStatus.Pending,
            AvailableAt = now.AddMinutes(-1),
            MaxAttempts = 3,
            CorrelationId = $"lane-{suffix}",
            CreatedAt = now.AddMinutes(-1),
            Version = 1
        }.Stamped();
    }
}
