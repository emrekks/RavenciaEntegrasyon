using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Worker;

public sealed partial class Worker(IServiceScopeFactory scopeFactory, ILogger<Worker> logger, IConfiguration configuration, IHostApplicationLifetime applicationLifetime) : BackgroundService
{
    // The lanes (and the job types each takes) are defined in WorkerLanes, shared with the queue metrics.
    internal static readonly string[] OrderStatusLaneJobTypes = [.. MarketplaceHub.Infrastructure.Jobs.WorkerLanes.OrderStatusJobTypes];

    private readonly string healthFile = configuration["Worker:HealthFile"] ?? "/tmp/marketplacehub-worker-heartbeat";

    private readonly TimeSpan schedulerScanInterval = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:SchedulerScanSeconds", 10), 1, 30));

    private readonly int hotPriorityCeiling = Math.Clamp(configuration.GetValue("Worker:HotPriorityCeiling", 2), 0, 5);

    private readonly TimeSpan healthStaleAfter = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:HealthStaleAfterSeconds", 120), 30, 900));

    private readonly bool schedulerEnabled = configuration.GetValue("Worker:EnableScheduler", true);

    private readonly string? singleJobIdText = string.IsNullOrWhiteSpace(configuration["Worker:SingleJobId"]) ? null : configuration["Worker:SingleJobId"]!.Trim();

    private readonly Guid? singleJobId = Guid.TryParse(configuration["Worker:SingleJobId"], out var parsedJobId) ? parsedJobId : null;

    private readonly string? singleJobType = string.IsNullOrWhiteSpace(configuration["Worker:SingleJobType"]) ? null : configuration["Worker:SingleJobType"]!.Trim();

    private long lastDatabaseContactUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // Pulsed on every job notification: the due-time wake reads the next due moment again.
    private readonly JobWakeSignal wakeSignal = new();

    // KUYRUK-6: wakes the idle slots of the lanes a notification concerns (set up with the lanes in ExecuteAsync).
    private JobWakeRouter wakeRouter = new([]);

    // The flexible lane pool (null with the legacy lane model).
    private LaneSlotPool? lanePool;

    // Queue phase 2: the dispatcher (Worker:LaneModel=dispatcher; null with the other lane models).
    private LaneDispatcher? dispatcher;

    // Asks the due-time wake to read the next due moment again (a scheduler pass enqueued jobs).
    private readonly JobWakeSignal dueRecheck = new();

    private static readonly TimeSpan DueRecheckDebounce = TimeSpan.FromSeconds(1);

    // Worker lanes step 1: quota-aware leasing (QuotaPressure, JobQuotaHold). Worker:QuotaAwareLeasing:Enabled=false restores
    // the earlier behaviour (a job waits for its quota inside its slot).
    private readonly QuotaAwareLeasingSettings quotaAwareLeasing = QuotaAwareLeasingSettings.From(configuration);

    // Queue phase 3: quota-aware work (QuotaAwareWorkSettings: release before the run, token order, background headroom).
    // Worker:QuotaAwareWork:Enabled=false restores the earlier behaviour.
    private readonly MarketplaceHub.Infrastructure.Jobs.QuotaAwareWorkSettings quotaAwareWork =
        MarketplaceHub.Infrastructure.Jobs.QuotaAwareWorkSettings.From(configuration, Math.Clamp(configuration.GetValue("Worker:HotPriorityCeiling", 2), 0, 5));

    private readonly MarketplaceHub.Infrastructure.Jobs.QuotaParking quotaParking = new(TimeProvider.System);

    // The lines and learned buckets the park decision reads (the process-wide ones; a test hands its own).
    internal MarketplaceHub.Infrastructure.Jobs.QuotaLines QuotaLinesForPark { get; set; } = MarketplaceHub.Infrastructure.Jobs.QuotaLines.Shared;

    internal MarketplaceHub.Infrastructure.Jobs.QuotaPressure QuotaPressureForPark { get; set; } = MarketplaceHub.Infrastructure.Jobs.QuotaPressure.Shared;

    internal MarketplaceHub.Infrastructure.Jobs.QuotaParking QuotaParkingForTests => quotaParking;

    // Worker lanes step 2: connection fairness and per-marketplace bulkheads (Worker:Fairness:*, Worker:Bulkhead:*).
    private readonly FairnessSettings fairnessSettings = FairnessSettings.From(configuration);

    // Worker lanes step 3: legacy (own slots only) or flexible (LaneSlotPool) lanes (Worker:LaneModel). With flexible lanes the
    // bulkhead classes take their isolation caps by default (what each dedicated lane's single slot gave).
    private readonly LaneModelSettings laneModel = LaneModelSettings.From(configuration);

    private readonly BulkheadSettings bulkheads = BulkheadSettings.From(configuration, LaneModelSettings.From(configuration).Flexible);

    // Queue phase 0: what this process saw of lock groups, backoffs, quota holds and free slots, to say why a leased job waited
    // (written with its attempt row). Measurement only.
    private readonly MarketplaceHub.Infrastructure.Jobs.JobWaitLedger waitLedger = new(TimeProvider.System);

    // Recording failures are logged once per kind, never raised.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> recordingFailures = new(StringComparer.Ordinal);

    // Queue phase 4 (Worker:Resilience:*): the lease writes' own pool and the shutdown hand-over of long writes.
    private readonly MarketplaceHub.Infrastructure.Jobs.QueueResilienceSettings resilience = MarketplaceHub.Infrastructure.Jobs.QueueResilienceSettings.From(configuration);

    private LeaseControlDatabase? leaseControl;

    private bool leaseControlResolved;

    // The wait before the hand-over (a test steps it instead of the clock).
    internal Func<TimeSpan, CancellationToken, Task> ShutdownHandoverDelay { get; set; } = (delay, token) => Task.Delay(delay, token);

    // A dispatcher failure: every one logged as an error, a repeat of the same kind within a minute only counted (the log stays
    // readable when the database is down and every lane backs off).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> dispatcherFailureLogged = new(StringComparer.Ordinal);

    private static readonly TimeSpan LongQueueWait = TimeSpan.FromSeconds(10);

    // Queue phase 0: which connection used which quota bucket (the quota card's tenant scope), written only for a pair not
    // written in the last few hours. The write runs beside the slot, never in it: the slot is released at once whatever the
    // database does (review of 27 Nov 2026). One write at a time; a pair whose write is skipped (another is running, or the
    // worker is stopping) stays due and goes with a later job. A failure is logged once and never touches the job.
    private readonly SemaphoreSlim bucketOwnerWrites = new(1, 1);

    // Waits between completion attempts: about one and a half minutes in all, inside the two-minute lease
    // the heartbeat keeps renewing.
    internal static readonly TimeSpan[] CompletionRetryDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15)];

    // The hourly job retention pass's steps, in the order they run (MaintenanceSteps; each its own try). The send log repair
    // is tolerated: as before 6 Dec 2026 its failure is logged under its name and does not fail the pass (it is a repair of
    // display rows, settled again next hour); every other step's failure fails the pass after the last step.
    internal static readonly IReadOnlyList<string> JobRetentionSteps =
    [
        "jobs", "webhook-inbox", "quota-usage", "effect-records", "send-log", "send-log-repair", "offer-write-shadow",
        "reconciliation-catches", "return-quarantine", "panel-notifications", "realtime-outbox", "comparisons", "reference-lists",
        "audit-logs", "ai-usage-logs", "channel-price-history", "product-change-entries", "order-status-history"
    ];

    internal static readonly IReadOnlySet<string> TolerantJobRetentionSteps = new HashSet<string>(StringComparer.Ordinal) { "send-log-repair" };

    private static readonly string[] ConnectionFaultMessages =
        ["connection is not open", "connection was closed", "connection is broken", "connection has been closed", "transient failure", "while reading from stream", "exception while connecting"];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (singleJobIdText is not null && singleJobId is null)
            throw new InvalidOperationException("Worker:SingleJobId must be a valid job identifier.");
        if (singleJobId.HasValue)
        {
            if (schedulerEnabled || singleJobType != MarketplaceJobTypes.ProductApprovalReconcile)
                throw new InvalidOperationException("Single-job mode requires the scheduler disabled and the product approval reconciliation job type.");
            await ExecuteSingleJobAsync(stoppingToken);
            return;
        }
        if (singleJobType is not null)
            throw new InvalidOperationException("Worker:SingleJobType can only be used together with Worker:SingleJobId.");

        if (schedulerEnabled) await RecoverAtStartupAsLeaderAsync(stoppingToken);
        else TouchHealthFile();
        await AlignProductModelsAtStartupAsync(stoppingToken);
        // Each lane runs Worker:LaneSlots:<lane> concurrent loops. Slots of one lane lease
        // independently (FOR UPDATE SKIP LOCKED); jobs that collide on the same connection
        // lock group are deferred without consuming an attempt.
        var loops = new List<Task>();
        if (laneModel.Dispatcher)
        {
            loops.Add(StartDispatcher(stoppingToken, out var dispatcherSlots));
            await WarnWhenPoolIsTooSmallAsync(dispatcherSlots, stoppingToken);
            StartQuotaAwareLeasing();
            StartQuotaAwareWork();
            LogFairnessAndBulkheads();
            AddSupportLoops(loops, stoppingToken);
            await Task.WhenAll(loops);
            return;
        }
        var lanes = MarketplaceHub.Infrastructure.Jobs.WorkerLanes.All(hotPriorityCeiling);
        wakeRouter = new JobWakeRouter(lanes);
        var laneSlots = lanes.ToDictionary(lane => lane.Name, lane => LaneSlots(configuration, lane.Name, lane.DefaultSlots));
        var totalSlots = laneSlots.Values.Sum();
        // Worker lanes step 3: with the flexible model the lanes' slots form one pool (LaneSlotPool); each lane also runs
        // borrowing slots, which lease only while the pool lends them a free slot.
        var pool = laneModel.Flexible ? new LaneSlotPool(laneSlots, laneModel.ProtectedLanes, laneModel.BorrowLimits) : null;
        lanePool = pool;
        ConfigureWaitLedger(lanes, pool);
        if (pool is not null)
        {
            wakeRouter.LaneNotified += pool.NoteWork;
            // A job ended (here or on another worker): a lock group or a bulkhead may have opened for any lane.
            wakeRouter.JobEnded += pool.Unquiet;
        }
        // Borrowing slots wait on a signal of their own: a lane's notification goes to its own slots first (a borrowing slot
        // that may not borrow would use the wake up and leave the job to the idle poll). They are woken when a slot is freed
        // and when one of the lane's own slots found work (there may be more), and by the lane's notifications (JobWakeRouter).
        var borrowWakes = lanes.ToDictionary(lane => lane.Name, lane => wakeRouter.BorrowSignalFor(lane.Name));
        if (pool is not null)
            pool.SlotFreed += freedFor =>
            {
                foreach (var lane in freedFor)
                {
                    wakeRouter.SignalFor(lane).WakeOne();
                    borrowWakes[lane].WakeOne();
                }
            };
        foreach (var lane in lanes)
        {
            var slots = laneSlots[lane.Name];
            var laneWake = wakeRouter.SignalFor(lane.Name);
            var borrowWake = borrowWakes[lane.Name];
            var bulkhead = bulkheads.For(lane.Name, hotPriorityCeiling);
            loops.AddRange(Lane(lane.Name, slots, slot => RunLeaseLaneAsync(slot, lane.MaximumPriority, lane.MinimumPriority, laneWake, stoppingToken,
                includedJobTypes: [.. lane.IncludedJobTypes], excludedJobTypes: [.. lane.ExcludedJobTypes], bulkhead: bulkhead, pool: pool, laneName: lane.Name, ownSlot: true,
                leased: pool is null ? null : borrowWake.WakeOne)));
            if (pool is not null)
                loops.AddRange(Enumerable.Range(1, totalSlots - slots).Select(borrow => RunLeaseLaneAsync($"{lane.Name}+{borrow}", lane.MaximumPriority, lane.MinimumPriority, borrowWake, stoppingToken,
                    includedJobTypes: [.. lane.IncludedJobTypes], excludedJobTypes: [.. lane.ExcludedJobTypes], bulkhead: bulkhead, pool: pool, laneName: lane.Name, ownSlot: false)));
        }
        LogLaneModel(pool);
        await WarnWhenPoolIsTooSmallAsync(totalSlots, stoppingToken);
        StartQuotaAwareLeasing();
        StartQuotaAwareWork();
        LogFairnessAndBulkheads();
        AddSupportLoops(loops, stoppingToken);
        await Task.WhenAll(loops);
    }

    // The loops every lane model runs beside its lease loops (watchdog, reaper, notifications, due-time wake, scheduler, upkeep).
    private void AddSupportLoops(List<Task> loops, CancellationToken stoppingToken)
    {
        loops.Add(RunHealthWatchdogAsync(stoppingToken));
        loops.Add(RunLeaseReaperAsync(stoppingToken));
        loops.Add(RunJobNotificationListenerAsync(stoppingToken));
        loops.Add(RunDueJobWakeAsync(stoppingToken));
        AddSchedulerLoops(loops, stoppingToken);
    }

    private async Task ExecuteSingleJobAsync(CancellationToken stoppingToken)
    {
        try
        {
            TouchHealthFile();
            var job = await LeaseNextAsync(null, null, stoppingToken);
            if (job is null)
            {
                logger.LogWarning("Single approval reconciliation job {JobId} was not available to lease", singleJobId);
                return;
            }

            logger.LogInformation("Single approval reconciliation job {JobId} leased", job.Id);
            await ExecuteLeasedJobAsync(job, stoppingToken);
        }
        finally
        {
            applicationLifetime.StopApplication();
        }
    }

    // KATALOG-14 phase D5b: before any job is taken, the cards the previous release linked during the deploy are linked to
    // their code's model, nothing of the model fields written (ProductModelValues.AlignStaleAsync). A failure is logged and
    // the nightly model scan repeats it.
    private async Task AlignProductModelsAtStartupAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await ProductModelValues.AlignStaleAsync(db, DateTimeOffset.UtcNow, cancellationToken);
            logger.LogInformation("Product models checked at startup (nothing of the model fields written)");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogError(exception, "Product models were not aligned at startup; the nightly model scan repairs them");
        }
    }

    private async Task RecoverAtStartupAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var jobs = scope.ServiceProvider.GetRequiredService<IJobLeaseService>();
            var reaped = await jobs.ReapExpiredAsync(cancellationToken);
            var producer = scope.ServiceProvider.GetRequiredService<IScheduledJobProducer>();
            if (producer is ScheduledJobProducer maintenance) await maintenance.MaintainPoliciesAsync(includeDefaults: true, cancellationToken);
            // Queue phase 1A: the background reads due at startup are spread over the next minutes (Worker:StartupSpread:*);
            // order reads, webhooks, user jobs, invoice jobs and writes start at once.
            var scheduled = producer is ScheduledJobProducer startupProducer
                ? await startupProducer.EnqueueDueAsync(atStartup: true, cancellationToken)
                : await producer.EnqueueDueAsync(cancellationToken);
            TouchHealthFile();
            logger.LogInformation("Worker startup recovery completed; reaped {ReapedJobs} expired jobs and enqueued {ScheduledJobs} due jobs", reaped, scheduled);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            // The normal loops will retry the database recovery. The watchdog
            // keeps this process restartable if the database never becomes
            // reachable instead of leaving a half-alive worker behind.
            logger.LogError(exception, "Worker startup recovery failed; normal recovery loops will retry");
        }
    }

    private sealed record ImportJobPayload(Guid SessionId, string Operation);
}
