using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Backups;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Worker.WorkerPeriodic;

namespace MarketplaceHub.Worker;

// Big job 4, F1: the scheduler and the upkeep loops run on the scheduler leader only (SchedulerLeadership: a PostgreSQL session
// advisory lock). Every worker still leases and runs jobs, watches its health and listens for notifications; the lease reaper is
// the leader's since the second worker work (one process counts the rows it cannot reap, JobLeaseService.SkippedReaps).
// Worker:Leadership:Enabled=false (or a database that is not PostgreSQL) gives this worker the loops without a lock, as before.
// Class split W4: the leadership, the startup recovery and the scheduler's own two loops, taken out of the Worker. A singleton
// in DI (WorkerRegistration) over the root services, like the Worker that holds it, so its state (the election, whether the
// startup recovery ran, the hourly policy pass, the due recheck signal) is one per process as it was one per Worker. The
// Worker lists the loops (Worker.SchedulerLoops) and starts them through RunSchedulerLeadershipAsync.
internal sealed class SchedulerLeaderLoops(IServiceScopeFactory scopeFactory, ILogger<Worker> logger, IConfiguration configuration, IHostApplicationLifetime applicationLifetime, WorkerHeartbeat heartbeat)
{
    private readonly TimeSpan schedulerScanInterval = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:SchedulerScanSeconds", 10), 1, 30));

    // Asks the due-time wake to read the next due moment again (a scheduler pass enqueued jobs).
    private readonly JobWakeSignal dueRecheck = new();

    // The lanes' due-time wake waits on it (LaneWakeLoops.RunDueJobWakeAsync).
    internal JobWakeSignal DueRecheck => dueRecheck;

    private readonly SchedulerLeadershipSettings leadershipSettings = SchedulerLeadershipSettings.From(configuration);
    private SchedulerLeadership? leadership;
    private bool leadershipResolved;
    // The startup recovery (RecoverAtStartupAsync) runs once per process, by the first worker that is the leader.
    private bool startupRecoveryDone;
    // When the policy upkeep last upgraded the defaults (hourly); kept across the loop's restarts under a changing leadership.
    private DateTimeOffset policyDefaultsPassAt = DateTimeOffset.UtcNow;

    // The leadership of this worker; null when it takes no part (switched off, or no PostgreSQL connection string to take a lock on).
    private async Task<SchedulerLeadership?> LeadershipAsync()
    {
        if (leadershipResolved) return leadership;
        leadershipResolved = true;
        if (!leadershipSettings.Enabled)
        {
            logger.LogInformation("Scheduler leadership is off (Worker:Leadership:Enabled=false): this worker runs the scheduler loops without taking a lock");
            return null;
        }
        string? connectionString;
        bool postgres;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            postgres = db.Database.IsNpgsql();
            connectionString = postgres ? db.Database.GetConnectionString() : null;
        }
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            logger.LogInformation("Scheduler leadership needs a PostgreSQL connection string: this worker runs the scheduler loops without taking a lock");
            return null;
        }
        leadership = new SchedulerLeadership(connectionString, leadershipSettings, logger);
        return leadership;
    }

    // Startup: the recovery (reap, policy upkeep, first scheduling pass) is the leader's. A worker that is not the leader yet leaves it
    // to the worker that is, and does it itself, once, when it takes the lock over (SchedulerLeadership.RunAsync's onAcquired).
    internal async Task RecoverAtStartupAsLeaderAsync(CancellationToken cancellationToken)
    {
        var election = await LeadershipAsync();
        if (election is not null)
        {
            var attempt = await election.TryAcquireAsync(cancellationToken);
            if (attempt != LeadershipAttempt.Acquired)
            {
                logger.LogInformation(attempt == LeadershipAttempt.HeldElsewhere
                    ? "Another worker leads the scheduler: this worker leaves the startup recovery to it and takes over when the lock is free"
                    : "The scheduler lock could not be tried at startup (database unreachable): the startup recovery runs when this worker takes the lock");
                heartbeat.Touch();
                return;
            }
        }
        startupRecoveryDone = true;
        await RecoverAtStartupAsync(cancellationToken);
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
            heartbeat.Touch();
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

    internal async Task RunSchedulerLeadershipAsync(IReadOnlyList<Func<CancellationToken, Task>> scheduled, CancellationToken stoppingToken)
    {
        try
        {
            var election = await LeadershipAsync();
            new PeriodicMemory().Use();
            if (election is null)
            {
                await Task.WhenAll(scheduled.Select(loop => SchedulerLeadership.Start(loop, stoppingToken)));
                return;
            }
            await election.RunAsync(scheduled, async token =>
            {
                if (startupRecoveryDone) return;
                startupRecoveryDone = true;
                await RecoverAtStartupAsync(token);
            }, stoppingToken);
        }
        catch (LoopStartFailedException exception)
        {
            // A loop that cannot start is a configuration error; before leadership it ended the worker at start, and it still does.
            logger.LogCritical(exception, "A scheduler loop could not be started; the worker stops");
            applicationLifetime.StopApplication();
            throw;
        }
    }

    internal async Task RunSchedulerAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProduceScheduledJobsAsync(stoppingToken);
                heartbeat.Touch();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception) { logger.LogError(exception, "Worker scheduler loop failed"); }
            // A pass ended, enqueued or failed: the leader is not stuck (A6, SchedulerLeadership.Pulse).
            leadership?.Pulse();

            if (!stoppingToken.IsCancellationRequested)
                await Task.Delay(schedulerScanInterval, stoppingToken);
        }
    }

    // The policy passes (default upgrades, switching off product and write automation) do not need to run
    // every scheduler tick: they run every five minutes, the default upgrades once an hour. The startup
    // recovery runs them all once before the first scheduling pass.
    internal Task RunPolicyMaintenanceAsync(CancellationToken stoppingToken)
    {
        return RunPeriodicAsync(null, TimeSpan.FromMinutes(5), async token =>
        {
            var includeDefaults = DateTimeOffset.UtcNow - policyDefaultsPassAt >= TimeSpan.FromHours(1);
            await using var scope = scopeFactory.CreateAsyncScope();
            if (scope.ServiceProvider.GetRequiredService<IScheduledJobProducer>() is ScheduledJobProducer producer)
                await producer.MaintainPoliciesAsync(includeDefaults, token);
            if (includeDefaults) policyDefaultsPassAt = DateTimeOffset.UtcNow;
        }, exception => logger.LogError(exception, "Sync policy maintenance pass failed"), stoppingToken, "policy-maintenance");
    }

    // Leads each tenant that is being reopened to its end (TenantReopeningService), each in a scope of its own; on a usual day there is none.
    internal Task RunTenantReopeningAsync(CancellationToken stoppingToken) =>
        RunPeriodicAsync(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20), async token =>
        {
            List<Guid> tenants;
            await using (var scope = scopeFactory.CreateAsyncScope())
                tenants = await TenantReopeningService.HeldTenantsAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), token);
            if (tenants.Count == 0) return;
            await Task.WhenAll(tenants.Select(async tenant =>
            {
                await using var scope = scopeFactory.CreateTenantScope(tenant);
                await scope.ServiceProvider.GetRequiredService<TenantReopeningService>().AdvanceAsync(tenant, token);
            }));
            dueRecheck.Pulse();
        }, exception => logger.LogError(exception, "The reopening of a tenant could not be led on"), stoppingToken, "tenant-reopening");

    // Opens the new stores whose test passed and leads their first price and stock send on (ConnectionOpeningService), each in a scope of its
    // tenant; on a usual day there is none. One that fails keeps no other waiting.
    internal Task RunConnectionOpeningsAsync(CancellationToken stoppingToken) =>
        RunPeriodicAsync(TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(30), async token =>
        {
            IReadOnlyList<(Guid TenantId, Guid ConnectionId)> due;
            await using (var scope = scopeFactory.CreateAsyncScope())
                due = await ConnectionOpeningService.DueAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), token);
            if (due.Count == 0) return;
            // A store whose owner has not read its products yet waits here for days: a few database connections at a time, however many wait.
            await EachStoreAsync(due, (services, store) => services.GetRequiredService<ConnectionOpeningService>().AdvanceAsync(store.TenantId, store.ConnectionId, token), token);
            dueRecheck.Pulse();
        }, exception => logger.LogError(exception, "The new stores could not be led on"), stoppingToken, "connection-openings");

    // Other firms' stores connected before a store opened by itself (ConnectedStoreCatchUp): each gets what it lacks once.
    internal Task RunConnectedStoreCatchUpAsync(CancellationToken stoppingToken) =>
        RunPeriodicAsync(TimeSpan.FromMinutes(1), TimeSpan.FromHours(1), async token =>
        {
            IReadOnlyList<(Guid TenantId, Guid ConnectionId)> due;
            await using (var scope = scopeFactory.CreateAsyncScope())
                due = await ConnectedStoreCatchUp.DueAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), token);
            await EachStoreAsync(due, (services, store) => services.GetRequiredService<ConnectedStoreCatchUp>().AdvanceAsync(store.TenantId, store.ConnectionId, token), token);
        }, exception => logger.LogError(exception, "The stores connected before could not be led on"), stoppingToken, "connected-stores");

    // Each store in a scope of its tenant, four at a time. Every one is tried: one that fails is told when the others are done
    // (Parallel.ForEachAsync would cancel them).
    private async Task EachStoreAsync(IReadOnlyList<(Guid TenantId, Guid ConnectionId)> stores, Func<IServiceProvider, (Guid TenantId, Guid ConnectionId), Task> advance, CancellationToken token)
    {
        using var places = new SemaphoreSlim(4);
        await Task.WhenAll(stores.Select(async store =>
        {
            await places.WaitAsync(token);
            try
            {
                await using var scope = scopeFactory.CreateTenantScope(store.TenantId);
                await advance(scope.ServiceProvider, store);
            }
            finally { places.Release(); }
        }));
    }

    // The closed tenants that are to be deleted for good (TenantDeletionService); on a usual day there is none.
    internal Task RunTenantDeletionAsync(CancellationToken stoppingToken) =>
        RunPeriodicAsync(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5), async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantDeletionService>().AdvanceAsync(scope.ServiceProvider.GetRequiredService<IBackupSetSource>().NewestVerifiedSetTime(), token);
        }, exception => logger.LogError(exception, "The permanent deletion of a tenant broke off; the next pass goes on"), stoppingToken, "tenant-deletion");

    private async Task ProduceScheduledJobsAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var producer = scope.ServiceProvider.GetRequiredService<IScheduledJobProducer>();
        var count = await producer.EnqueueDueAsync(cancellationToken);
        if (count > 0)
        {
            logger.LogInformation("Enqueued {Count} scheduled integration jobs", count);
            dueRecheck.Pulse();
        }
    }
}
