using MarketplaceHub.Application.Tests.QueueReplay;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Queue phase 3 (28 Nov 2026), quota-aware work: the token line (order, headroom, never past the limit), the release of a job
// before its run (decision, park, wait ledger) and the shipped switch. Time is a simulated clock on one thread (ReplayPump):
// no outcome depends on the machine's speed or the wall clock.
public sealed class QuotaAwareWorkTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly QuotaAwareWorkSettings On = QuotaAwareWorkSettings.Off with { Enabled = true };

    // A shared bucket as PostgreSQL keeps it (integration.take_rate_token), on the simulated clock; it records every token.
    private sealed class BucketLimiter(TimeProvider clock, double startTokens, double tokensPerSecond) : ISharedRateLimiter
    {
        private readonly double capacity = startTokens;
        private double tokens = startTokens;
        private DateTimeOffset updated = clock.GetUtcNow();
        public int Calls { get; private set; }
        public List<DateTimeOffset> Granted { get; } = [];

        public ValueTask<TimeSpan> TryTakeAsync(string key, double requestedCapacity, double requestedRate, CancellationToken cancellationToken)
        {
            Calls++;
            var now = clock.GetUtcNow();
            tokens = Math.Min(capacity, tokens + (now - updated).TotalSeconds * tokensPerSecond);
            updated = now;
            if (tokens >= 1)
            {
                tokens -= 1;
                Granted.Add(now);
                return ValueTask.FromResult(TimeSpan.Zero);
            }
            return ValueTask.FromResult(TimeSpan.FromSeconds((1 - tokens) / tokensPerSecond));
        }
    }

    private static void Pumped(Action<ReplayPump, ReplayClock> body)
    {
        var pump = new ReplayPump();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(pump);
        try { body(pump, new ReplayClock(Start, pump)); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void RunUntil(ReplayPump pump, ReplayClock clock, Func<bool> done, TimeSpan limit)
    {
        pump.Drain();
        var until = clock.UtcNow + limit;
        while (!done() && clock.UtcNow < until && clock.AdvanceToNext()) pump.Drain();
    }

    // One request of a job (background or not) through the line; records when it got its token.
    private static async Task RequestAsync(QuotaLines lines, ISharedRateLimiter limiter, string key, (double, double) bucket, ReplayClock clock, QuotaPressure pressure,
        bool background, List<(int Id, bool Background, DateTimeOffset At)> served, int id, CancellationToken cancellationToken = default)
    {
        using var scope = JobQuotaScope.Enter(Guid.NewGuid(), background);
        await SharedRateLimits.WaitAsync(limiter, key, bucket, clock, pressure, cancellationToken, lines);
        served.Add((id, background, clock.UtcNow));
    }

    // Item 2: a crowd waiting for one bucket. Every request is served exactly once, never more than the limit in any window,
    // first come first served within foreground and within background, foreground (also the late ones) before background, and
    // the database is asked a few times per request, not once per waiter at every token (the earlier thundering herd).
    [Fact]
    public void ACrowdIsServedInOrderForegroundFirstAndTheBucketNeverPassesItsLimit()
    {
        Pumped((pump, clock) =>
        {
            const int limit = 12;
            var bucket = SharedRateLimits.ForWindow(limit, TimeSpan.FromMinutes(1));
            var limiter = new BucketLimiter(clock, bucket.Capacity, bucket.TokensPerSecond);
            var lines = new QuotaLines { Settings = On };
            var pressure = new QuotaPressure();
            var served = new List<(int Id, bool Background, DateTimeOffset At)>();
            var tasks = new List<Task>();
            for (var id = 0; id < 30; id++) tasks.Add(RequestAsync(lines, limiter, "trendyol:orders:h:s:fg", bucket, clock, pressure, background: id % 3 != 0, served, id));
            // Five foreground requests come later, while the line is long.
            for (var late = 30; late < 35; late++)
            {
                var id = late;
                clock.Schedule(Start.AddSeconds(20), () => tasks.Add(RequestAsync(lines, limiter, "trendyol:orders:h:s:fg", bucket, clock, pressure, background: false, served, id)));
            }

            RunUntil(pump, clock, () => served.Count == 35, TimeSpan.FromHours(1));

            Assert.Equal(35, served.Count);
            Assert.Equal(35, served.Select(item => item.Id).Distinct().Count());
            Assert.Equal(35, limiter.Granted.Count);
            foreach (var at in limiter.Granted)
                Assert.True(limiter.Granted.Count(other => other >= at && other < at + TimeSpan.FromMinutes(1)) <= limit, $"more than {limit} tokens in the minute from {at:O}");
            int[] foreground = [.. served.Where(item => !item.Background).Select(item => item.Id)];
            int[] background = [.. served.Where(item => item.Background).Select(item => item.Id)];
            Assert.Equal(foreground.Order(), foreground);
            Assert.Equal(background.Order(), background);
            // The bucket's burst served the first two at once, in arrival order; of the requests that had to wait, every
            // foreground one (the late ones too) got its token before any background one.
            var waited = served.Where(item => item.At > Start).ToList();
            Assert.Equal(33, waited.Count);
            Assert.True(waited.Where(item => !item.Background).Max(item => item.At) <= waited.Where(item => item.Background).Min(item => item.At));
            Assert.True(limiter.Calls <= 3 * 35, $"{limiter.Calls} token asks for 35 requests");
            Assert.All(tasks, task => Assert.True(task.IsCompletedSuccessfully));
        });
    }

    // Item 4: background work of a near-limit bucket keeps out of its headroom; a foreground request coming in meanwhile is
    // served at the next token, ahead of the background line.
    [Fact]
    public void BackgroundWorkLeavesTheHeadroomAndForegroundFindsIt()
    {
        Pumped((pump, clock) =>
        {
            var bucket = SharedRateLimits.ForWindow(30, TimeSpan.FromMinutes(1));
            var limiter = new BucketLimiter(clock, bucket.Capacity, bucket.TokensPerSecond);
            var lines = new QuotaLines { Settings = On };
            var pressure = new QuotaPressure();
            var served = new List<(int Id, bool Background, DateTimeOffset At)>();
            for (var id = 0; id < 60; id++) _ = RequestAsync(lines, limiter, "pazarama:seller:reads", bucket, clock, pressure, background: true, served, id);
            clock.Schedule(Start.AddSeconds(90), () => _ = RequestAsync(lines, limiter, "pazarama:seller:reads", bucket, clock, pressure, background: false, served, 100));

            RunUntil(pump, clock, () => served.Count == 61, TimeSpan.FromHours(1));

            Assert.Equal(61, served.Count);
            // The share (0.8) of the bucket: 4 at once and 0.8 of its rate, at most 23 a minute of the 30.
            var backgroundTimes = served.Where(item => item.Background).Select(item => item.At).ToList();
            foreach (var at in backgroundTimes)
                Assert.True(backgroundTimes.Count(other => other >= at && other < at + TimeSpan.FromMinutes(1)) <= 23, $"background passed its share in the minute from {at:O}");
            var foregroundAt = served.Single(item => item.Id == 100).At;
            Assert.True(foregroundAt - Start.AddSeconds(90) <= TimeSpan.FromSeconds(1 / bucket.TokensPerSecond) + TimeSpan.FromMilliseconds(20), $"foreground served {foregroundAt - Start.AddSeconds(90)} after it asked");
            foreach (var at in limiter.Granted)
                Assert.True(limiter.Granted.Count(other => other >= at && other < at + TimeSpan.FromMinutes(1)) <= 30);
        });
    }

    [Fact]
    public void ABackgroundShareMatchesOnlyItsBuckets()
    {
        var settings = On;
        Assert.Equal(0.8, settings.BackgroundShareFor("pazarama:ab12:reads"));
        Assert.Equal(0.8, settings.BackgroundShareFor("hepsiburada:cd34:listing"));
        Assert.Equal(0.8, settings.BackgroundShareFor("trendyol:finance:apigw.trendyol.com:123"));
        Assert.Null(settings.BackgroundShareFor("pazarama:ab12:orders"));
        Assert.Null(settings.BackgroundShareFor("hepsiburada:cd34:oms"));
        Assert.Null(settings.BackgroundShareFor("trendyol:orders:h:s:bg"));
        Assert.Null(settings.BackgroundShareFor("hepsiburada:egress:catalog"));
        var full = QuotaAwareWorkSettings.From(Config(("Worker:QuotaAwareWork:Enabled", "true"), ("Worker:QuotaAwareWork:BackgroundShare:PazaramaReads", "1")), 2);
        Assert.Null(full.BackgroundShareFor("pazarama:ab12:reads"));
    }

    // Three requests wait for a bucket whose next token is 30 s away: a fourth would wait for that token and three intervals.
    private static (QuotaLines Lines, CancellationTokenSource Stop) LineOfThree(ReplayPump pump, ReplayClock clock, string key, (double Capacity, double TokensPerSecond) bucket)
    {
        var lines = new QuotaLines { Settings = On };
        var stop = new CancellationTokenSource();
        var limiter = new ScriptedWait(TimeSpan.FromSeconds(30));
        var served = new List<(int, bool, DateTimeOffset)>();
        for (var id = 0; id < 3; id++) _ = RequestAsync(lines, limiter, key, bucket, clock, new QuotaPressure(), background: false, served, id, stop.Token);
        pump.Drain();
        return (lines, stop);
    }

    private sealed class ScriptedWait(TimeSpan wait) : ISharedRateLimiter
    {
        public ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken) => ValueTask.FromResult(wait);
    }

    [Fact]
    public void TheExpectedWaitCountsTheRequestsAheadInTheLine()
    {
        Pumped((pump, clock) =>
        {
            var (lines, stop) = LineOfThree(pump, clock, "n11:k:orders", (1, 0.5));
            // The first in line asked once and waits for its token in 30 s; each request ahead adds one 2 s interval.
            Assert.Equal(TimeSpan.FromSeconds(36), lines.PredictedWait(["n11:k:orders"], background: false, Start));
            Assert.Equal(TimeSpan.FromSeconds(36), lines.PredictedWait(["n11:k:orders", "n11:k:products"], background: true, Start));
            Assert.Equal(TimeSpan.Zero, lines.PredictedWait(["n11:k:products"], background: false, Start));
            Assert.Equal(1, lines.Asks);
            stop.Cancel();
            pump.Drain();
            Assert.Equal(TimeSpan.Zero, lines.PredictedWait(["n11:k:orders"], background: false, Start));
        });
    }

    // Item 1: who is parked before the run, and for how long.
    [Fact]
    public void OnlyAReadWhoseQuotaWouldKeepItWaitingIsParkedAndNeverAWriteAUserActionOrALongWaitingJob()
    {
        Pumped((pump, clock) =>
        {
            var (lines, stop) = LineOfThree(pump, clock, "n11:k:orders", (1, 0.5));
            var pressure = new QuotaPressure();
            var store = Guid.NewGuid();
            pressure.Learn(store, MarketplaceJobTypes.N11OrderSync, ["n11:k:orders"]);
            pressure.Learn(store, MarketplaceJobTypes.PriceInventorySync, ["n11:k:orders"]);
            pressure.Learn(store, MarketplaceJobTypes.ProductSync, ["n11:k:products"]);
            LeasedJob Job(string type, int priority, DateTimeOffset? eligible = null) =>
                new(Guid.NewGuid(), Guid.NewGuid(), store, type, "{}", "test", "token", TimeSpan.Zero, priority, "orders", eligible ?? Start);

            Assert.Equal(TimeSpan.FromSeconds(36), QuotaParkDecision.For(On, lines, pressure, Job(MarketplaceJobTypes.N11OrderSync, JobPriorityPolicy.Realtime), Start));
            Assert.Equal(TimeSpan.FromSeconds(36), QuotaParkDecision.For(On, lines, pressure, Job(MarketplaceJobTypes.N11OrderSync, JobPriorityPolicy.Default), Start));
            // Never parked: a write, a user's action, a job runnable for the maximum park already, a bucket with no line,
            // a pair with nothing learned, the switch off.
            Assert.Null(QuotaParkDecision.For(On, lines, pressure, Job(MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.Realtime), Start));
            Assert.Null(QuotaParkDecision.For(On, lines, pressure, Job(MarketplaceJobTypes.N11OrderSync, JobPriorityPolicy.UserAction), Start));
            Assert.Null(QuotaParkDecision.For(On, lines, pressure, Job(MarketplaceJobTypes.N11OrderSync, JobPriorityPolicy.BulkUserAction), Start));
            Assert.Null(QuotaParkDecision.For(On, lines, pressure, Job(MarketplaceJobTypes.N11OrderSync, JobPriorityPolicy.Realtime, Start.AddMinutes(-5)), Start));
            Assert.Null(QuotaParkDecision.For(On, lines, pressure, Job(MarketplaceJobTypes.ProductSync, JobPriorityPolicy.Default), Start));
            Assert.Null(QuotaParkDecision.For(On, lines, pressure, Job(MarketplaceJobTypes.ReturnSync, JobPriorityPolicy.Default), Start));
            Assert.Null(QuotaParkDecision.For(QuotaAwareWorkSettings.Off, lines, pressure, Job(MarketplaceJobTypes.N11OrderSync, JobPriorityPolicy.Realtime), Start));
            // A wait below the release threshold stays in the slot; a very long one is parked for the maximum park at most.
            Assert.Null(QuotaParkDecision.For(On with { ReleaseAfter = TimeSpan.FromSeconds(40) }, lines, pressure, Job(MarketplaceJobTypes.N11OrderSync, JobPriorityPolicy.Realtime), Start));
            Assert.Equal(TimeSpan.FromSeconds(30), QuotaParkDecision.For(On with { MaximumPark = TimeSpan.FromSeconds(30) }, lines, pressure, Job(MarketplaceJobTypes.N11OrderSync, JobPriorityPolicy.Realtime), Start));
            stop.Cancel();
            pump.Drain();
        });
    }

    [Fact]
    public void AParkEndsAtItsMomentAndSaysSo()
    {
        Pumped((pump, clock) =>
        {
            var parking = new QuotaParking(clock);
            var ended = 0;
            parking.Ended += () => ended++;
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            Assert.True(parking.Park(first, Start.AddSeconds(5)));
            Assert.True(parking.Park(second, Start.AddSeconds(12)));
            Assert.False(parking.Park(Guid.NewGuid(), Start));
            Assert.Equal(new[] { first, second }.Order(), parking.Now(Start).JobIds.Order());

            clock.AdvanceToNext();
            pump.Drain();
            Assert.Equal(Start.AddSeconds(5), clock.UtcNow);
            Assert.Equal(1, ended);
            Assert.Equal([second], parking.Now(clock.UtcNow).JobIds);

            clock.AdvanceToNext();
            pump.Drain();
            Assert.Equal(2, ended);
            Assert.True(parking.Now(clock.UtcNow).IsEmpty);
            Assert.False(clock.AdvanceToNext());
        });
    }

    // The next attempt of a parked job: its park is quota hold, its own short lease is not a lock wait, the rest is slot.
    [Fact]
    public void TheParkIsQuotaHoldInTheNextAttemptAndTheJobsOwnLeaseIsNoLockWait()
    {
        var ledger = new JobWaitLedger(new FrozenClock(Start))
        {
            LanesFor = (_, _) => ["siparis-okuma"],
            SlotSpells = (_, from, to) => [new JobWaitLedger.Span(from, to)]
        };
        var job = Guid.NewGuid();
        var store = Guid.NewGuid();
        ledger.RunStarted(job, store, "orders", Start.AddSeconds(1));
        ledger.Parked(job, Start.AddSeconds(1), Start.AddSeconds(31));
        ledger.RunEnded(job, Start.AddSeconds(1.1));

        var waits = ledger.Attribute(new JobWaitQuery(job, store, MarketplaceJobTypes.N11OrderSync, JobPriorityPolicy.Realtime, "orders", Start, Start.AddSeconds(0.5), Start.AddSeconds(40), Fresh: true));

        Assert.Equal(30_000, waits.QuotaHoldMs);
        Assert.Equal(0, waits.LockMs);
        Assert.Equal(9_500, waits.SlotMs);
        // Another job of the store's group waited for the parked job's short lease: that was a lock wait.
        var other = ledger.Attribute(new JobWaitQuery(Guid.NewGuid(), store, MarketplaceJobTypes.N11OrderSync, JobPriorityPolicy.Realtime, "orders", Start, Start.AddSeconds(0.5), Start.AddSeconds(2), Fresh: true));
        Assert.Equal(100, other.LockMs);
        Assert.Equal(0, other.QuotaHoldMs);
    }

    // The switch: shipped on in the worker (the API runs no queued work and does not read it), off in code, off = earlier lease.
    [Fact]
    public void QuotaAwareWorkShipsOnInTheWorkerAndItsSwitchTurnsItOff()
    {
        using (var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ShippedSettings", "worker.appsettings.json"))))
            Assert.True(document.RootElement.GetProperty("Worker").GetProperty("QuotaAwareWork").GetProperty("Enabled").GetBoolean());
        using (var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ShippedSettings", "api.appsettings.json"))))
            Assert.False(document.RootElement.GetProperty("Worker").TryGetProperty("QuotaAwareWork", out _));

        var defaults = QuotaAwareWorkSettings.From(new ConfigurationBuilder().Build(), 2);
        Assert.False(defaults.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(10), defaults.ReleaseAfter);
        Assert.Equal(TimeSpan.FromMinutes(5), defaults.MaximumPark);
        Assert.All(defaults.BackgroundShares, share => Assert.Equal(0.8, share.Share));
        var clamped = QuotaAwareWorkSettings.From(Config(("Worker:QuotaAwareWork:ReleaseAfterSeconds", "1"), ("Worker:QuotaAwareWork:MaximumParkSeconds", "5000"), ("Worker:QuotaAwareWork:BackgroundShare:TrendyolFinance", "0.1")), 2);
        Assert.Equal(TimeSpan.FromSeconds(3), clamped.ReleaseAfter);
        Assert.Equal(TimeSpan.FromSeconds(900), clamped.MaximumPark);
        Assert.Equal(0.5, clamped.BackgroundShares.Single(share => share.Name == "TrendyolFinance").Share);

        var shipped = new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "ShippedSettings", "worker.appsettings.json")).Build();
        Assert.NotNull(NewWorkerParts(shipped).Lanes.QuotaParkNow(Start));
        Assert.Null(NewWorkerParts(Config(("Worker:QuotaAwareWork:Enabled", "false"))).Lanes.QuotaParkNow(Start));
    }

    // Off, the wait is the earlier loop: every waiter asks the database itself (no line is kept).
    [Fact]
    public async Task SwitchedOffTheWaitKeepsItsEarlierLoop()
    {
        var lines = new QuotaLines();
        var clock = new WorkerLaneQuotaAndTargetTests.SteppingTime(Start);
        var calls = 0;
        var limiter = new CountingLimiter(() => ++calls < 3 ? TimeSpan.FromSeconds(5) : TimeSpan.Zero);
        await SharedRateLimits.WaitAsync(limiter, "n11:k:orders", (1, 0.2), clock, new QuotaPressure(), CancellationToken.None, lines);
        Assert.Equal(3, calls);
        Assert.Equal(0, lines.Asks);
        Assert.Equal(0, lines.LineCount);
    }

    // Review of 28 Nov, B3: work a user started stays foreground and in its slot whatever priority its type gives it.
    [Fact]
    public void AUsersWorkIsNeverParkedNorPutInTheBackgroundShare()
    {
        Pumped((pump, clock) =>
        {
            var (lines, stop) = LineOfThree(pump, clock, "n11:k:orders", (1, 0.5));
            var pressure = new QuotaPressure();
            var store = Guid.NewGuid();
            pressure.Learn(store, MarketplaceJobTypes.N11ReferenceSync, ["n11:k:orders"]);
            LeasedJob Job(string trigger) => new(Guid.NewGuid(), Guid.NewGuid(), store, MarketplaceJobTypes.N11ReferenceSync, "{}", "test", "token", TimeSpan.Zero, 5, "references", Start, trigger);

            Assert.NotNull(QuotaParkDecision.For(On, lines, pressure, Job("scheduled"), Start));
            Assert.Null(QuotaParkDecision.For(On, lines, pressure, Job("user"), Start));
            Assert.True(On.IsBackground(MarketplaceJobTypes.N11ReferenceSync, 5, "scheduled"));
            Assert.False(On.IsBackground(MarketplaceJobTypes.N11ReferenceSync, 5, "user"));
            // A job parked the maximum number of times waits in its slot.
            Assert.Null(QuotaParkDecision.For(On, lines, pressure, Job("scheduled"), Start, QuotaParkDecision.MaximumParksPerJob));
            stop.Cancel();
            pump.Drain();
        });
    }

    // The worker's wiring (review of 28 Nov, low b and B2): a read whose quota would keep it waiting is handed back and never
    // run; a hand-back that fails with an exception (it may have landed) is not run either; a user's read runs; and after the
    // maximum number of parks the job runs in its slot.
    [Fact]
    public async Task TheWorkerHandsBackAReadInsteadOfRunningItAndNeverRunsOneWhoseHandBackFailed()
    {
        var store = Guid.NewGuid();
        var key = $"n11:{store:N}:orders";
        var pressure = new QuotaPressure();
        pressure.Learn(store, MarketplaceJobTypes.N11OrderSync, [key]);
        var lines = new QuotaLines { Settings = On };
        using var stop = new CancellationTokenSource();
        // Three requests wait for the bucket on a clock whose timers never fire, an hour ahead of the worker's own clock: each is
        // queued and the first has asked (its token 30 s after that clock's now) before WaitAsync hands back its task, so the
        // line is complete when the worker is asked, whatever the machine's speed (Validate, 30 Nov: the earlier version
        // started them on the thread pool and waited only for the first ask, before the first's token time was known).
        var lineClock = new NeverFiringClock(DateTimeOffset.UtcNow.AddHours(1));
        var waiting = Enumerable.Range(0, 3).Select(_ => QueueAsync(lines, key, pressure, lineClock, stop.Token)).ToList();
        Assert.Equal(3, lines.WaitingIn(key));
        Assert.Equal(1, lines.Asks);
        Assert.All(waiting, task => Assert.False(task.IsCompleted));
        try
        {
            LeasedJob Read(Guid id, string trigger = "scheduled") => new(id, Guid.NewGuid(), store, MarketplaceJobTypes.N11OrderSync, "{}", "test", "token",
                TimeSpan.Zero, JobPriorityPolicy.Realtime, "orders", DateTimeOffset.UtcNow, trigger);

            var parks = new ParkingLeases(_ => true);
            var runner = RunnerWith(parks, lines, pressure);
            await runner.ExecuteLeasedJobAsync(Read(Guid.NewGuid()), CancellationToken.None);
            Assert.Equal(1, parks.Parked);
            Assert.Equal(0, parks.Processed);
            Assert.Empty(parks.Completed);

            var failing = new ParkingLeases(_ => throw new TimeoutException("the hand-back's commit timed out"));
            await RunnerWith(failing, lines, pressure).ExecuteLeasedJobAsync(Read(Guid.NewGuid()), CancellationToken.None);
            Assert.Equal(1, failing.Parked);
            Assert.Equal(0, failing.Processed);
            Assert.Empty(failing.Completed);

            var user = new ParkingLeases(_ => true);
            await RunnerWith(user, lines, pressure).ExecuteLeasedJobAsync(Read(Guid.NewGuid(), "user"), CancellationToken.None);
            Assert.Equal(0, user.Parked);
            Assert.Equal(1, user.Processed);

            var again = Guid.NewGuid();
            for (var round = 0; round <= QuotaParkDecision.MaximumParksPerJob; round++)
                await runner.ExecuteLeasedJobAsync(Read(again), CancellationToken.None);
            Assert.Equal(1 + QuotaParkDecision.MaximumParksPerJob, parks.Parked);
            Assert.Equal(1, parks.Processed);
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(waiting.Select(task => task.ContinueWith(_ => { }, TaskScheduler.Default)));
        }
    }

    // Runs synchronously until the request waits (queued, or after its ask, on a timer that never fires): the line is set when
    // this returns.
    private static async Task QueueAsync(QuotaLines lines, string key, QuotaPressure pressure, TimeProvider clock, CancellationToken token)
    {
        using var scope = JobQuotaScope.Enter(Guid.NewGuid());
        await SharedRateLimits.WaitAsync(new ScriptedWait(TimeSpan.FromSeconds(30)), key, (1, 0.5), clock, pressure, token, lines);
    }

    // A clock that stands still and whose timers never fire (a Task.Delay on it ends only by its cancellation).
    private sealed class NeverFiringClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new Silent();

        private sealed class Silent : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static MarketplaceHub.Worker.LeasedJobRunner RunnerWith(ParkingLeases leases, QuotaLines lines, QuotaPressure pressure)
    {
        var services = new ServiceCollection()
            .AddSingleton<IJobLeaseService>(leases)
            .AddSingleton<IMarketplaceJobProcessor>(leases)
            .BuildServiceProvider();
        var parts = WorkerGraph.CreateParts(services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<MarketplaceHub.Worker.Worker>.Instance,
            Config(("Worker:QuotaAwareWork:Enabled", "true")), null!);
        parts.Lanes.QuotaLinesForPark = lines;
        parts.Lanes.QuotaPressureForPark = pressure;
        return parts.Runner;
    }

    // A lease service whose hand-back answers park(job) and a processor that counts its runs.
    private sealed class ParkingLeases(Func<Guid, bool> park) : IJobLeaseService, IMarketplaceJobProcessor
    {
        private int parked;
        private int processed;
        public int Parked => parked;
        public int Processed => processed;
        public System.Collections.Concurrent.ConcurrentQueue<JobExecutionResult> Completed { get; } = new();

        public Task<LeasedJob?> TryLeaseAsync(TimeSpan leaseDuration, int? maximumPriority, int? minimumPriority, CancellationToken cancellationToken, string? onlyJobType = null, Guid? onlyJobId = null, string[]? includedJobTypes = null, string[]? excludedJobTypes = null, JobQuotaHold? quotaHold = null, JobFairness? fairness = null, JobBulkhead? bulkhead = null, JobAttemptStart? attemptStart = null, JobConnectionCap? connectionCap = null, JobDeferral? deferral = null, JobQuotaPark? quotaPark = null, JobLaneSlots? laneSlots = null) =>
            Task.FromResult<LeasedJob?>(null);
        public Task<bool> HeartbeatAsync(Guid tenantId, Guid jobId, string leaseToken, TimeSpan extension, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> CompleteAsync(Guid jobId, string leaseToken, JobExecutionResult result, CancellationToken cancellationToken, JobAttemptRun? run = null)
        {
            Completed.Enqueue(result);
            return Task.FromResult(true);
        }
        public Task<int> ReapExpiredAsync(CancellationToken cancellationToken) => Task.FromResult(0);
        public Task<bool> ReleaseAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> ParkForQuotaAsync(Guid tenantId, Guid jobId, string leaseToken, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref parked);
            return Task.FromResult(park(jobId));
        }
        public Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken, Guid? jobId = null)
        {
            Interlocked.Increment(ref processed);
            return Task.FromResult(JobExecutionResult.Success());
        }
    }

    private sealed class CountingLimiter(Func<TimeSpan> answer) : ISharedRateLimiter
    {
        public ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken) => ValueTask.FromResult(answer());
    }

    private sealed class FrozenClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    internal static MarketplaceHub.Worker.Worker NewWorker(IConfiguration configuration) => NewWorkerParts(configuration).Worker;

    internal static WorkerGraph.Parts NewWorkerParts(IConfiguration configuration) =>
        WorkerGraph.CreateParts(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MarketplaceHub.Worker.Worker>.Instance, configuration, null!);

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(item => item.Key, item => (string?)item.Value)).Build();
}

// The park against the real schema: the lease skips a parked job and the jobs behind it in its group, a refunded hand-back,
// and the job's original place once the park is over.
[Collection("postgres-integration")]
public sealed class QuotaAwareWorkPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string ReadType = "QUOTA_PARK_TEST_READ";
    private const string OtherType = "QUOTA_PARK_TEST_USER";

    [PostgreSqlFact]
    public async Task AParkedJobKeepsItsPlaceItsGroupWaitsBehindItAndItsHandBackSpendsNothing()
    {
        var tenant = NewTenant("quota-park");
        var store = NewConnection(tenant);
        var now = DateTimeOffset.UtcNow;
        var parked = NewJob(tenant.Id, store.Id, ReadType, JobPriorityPolicy.Realtime, "park-group", now.AddSeconds(-60));
        var behind = NewJob(tenant.Id, store.Id, ReadType, JobPriorityPolicy.Realtime, "park-group", now.AddSeconds(-30));
        var later = NewJob(tenant.Id, store.Id, ReadType, JobPriorityPolicy.Realtime, "other-group", now.AddSeconds(-10));
        var userAhead = NewJob(tenant.Id, store.Id, OtherType, JobPriorityPolicy.UserAction, "park-group", now.AddSeconds(-5));
        // Retried after a real error: parked, it keeps its state and its error.
        var retried = NewJob(tenant.Id, store.Id, OtherType, JobPriorityPolicy.Realtime, "retried-group", now.AddSeconds(-40));
        retried.Status = JobStatus.RetryScheduled;
        retried.AttemptCount = 1;
        retried.LastErrorCode = "N11_TIMEOUT";
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.PlatformConnections.Add(store);
            setup.IntegrationJobs.AddRange(parked, behind, later, userAhead, retried);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using (var db = fixture.CreateContext())
            {
                var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
                var leased = await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: parked.Id);
                Assert.NotNull(leased);
                Assert.True(await leases.ParkForQuotaAsync(leased.TenantId, leased.Id, leased.LeaseToken, CancellationToken.None));
                // A second hand-back of the same lease is refused (it is no longer leased).
                Assert.False(await leases.ParkForQuotaAsync(leased.TenantId, leased.Id, leased.LeaseToken, CancellationToken.None));
                var again = await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: retried.Id);
                Assert.NotNull(again);
                Assert.True(await leases.ParkForQuotaAsync(again.TenantId, again.Id, again.LeaseToken, CancellationToken.None));
            }
            await using (var check = fixture.CreateContext())
            {
                var row = await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == parked.Id);
                // No error behind it: waiting (PENDING), never shown as a retry.
                Assert.Equal(JobStatus.Pending, row.Status);
                Assert.Equal(0, row.AttemptCount);
                Assert.Equal(parked.AvailableAt.ToUnixTimeMilliseconds(), row.AvailableAt.ToUnixTimeMilliseconds());
                Assert.Null(row.StartedAt);
                Assert.Null(row.LastErrorCode);
                Assert.Null(row.LeaseTokenHash);
                Assert.False(await check.JobAttempts.AnyAsync(x => x.JobId == parked.Id));
                var retriedRow = await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == retried.Id);
                Assert.Equal(JobStatus.RetryScheduled, retriedRow.Status);
                Assert.Equal("N11_TIMEOUT", retriedRow.LastErrorCode);
                Assert.Equal(1, retriedRow.AttemptCount);
                Assert.False(await check.JobAttempts.AnyAsync(x => x.JobId == retried.Id));
                // The lane alert does not count a parked job (nor the job behind it in its group) as waiting; without the park
                // it does. The other queued jobs of the store are parked too here, so nothing of the tenant is left waiting.
                var monitor = new LaneWaitMonitor(check, TimeProvider.System);
                Assert.Contains(await monitor.SnapshotAsync(tenant.Id, TimeSpan.FromMinutes(5), CancellationToken.None), lane => lane.OldestWaitSeconds >= 25);
                Assert.DoesNotContain(await monitor.SnapshotAsync(tenant.Id, TimeSpan.FromMinutes(5), CancellationToken.None, new JobQuotaPark([parked.Id, retried.Id, later.Id, userAhead.Id])), lane => lane.OldestWaitSeconds is not null);
            }

            var park = new JobQuotaPark([parked.Id]);
            await using (var db = fixture.CreateContext())
            {
                var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
                // Parked: neither the job nor the job behind it in its group; another group of the store and a user's action
                // ahead of it in the group go.
                Assert.Null(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: parked.Id, quotaPark: park));
                Assert.Null(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: behind.Id, quotaPark: park));
                Assert.NotNull(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: later.Id, quotaPark: park));
                var user = await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: userAhead.Id, quotaPark: park);
                Assert.NotNull(user);
                // Handed back so its group is free again for the rest of the test.
                Assert.True(await leases.ReleaseAsync(user.TenantId, user.Id, user.LeaseToken, CancellationToken.None));
            }
            await using (var db = fixture.CreateContext())
            {
                // The park is over: the job goes before the one behind it, by its original place, not by its hand-back.
                var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
                var next = await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobType: ReadType);
                Assert.Equal(parked.Id, next?.Id);
                Assert.Equal(1, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == parked.Id)).AttemptCount);
            }
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.JobAttempts.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.PlatformConnections.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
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
        PlatformCode = "N11",
        Environment = "PRODUCTION",
        DisplayName = "Kota testi",
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{}"
    };

    private static IntegrationJob NewJob(Guid tenantId, Guid connectionId, string jobType, int priority, string lockGroup, DateTimeOffset availableAt)
    {
        var suffix = Guid.NewGuid().ToString("N");
        return new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            JobType = jobType,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "park-payload-hash",
            JobDedupKey = $"park-{suffix}",
            EffectIdempotencyKey = $"park-{suffix}",
            Priority = priority,
            Status = JobStatus.Pending,
            LockGroup = lockGroup,
            AvailableAt = availableAt,
            MaxAttempts = 3,
            CorrelationId = $"park-{suffix}",
            CreatedAt = availableAt,
            Version = 1
        };
    }
}
