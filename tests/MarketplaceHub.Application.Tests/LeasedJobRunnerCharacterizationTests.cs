using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static MarketplaceHub.Application.Tests.WorkerMembers;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// Pins the leased-job run before it leaves the Worker class (class splits W5 and W6): each kind of outcome written once with the
// run's own result (a generic refusal is a plain Blocked outcome, never a failure of the worker's own), what an exception and a
// cancellation outside the shutdown become, the queue wait line of the lane that leased it, the wait ledger's run end, the
// hand-back for the quota (parked, refused, failed) and the shutdown (a job the stop cancelled goes back to the queue once and is
// never completed; a write finishes and records its outcome). The members are reached by name on the worker or on an object it
// holds (WorkerMembers), so the tests read the same before and after the move. Every stop lands at a known point: the
// processor says when it runs and the test cancels then; nothing waits for a clock.
public sealed class LeasedJobRunnerCharacterizationTests
{
    private const string ReadType = MarketplaceJobTypes.N11OrderSync;

    public static TheoryData<string, string> Outcomes => new()
    {
        { "success", "succeeded" },
        { "retry", "retry" },
        { "deferred", "deferred" },
        { "continue", "continued" },
        { "rate-limit", "deferred" },
        { "blocked", "blocked" },
        { "generic-refusal", "blocked" },
        { "manual-review", "manual-review" },
        { "dead", "dead" },
    };

    private static JobExecutionResult ResultFor(string name) => name switch
    {
        "success" => JobExecutionResult.Success(),
        "retry" => JobExecutionResult.Retry("TRANSIENT_TEST", "geçici"),
        "deferred" => JobExecutionResult.Deferred("LOCK_BUSY_TEST"),
        "continue" => JobExecutionResult.Continue("dilim"),
        "rate-limit" => JobExecutionResult.FromAdapterError(new AdapterError(AdapterErrorClass.RateLimit, "N11_RATE_LIMIT_TEST", "kota", 429, TimeSpan.FromSeconds(20), null)),
        "blocked" => JobExecutionResult.Blocked("BLOCKED_TEST", "engel"),
        "generic-refusal" => JobExecutionResult.GenericRefusal("REFUSED_TEST", "ret"),
        "manual-review" => JobExecutionResult.ManualReview("REVIEW_TEST"),
        "dead" => JobExecutionResult.Dead("DEAD_TEST"),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    [Theory]
    [MemberData(nameof(Outcomes))]
    public async Task EachOutcomeIsWrittenOnceWithTheRunsOwnResult_AndLogged(string kind, string outcomeTag)
    {
        var result = ResultFor(kind);
        var leases = new ScriptedLeases();
        var processor = new ScriptedProcessor(_ => Task.FromResult(result));
        var (worker, log) = NewWorker(leases, processor);
        var job = Read();
        using var outcomes = new OutcomeTags();

        await Run(worker, job, CancellationToken.None);

        Assert.Equal(1, processor.Runs);
        Assert.Equal(["complete"], leases.Calls);
        var completed = Assert.Single(leases.Completed);
        Assert.Equal(job.Id, completed.JobId);
        Assert.Equal(job.LeaseToken, completed.LeaseToken);
        // The run's own result object, not a copy: a generic refusal keeps its mark (the processor counts no failure for it).
        Assert.Same(result, completed.Result);
        Assert.Equal(kind == "generic-refusal", completed.Result.IsGenericRefusal);
        Assert.Equal(new JobAttemptRun(0, 0), completed.Run);
        var line = Assert.Single(log.Lines, entry => entry.Message.Contains("completed with", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Equal($"Job {job.Id} ({ReadType}) completed with {result.Kind}; error {result.ErrorCode ?? "none"}", line.Message);
        Assert.DoesNotContain(log.Lines, entry => entry.Level >= LogLevel.Warning);
        Assert.Contains((ReadType, outcomeTag), outcomes.Seen);
        // The wait ledger saw the run end (its lock group is free from now).
        Assert.Equal(1, Get<JobWaitLedger>(worker, "waitLedger").RunEndCount);
    }

    // The main lock (TenantGate) stopped a request of the run: no result is written and no try is spent, the job waits for the reopening.
    [Fact]
    public async Task ARunStoppedBecauseItsTenantIsClosedIsHandedBackWithoutAResult()
    {
        var leases = new ScriptedLeases();
        var (worker, log) = NewWorker(leases, new ScriptedProcessor(_ => throw new TenantClosedException(Guid.CreateVersion7())));

        await Run(worker, Read(), CancellationToken.None);

        Assert.Equal(["release"], leases.Calls);
        Assert.Empty(leases.Completed);
        Assert.DoesNotContain(log.Lines, line => line.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task AnExceptionBecomesItsResult_AndACancellationOutsideTheShutdownIsRetried()
    {
        var failure = new InvalidOperationException("processor failed");
        var failingLeases = new ScriptedLeases();
        var (failing, failingLog) = NewWorker(failingLeases, new ScriptedProcessor(_ => throw failure));
        var job = Read();

        await Run(failing, job, CancellationToken.None);

        var expected = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(failure);
        var written = Assert.Single(failingLeases.Completed).Result;
        Assert.Equal((expected.Kind, expected.ErrorCode, expected.ErrorSummary), (written.Kind, written.ErrorCode, written.ErrorSummary));
        var error = Assert.Single(failingLog.Lines, line => line.Level == LogLevel.Error);
        Assert.Equal($"Job {job.Id} execution failed", error.Message);
        Assert.Same(failure, error.Exception);

        var cancelledLeases = new ScriptedLeases();
        var (cancelled, cancelledLog) = NewWorker(cancelledLeases, new ScriptedProcessor(_ => throw new OperationCanceledException("own timeout")));
        var timedOut = Read();

        await Run(cancelled, timedOut, CancellationToken.None);

        var retry = Assert.Single(cancelledLeases.Completed).Result;
        Assert.Equal(JobCompletionKind.Retry, retry.Kind);
        Assert.Equal("JOB_EXECUTION_CANCELLED", retry.ErrorCode);
        Assert.Equal("İşlem geçici olarak iptal edildi ve yeniden denenecek.", retry.ErrorSummary);
        Assert.Equal(JobTypeRegistry.For(ReadType).RetryAfterTimeout, retry.RetryAfter);
        var warning = Assert.Single(cancelledLog.Lines, line => line.Level == LogLevel.Warning);
        Assert.Equal($"Job {timedOut.Id} execution timed out or was cancelled outside shutdown", warning.Message);
        Assert.Empty(cancelledLeases.Released);
    }

    // The lane that leased the job records its queue wait once the job really runs: a short wait in one line, a long one (10 s or
    // more) with the type and the seconds, both under the lane's name without its slot number.
    [Fact]
    public async Task TheLeasingLaneRecordsTheQueueWait()
    {
        var leases = new ScriptedLeases();
        var (worker, log) = NewWorker(leases, new ScriptedProcessor(_ => Task.FromResult(JobExecutionResult.Success())));
        using var waits = new QueueWaits();
        var shortWait = Read() with { QueueWait = TimeSpan.FromSeconds(3) };
        var longWait = Read() with { QueueWait = TimeSpan.FromSeconds(12) };
        var noLane = Read() with { QueueWait = TimeSpan.FromSeconds(30) };

        await Run(worker, shortWait, CancellationToken.None, "hot#2");
        await Run(worker, longWait, CancellationToken.None, "order-status+1");
        await Run(worker, noLane, CancellationToken.None);

        var leased = log.Messages.Where(message => message.Contains(" leased by ", StringComparison.Ordinal)).ToArray();
        Assert.Equal([$"Job {shortWait.Id} leased by hot#2 lane", $"Job {longWait.Id} ({ReadType}) leased by order-status+1 lane after waiting 12 s in the queue"], leased);
        Assert.Contains((ReadType, "hot", 3d), waits.Seen);
        Assert.Contains((ReadType, "order-status", 12d), waits.Seen);
        Assert.Equal(3, leases.Completed.Count);
    }

    [Fact]
    public async Task AFencedCompletionIsLoggedAsAnError()
    {
        var leases = new ScriptedLeases { Complete = () => false };
        var (worker, log) = NewWorker(leases, new ScriptedProcessor(_ => Task.FromResult(JobExecutionResult.Success())));
        var job = Read();

        await Run(worker, job, CancellationToken.None);

        Assert.Equal(["complete"], leases.Calls);
        var error = Assert.Single(log.Lines, line => line.Level == LogLevel.Error);
        Assert.Equal($"Job {job.Id} completion was fenced because the lease owner or expiry no longer matched", error.Message);
        Assert.DoesNotContain(log.Messages, message => message.Contains("completed with", StringComparison.Ordinal));
    }

    // Stop while a read runs: the stop cancels it, and the job goes back to the queue once (no attempt spent), never completed.
    [Fact]
    public async Task AReadTheStopCancelledIsHandedBackOnce_AndNeverCompleted()
    {
        var leases = new ScriptedLeases();
        var processor = new ScriptedProcessor(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return JobExecutionResult.Success();
        });
        var (worker, log) = NewWorker(leases, processor);
        using var stopping = new CancellationTokenSource();
        var job = Read();

        var run = Run(worker, job, stopping.Token, "background");
        await processor.Started;
        await stopping.CancelAsync();
        await run;

        Assert.Equal(1, processor.Runs);
        Assert.Equal(["release"], leases.Calls);
        Assert.Equal((job.Id, job.LeaseToken), Assert.Single(leases.Released));
        Assert.Contains($"Job {job.Id} ({ReadType}) released back to the queue on shutdown", log.Messages);
        Assert.Equal(1, Get<JobWaitLedger>(worker, "waitLedger").RunEndCount);
    }

    // A read that answers after the stop: a retry goes back to the queue, a real outcome is written.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadThatAnswersAfterTheStop_GoesBackWhenItIsToBeRetried_ElseItsOutcomeIsWritten(bool retry)
    {
        var leases = new ScriptedLeases();
        var processor = new ScriptedProcessor(async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { }
            return retry ? JobExecutionResult.Retry("TRANSIENT_EXECUTION_FAILURE") : JobExecutionResult.Success();
        });
        var (worker, _) = NewWorker(leases, processor);
        using var stopping = new CancellationTokenSource();

        var run = Run(worker, Read(), stopping.Token);
        await processor.Started;
        await stopping.CancelAsync();
        await run;

        Assert.Equal(retry ? ["release"] : ["complete"], leases.Calls);
    }

    // A job leased just as the stop began is still cancelled before it does anything and handed back.
    [Fact]
    public async Task AJobLeasedAfterTheStopBeganIsHandedBack()
    {
        var leases = new ScriptedLeases();
        var processor = new ScriptedProcessor(token =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(JobExecutionResult.Success());
        });
        var (worker, _) = NewWorker(leases, processor);
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();

        await Run(worker, Read(), stopped.Token);

        Assert.Equal(["release"], leases.Calls);
        Assert.Empty(leases.Completed);
    }

    [Fact]
    public async Task AHandBackTheQueueRefusedIsLogged()
    {
        var leases = new ScriptedLeases { Release = () => false };
        var processor = new ScriptedProcessor(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return JobExecutionResult.Success();
        });
        var (worker, log) = NewWorker(leases, processor);
        using var stopping = new CancellationTokenSource();
        var job = Read();

        var run = Run(worker, job, stopping.Token);
        await processor.Started;
        await stopping.CancelAsync();
        await run;

        Assert.Equal(["release"], leases.Calls);
        var warning = Assert.Single(log.Lines, line => line.Level == LogLevel.Warning);
        Assert.Equal($"Job {job.Id} could not be released on shutdown; lease expiry will recover it", warning.Message);
    }

    // A write (shutdown-protected) is not cancelled by the stop: it finishes and writes its real outcome; the stop is logged.
    [Fact]
    public async Task AWriteRunningAtTheStopFinishesAndWritesItsOutcome()
    {
        var leases = new ScriptedLeases();
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledInRun = true;
        var processor = new ScriptedProcessor(async token =>
        {
            await answer.Task;
            cancelledInRun = token.IsCancellationRequested;
            return JobExecutionResult.Success();
        });
        var (worker, log) = NewWorker(leases, processor);
        // The hand-over of a long write (queue phase 4) is not reached here: its wait ends only with the run.
        Set(worker, "ShutdownHandoverDelay", (Func<TimeSpan, CancellationToken, Task>)((_, token) => Task.Delay(Timeout.Infinite, token)));
        using var stopping = new CancellationTokenSource();
        var job = Write();

        var run = Run(worker, job, stopping.Token);
        await processor.Started;
        await stopping.CancelAsync();
        await log.WhenLogged(message => message.Contains("writes externally", StringComparison.Ordinal));
        answer.SetResult();
        await run;

        Assert.False(cancelledInRun);
        Assert.Equal(["complete"], leases.Calls);
        Assert.True(Assert.Single(leases.Completed).Result.Succeeded);
        Assert.Contains($"Job {job.Id} ({MarketplaceJobTypes.ShipmentAction}) writes externally; shutdown waits for it to finish", log.Messages);
    }

    // Queue phase 3: a read whose quota would keep it waiting is handed back before it runs, parked, and the lease skips it until
    // its token is expected; the ledger records the park and the run's end. The lane that leased it records no queue wait.
    [Fact]
    public async Task AReadWhoseQuotaIsFullIsHandedBackAndParked()
    {
        await WithFullQuotaLine(async (lines, pressure, store) =>
        {
            var leases = new ScriptedLeases();
            var processor = new ScriptedProcessor(_ => Task.FromResult(JobExecutionResult.Success()));
            var (worker, log) = NewParkingWorker(leases, processor, lines, pressure);
            var job = ParkableRead(store);

            await Run(worker, job, CancellationToken.None, "background");

            Assert.Equal(["park"], leases.Calls);
            Assert.Equal(0, processor.Runs);
            Assert.Contains(job.Id, ParkNow(worker).JobIds);
            Assert.Equal(1, Get<QuotaParking>(worker, "QuotaParkingForTests").ParksOf(job.Id));
            var ledger = Get<JobWaitLedger>(worker, "waitLedger");
            Assert.Equal(1, ledger.ParkedJobCount);
            Assert.Equal(1, ledger.RunEndCount);
            var parked = Assert.Single(log.Messages, message => message.Contains("handed back before its run", StringComparison.Ordinal));
            Assert.StartsWith($"Job {job.Id} ({ReadType}) handed back before its run: its marketplace quota would keep it waiting ", parked);
            Assert.EndsWith(", no attempt spent", parked);
            Assert.DoesNotContain(log.Messages, message => message.Contains(" leased by ", StringComparison.Ordinal));
        });
    }

    // The queue answered that the lease was no longer this worker's: the park never happened and the job runs in its slot.
    [Fact]
    public async Task AHandBackTheQueueRefusedIsUnparked_AndTheJobRunsInItsSlot()
    {
        await WithFullQuotaLine(async (lines, pressure, store) =>
        {
            var leases = new ScriptedLeases { Park = () => false };
            var processor = new ScriptedProcessor(_ => Task.FromResult(JobExecutionResult.Success()));
            var (worker, _) = NewParkingWorker(leases, processor, lines, pressure);
            var job = ParkableRead(store);

            await Run(worker, job, CancellationToken.None);

            Assert.Equal(["park", "complete"], leases.Calls);
            Assert.Equal(1, processor.Runs);
            Assert.DoesNotContain(job.Id, ParkNow(worker).JobIds);
            Assert.Equal(0, Get<QuotaParking>(worker, "QuotaParkingForTests").ParksOf(job.Id));
            Assert.Equal(0, Get<JobWaitLedger>(worker, "waitLedger").ParkedJobCount);
        });
    }

    // A hand-back that failed may still have landed: the job is not run here, its park stays, and its run ends in the ledger.
    [Fact]
    public async Task AHandBackThatFailedLeavesTheParkAndDoesNotRunTheJob()
    {
        await WithFullQuotaLine(async (lines, pressure, store) =>
        {
            var leases = new ScriptedLeases { Park = () => throw new TimeoutException("the hand-back's commit timed out") };
            var processor = new ScriptedProcessor(_ => Task.FromResult(JobExecutionResult.Success()));
            var (worker, log) = NewParkingWorker(leases, processor, lines, pressure);
            var job = ParkableRead(store);

            await Run(worker, job, CancellationToken.None);

            Assert.Equal(["park"], leases.Calls);
            Assert.Equal(0, processor.Runs);
            Assert.Contains(job.Id, ParkNow(worker).JobIds);
            var ledger = Get<JobWaitLedger>(worker, "waitLedger");
            Assert.Equal(0, ledger.ParkedJobCount);
            Assert.Equal(1, ledger.RunEndCount);
            var warning = Assert.Single(log.Lines, line => line.Level == LogLevel.Warning);
            Assert.Equal($"Job {job.Id} ({ReadType}) hand-back for its quota failed; not run here, its lease expiry recovers it if the hand-back did not land", warning.Message);
            Assert.IsType<TimeoutException>(warning.Exception);
        });
    }

    // A job leased as the stop began is never parked (it is handed back by the shutdown instead).
    [Fact]
    public async Task NoParkOnceTheStopBegan()
    {
        await WithFullQuotaLine(async (lines, pressure, store) =>
        {
            var leases = new ScriptedLeases();
            var processor = new ScriptedProcessor(token =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(JobExecutionResult.Success());
            });
            var (worker, _) = NewParkingWorker(leases, processor, lines, pressure);
            using var stopped = new CancellationTokenSource();
            await stopped.CancelAsync();

            await Run(worker, ParkableRead(store), stopped.Token);

            Assert.Equal(["release"], leases.Calls);
        });
    }

    private static Task Run(WorkerService worker, LeasedJob job, CancellationToken token, string? lane = null) =>
        CallAsync(worker, "ExecuteLeasedJobAsync", job, token, lane);

    private static JobQuotaPark ParkNow(WorkerService worker) => (JobQuotaPark)Call(worker, "QuotaParkNow", DateTimeOffset.UtcNow)!;

    private static LeasedJob Read() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ReadType, "{}", "corr", "lease-token", TimeSpan.Zero, JobPriorityPolicy.Realtime, "orders",
        DateTimeOffset.UtcNow, "scheduled");

    private static LeasedJob Write() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), MarketplaceJobTypes.ShipmentAction, "{}", "corr", "lease-token");

    private static LeasedJob ParkableRead(Guid store) => new(Guid.NewGuid(), Guid.NewGuid(), store, ReadType, "{}", "corr", "lease-token", TimeSpan.Zero, JobPriorityPolicy.Realtime, "orders",
        DateTimeOffset.UtcNow, "scheduled");

    internal static (WorkerService Worker, WorkerLogLines Log) NewWorker(ScriptedLeases leases, IMarketplaceJobProcessor processor, params (string Key, string Value)[] values)
    {
        var services = new ServiceCollection()
            .AddSingleton<IJobLeaseService>(leases)
            .AddTestTenantScope()
            .AddSingleton(processor)
            .BuildServiceProvider();
        var settings = new Dictionary<string, string?> { ["Worker:HealthFile"] = Path.Combine(Path.GetTempPath(), $"mh-runner-{Guid.NewGuid():N}") };
        foreach (var (key, value) in values) settings[key] = value;
        var log = new WorkerLogLines();
        var worker = WorkerGraph.Create(services.GetRequiredService<IServiceScopeFactory>(), log, new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), new CountingWorkerLifetime());
        return (worker, log);
    }

    private static (WorkerService Worker, WorkerLogLines Log) NewParkingWorker(ScriptedLeases leases, IMarketplaceJobProcessor processor, QuotaLines lines, QuotaPressure pressure)
    {
        var (worker, log) = NewWorker(leases, processor, ("Worker:QuotaAwareWork:Enabled", "true"));
        Set(worker, "QuotaLinesForPark", lines);
        Set(worker, "QuotaPressureForPark", pressure);
        return (worker, log);
    }

    // A store whose order bucket has three requests in line on a clock whose timers never fire, an hour ahead of the worker's
    // clock (as QuotaAwareWorkTests sets it up): the line is complete before the worker is asked, whatever the machine's speed.
    private static async Task WithFullQuotaLine(Func<QuotaLines, QuotaPressure, Guid, Task> test)
    {
        var store = Guid.NewGuid();
        var key = $"n11:{store:N}:orders";
        var pressure = new QuotaPressure();
        pressure.Learn(store, ReadType, [key]);
        var lines = new QuotaLines { Settings = QuotaAwareWorkSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Worker:QuotaAwareWork:Enabled"] = "true" }).Build(), 2) };
        using var stop = new CancellationTokenSource();
        var lineClock = new NeverFiringClock(DateTimeOffset.UtcNow.AddHours(1));
        var waiting = Enumerable.Range(0, 3).Select(_ => QueueAsync(lines, key, pressure, lineClock, stop.Token)).ToList();
        Assert.Equal(3, lines.WaitingIn(key));
        try
        {
            await test(lines, pressure, store);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(waiting.Select(task => task.ContinueWith(_ => { }, TaskScheduler.Default)));
        }
    }

    private static async Task QueueAsync(QuotaLines lines, string key, QuotaPressure pressure, TimeProvider clock, CancellationToken token)
    {
        using var scope = JobQuotaScope.Enter(Guid.NewGuid());
        await SharedRateLimits.WaitAsync(new ScriptedWait(TimeSpan.FromSeconds(30)), key, (1, 0.5), clock, pressure, token, lines);
    }

    private sealed class ScriptedWait(TimeSpan wait) : ISharedRateLimiter
    {
        public ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken) => ValueTask.FromResult(wait);
    }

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

    // The job outcome metric (job.type, outcome) as the worker records it.
    private sealed class OutcomeTags : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly ConcurrentQueue<(string JobType, string Outcome)> seen = new();

        public OutcomeTags()
        {
            listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == MarketplaceHubTelemetry.Name && instrument.Name == MarketplaceHubTelemetry.JobsCompleted.Name) meterListener.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                var values = tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value?.ToString());
                seen.Enqueue((values.GetValueOrDefault("job.type") ?? "", values.GetValueOrDefault("outcome") ?? ""));
            });
            listener.Start();
        }

        public IReadOnlyList<(string JobType, string Outcome)> Seen => [.. seen];

        public void Dispose() => listener.Dispose();
    }

    // The queue wait metric (job.type, lane, seconds).
    private sealed class QueueWaits : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly ConcurrentQueue<(string JobType, string Lane, double Seconds)> seen = new();

        public QueueWaits()
        {
            listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == MarketplaceHubTelemetry.Name && instrument.Name == MarketplaceHubTelemetry.JobQueueWait.Name) meterListener.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            {
                var values = tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value?.ToString());
                seen.Enqueue((values.GetValueOrDefault("job.type") ?? "", values.GetValueOrDefault("lane") ?? "", value));
            });
            listener.Start();
        }

        public IReadOnlyList<(string JobType, string Lane, double Seconds)> Seen => [.. seen];

        public void Dispose() => listener.Dispose();
    }
}
