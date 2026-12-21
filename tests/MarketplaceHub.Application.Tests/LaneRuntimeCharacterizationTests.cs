using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static MarketplaceHub.Application.Tests.WorkerMembers;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// Pins the lane runtime before it leaves the Worker class (class split W6): what a lease hands the queue (the quota hold, the
// connection fairness, the quota park, the bulkhead, the attempt facts; none of them in single-job mode), how each lane model
// starts (its lanes with their filters, the startup lines in their order, the wait ledger's setup), a job leased by a lane and
// run to its outcome, a job running at the stop handed back once, the un-park wake (a park that ends wakes the lanes) and the
// lane wait alerts (on: a pass, its failure logged and the loop going on, the start line once per worker; off: the open alerts
// resolved). The members are reached by name on the worker or on an object it holds (WorkerMembers), the worker itself only
// through StartAsync/StopAsync and its loop list, so the tests read the same before and after the move. Nothing waits for a
// clock: a test waits for the line or the call it needs, then stops the worker.
[Collection(ProcessWideQueueStateCollection.Name)]
public sealed class LaneRuntimeCharacterizationTests
{
    // An address nothing listens on: every database read fails at once, nothing is written anywhere.
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Maximum Pool Size=5;Timeout=1;Command Timeout=1";

    [Fact]
    public async Task ALeaseHandsTheQueueTheHoldTheFairnessTheParkAndTheAttemptFacts()
    {
        var connection = Guid.NewGuid();
        var job = new LeasedJob(Guid.NewGuid(), Guid.NewGuid(), connection, MarketplaceJobTypes.N11OrderSync, "{}", "corr", "token", LockGroup: "orders");
        var leases = new ScriptedLeases { Lease = _ => job, Reaped = 2 };
        var (worker, log) = NewWorker(leases, ("Worker:QuotaAwareWork:Enabled", "true"));

        var leased = await Lease(worker, maximumPriority: 2, minimumPriority: 0, reap: true, included: ["A"], excluded: ["B"]);

        Assert.Same(job, leased);
        Assert.Equal(["reap", "lease"], leases.Calls);
        Assert.Contains("Reaped 2 expired job leases", log.Messages);
        var call = Assert.Single(leases.Leases);
        Assert.Equal(JobRetryPolicy.DefaultLeaseDuration, call.LeaseDuration);
        Assert.Equal((2, 0), (call.MaximumPriority, call.MinimumPriority));
        Assert.Equal(["A"], call.IncludedJobTypes!);
        Assert.Equal(["B"], call.ExcludedJobTypes!);
        Assert.Null(call.OnlyJobType);
        Assert.Null(call.OnlyJobId);
        // The process-wide pressure decides what is held (other tests share it): only that a hold is handed is pinned.
        Assert.NotNull(call.QuotaHold);
        Assert.NotNull(call.Fairness);
        Assert.Equal(TimeSpan.FromMinutes(15), call.Fairness.Aging);
        Assert.NotNull(call.QuotaPark);
        Assert.Null(call.Bulkhead);
        Assert.Null(call.ConnectionCap);
        Assert.Null(call.Deferral);
        // One copy: no fleet slot count (second worker G1).
        Assert.Null(call.LaneSlots);
        // Without attempt facts of its own the lease names no lane and no borrowing.
        Assert.NotNull(call.AttemptStart);
        Assert.Equal((null, null, false), (call.AttemptStart.Lane, call.AttemptStart.Borrowed, call.AttemptStart.FinishOnceLocked));
        Assert.NotNull(call.AttemptStart.Waits);
        // The lease clock knows the connection was served now: the next fairness order names it.
        Assert.Contains(connection, ((JobFairness)Call(worker, "FairnessNow")!).ConnectionIds);
    }

    [Fact]
    public async Task WithTheModesOffTheLeaseGetsNoHoldFairnessOrPark()
    {
        var leases = new ScriptedLeases();
        var (worker, _) = NewWorker(leases, ("Worker:QuotaAwareLeasing:Enabled", "false"), ("Worker:Fairness:Enabled", "false"), ("Worker:QuotaAwareWork:Enabled", "false"));

        Assert.Null(await Lease(worker, maximumPriority: null, minimumPriority: null, reap: false));

        Assert.Equal(["lease"], leases.Calls);
        var call = Assert.Single(leases.Leases);
        Assert.Null(call.QuotaHold);
        Assert.Null(call.Fairness);
        Assert.Null(call.QuotaPark);
        Assert.Null(Call(worker, "QuotaHoldNow", DateTimeOffset.UtcNow));
        Assert.Null(Call(worker, "QuotaParkNow", DateTimeOffset.UtcNow));
        Assert.Null(Call(worker, "FairnessNow"));
    }

    // Single-job mode leases exactly the one job: no reaping and none of the lane's own limits.
    [Fact]
    public async Task SingleJobModeLeasesOnlyItsJob_WithoutReapingOrLimits()
    {
        var single = Guid.NewGuid();
        var leases = new ScriptedLeases();
        var (worker, _) = NewWorker(leases, ("Worker:SingleJobId", single.ToString()), ("Worker:SingleJobType", MarketplaceJobTypes.ProductApprovalReconcile),
            ("Worker:EnableScheduler", "false"), ("Worker:QuotaAwareWork:Enabled", "true"));
        var bulkhead = new JobBulkhead(["X"], ["c"], ["c"], [1], 1);

        await Lease(worker, maximumPriority: 1, minimumPriority: 0, reap: true, bulkhead: bulkhead);

        Assert.Equal(["lease"], leases.Calls);
        var call = Assert.Single(leases.Leases);
        Assert.Equal(single, call.OnlyJobId);
        Assert.Equal(MarketplaceJobTypes.ProductApprovalReconcile, call.OnlyJobType);
        Assert.Null(call.QuotaHold);
        Assert.Null(call.Fairness);
        Assert.Null(call.Bulkhead);
        Assert.Null(call.QuotaPark);
    }

    [Fact]
    public void TheAttemptFactsNameTheLaneAndTheBorrowing()
    {
        var (worker, _) = NewWorker(new ScriptedLeases());
        var start = (JobAttemptStart)Call(worker, "AttemptStart", "product-catalog", (bool?)true)!;
        Assert.Equal(("product-catalog", true, false), (start.Lane, start.Borrowed, start.FinishOnceLocked));
        Assert.NotNull(start.Waits);
    }

    // Each own slot of every lane leases with its lane's filter and bulkhead; one job, given to the first lease of the user lane,
    // runs once in that slot and is completed; the startup lines come in their order; the wait ledger knows the lanes.
    [Theory]
    [InlineData("legacy")]
    [InlineData("flexible")]
    public async Task TheLanesStartInOrder_LeaseWithTheirFilters_AndRunALeasedJobToItsOutcome(string model)
    {
        var lanes = WorkerLanes.All(2);
        var allLeased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new HashSet<string>();
        var given = 0;
        var job = new LeasedJob(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), MarketplaceJobTypes.N11OrderSync, "{}", "corr", "token", TimeSpan.Zero, 0, "orders");
        var leases = new ScriptedLeases
        {
            Lease = call =>
            {
                lock (seen)
                {
                    if (call.AttemptStart is { Lane: { } lane, Borrowed: false }) seen.Add(lane);
                    if (seen.Count == lanes.Count) allLeased.TrySetResult();
                }
                return call.AttemptStart?.Lane == "user" && Interlocked.Exchange(ref given, 1) == 0 ? job : null;
            }
        };
        var processor = new ScriptedProcessor(_ => Task.FromResult(JobExecutionResult.Success()));
        var (worker, log) = NewHostWorker(leases, processor, model);

        await worker.StartAsync(CancellationToken.None);
        await Task.WhenAll(allLeased.Task, leases.Ended, log.WhenLogged(message => message.StartsWith("Marketplace bulkheads are", StringComparison.Ordinal)));
        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        var expectedLaneLines = lanes.Select(lane => $"Worker lane {lane.Name} starting with {lane.DefaultSlots} slot(s)");
        Assert.Equal([.. expectedLaneLines, model == "legacy" ? "Lane model is legacy" : "Lane model is flexible", "Worker runs", "Quota-aware leasing is on", "Quota-aware work is off",
            "Connection fairness is on", "Marketplace bulkheads are on"], StartupLines(log, expectedLaneLines));

        var bulkheads = BulkheadSettings.From(Configuration(model), model == "flexible");
        foreach (var lane in lanes)
        {
            var call = leases.Leases.First(item => item.AttemptStart is { Borrowed: false } start && start.Lane == lane.Name);
            Assert.Equal((lane.MaximumPriority, lane.MinimumPriority), (call.MaximumPriority, call.MinimumPriority));
            Assert.Equal(lane.IncludedJobTypes, call.IncludedJobTypes!);
            Assert.Equal(lane.ExcludedJobTypes, call.ExcludedJobTypes!);
            Assert.Equal(Describe(bulkheads.For(lane.Name, 2)), Describe(call.Bulkhead));
            Assert.NotNull(call.Fairness);
            Assert.NotNull(call.QuotaHold);
            Assert.Null(call.QuotaPark);
        }
        // Legacy slots never borrow.
        if (model == "legacy") Assert.DoesNotContain(leases.Leases, call => call.AttemptStart?.Borrowed == true);

        Assert.Equal(1, processor.Runs);
        Assert.Equal(job.Id, Assert.Single(leases.Completed).JobId);
        Assert.Empty(leases.Released);
        Assert.Matches(@$"^Job {job.Id} leased by user(#[12])? lane$", Assert.Single(log.Messages, message => message.Contains(" leased by ", StringComparison.Ordinal)));

        var ledger = Get<JobWaitLedger>(worker, "waitLedger");
        Assert.Equal([.. lanes.Where(lane => lane.Takes(MarketplaceJobTypes.N11OrderSync, 0)).Select(lane => lane.Name)], ledger.LanesFor!(MarketplaceJobTypes.N11OrderSync, 0));
        Assert.Equal(model == "flexible", ledger.SlotSpells is not null);
        Assert.Equal(new JobWaitLedger.QuotaHoldShape(TimeSpan.FromMinutes(15), Math.Max(JobPriorityPolicy.BulkUserAction, 2)), ledger.QuotaHold);
    }

    [Fact]
    public async Task TheDispatcherStartsInOrder_AndTheLedgerKnowsItsLanes()
    {
        var (worker, log) = NewHostWorker(new ScriptedLeases(), new ScriptedProcessor(_ => Task.FromResult(JobExecutionResult.Success())), "dispatcher");

        await worker.StartAsync(CancellationToken.None);
        await log.WhenLogged(message => message.StartsWith("Marketplace bulkheads are", StringComparison.Ordinal));
        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(["Lane model is dispatcher", "Worker runs", "Quota-aware leasing is on", "Quota-aware work is off", "Connection fairness is on", "Marketplace bulkheads are on"],
            StartupLines(log, []));
        var ledger = Get<JobWaitLedger>(worker, "waitLedger");
        Assert.Equal([DispatcherLanes.LaneFor(MarketplaceJobTypes.N11OrderSync, 0, 2)], ledger.LanesFor!(MarketplaceJobTypes.N11OrderSync, 0));
        Assert.NotNull(ledger.SlotSpells);
        Assert.Equal(new JobWaitLedger.QuotaHoldShape(TimeSpan.FromMinutes(15), Math.Max(JobPriorityPolicy.BulkUserAction, 2)), ledger.QuotaHold);
    }

    // A job running in a lane when the worker stops: cancelled by the stop, handed back to the queue once, never completed.
    [Fact]
    public async Task AJobRunningInALaneAtTheStopIsHandedBackOnce()
    {
        var given = 0;
        var job = new LeasedJob(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), MarketplaceJobTypes.N11OrderSync, "{}", "corr", "token", TimeSpan.Zero, 0, "orders");
        var leases = new ScriptedLeases { Lease = call => call.AttemptStart?.Lane == "user" && Interlocked.Exchange(ref given, 1) == 0 ? job : null };
        var processor = new ScriptedProcessor(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return JobExecutionResult.Success();
        });
        var (worker, log) = NewHostWorker(leases, processor, "flexible");

        await worker.StartAsync(CancellationToken.None);
        await processor.Started;
        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(1, processor.Runs);
        Assert.Equal((job.Id, job.LeaseToken), Assert.Single(leases.Released));
        Assert.Empty(leases.Completed);
        Assert.Contains($"Job {job.Id} ({MarketplaceJobTypes.N11OrderSync}) released back to the queue on shutdown", log.Messages);
    }

    // A full bucket that emptied wakes the lanes of this worker at once (quota-aware leasing, on by default); with quota-aware work
    // off a park never ends anything. The host keeps quota-aware work off here: it would switch the process-wide quota lines on
    // for every other test running beside this one.
    [Fact]
    public async Task AReleasedBucketWakesTheLanes_AndWithQuotaAwareWorkOffNoParkDoes()
    {
        var (worker, log) = NewHostWorker(new ScriptedLeases(), new ScriptedProcessor(_ => Task.FromResult(JobExecutionResult.Success())), "flexible");

        await worker.StartAsync(CancellationToken.None);
        await log.WhenLogged(message => message.StartsWith("Marketplace bulkheads are", StringComparison.Ordinal));
        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        var (owner, _) = Locate(worker, "QuotaOpened");
        var released = (Delegate?)typeof(QuotaPressure).GetField("Released", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(QuotaPressure.Shared);
        Assert.Contains(released!.GetInvocationList(), handler => handler.Method.Name == "QuotaOpened" && ReferenceEquals(handler.Target, owner));
        Assert.Null(ParkEnded(worker));
    }

    // Quota-aware work on: a park that ends wakes the lanes of this worker at once. Only the start of quota-aware work runs (not the
    // host), and the process-wide quota lines it switches on are switched back at once.
    [Fact]
    public void AnEndedParkWakesTheLanes()
    {
        var (worker, log) = NewWorker(new ScriptedLeases(), ("Worker:QuotaAwareWork:Enabled", "true"));
        var shared = QuotaLines.Shared.Settings;
        try { Call(worker, "StartQuotaAwareWork"); }
        finally { QuotaLines.Shared.Settings = shared; }

        var (owner, _) = Locate(worker, "QuotaOpened");
        var wake = Assert.Single(ParkEnded(worker)!.GetInvocationList());
        Assert.Equal(("QuotaOpened", owner), (wake.Method.Name, wake.Target));
        Assert.StartsWith("Quota-aware work is on:", Assert.Single(log.Messages));
    }

    private static Delegate? ParkEnded(WorkerService worker) =>
        (Delegate?)typeof(QuotaParking).GetField("Ended", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(Get<QuotaParking>(worker, "QuotaParkingForTests"));

    // Alerts on: the start line once per worker; a pass that fails is logged and the loop goes on until the stop.
    [Fact]
    public async Task TheLaneWaitAlertLoopLogsItsStartOnce_AndAFailedPassIsLogged()
    {
        var (worker, log) = NewWorker(new ScriptedLeases());
        var memory = new PeriodicMemory();
        // The last pass was a day ago: the first pass is due at once.
        memory.Record("lane-wait-alerts", DateTimeOffset.UtcNow - TimeSpan.FromDays(1));
        memory.Use();
        using var stopping = new CancellationTokenSource();

        var loop = AlertLoop(worker)(stopping.Token);
        await log.WhenLogged(message => message == "Lane wait alert pass failed");
        await stopping.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(60));
        using var again = new CancellationTokenSource();
        var second = AlertLoop(worker)(again.Token);
        await again.CancelAsync();
        await second.WaitAsync(TimeSpan.FromSeconds(60));

        var started = Assert.Single(log.Lines, line => line.Message.StartsWith("Lane wait alerts are on:", StringComparison.Ordinal));
        Assert.Equal("Lane wait alerts are on: every 60 s, p95 of the last 5 min against each lane's target, opened after 10 min, closed after 10 min", started.Message);
        var failed = Assert.Single(log.Lines, line => line.Level == LogLevel.Error);
        Assert.Equal("Lane wait alert pass failed", failed.Message);
        Assert.IsType<InvalidOperationException>(failed.Exception);
    }

    // Alerts off: the open alerts are resolved once (here the database is not there: the failure is logged, never raised).
    [Fact]
    public async Task SwitchedOffTheAlertLoopResolvesTheOpenAlertsOnce()
    {
        var (worker, log) = NewWorker(new ScriptedLeases(), ("Worker:LaneAlerts:Enabled", "false"));

        await AlertLoop(worker)(CancellationToken.None);

        Assert.Equal("Lane wait alerts are off (Worker:LaneAlerts:Enabled): open lane alerts are resolved", log.Lines[0].Message);
        var error = Assert.Single(log.Lines, line => line.Level == LogLevel.Error);
        Assert.Equal("Resolving the open lane wait alerts failed", error.Message);
    }

    internal static Func<CancellationToken, Task> AlertLoop(WorkerService worker) => worker.SchedulerLoops().Single(loop => loop.Name == "RunLaneWaitAlertsAsync").Run;

    private static Task<LeasedJob?> Lease(WorkerService worker, int? maximumPriority, int? minimumPriority, bool reap, string[]? included = null, string[]? excluded = null, JobBulkhead? bulkhead = null) =>
        CallAsync<LeasedJob?>(worker, "LeaseNextAsync", maximumPriority, minimumPriority, CancellationToken.None, null, reap, included, excluded, bulkhead, null, null, null, null);

    // The startup lines in the order they were logged: the lane lines in full, the others by their opening words.
    private static string[] StartupLines(WorkerLogLines log, IEnumerable<string> laneLines)
    {
        string[] openings = ["Lane model is legacy", "Lane model is flexible", "Lane model is dispatcher", "Worker runs", "Worker could not check", "Quota-aware leasing is on", "Quota-aware leasing is off",
            "Quota-aware work is on", "Quota-aware work is off", "Connection fairness is on", "Connection fairness is off", "Marketplace bulkheads are on", "Marketplace bulkheads are off"];
        var lanes = laneLines.ToHashSet(StringComparer.Ordinal);
        return [.. log.Messages.Select(message => lanes.Contains(message) ? message : openings.FirstOrDefault(opening => message.StartsWith(opening, StringComparison.Ordinal))).OfType<string>()];
    }

    private static string Describe(JobBulkhead? bulkhead) => bulkhead is null ? "none"
        : $"{string.Join(",", bulkhead.JobTypes)}|{string.Join(",", bulkhead.Classes)}|{string.Join(",", bulkhead.ClassNames)}|{string.Join(",", bulkhead.ClassCaps)}|{bulkhead.LaneCap}|{bulkhead.ClassMinimumPriority}|{bulkhead.ClassMaximumPriority}";

    private static IConfiguration Configuration(string model, params (string Key, string Value)[] values)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Worker:HealthFile"] = Path.Combine(Path.GetTempPath(), $"mh-lanes-{Guid.NewGuid():N}"),
            ["Worker:EnableScheduler"] = "false",
            ["Worker:LaneModel"] = model,
        };
        foreach (var (key, value) in values) settings[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static (WorkerService Worker, WorkerLogLines Log) NewWorker(ScriptedLeases leases, params (string Key, string Value)[] values) =>
        LeasedJobRunnerCharacterizationTests.NewWorker(leases, new ScriptedProcessor(_ => Task.FromResult(JobExecutionResult.Success())), values);

    // The worker as the host runs it, over a database address nothing listens on (the startup reads, the notification listener,
    // the due-time wake and the dispatcher's census fail and are logged; the lanes lease from the scripted queue).
    private static (WorkerService Worker, WorkerLogLines Log) NewHostWorker(ScriptedLeases leases, IMarketplaceJobProcessor processor, string model, params (string Key, string Value)[] values)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Unreachable).Options;
        var services = new ServiceCollection()
            .AddScoped(_ => new AppDbContext(options))
            .AddSingleton<IJobLeaseService>(leases)
            .AddSingleton(processor)
            .BuildServiceProvider();
        var log = new WorkerLogLines();
        return (WorkerGraph.Create(services.GetRequiredService<IServiceScopeFactory>(), log, Configuration(model, values), new CountingWorkerLifetime()), log);
    }
}

// Alerts off, against the real schema: the open lane alerts are resolved when the loop starts.
[Collection("postgres-integration")]
public sealed class LaneRuntimeCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task SwitchedOffTheAlertLoopResolvesTheOpenLaneAlerts()
    {
        var tenant = new Tenant
        {
            Id = Guid.CreateVersion7(),
            Code = $"lane-runtime-{Guid.NewGuid():N}",
            DisplayName = "lane-runtime",
            Status = RecordStatus.Active,
            Timezone = "Europe/Istanbul",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = 1
        };
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            await setup.SaveChangesAsync();
            await new IssueRecorder(setup).RecordAsync(tenant.Id, LaneWaitTargets.IssueKey("hot"), LaneWaitTargets.IssueCode, "test", DateTimeOffset.UtcNow, CancellationToken.None);
            await setup.SaveChangesAsync();
        }

        try
        {
            var services = new ServiceCollection()
                .AddScoped(_ => fixture.CreateContext())
                .AddSingleton(TimeProvider.System)
                .AddSingleton<IJobLeaseService>(new ScriptedLeases())
                .BuildServiceProvider();
            var log = new WorkerLogLines();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Worker:HealthFile"] = Path.Combine(Path.GetTempPath(), $"mh-lanes-{Guid.NewGuid():N}"),
                ["Worker:LaneAlerts:Enabled"] = "false"
            }).Build();
            var worker = WorkerGraph.Create(services.GetRequiredService<IServiceScopeFactory>(), log, configuration, new CountingWorkerLifetime());

            await LaneRuntimeCharacterizationTests.AlertLoop(worker)(CancellationToken.None);

            Assert.Matches(@"^Lane wait alerts are off: [1-9]\d* open lane alert\(s\) resolved$", Assert.Single(log.Messages, message => message.StartsWith("Lane wait alerts are off: ", StringComparison.Ordinal)));
            Assert.DoesNotContain(log.Lines, line => line.Level >= LogLevel.Warning);
            await using var db = fixture.CreateContext();
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(item => item.TenantId == tenant.Id && item.Code == LaneWaitTargets.IssueCode);
            Assert.Equal(IssueStatus.Resolved, issue.Status);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.OperationalIssues.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }
}
