using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// Queue phase 4 (28 Nov 2026), resilience: the wide retry spread, the circuit breakers shared between processes, the lease
// writes' own pool and the hand-over of a long write at a shutdown. No test reads the wall clock: delays and time are stepped.
public sealed class QueuePhase4ResilienceTests
{
    // ---- 1. Retry spread ----

    [Fact]
    public void TheFirstRetryIsSpreadButNeverLaterThanTheOldSixSeconds()
    {
        var delays = Ids(400).Select(id => JobRetryPolicy.DelayAfterAttempt(1, id, wideJitter: true)).ToArray();

        Assert.All(delays, delay => Assert.InRange(delay, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6)));
        // Old: 5-6 s (a one-second window). Now the first retries of one outage spread over about three seconds.
        Assert.True(delays.Max() - delays.Min() >= TimeSpan.FromSeconds(2.5), $"{delays.Min()}..{delays.Max()}");
    }

    [Theory]
    [InlineData(2, 15, 15)]
    [InlineData(3, 60, 60)]
    [InlineData(4, 120, 120)]
    [InlineData(5, 300, 180)]
    [InlineData(6, 300, 180)]
    public void LaterRetriesSpreadOverUpToTheirWholeStepCappedAtThreeMinutesAndNeverComeEarlier(int attempt, int baseSeconds, int spreadSeconds)
    {
        var step = TimeSpan.FromSeconds(baseSeconds);
        var delays = Ids(400).Select(id => JobRetryPolicy.DelayAfterAttempt(attempt, id, wideJitter: true)).ToArray();

        Assert.All(delays, delay => Assert.InRange(delay, step, step + TimeSpan.FromSeconds(spreadSeconds)));
        // The old spread was a fifth of the step (12 s for the minute step); jobs failing together now come back over at
        // least three quarters of the new window.
        Assert.True(delays.Max() - delays.Min() >= TimeSpan.FromSeconds(spreadSeconds * 0.75), $"{delays.Min()}..{delays.Max()}");
    }

    [Fact]
    public void TheSpreadIsStablePerJobAndAttemptButAJobDoesNotKeepItsPlaceInEveryWave()
    {
        var ids = Ids(200);
        Assert.All(ids, id => Assert.Equal(JobRetryPolicy.DelayAfterAttempt(3, id, true), JobRetryPolicy.DelayAfterAttempt(3, id, true)));
        var sameFraction = ids.Count(id => JobRetryPolicy.WideJitterPermille(id, 2) == JobRetryPolicy.WideJitterPermille(id, 3));
        Assert.True(sameFraction < 10, sameFraction.ToString());
        // The attempt count and the give-up rule are unchanged.
        Assert.Equal(6, JobRetryPolicy.DefaultMaxAttempts);
        Assert.Equal(new[] { 5d, 15d, 60d, 120d, 300d }, JobRetryPolicy.DefaultSchedule.Select(x => x.TotalSeconds));
    }

    [Fact]
    public void OffTheRetriesKeepTheOldZeroToTwentyPercent()
    {
        foreach (var id in Ids(100))
            for (var attempt = 1; attempt <= 6; attempt++)
            {
                var step = JobRetryPolicy.DefaultSchedule[Math.Min(attempt - 1, 4)];
                Assert.Equal(step + TimeSpan.FromTicks(step.Ticks * JobRetryPolicy.JitterPercent(id) / 100), JobRetryPolicy.DelayAfterAttempt(attempt, id, wideJitter: false));
            }
    }

    // ---- Switches: shipped positions, rollback ----

    [Fact]
    public void TheSettingsFilesShipEveryPhase4SwitchOnAndTheRollbackTurnsThemOff()
    {
        var worker = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MarketplaceHub.Worker", "appsettings.json"));
        var api = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MarketplaceHub.Api", "appsettings.json"));
        Assert.Contains("\"Resilience\": { \"WideRetryJitter\": true, \"SharedCircuits\": true, \"LeaseControlPool\": true, \"ShutdownHandover\": true, \"ShutdownHandoverAfterSeconds\": 25 }", worker);
        Assert.Contains("\"Resilience\": { \"WideRetryJitter\": true, \"SharedCircuits\": true }", api);

        var shipped = QueueResilienceSettings.From(Json(worker));
        Assert.Equal(new QueueResilienceSettings(true, true, true, true, TimeSpan.FromSeconds(25)), shipped);
        var apiShipped = QueueResilienceSettings.From(Json(api));
        Assert.True(apiShipped.WideRetryJitter);
        Assert.True(apiShipped.SharedCircuits);

        var rolledBack = QueueResilienceSettings.From(Json(worker.Replace(": true, \"SharedCircuits\": true, \"LeaseControlPool\": true, \"ShutdownHandover\": true", ": false, \"SharedCircuits\": false, \"LeaseControlPool\": false, \"ShutdownHandover\": false", StringComparison.Ordinal)));
        Assert.Equal(new QueueResilienceSettings(false, false, false, false, TimeSpan.FromSeconds(25)), rolledBack);
        // The hand-over always comes inside the host's 40 s shutdown window.
        Assert.Equal(TimeSpan.FromSeconds(35), QueueResilienceSettings.From(Json("""{ "Worker": { "Resilience": { "ShutdownHandoverAfterSeconds": 90 } } }""")).ShutdownHandoverAfter);
        // Scan of 1 Dec 2026 (D-5): never before the lease closes (about 15 s into a stop).
        Assert.Equal(TimeSpan.FromSeconds(15), QueueResilienceSettings.From(Json("""{ "Worker": { "Resilience": { "ShutdownHandoverAfterSeconds": 5 } } }""")).ShutdownHandoverAfter);
    }

    [Fact]
    public void TheSharedCircuitStoreIsRegisteredOnlyWithItsSwitchOn()
    {
        static ServiceProvider Build(bool shared) => new ServiceCollection()
            .AddLogging()
            .AddMarketplaceInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:AppDb"] = "Host=localhost;Database=unused;Username=u;Password=p",
                ["Security:CredentialKey"] = Convert.ToBase64String(new byte[32]),
                ["MARKETPLACEHUB_ENVIRONMENT"] = "PILOT_LOCAL",
                [QueueResilienceSettings.SharedCircuitsKey] = shared ? "true" : "false",
                [QueueResilienceSettings.WideRetryJitterKey] = "true"
            }).Build())
            .BuildServiceProvider();

        using var on = Build(true);
        using var off = Build(false);
        Assert.NotNull(on.GetRequiredService<MarketplaceCircuitBreakerState>().Shared);
        Assert.NotNull(on.GetRequiredService<TrendyolResilienceState>().Shared);
        Assert.Null(off.GetRequiredService<MarketplaceCircuitBreakerState>().Shared);
        Assert.Null(off.GetRequiredService<TrendyolResilienceState>().Shared);
        // The lease writes' own pool is the worker's: the shared registration (the API's too) has none.
        Assert.Null(on.GetService<LeaseControlDatabase>());
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AppDb"] = "Host=localhost;Database=unused;Username=u;Password=p",
            [QueueResilienceSettings.LeaseControlPoolKey] = "true"
        }).Build();
        Assert.Contains(new ServiceCollection().AddLeaseControlDatabase(settings), service => service.ServiceType == typeof(LeaseControlDatabase));
        Assert.DoesNotContain(new ServiceCollection().AddLeaseControlDatabase(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AppDb"] = "Host=localhost;Database=unused;Username=u;Password=p",
            [QueueResilienceSettings.LeaseControlPoolKey] = "false"
        }).Build()), service => service.ServiceType == typeof(LeaseControlDatabase));
    }

    // ---- 3. Pool headroom ----

    [Fact]
    public void TheLeaseWritesOwnPoolHalvesWhatTheJobsNeedFromTheMainPool()
    {
        var slots = DispatcherSettings.Default.Total;
        Assert.Equal(20, slots);
        Assert.Equal(50, WorkerLanes.RequiredPoolSize(slots));
        Assert.Equal(30, WorkerLanes.RequiredPoolSize(slots, leaseControlPool: true));

        var lease = new NpgsqlConnectionStringBuilder(LeaseControlDatabase.ConnectionStringFor("Host=db;Minimum Pool Size=10;Maximum Pool Size=55;Application Name=marketplacehub-worker"));
        Assert.Equal(LeaseControlDatabase.MaxPoolSize, lease.MaxPoolSize);
        Assert.True(lease.MinPoolSize <= lease.MaxPoolSize);
        Assert.Equal("marketplacehub-worker-lease", lease.ApplicationName);
        var circuits = new NpgsqlConnectionStringBuilder(PostgresSharedCircuitStore.ConnectionStringFor("Host=db;Maximum Pool Size=55"));
        Assert.Equal(PostgresSharedCircuitStore.MaxPoolSize, circuits.MaxPoolSize);
        Assert.Equal("marketplacehub-circuits", circuits.ApplicationName);
    }

    [Fact]
    public void TheConnectionCeilingsOfOneApiAndTwoWorkersStayUnderMaxConnections()
    {
        // Read where live reads them; MARKETPLACEHUB_WORKER_REPLICAS=2 is set in production.env, which git does not hold.
        const int workers = 2;
        var apiPool = int.Parse(Setting("deploy/scripts/initialize-deployment.sh", @"Maximum Pool Size=(\d+)"), CultureInfo.InvariantCulture);
        var workerPool = int.Parse(Setting("src/MarketplaceHub.Worker/appsettings.json", @"""MaxPoolSize"": (\d+)"), CultureInfo.InvariantCulture);
        var maxConnections = int.Parse(Setting("deploy/compose/compose.yaml", @"- max_connections=(\d+)"), CultureInfo.InvariantCulture);

        var api = apiPool + DependencyInjection.SharedRateLimiterMaxPoolSize + PostgresSharedCircuitStore.MaxPoolSize;
        var worker = WorkerReplicas.Share(workerPool, workers) + DependencyInjection.SharedRateLimiterMaxPoolSize + LeaseControlDatabase.MaxPoolSize + PostgresSharedCircuitStore.MaxPoolSize;
        Assert.Equal((33, 41), (api, worker));
        // Outside the pools: the API's LISTEN, each worker's LISTEN and the scheduler leader's lock.
        var steady = api + 1 + workers * (worker + 1) + 1;
        Assert.Equal(119, steady);
        Assert.True(steady < maxConnections, $"{steady} of {maxConnections}");
        // A full release runs a second API copy beside the first for a moment (deploy/scripts/api-rollover.sh): another
        // api + 1, so the ceilings then add up to 153, above max_connections. Nothing here holds that case.
    }

    private static string Setting(string file, string pattern)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) directory = directory.Parent;
        var match = Regex.Match(File.ReadAllText(Path.Combine(directory!.FullName, file)), pattern);
        Assert.True(match.Success, $"{file}: {pattern}");
        return match.Groups[1].Value;
    }

    // ---- 4. Shutdown hand-over ----

    [Fact]
    public void TheHandOverCoversTheMarketplaceWritesAndLeavesInvoicesAndProbesAsToday()
    {
        // An allow-list: only writes whose next run never re-sends a write that has a record. A new writing type stays as today.
        // RETURN_BULK_ACTION (17 Dec 2026) is handed over on purpose: its run may sit in a Trendyol quota wait (up to ten
        // minutes) before the request leaves, and its next run reads the attempt's decision row first (ReturnBulkActionPolicy.Decide):
        // a reserved or sent decision is checked, never sent again, so a restart costs it no attempt and no second write.
        string[] expected = [MarketplaceJobTypes.ShipmentAction, MarketplaceJobTypes.ReturnAction, MarketplaceJobTypes.ReturnBulkAction, MarketplaceJobTypes.CommonLabel, MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductArchive];
        Assert.Equal(expected.Order(StringComparer.Ordinal), ShutdownHandover.HandedOverJobTypes.Order(StringComparer.Ordinal));
        Assert.All(ShutdownHandover.HandedOverJobTypes, type => Assert.True(JobTypeRegistry.IsShutdownProtected(type)));
        // Owner rule: the automatic price/stock sending is never broadened; a price/stock send re-opens its record on a re-run.
        Assert.False(ShutdownHandover.Applies(MarketplaceJobTypes.PriceInventorySync));
        Assert.False(ShutdownHandover.Applies(MarketplaceJobTypes.StockProjectionDispatch));
        Assert.False(ShutdownHandover.Applies(MarketplaceJobTypes.ProductCreate));
        Assert.False(ShutdownHandover.Applies(InvoicingJobTypes.InvoiceSubmit));
        Assert.Equal(3, ShutdownHandover.MaximumHandovers);
        // The cut lease outlasts the process: marked at 25 s, it runs to 50 s; the host stops at 40 s and Docker kills at 45 s.
        Assert.True(TimeSpan.FromSeconds(QueueResilienceSettings.DefaultShutdownHandoverAfterSeconds) + ShutdownHandover.LeaseAfterMark > TimeSpan.FromSeconds(45));
    }

    [Fact]
    public async Task AWriteStillRunningAtTheHandOverMomentIsMarkedNotCancelledAndStillRecordsItsOutcome()
    {
        var leases = new RecordingLeases();
        var processor = new BlockingProcessor();
        var runner = NewRunner(leases, processor, new Dictionary<string, string?>());
        var delayAsked = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayEnds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.ShutdownHandoverDelay = async (delay, token) =>
        {
            delayAsked.TrySetResult(delay);
            await delayEnds.Task.WaitAsync(token);
        };
        using var stopping = new CancellationTokenSource();
        var job = Job(MarketplaceJobTypes.ProductUpdate);

        var run = runner.ExecuteLeasedJobAsync(job, stopping.Token);
        await processor.Started.Task.WaitAsync(Patience);
        stopping.Cancel();
        Assert.Equal(TimeSpan.FromSeconds(25), await delayAsked.Task.WaitAsync(Patience));
        Assert.Empty(leases.Marked);
        delayEnds.SetResult();
        await leases.MarkedOnce.Task.WaitAsync(Patience);

        // Marked under its own lease token with the cut lease; the run was not cancelled and goes on.
        Assert.Equal((job.Id, job.LeaseToken, ShutdownHandover.LeaseAfterMark), Assert.Single(leases.Marked));
        Assert.False(processor.Token.IsCancellationRequested);
        processor.Finish.SetResult();
        await run.WaitAsync(Patience);

        // It finished in time: its real outcome is recorded (not released, not lost).
        Assert.Equal(JobCompletionKind.Succeeded, Assert.Single(leases.Completed).Kind);
        Assert.Equal(0, leases.Released);
    }

    [Theory]
    [InlineData(false, MarketplaceJobTypes.ProductUpdate)]
    [InlineData(true, MarketplaceJobTypes.PriceInventorySync)]
    [InlineData(true, InvoicingJobTypes.InvoiceSubmit)]
    public async Task OffOrForAnInvoiceTheShutdownLeavesTheWriteAsToday(bool switchOn, string jobType)
    {
        var leases = new RecordingLeases();
        var processor = new BlockingProcessor();
        var runner = NewRunner(leases, processor, new Dictionary<string, string?> { [QueueResilienceSettings.ShutdownHandoverKey] = switchOn ? "true" : "false" });
        var delays = 0;
        runner.ShutdownHandoverDelay = (_, _) =>
        {
            Interlocked.Increment(ref delays);
            return Task.CompletedTask;
        };
        using var stopping = new CancellationTokenSource();

        var run = runner.ExecuteLeasedJobAsync(Job(jobType), stopping.Token);
        await processor.Started.Task.WaitAsync(Patience);
        stopping.Cancel();
        processor.Finish.SetResult();
        await run.WaitAsync(Patience);

        Assert.Equal(0, delays);
        Assert.Empty(leases.Marked);
        Assert.Equal(JobCompletionKind.Succeeded, Assert.Single(leases.Completed).Kind);
    }

    // ---- 2. Shared circuits ----

    [Fact]
    public async Task AnotherProcessAndARestartedOneAnswerAnOpenCircuitLocallyAndOnlyOneProbeGoesOut()
    {
        var clock = new StepClock();
        var store = new Phase4InMemorySharedCircuits(clock);
        using var worker = new Process(store, clock, HttpStatusCode.InternalServerError);
        using var api = new Process(store, clock, HttpStatusCode.InternalServerError);
        const string url = "https://hb.test/packages/merchantid/1";

        for (var i = 0; i < MarketplaceCircuitBreakerHandler.FailureThreshold; i++) await worker.Client.GetAsync(url);
        // The API never saw a failure, yet answers locally: nothing is sent.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await api.Client.GetAsync(url)).StatusCode);
        Assert.Equal(0, api.Downstream.Calls);
        // A restarted worker (fresh memory) does not send five more failing requests either.
        using (var restarted = new Process(store, clock, HttpStatusCode.InternalServerError))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await restarted.Client.GetAsync(url)).StatusCode);
            Assert.Equal(0, restarted.Downstream.Calls);
        }

        // After the break one probe goes out in all processes together: the worker's is in flight, the API's is answered locally.
        clock.Advance(MarketplaceCircuitBreakerHandler.BreakDuration + TimeSpan.FromSeconds(1));
        worker.Downstream.Status = HttpStatusCode.OK;
        api.Downstream.Status = HttpStatusCode.OK;
        worker.Downstream.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = worker.Client.GetAsync(url);
        await worker.Downstream.Entered.Task.WaitAsync(Patience);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await api.Client.GetAsync(url)).StatusCode);
        Assert.Equal(0, api.Downstream.Calls);
        worker.Downstream.Gate.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await probe).StatusCode);

        // The probe closed the shared circuit: every process sends again (recovery right after the probe).
        Assert.Null(await store.GetAsync(MarketplaceCircuitBreakerHandler.CircuitKeyFor(new HttpRequestMessage(HttpMethod.Get, url)), CancellationToken.None));
        Assert.Equal(HttpStatusCode.OK, (await api.Client.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.Client.GetAsync(url)).StatusCode);
        Assert.Equal(2, api.Downstream.Calls);
        Assert.Equal(1, store.Opens);
    }

    [Fact]
    public async Task WithoutTheSharedStoreEachProcessKeepsItsOwnCircuitAsBefore()
    {
        var clock = new StepClock();
        using var worker = new Process(null, clock, HttpStatusCode.InternalServerError);
        using var api = new Process(null, clock, HttpStatusCode.InternalServerError);
        const string url = "https://hb.test/packages/merchantid/1";

        for (var i = 0; i < MarketplaceCircuitBreakerHandler.FailureThreshold; i++) await worker.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await worker.Client.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await api.Client.GetAsync(url)).StatusCode);
        Assert.Equal(1, api.Downstream.Calls);
    }

    [Fact]
    public async Task TrendyolsCircuitIsSharedTheSameWay()
    {
        var clock = new StepClock();
        var store = new Phase4InMemorySharedCircuits(clock);
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 4, RequestsPerInterval = 1000, RequestInterval = TimeSpan.FromMinutes(1), CircuitFailureThreshold = 5, CircuitBreakDuration = TimeSpan.FromSeconds(30) });
        using var workerDownstream = new Downstream(HttpStatusCode.InternalServerError);
        using var apiDownstream = new Downstream(HttpStatusCode.InternalServerError);
        using var worker = new HttpClient(new TrendyolResilienceHandler(options, clock, new TrendyolResilienceState(options, store)) { InnerHandler = workerDownstream });
        using var api = new HttpClient(new TrendyolResilienceHandler(options, clock, new TrendyolResilienceState(options, store)) { InnerHandler = apiDownstream });
        const string url = "https://apigw.test/integration/inventory/sellers/seller-1/products/price-and-inventory";

        for (var i = 0; i < 5; i++) await worker.GetAsync(url);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await api.GetAsync(url)).StatusCode);
        Assert.Equal(0, apiDownstream.Calls);

        clock.Advance(TimeSpan.FromSeconds(31));
        workerDownstream.Status = HttpStatusCode.OK;
        apiDownstream.Status = HttpStatusCode.OK;
        workerDownstream.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = worker.GetAsync(url);
        await workerDownstream.Entered.Task.WaitAsync(Patience);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await api.GetAsync(url)).StatusCode);
        Assert.Equal(0, apiDownstream.Calls);
        workerDownstream.Gate.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await probe).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync(url)).StatusCode);
        Assert.Equal(1, apiDownstream.Calls);
    }

    // ---- helpers ----

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static Guid[] Ids(int count) => [.. Enumerable.Range(0, count).Select(index => Guid.CreateVersion7(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero).AddMilliseconds(index)))];

    private static IConfiguration Json(string text) => new ConfigurationBuilder().AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text))).Build();

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) return directory.FullName;
        throw new InvalidOperationException("MarketplaceHub.sln not found above the test output.");
    }

    private static MarketplaceHub.Worker.LeasedJobRunner NewRunner(RecordingLeases leases, BlockingProcessor processor, Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection()
            .AddSingleton<IJobLeaseService>(leases)
            .AddTestTenantScope()
            .AddSingleton<IMarketplaceJobProcessor>(processor)
            .AddSingleton<IInvoicingJobProcessor>(processor)
            .BuildServiceProvider();
        return WorkerGraph.CreateParts(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkerService>.Instance, new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), null!).Runner;
    }

    private static LeasedJob Job(string jobType) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), jobType, "{}", "test", "lease-token");

    private sealed class BlockingProcessor : IMarketplaceJobProcessor, IInvoicingJobProcessor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; private set; }

        public async Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken, Guid? jobId = null)
        {
            Token = cancellationToken;
            Started.TrySetResult();
            await Finish.Task.WaitAsync(cancellationToken);
            return JobExecutionResult.Success();
        }

        Task<JobExecutionResult> IInvoicingJobProcessor.ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken) =>
            ProcessAsync(tenantId, connectionId, jobType, payloadJson, correlationId, cancellationToken);
    }

    private sealed class RecordingLeases : IJobLeaseService
    {
        private int released;
        public int Released => released;
        public ConcurrentQueue<JobExecutionResult> Completed { get; } = new();
        public ConcurrentQueue<(Guid, string, TimeSpan)> Marked { get; } = new();
        public TaskCompletionSource MarkedOnce { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<LeasedJob?> TryLeaseAsync(TimeSpan leaseDuration, int? maximumPriority, int? minimumPriority, CancellationToken cancellationToken, string? onlyJobType = null, Guid? onlyJobId = null, string[]? includedJobTypes = null, string[]? excludedJobTypes = null, JobQuotaHold? quotaHold = null, JobFairness? fairness = null, JobBulkhead? bulkhead = null, JobAttemptStart? attemptStart = null, JobConnectionCap? connectionCap = null, JobDeferral? deferral = null, JobQuotaPark? quotaPark = null, JobLaneSlots? laneSlots = null) =>
            Task.FromResult<LeasedJob?>(null);
        public Task<bool> HeartbeatAsync(Guid tenantId, Guid jobId, string leaseToken, TimeSpan extension, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> CompleteAsync(Guid jobId, string leaseToken, JobExecutionResult result, CancellationToken cancellationToken, JobAttemptRun? run = null)
        {
            Completed.Enqueue(result);
            return Task.FromResult(true);
        }
        public Task<int> ReapExpiredAsync(CancellationToken cancellationToken) => Task.FromResult(0);
        public Task<bool> ParkForQuotaAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> ReleaseAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref released);
            return Task.FromResult(true);
        }
        public Task<bool> MarkShutdownHandoverAsync(Guid tenantId, Guid jobId, string leaseToken, TimeSpan remainingLease, CancellationToken cancellationToken)
        {
            Marked.Enqueue((jobId, leaseToken, remainingLease));
            MarkedOnce.TrySetResult();
            return Task.FromResult(true);
        }
    }

    private sealed class Process : IDisposable
    {
        public Process(ISharedCircuitStore? store, TimeProvider clock, HttpStatusCode status)
        {
            Downstream = new Downstream(status);
            Client = new HttpClient(new MarketplaceCircuitBreakerHandler(new MarketplaceCircuitBreakerState(store), clock) { InnerHandler = Downstream });
        }

        public Downstream Downstream { get; }
        public HttpClient Client { get; }

        public void Dispose() => Client.Dispose();
    }

    private sealed class Downstream(HttpStatusCode status) : HttpMessageHandler
    {
        private int calls;
        public int Calls => calls;
        public HttpStatusCode Status { get; set; } = status;
        public TaskCompletionSource? Gate { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            Entered.TrySetResult();
            if (Gate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(Status);
        }
    }

    private sealed class StepClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan delta) => now = now.Add(delta);
        public override DateTimeOffset GetUtcNow() => now;
    }

    // The store's rules (PostgresSharedCircuitStore, pinned against PostgreSQL in QueuePhase4ResiliencePostgreSqlTests) in memory.
    internal sealed class Phase4InMemorySharedCircuits(TimeProvider clock) : ISharedCircuitStore
    {
        private sealed record Row(DateTimeOffset? OpenUntil, bool ForQuota, Guid? ProbeOwner, DateTimeOffset? ProbeUntil);

        private readonly object sync = new();
        private readonly Dictionary<string, Row> rows = new(StringComparer.Ordinal);
        public int Opens { get; private set; }

        public ValueTask<SharedCircuitState?> GetAsync(string circuitKey, CancellationToken cancellationToken)
        {
            lock (sync)
                return ValueTask.FromResult(rows.TryGetValue(circuitKey, out var row) && row.OpenUntil is { } until ? new SharedCircuitState(until, row.ForQuota) : null);
        }

        public Task OpenedAsync(string circuitKey, string scope, DateTimeOffset openUntil, bool forQuota, Guid? probeOwner)
        {
            lock (sync)
            {
                rows.TryGetValue(circuitKey, out var row);
                if (row?.OpenUntil is null) Opens++;
                var later = row?.OpenUntil is not { } known || openUntil >= known;
                var ownProbe = row?.ProbeOwner is { } owner && owner == probeOwner;
                rows[circuitKey] = new Row(later ? openUntil : row!.OpenUntil, later ? forQuota : row!.ForQuota, ownProbe ? null : row?.ProbeOwner, ownProbe ? null : row?.ProbeUntil);
            }
            return Task.CompletedTask;
        }

        public Task ClosedAsync(string circuitKey, Guid? probeOwner)
        {
            lock (sync)
                if (rows.TryGetValue(circuitKey, out var row) && row.OpenUntil is { } until && (!row.ForQuota || until <= clock.GetUtcNow()))
                {
                    var ownProbe = row.ProbeOwner is { } owner && owner == probeOwner;
                    rows[circuitKey] = new Row(null, false, ownProbe ? null : row.ProbeOwner, ownProbe ? null : row.ProbeUntil);
                }
            return Task.CompletedTask;
        }

        public Task<bool> TryClaimProbeAsync(string circuitKey, string scope, Guid owner, TimeSpan lease)
        {
            var now = clock.GetUtcNow();
            lock (sync)
            {
                if (rows.TryGetValue(circuitKey, out var row) && (row.OpenUntil > now || row.ProbeUntil > now)) return Task.FromResult(false);
                rows[circuitKey] = new Row(row?.OpenUntil, row?.ForQuota ?? false, owner, now + lease);
                return Task.FromResult(true);
            }
        }

        public Task ReleaseProbeAsync(string circuitKey, Guid owner)
        {
            lock (sync)
                if (rows.TryGetValue(circuitKey, out var row) && row.ProbeOwner == owner) rows[circuitKey] = row with { ProbeOwner = null, ProbeUntil = null };
            return Task.CompletedTask;
        }
    }
}
