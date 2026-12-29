using System.Collections.Concurrent;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static MarketplaceHub.Worker.WorkerPeriodic;

namespace MarketplaceHub.Worker;

// Class split W6: the lane runtime, taken out of the Worker. It owns what the lanes and the leased-job run share: the lane setup
// (the dispatcher, or the lanes with their own and borrowing slots: LaneSlotPool, JobWakeRouter), the lease and its limits (quota
// hold, connection fairness, bulkheads, quota park), the quota parking and its hand-back, the lease writes, the wait ledger, the
// lease reaper, the health watchdog and the lane wait alerts. A singleton in DI (WorkerRegistration) over the root services, so
// all of it is one per process, as it was one per Worker. The leased-job run (LeasedJobRunner) and the wakes (LaneWakeLoops) read
// it; the lanes run their jobs through the run the Worker hands StartLanesAsync, so this class never refers back to the runner,
// the wakes or the Worker.
internal sealed class LaneRuntime(IServiceScopeFactory scopeFactory, ILogger<Worker> logger, IConfiguration configuration, WorkerHeartbeat heartbeat)
{
    private readonly int hotPriorityCeiling = Math.Clamp(configuration.GetValue("Worker:HotPriorityCeiling", 2), 0, 5);

    // Single-job mode (Worker:SingleJobId, read and checked by the Worker before anything starts): the lease takes only that job, without
    // reaping or the lanes' limits, and the run never parks it.
    private readonly string? singleJobIdText = string.IsNullOrWhiteSpace(configuration["Worker:SingleJobId"]) ? null : configuration["Worker:SingleJobId"]!.Trim();

    private readonly Guid? singleJobId = Guid.TryParse(configuration["Worker:SingleJobId"], out var parsedJobId) ? parsedJobId : null;

    private readonly string? singleJobType = string.IsNullOrWhiteSpace(configuration["Worker:SingleJobType"]) ? null : configuration["Worker:SingleJobType"]!.Trim();

    // KUYRUK-6: wakes the idle slots of the lanes a notification concerns (set up with the lanes in StartLanesAsync).
    private JobWakeRouter wakeRouter = new([]);

    // The flexible lane pool (null with the legacy lane model).
    private LaneSlotPool? lanePool;

    // Queue phase 2: the dispatcher (Worker:LaneModel=dispatcher; null with the other lane models).
    private LaneDispatcher? dispatcher;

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

    // A dispatcher failure: every one logged as an error, a repeat of the same kind within a minute only counted (the log stays
    // readable when the database is down and every lane backs off).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> dispatcherFailureLogged = new(StringComparer.Ordinal);

    private static readonly TimeSpan LongQueueWait = TimeSpan.FromSeconds(10);

    // What the leased-job run (LeasedJobRunner) and the wakes (LaneWakeLoops) read of the state kept here, each read when used.
    internal bool SingleJob => singleJobId.HasValue;
    // The Worker checks the single-job settings with these before anything starts (one parse of them, here).
    internal string? SingleJobIdText => singleJobIdText;
    internal Guid? SingleJobId => singleJobId;
    internal string? SingleJobType => singleJobType;
    internal QuotaAwareLeasingSettings QuotaAwareLeasing => quotaAwareLeasing;
    internal MarketplaceHub.Infrastructure.Jobs.QuotaAwareWorkSettings QuotaAwareWork => quotaAwareWork;
    internal MarketplaceHub.Infrastructure.Jobs.QueueResilienceSettings Resilience => resilience;
    internal MarketplaceHub.Infrastructure.Jobs.JobWaitLedger WaitLedger => waitLedger;
    internal int ParksOf(Guid jobId) => quotaParking.ParksOf(jobId);
    internal JobWakeRouter WakeRouter => wakeRouter;
    internal LaneDispatcher? Dispatcher => dispatcher;
    internal bool FlexibleLanes => laneModel.Flexible;

    // The lease loops of the lane model (the dispatcher, or the lanes with their own and borrowing slots), started into loops, then
    // the startup checks and logs of the lane modes. Each lane runs Worker:LaneSlots:<lane> concurrent loops. Slots of one lane lease
    // independently (FOR UPDATE SKIP LOCKED); jobs that collide on the same connection lock group are deferred without consuming an attempt.
    internal async Task StartLanesAsync(List<Task> loops, Func<LeasedJob, CancellationToken, string?, Task> run, CancellationToken stoppingToken)
    {
        if (laneModel.Dispatcher)
        {
            loops.Add(StartDispatcher(run, stoppingToken, out var dispatcherSlots));
            await WarnWhenPoolIsTooSmallAsync(dispatcherSlots, stoppingToken);
            StartQuotaAwareLeasing(loops, stoppingToken);
            StartQuotaAwareWork();
            LogFairnessAndBulkheads();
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
            loops.AddRange(Lane(lane.Name, slots, slot => RunLeaseLaneAsync(run, slot, lane.MaximumPriority, lane.MinimumPriority, laneWake, stoppingToken,
                includedJobTypes: [.. lane.IncludedJobTypes], excludedJobTypes: [.. lane.ExcludedJobTypes], bulkhead: bulkhead, pool: pool, laneName: lane.Name, ownSlot: true,
                leased: pool is null ? null : borrowWake.WakeOne)));
            if (pool is not null)
                loops.AddRange(Enumerable.Range(1, totalSlots - slots).Select(borrow => RunLeaseLaneAsync(run, $"{lane.Name}+{borrow}", lane.MaximumPriority, lane.MinimumPriority, borrowWake, stoppingToken,
                    includedJobTypes: [.. lane.IncludedJobTypes], excludedJobTypes: [.. lane.ExcludedJobTypes], bulkhead: bulkhead, pool: pool, laneName: lane.Name, ownSlot: false)));
        }
        LogLaneModel(pool);
        await WarnWhenPoolIsTooSmallAsync(totalSlots, stoppingToken);
        StartQuotaAwareLeasing(loops, stoppingToken);
        StartQuotaAwareWork();
        LogFairnessAndBulkheads();
    }

    // Queue phase 2 (Worker:LaneModel=dispatcher): one dispatcher over the work-type lanes (DispatcherLanes) instead of the
    // lanes' own and borrowing loops. Each lease passes the lane's filter, the bulkheads (isolation caps, as with flexible
    // lanes), the quota hold, the connection fairness, the per-store cap on the capped lanes and, for the status scans, the
    // deferral behind the store's queued order read.
    private Task StartDispatcher(Func<LeasedJob, CancellationToken, string?, Task> run, CancellationToken stoppingToken, out int totalSlots)
    {
        var settings = DispatcherSettingsChecked(MarketplaceHub.Infrastructure.Jobs.DispatcherSettings.From(configuration), heartbeat.StaleAfter, logger);
        var lanes = MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.All(hotPriorityCeiling, settings);
        // Second worker A4: with more than one copy the capped leases are serialised across the copies (JobConnectionCap.AcrossProcesses).
        var connectionCap = MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.ConnectionCap(settings, hotPriorityCeiling) with { AcrossProcesses = multipleCopies };
        var statusDeferral = MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.DeferralFor(MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.StatusScans, settings, hotPriorityCeiling);
        // Second worker G1: with more than one copy every lease also counts each lane's running jobs on every copy against the
        // fleet's slots (JobLaneSlots, WorkerReplicas.FleetSlots); null with one copy.
        var fleetSlots = WorkerReplicas.FleetSlots(configuration);
        var created = new LaneDispatcher(LaneDispatcher.LanesFrom(lanes, settings), TimeProvider.System,
            async (lane, outsideShare, token) =>
            {
                // A lane with several filters (toplu, yazma) tries them in turn. Every lease passes the store cap: its rules
                // name only the capped lanes' jobs, so it holds nothing else, and a deferral then checks the job ahead against
                // the same cap as the census does.
                LeasedJob? job = null;
                foreach (var filter in lane.Filters)
                {
                    job = await LeaseNextAsync(filter.MaximumPriority, filter.MinimumPriority, token, includedJobTypes: [.. filter.IncludedJobTypes], excludedJobTypes: [.. filter.ExcludedJobTypes],
                        bulkhead: AcrossCopies(bulkheads.For(lane.Definition.Name, hotPriorityCeiling)), attemptStart: AttemptStart(lane.Definition.Name, outsideShare) with { FinishOnceLocked = true },
                        connectionCap: connectionCap.Cap > 0 ? connectionCap : null,
                        deferral: MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.DeferralFor(lane.Definition.Name, settings, hotPriorityCeiling),
                        laneSlots: fleetSlots?.GetValueOrDefault(lane.Definition.Name));
                    if (job is not null) break;
                }
                heartbeat.Touch();
                return job;
            },
            async token =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var rows = await QueueHealthService.RunnableJobKindsAsync(db, DateTimeOffset.UtcNow, token,
                    connectionCap, MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.DeferredRules(settings, hotPriorityCeiling), statusDeferral, bulkheads.For(MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.OrderReads, hotPriorityCeiling));
                rows = await TenantJobShare.WithBlockersAsync(db, rows, (jobType, priority) => MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.LaneFor(jobType, priority, hotPriorityCeiling), DateTimeOffset.UtcNow, token);
                heartbeat.Touch();
                return [.. rows.Select(row => new LaneDispatcher.CensusRow(row.JobType, row.Priority, row.ConnectionId, row.HeldBy))];
            },
            async (job, lane) =>
            {
                await run(job, stoppingToken, lane);
            },
            (what, exception) => DispatcherFailed(what, exception),
            new LaneDispatcher.Options(settings.SafetyTick, settings.LeaseTimeout, MarketplaceHub.Infrastructure.Jobs.DispatcherSettings.ShortTickLanes, MarketplaceHub.Infrastructure.Jobs.DispatcherSettings.ShortSafetyTick));
        dispatcher = created;
        waitLedger.LanesFor = (jobType, priority) => [MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.LaneFor(jobType, priority, hotPriorityCeiling)];
        // Under the dispatcher every part of a wait that is not the lock group, a quota backoff or a quota hold is the dispatcher's
        // own (no free slot, the lease line, the store cap, a lane waiting for its blocker): WaitSlotMs. Only a job another copy handed back leaves a wait without a cause (OtherCopyLockWaits).
        waitLedger.SlotSpells = (_, from, to) => [new MarketplaceHub.Infrastructure.Jobs.JobWaitLedger.Span(from, to)];
        waitLedger.QuotaHold = quotaAwareLeasing.Enabled
            ? new MarketplaceHub.Infrastructure.Jobs.JobWaitLedger.QuotaHoldShape(quotaAwareLeasing.MaximumHold, Math.Max(JobPriorityPolicy.BulkUserAction, hotPriorityCeiling))
            : null;
        totalSlots = created.Total;
        if (fleetSlots?.Values.FirstOrDefault() is { } fleet)
            logger.LogInformation("Dispatcher slots are counted over every worker copy: the copies together run at most {FleetTotal} jobs, lane by lane as one worker; this copy holds {Total}",
                fleet.Reserved.Sum() + fleet.Share.Sum(), created.Total);
        logger.LogInformation("Lane model is dispatcher: one dispatcher hands {Total} slots to the lanes {Lanes}; per-store cap {Cap} on {CappedLanes}; safety census every {Tick} s",
            created.Total, string.Join(", ", lanes.Select(lane => $"{lane.Name} (reserved {settings.ReservedOf(lane.Name)}, share {settings.ShareOf(lane.Name)})")),
            settings.ConnectionCap == 0 ? "off" : settings.ConnectionCap.ToString(System.Globalization.CultureInfo.InvariantCulture), string.Join(",", settings.CappedLanes), settings.SafetyTick.TotalSeconds);
        return created.RunAsync(stoppingToken);
    }

    // Second correctness review (28 Nov): an idle dispatcher turns at least once per safety tick, and the watchdog restarts the
    // worker when the last turn is older than Worker:HealthStaleAfterSeconds. A safety tick that long or longer would restart an
    // idle worker for nothing: it is lowered to a third of the stale limit, with a warning.
    internal static MarketplaceHub.Infrastructure.Jobs.DispatcherSettings DispatcherSettingsChecked(MarketplaceHub.Infrastructure.Jobs.DispatcherSettings settings, TimeSpan healthStaleAfter, ILogger logger)
    {
        if (settings.SafetyTick < healthStaleAfter) return settings;
        var lowered = TimeSpan.FromSeconds(Math.Max(5, Math.Floor(healthStaleAfter.TotalSeconds / 3)));
        logger.LogWarning("Worker:Dispatcher:SafetyTickSeconds ({Tick} s) is not below Worker:HealthStaleAfterSeconds ({Stale} s): the watchdog would restart an idle worker; the safety census runs every {Lowered} s instead",
            settings.SafetyTick.TotalSeconds, healthStaleAfter.TotalSeconds, lowered.TotalSeconds);
        return settings with { SafetyTick = lowered };
    }

    private void DispatcherFailed(string what, Exception exception)
    {
        var kind = what.Split(' ')[0];
        var now = DateTimeOffset.UtcNow;
        if (dispatcherFailureLogged.TryGetValue(kind, out var last) && now - last < TimeSpan.FromMinutes(1)) return;
        dispatcherFailureLogged[kind] = now;
        logger.LogError(exception, "Dispatcher {What} failed (same kind not logged again for a minute)", what);
    }

    // Queue phase 0: the ledger learns the lanes a job can go to, the pool's full spells (none with legacy lanes: the slot
    // figure stays unknown) and how the quota hold is set up.
    private void ConfigureWaitLedger(IReadOnlyList<MarketplaceHub.Infrastructure.Jobs.WorkerLane> lanes, LaneSlotPool? pool)
    {
        waitLedger.LanesFor = (jobType, priority) => [.. lanes.Where(lane => lane.Takes(jobType, priority)).Select(lane => lane.Name)];
        waitLedger.SlotSpells = pool is null
            ? null
            : (laneNames, from, to) => [.. pool.NoRoomSpells(laneNames, from, to).Select(spell => new MarketplaceHub.Infrastructure.Jobs.JobWaitLedger.Span(spell.From, spell.To))];
        waitLedger.QuotaHold = quotaAwareLeasing.Enabled
            ? new MarketplaceHub.Infrastructure.Jobs.JobWaitLedger.QuotaHoldShape(quotaAwareLeasing.MaximumHold, Math.Max(JobPriorityPolicy.BulkUserAction, hotPriorityCeiling))
            : null;
    }

    // The attempt facts a lease slot hands the lease (lane, borrowed slot, wait causes). A failure to attribute is logged once.
    internal JobAttemptStart AttemptStart(string? lane, bool? borrowed) => new(lane, borrowed, query =>
    {
        try { return waitLedger.Attribute(query); }
        catch (Exception exception)
        {
            RecordingFailed("wait-attribution", exception);
            return JobWaitBreakdown.Unknown;
        }
    });

    internal void RecordingFailed(string kind, Exception exception)
    {
        if (recordingFailures.TryAdd(kind, true))
            logger.LogWarning(exception, "Queue measurement {Kind} failed; the value is left empty and the job is not affected (logged once per kind)", kind);
    }

    // The startup log names the mode, so a rollback (Worker__QuotaAwareLeasing__Enabled=false) shows in the logs.
    private void StartQuotaAwareLeasing(List<Task> loops, CancellationToken stoppingToken)
    {
        if (!quotaAwareLeasing.Enabled)
        {
            logger.LogInformation("Quota-aware leasing is off: jobs wait for their marketplace quota inside their slot");
            return;
        }
        var pressure = MarketplaceHub.Infrastructure.Jobs.QuotaPressure.Shared;
        pressure.Saturation = quotaAwareLeasing.Saturation;
        // A full bucket that has emptied its waiters: the jobs held for it are runnable again now, not at the next poll.
        pressure.Released += QuotaOpened;
        pressure.PairsTrimmed += dropped => logger.LogWarning("Quota-aware leasing: {Dropped} least recently learned connection + job type pairs dropped (limit reached)", dropped);
        logger.LogInformation("Quota-aware leasing is on: a background job (priority above {HotPriorityCeiling}) whose marketplace quota has kept a request waiting for {SaturationSeconds} s is held in the queue for at most {MaximumHoldMinutes} min; user actions, new-order reads, webhooks and writes are never held",
            hotPriorityCeiling, quotaAwareLeasing.Saturation.TotalSeconds, quotaAwareLeasing.MaximumHold.TotalMinutes);
        // Second worker G3: with more than one copy the full buckets are shared between the copies.
        if (multipleCopies) loops.Add(RunQuotaShareAsync(pressure, stoppingToken));
    }

    // Second worker G3: every QuotaFullBuckets.Interval this copy records the buckets it finds full and reads the ones the other
    // copies found full into its pressure, so a background job of a bucket either copy found full is held by both. A bucket another
    // copy no longer finds full makes the jobs held for it leasable here at once (QuotaOpened). A failed pass is logged at most once
    // a minute; the other copies' records then run out on their own (QuotaFullBuckets.Lifetime).
    private Task RunQuotaShareAsync(MarketplaceHub.Infrastructure.Jobs.QuotaPressure pressure, CancellationToken stoppingToken)
    {
        var share = new QuotaFullBuckets(pressure, WorkerReplicas.Name);
        logger.LogInformation("Quota-aware leasing is shared between the worker copies: a bucket one copy finds full holds the other copies' background jobs of it too (checked every {Seconds} s)",
            QuotaFullBuckets.Interval.TotalSeconds);
        return RunPeriodicAsync(QuotaFullBuckets.Interval, QuotaFullBuckets.Interval, async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            if (await share.SyncAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), DateTimeOffset.UtcNow, token)) QuotaOpened();
        }, exception =>
        {
            var now = DateTimeOffset.UtcNow;
            if (dispatcherFailureLogged.TryGetValue("quota-share", out var last) && now - last < TimeSpan.FromMinutes(1)) return;
            dispatcherFailureLogged["quota-share"] = now;
            logger.LogWarning(exception, "Sharing the full quota buckets with the other worker copies failed (not logged again for a minute)");
        }, stoppingToken, "quota-share");
    }

    // Jobs held or parked for a quota are runnable again: every lane model leases them now, not at its next poll.
    private void QuotaOpened()
    {
        lanePool?.QuotaReleased();
        dispatcher?.Unblock();
        wakeRouter.WakeAll();
    }

    // Queue phase 3: the startup log names the mode, so a rollback (Worker:QuotaAwareWork:Enabled=false) shows in the logs.
    private void StartQuotaAwareWork()
    {
        MarketplaceHub.Infrastructure.Jobs.QuotaLines.Shared.Settings = quotaAwareWork;
        if (!quotaAwareWork.Enabled)
        {
            logger.LogInformation("Quota-aware work is off: a job waits for its marketplace quota inside its slot and waiting requests race for each token");
            return;
        }
        // A park ran out: the parked job (and the jobs behind it in its lock group) may be leased now.
        quotaParking.Ended += QuotaOpened;
        logger.LogInformation("Quota-aware work is on: a job whose quota would keep it waiting {ReleaseSeconds} s or longer is handed back before its run (no attempt spent) and parked until its token is expected, at most {ParkSeconds} s; requests queue for each token in order, foreground first; background headroom {Shares}",
            quotaAwareWork.ReleaseAfter.TotalSeconds, quotaAwareWork.MaximumPark.TotalSeconds,
            string.Join(", ", quotaAwareWork.BackgroundShares.Select(share => $"{share.Pattern}={share.Share:0.##}")));
    }

    // The jobs parked for their quota the lease skips now (null when quota-aware work is off).
    // With more than one worker copy (Worker:Replicas) the lease also keeps off the parks the other copies recorded (second worker
    // A3, JobQuotaPark.Shared); with one copy the park is this process's memory alone, as before.
    internal JobQuotaPark? QuotaParkNow(DateTimeOffset now) => !quotaAwareWork.Enabled ? null
        : multipleCopies ? quotaParking.Now(now) is { IsEmpty: false } own ? own with { Shared = true } : JobQuotaPark.SharedOnly
        : quotaParking.Now(now);

    // More than one worker copy (Worker:Replicas): parks are recorded in and read from the database (A3), capped leases serialised (A4).
    private readonly bool multipleCopies = WorkerReplicas.Count(configuration) > 1;

    // A4: the dispatcher's bulkhead, serialised across the copies when more than one runs.
    private JobBulkhead? AcrossCopies(JobBulkhead? bulkhead) => bulkhead is not null && multipleCopies ? bulkhead with { AcrossProcesses = true } : bulkhead;

    // The quota hold the lease gets now (null when quota-aware leasing is off): the pairs whose bucket is full, held only
    // above the hot priority ceiling.
    internal JobQuotaHold? QuotaHoldNow(DateTimeOffset now) => quotaAwareLeasing.Enabled
        ? MarketplaceHub.Infrastructure.Jobs.QuotaPressure.Shared.Held(now, quotaAwareLeasing.MaximumHold, hotPriorityCeiling)
        : null;

    private IEnumerable<Task> Lane(string lane, int slots, Func<string, Task> run)
    {
        logger.LogInformation("Worker lane {Lane} starting with {Slots} slot(s)", lane, slots);
        return Enumerable.Range(1, slots).Select(slot => run(slots == 1 ? lane : $"{lane}#{slot}")).ToArray();
    }

    internal static int LaneSlots(IConfiguration configuration, string lane, int defaultSlots) =>
        Math.Clamp(configuration.GetValue($"Worker:LaneSlots:{lane}", defaultSlots), 1, 8);

    // Every running job holds a pooled connection for its run (its context with the advisory lock); its heartbeat, completion
    // and release take another, from the lease writes' own pool when Worker:Resilience:LeaseControlPool is on (LeaseControlDatabase),
    // else from the same pool. A pool smaller than that makes jobs wait for a connection, and a waiting heartbeat can lose its
    // lease; the size is logged at startup with a warning when it is too small.
    private async Task WarnWhenPoolIsTooSmallAsync(int totalSlots, CancellationToken cancellationToken)
    {
        try
        {
            string? connectionString;
            await using (var scope = scopeFactory.CreateAsyncScope())
                connectionString = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetConnectionString();
            if (string.IsNullOrWhiteSpace(connectionString)) return;
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            var leasePool = LeaseControl() is not null;
            var required = MarketplaceHub.Infrastructure.Jobs.WorkerLanes.RequiredPoolSize(totalSlots, leasePool);
            if (!builder.Pooling || builder.MaxPoolSize >= required)
                logger.LogInformation("Worker runs {Slots} lane slot(s) with a database pool of {PoolSize} (needs at least {Required}); lease writes on {LeasePool}", totalSlots, builder.MaxPoolSize, required,
                    leasePool ? "their own pool" : "the same pool");
            else
                logger.LogWarning("Worker runs {Slots} lane slot(s) but the database pool allows only {PoolSize} connections; set Maximum Pool Size to at least {Required}", totalSlots, builder.MaxPoolSize, required);
        }
        // The builder refuses a connection string it cannot read with an ArgumentException (or the conversion's own exception); the
        // scope and context answer with InvalidOperationException.
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidCastException or InvalidOperationException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Worker could not check the database pool size");
        }
    }

    // A lease write (heartbeat, completion, release, quota park, hand-over mark): on the lease writes' own pool when
    // Worker:Resilience:LeaseControlPool is on and the host registered it (LeaseControlDatabase), else in a scope of the main pool.
    // What a lease write (release, hand-over mark, quota park) throws when it does not land: the store's faults, its own timeout's
    // cancellation or a timeout, and an unreadable lease hash (TokenHasher.Verify). BroadCatchRatchetTests counts it as narrow.
    internal static bool LeaseWriteFault(Exception exception) =>
        DatabaseFaults.IsStoreFault(exception) || exception is OperationCanceledException or TimeoutException or FormatException;

    // tenantId: the job's. The main pool's scope serves it, as the run's own scope did: a scope without a tenant is refused its queries
    // once the scope requirement is on (Database:TenantScopeRequired), and no job would ever end.
    internal async Task<T> LeaseWriteAsync<T>(Guid tenantId, Func<IJobLeaseService, Task<T>> write)
    {
        if (LeaseControl() is { } control)
        {
            await using var lease = control.Open();
            return await write(lease.Jobs);
        }
        await using var scope = scopeFactory.CreateTenantScope(tenantId);
        return await write(scope.ServiceProvider.GetRequiredService<IJobLeaseService>());
    }

    private LeaseControlDatabase? LeaseControl()
    {
        if (!resilience.LeaseControlPool) return null;
        if (!leaseControlResolved)
        {
            using var scope = scopeFactory.CreateScope();
            leaseControl = scope.ServiceProvider.GetService<LeaseControlDatabase>();
            leaseControlResolved = true;
        }
        return leaseControl;
    }

    // Queue phase 3: hands the job back before its run and parks it until its token is expected. The park is registered first,
    // so the lease cannot take the job again between the save and the park. True: handed back (this slot is free). False: the
    // job runs now in its slot as before (the park could not be kept, or the save answered that the lease was no longer ours).
    // A save that failed with an exception may still have landed (review of 28 Nov): the job is then not run here (two runs
    // reading at once), its park stays, and when the save did not land its lease runs out and the reaper hands it back.
    internal async Task<bool> ParkForQuotaAsync(LeasedJob job, TimeSpan park)
    {
        var now = DateTimeOffset.UtcNow;
        var until = now + park;
        if (!quotaParking.Park(job.Id, until)) return false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            // A lease write like the others: on the lease writes' own pool when it is on (queue phase 4).
            // With more than one copy the park's end is recorded in the database too (second worker A3), so the others keep off the job.
            if (!await LeaseWriteAsync(job.TenantId, jobs => multipleCopies
                    ? jobs.ParkForQuotaAsync(job.TenantId, job.Id, job.LeaseToken, until, timeout.Token)
                    : jobs.ParkForQuotaAsync(job.TenantId, job.Id, job.LeaseToken, timeout.Token)))
            {
                quotaParking.Unpark(job.Id);
                return false;
            }
        }
        catch (Exception exception) when (LeaseWriteFault(exception))
        {
            logger.LogWarning(exception, "Job {JobId} ({JobType}) hand-back for its quota failed; not run here, its lease expiry recovers it if the hand-back did not land", job.Id, job.JobType);
            waitLedger.RunEnded(job.Id, now);
            return true;
        }
        var leasedAt = job.EligibleAt is { } eligible && job.QueueWait is { } waited ? eligible + waited : now;
        waitLedger.Parked(job.Id, leasedAt < now ? leasedAt : now, until);
        waitLedger.RunEnded(job.Id, now);
        logger.LogInformation("Job {JobId} ({JobType}) handed back before its run: its marketplace quota would keep it waiting {Seconds:0.#} s; parked until {Until:O}, no attempt spent",
            job.Id, job.JobType, park.TotalSeconds, until);
        return true;
    }

    private async Task RunLeaseLaneAsync(Func<LeasedJob, CancellationToken, string?, Task> run, string lane, int? maximumPriority, int? minimumPriority, LaneWakeSignal laneWake, CancellationToken stoppingToken,
        string? onlyJobType = null, bool reapExpiredLeases = false, string[]? includedJobTypes = null, string[]? excludedJobTypes = null, JobBulkhead? bulkhead = null,
        LaneSlotPool? pool = null, string? laneName = null, bool ownSlot = true, Action? leased = null)
    {
        await RunSlotAsync(laneWake, token => LeaseThroughPoolAsync(pool, laneName ?? lane, ownSlot, async () =>
        {
            // Queue phase 0: the lane and whether this slot is borrowed (legacy lanes never borrow) go on the attempt row.
            var job = await LeaseNextAsync(maximumPriority, minimumPriority, token, onlyJobType, reapExpiredLeases, includedJobTypes, excludedJobTypes, bulkhead,
                AttemptStart(laneName ?? LaneName(lane), pool is null ? false : !ownSlot));
            // Health is refreshed only after a successful lease database cycle.
            // A live process that cannot reach the database must not remain healthy.
            heartbeat.Touch();
            return job;
        }, async job =>
        {
            await run(job, stoppingToken, lane);
        }, leased), exception => logger.LogError(exception, "Worker {Lane} lease loop failed", lane), stoppingToken);
    }

    // A slot leases only with room in the pool (flexible lane model; no pool: always), and gives the room back when it found
    // nothing, failed, or its job ended. It tells the pool what its poll found: a job (NoteWork), or nothing (NoteNoWork, with
    // the lane's epoch read before the poll, so a notification, a job's end or a hold's end during the poll is not undone by its
    // stale answer). Only the release of a job that ran wakes other lanes' slots. leased: called when the poll found a job
    // (the lane's borrowing slots are woken), after the pool knows it.
    internal static async Task<Func<Task>?> LeaseThroughPoolAsync(LaneSlotPool? pool, string lane, bool ownSlot, Func<Task<LeasedJob?>> lease, Func<LeasedJob, Task> run, Action? leased = null)
    {
        if (pool is not null && !pool.TryClaim(lane, ownSlot, polls: ownSlot)) return null;
        var epoch = pool?.Epoch(lane) ?? 0;
        LeasedJob? job;
        try
        {
            job = await lease();
        }
        catch
        {
            if (ownSlot) pool?.PollEnded(lane);
            pool?.Release(lane, ownSlot, ranJob: false);
            throw;
        }
        // While an own slot polls, the lane's borrowing slots wait for its answer (LaneSlotPool.TryClaim): it is noted before
        // the poll ends, so no borrowing slot reads the queue in between.
        if (job is null) pool?.NoteNoWork(lane, epoch);
        else pool?.NoteWork(lane);
        if (ownSlot) pool?.PollEnded(lane);
        if (job is null)
        {
            pool?.Release(lane, ownSlot, ranJob: false);
            return null;
        }
        // Only now, with the job noted and the poll ended: a borrowing slot woken earlier was refused and its wake lost.
        leased?.Invoke();
        return async () =>
        {
            try
            {
                await run(job);
            }
            finally
            {
                pool?.Release(lane, ownSlot, ranJob: true);
            }
        };
    }

    // The startup log names the lane model, so a switch (Worker__LaneModel) shows in the logs.
    private void LogLaneModel(LaneSlotPool? pool)
    {
        if (pool is null)
            logger.LogInformation("Lane model is legacy: each lane leases on its own slots only (Worker:LaneModel=flexible, the default, lets a busy lane borrow idle slots)");
        else
            logger.LogInformation("Lane model is flexible: {Total} slots in one pool, each lane keeps its own slots and borrows idle ones; lanes that never lend: {Protected}; borrow limits: {Limits}",
                pool.Total, string.Join(", ", pool.ProtectedLanes), pool.BorrowLimits.Count == 0 ? "none" : string.Join(", ", pool.BorrowLimits.Select(item => $"{item.Key}={item.Value}")));
    }

    // One lease slot of a lane: lease and run jobs until none is left, then wait for a wake of its lane (or the idle delay)
    // and poll again. lease returns how to run the job it leased, or null when the queue had nothing for the lane.
    // KUYRUK-6 (review A): PostgreSQL delivers identical notifications of one transaction once, so a scheduler pass that
    // queues the same job type for many connections wakes one slot per lane. A slot whose wait ended by a wake and that
    // then finds a job wakes the next idle slot, so the wake travels on until a slot finds nothing.
    internal static async Task RunSlotAsync(LaneWakeSignal laneWake, Func<CancellationToken, Task<Func<Task>?>> lease, Action<Exception> onFailure, CancellationToken stoppingToken,
        TimeSpan? firstDelay = null, Func<TimeSpan, bool, TimeSpan>? nextDelay = null, Func<Task, TimeSpan, CancellationToken, Task<bool>>? wait = null)
    {
        var first = firstDelay ?? JobIdleWait.First;
        nextDelay ??= JobIdleWait.Next;
        // The idle wait (tests run it on a simulated clock).
        wait ??= JobWakeSignal.WaitAsync;
        var idleDelay = first;
        var wokenLast = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            // Registered before the poll, so a wake that comes between the poll and the wait is not lost.
            var wake = laneWake.Register();
            var idle = false;
            try
            {
                var run = await lease(stoppingToken);
                if (run is not null)
                {
                    // A wake this slot got while it polled goes to the lane's next idle slot, and so does the wake that
                    // ended its last wait: more jobs of the same notification may be waiting.
                    laneWake.Leave(wake, forward: true);
                    if (wokenLast) laneWake.WakeOne();
                    wokenLast = false;
                    await run();
                    idleDelay = first;
                    continue;
                }
                idle = true;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                onFailure(exception);
                idleDelay = first;
            }
            if (!idle) laneWake.Leave(wake, forward: true);
            wokenLast = false;

            if (!stoppingToken.IsCancellationRequested)
            {
                // Polling stays as the fallback; a notification for a job this lane can lease, or the due-time wake when a
                // waiting job's time comes, ends the wait early.
                var woken = await wait(wake.Woken, idleDelay, stoppingToken);
                if (idle) laneWake.Leave(wake, forward: false);
                idleDelay = nextDelay(idleDelay, woken);
                wokenLast = woken;
            }
            else if (idle) laneWake.Leave(wake, forward: false);
        }
    }

    // How long the job waited to be leased (a free slot, its connection's lock group or a quota backoff). A long
    // wait is logged so a slow webhook ingest can be traced to what held its group.
    internal void RecordQueueWait(LeasedJob job, string lane)
    {
        var wait = job.QueueWait ?? TimeSpan.Zero;
        MarketplaceHub.Infrastructure.Telemetry.MarketplaceHubTelemetry.JobQueueWait.Record(wait.TotalSeconds,
            new System.Diagnostics.TagList { { "job.type", job.JobType }, { "lane", LaneName(lane) } });
        if (wait >= LongQueueWait)
            logger.LogInformation("Job {JobId} ({JobType}) leased by {Lane} lane after waiting {WaitSeconds} s in the queue", job.Id, job.JobType, lane, Math.Round(wait.TotalSeconds, 1));
        else
            logger.LogInformation("Job {JobId} leased by {Lane} lane", job.Id, lane);
    }

    internal static string LaneName(string slot) => slot.Split('#', '+')[0];

    internal async Task<LeasedJob?> LeaseNextAsync(int? maximumPriority, int? minimumPriority, CancellationToken cancellationToken, string? onlyJobType = null, bool reapExpiredLeases = false,
        string[]? includedJobTypes = null, string[]? excludedJobTypes = null, JobBulkhead? bulkhead = null,
        JobAttemptStart? attemptStart = null, JobConnectionCap? connectionCap = null, JobDeferral? deferral = null, JobLaneSlots? laneSlots = null)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobLeaseService>();
        var reaped = reapExpiredLeases && !singleJobId.HasValue ? await jobs.ReapExpiredAsync(cancellationToken) : 0;
        if (reaped > 0) logger.LogWarning("Reaped {Count} expired job leases", reaped);
        var now = DateTimeOffset.UtcNow;
        var hold = singleJobId.HasValue ? null : QuotaHoldNow(now);
        var fairness = singleJobId.HasValue ? null : FairnessNow();
        var job = await jobs.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, maximumPriority, minimumPriority, cancellationToken, onlyJobType ?? singleJobType, singleJobId, includedJobTypes, excludedJobTypes, hold,
            fairness, singleJobId.HasValue ? null : bulkhead, attemptStart ?? AttemptStart(null, null), singleJobId.HasValue ? null : connectionCap, singleJobId.HasValue ? null : deferral,
            singleJobId.HasValue ? null : QuotaParkNow(now), singleJobId.HasValue ? null : laneSlots);
        if (job?.ConnectionId is { } connectionId) MarketplaceHub.Infrastructure.Jobs.ConnectionLeaseClock.Shared.Record(connectionId, now);
        // Queue phase 0: while it runs, its connection's other jobs of its lock group wait for it.
        if (job is not null) waitLedger.RunStarted(job.Id, job.ConnectionId, job.LockGroup, DateTimeOffset.UtcNow);
        // 07-4: the ledger sees this copy's runs only; what the other copies held the group for is read beside the run.
        if (multipleCopies && job is not null && MarketplaceHub.Infrastructure.Jobs.OtherCopyLockWaits.Concerns(job)) _ = RecordOtherCopyLockWaitAsync(job);
        return job;
    }

    // Measurement only: never waited for, and a failure is logged once and leaves the figures as the lease wrote them.
    private async Task RecordOtherCopyLockWaitAsync(LeasedJob job)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var scope = scopeFactory.CreateAsyncScope();
            await MarketplaceHub.Infrastructure.Jobs.OtherCopyLockWaits.ApplyAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), job, waitLedger.KnownHolds(job), timeout.Token);
        }
        catch (System.Data.Common.DbException exception) { RecordingFailed("other-copy-lock-wait", exception); }
        catch (OperationCanceledException exception) { RecordingFailed("other-copy-lock-wait", exception); }
    }

    // The fairness order the lease gets now (null when connection fairness is off): when each connection was last served.
    internal JobFairness? FairnessNow() => fairnessSettings.Enabled
        ? MarketplaceHub.Infrastructure.Jobs.ConnectionLeaseClock.Shared.Fairness(fairnessSettings.Aging)
        : null;

    // The startup log names the modes, so a rollback (Worker__Fairness__Enabled=false, Worker__Bulkhead__Enabled=false) shows.
    private void LogFairnessAndBulkheads()
    {
        if (fairnessSettings.Enabled)
            logger.LogInformation("Connection fairness is on: within a priority the connection with fewer running jobs, then the one served longest ago, goes first; a job runnable for {AgingMinutes} min goes ahead; user actions keep their order",
                fairnessSettings.Aging.TotalMinutes);
        else
            logger.LogInformation("Connection fairness is off: jobs are leased by priority, tenant load and age");
        if (bulkheads.Enabled)
            logger.LogInformation("Marketplace bulkheads are on: classes {Classes}; lane caps {LaneCaps}",
                string.Join(", ", bulkheads.ClassCaps.Select(item => $"{item.Key}={item.Value}")),
                bulkheads.LaneCaps.Count == 0 ? "none" : string.Join(", ", bulkheads.LaneCaps.Select(item => $"{item.Key}={item.Value}")));
        else
            logger.LogInformation("Marketplace bulkheads are off");
    }

    private readonly ConcurrentDictionary<string, bool> loggedOnce = new(StringComparer.Ordinal);

    // A start-up line that a restarted loop would repeat is written once per process.
    private void LogOnce(string template, params object?[] arguments)
    {
        if (loggedOnce.TryAdd(template, true)) logger.LogInformation(template, arguments);
    }

    // Worker lanes step 1: every minute each lane's queue wait is compared with its target; a miss that lasts opens the lane's
    // operational issue, ten minutes back within target close it (LaneWaitMonitor, LaneWaitAlarm).
    internal Task RunLaneWaitAlertsAsync(CancellationToken stoppingToken)
    {
        var settings = LaneAlertSettings.From(configuration);
        if (!settings.Enabled)
        {
            logger.LogInformation("Lane wait alerts are off (Worker:LaneAlerts:Enabled): open lane alerts are resolved");
            return ResolveLaneWaitAlertsAsync(stoppingToken);
        }
        LogOnce("Lane wait alerts are on: every {EvaluateSeconds} s, p95 of the last {WindowMinutes} min against each lane's target, opened after {SustainMinutes} min, closed after {ClearMinutes} min",
            settings.Evaluate.TotalSeconds, settings.Window.TotalMinutes, settings.Sustain.TotalMinutes, settings.Clear.TotalMinutes);
        // A lane not looked at for two passes starts its count again (LaneWaitAlarm.StaleAfter).
        var alarm = new MarketplaceHub.Infrastructure.Jobs.LaneWaitAlarm(settings.Sustain, settings.Clear, 2 * settings.Evaluate);
        return RunPeriodicAsync(settings.Evaluate, settings.Evaluate, async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var monitor = ActivatorUtilities.CreateInstance<LaneWaitMonitor>(scope.ServiceProvider);
            // A job parked for its quota (queue phase 3) waits for its token, not for a slot: never counted against a lane.
            var changed = await monitor.EvaluateAsync(alarm, settings.Window, token, QuotaParkNow(DateTimeOffset.UtcNow));
            if (changed > 0) logger.LogInformation("Lane wait alerts: {Changed} lane alert(s) opened or closed", changed);
        }, exception => logger.LogError(exception, "Lane wait alert pass failed"), stoppingToken, "lane-wait-alerts");
    }

    // Lane alerts switched off: the alerts left open would never close, so they are resolved once at startup.
    private async Task ResolveLaneWaitAlertsAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var resolved = await ActivatorUtilities.CreateInstance<LaneWaitMonitor>(scope.ServiceProvider).ResolveAllAsync(stoppingToken);
            if (resolved > 0) logger.LogInformation("Lane wait alerts are off: {Resolved} open lane alert(s) resolved", resolved);
        }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception))
        {
            logger.LogError(exception, "Resolving the open lane wait alerts failed");
        }
    }

    // The hot lane only reaps between its own jobs; a long hot job would otherwise leave
    // expired leases (e.g. from a crashed run) stuck until it finishes.
    internal Task RunLeaseReaperAsync(CancellationToken stoppingToken) =>
        RunPeriodicAsync(null, TimeSpan.FromSeconds(30), async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var reaped = await scope.ServiceProvider.GetRequiredService<IJobLeaseService>().ReapExpiredAsync(token);
            if (reaped > 0) logger.LogWarning("Lease reaper recovered {Count} expired job leases", reaped);
        }, exception => logger.LogError(exception, "Lease reaper pass failed"), stoppingToken, "lease-reaper");

    internal Task RunHealthWatchdogAsync(CancellationToken cancellationToken) => heartbeat.RunWatchdogAsync(() => dispatcher?.LastTurnAt, cancellationToken);
}
