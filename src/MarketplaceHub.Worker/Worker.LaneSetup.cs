using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Worker;

internal sealed partial class Worker
{
    // Queue phase 2 (Worker:LaneModel=dispatcher): one dispatcher over the work-type lanes (DispatcherLanes) instead of the
    // lanes' own and borrowing loops. Each lease passes the lane's filter, the bulkheads (isolation caps, as with flexible
    // lanes), the quota hold, the connection fairness, the per-store cap on the capped lanes and, for the status scans, the
    // deferral behind the store's queued order read.
    private Task StartDispatcher(CancellationToken stoppingToken, out int totalSlots)
    {
        var settings = DispatcherSettingsChecked(MarketplaceHub.Infrastructure.Jobs.DispatcherSettings.From(configuration), heartbeat.StaleAfter, logger);
        var lanes = MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.All(hotPriorityCeiling, settings);
        var connectionCap = MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.ConnectionCap(settings, hotPriorityCeiling);
        var statusDeferral = MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.DeferralFor(MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.StatusScans, settings, hotPriorityCeiling);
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
                        bulkhead: bulkheads.For(lane.Definition.Name, hotPriorityCeiling), attemptStart: AttemptStart(lane.Definition.Name, outsideShare) with { FinishOnceLocked = true },
                        connectionCap: connectionCap.Cap > 0 ? connectionCap : null,
                        deferral: MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.DeferralFor(lane.Definition.Name, settings, hotPriorityCeiling));
                    if (job is not null) break;
                }
                heartbeat.Touch();
                return job;
            },
            async token =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var rows = await QueueHealthService.RunnableJobKindsAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), DateTimeOffset.UtcNow, token,
                    connectionCap, MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.DeferredRules(settings, hotPriorityCeiling), statusDeferral, bulkheads.For(MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.OrderReads, hotPriorityCeiling));
                heartbeat.Touch();
                return [.. rows.Select(row => new LaneDispatcher.CensusRow(row.JobType, row.Priority, row.ConnectionId, row.HeldBy))];
            },
            async (job, lane) =>
            {
                await ExecuteLeasedJobAsync(job, stoppingToken, lane);
            },
            (what, exception) => DispatcherFailed(what, exception),
            new LaneDispatcher.Options(settings.SafetyTick, settings.LeaseTimeout, MarketplaceHub.Infrastructure.Jobs.DispatcherSettings.ShortTickLanes, MarketplaceHub.Infrastructure.Jobs.DispatcherSettings.ShortSafetyTick));
        dispatcher = created;
        waitLedger.LanesFor = (jobType, priority) => [MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.LaneFor(jobType, priority, hotPriorityCeiling)];
        // Under the dispatcher every part of a wait that is not the lock group, a quota backoff or a quota hold is the dispatcher's
        // own (no free slot, the lease line, the store cap, a lane waiting for its blocker): WaitSlotMs, never left without a cause.
        waitLedger.SlotSpells = (_, from, to) => [new MarketplaceHub.Infrastructure.Jobs.JobWaitLedger.Span(from, to)];
        waitLedger.QuotaHold = quotaAwareLeasing.Enabled
            ? new MarketplaceHub.Infrastructure.Jobs.JobWaitLedger.QuotaHoldShape(quotaAwareLeasing.MaximumHold, Math.Max(JobPriorityPolicy.BulkUserAction, hotPriorityCeiling))
            : null;
        totalSlots = created.Total;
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

    private void RecordingFailed(string kind, Exception exception)
    {
        if (recordingFailures.TryAdd(kind, true))
            logger.LogWarning(exception, "Queue measurement {Kind} failed; the value is left empty and the job is not affected (logged once per kind)", kind);
    }

    // The startup log names the mode, so a rollback (Worker__QuotaAwareLeasing__Enabled=false) shows in the logs.
    private void StartQuotaAwareLeasing()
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
    internal JobQuotaPark? QuotaParkNow(DateTimeOffset now) => quotaAwareWork.Enabled ? quotaParking.Now(now) : null;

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
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Worker could not check the database pool size");
        }
    }
}
