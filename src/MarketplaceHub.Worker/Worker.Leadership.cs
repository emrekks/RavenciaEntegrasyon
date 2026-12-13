using System.Collections.Concurrent;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Worker;

// Big job 4, F1: the scheduler and the upkeep loops run on the scheduler leader only (SchedulerLeadership: a PostgreSQL session
// advisory lock). Every worker still leases and runs jobs, watches its health, reaps leases and listens for notifications.
// Worker:Leadership:Enabled=false (or a database that is not PostgreSQL) gives this worker the loops without a lock, as before.
internal sealed partial class Worker
{
    private readonly SchedulerLeadershipSettings leadershipSettings = SchedulerLeadershipSettings.From(configuration);
    private SchedulerLeadership? leadership;
    private bool leadershipResolved;
    // The startup recovery (RecoverAtStartupAsync) runs once per process, by the first worker that is the leader.
    private bool startupRecoveryDone;
    // When the policy upkeep last upgraded the defaults (hourly); kept across the loop's restarts under a changing leadership.
    private DateTimeOffset policyDefaultsPassAt = DateTimeOffset.UtcNow;
    private readonly ConcurrentDictionary<string, bool> loggedOnce = new(StringComparer.Ordinal);

    // A start-up line that a restarted loop would repeat is written once per process.
    private void LogOnce(string template, params object?[] arguments)
    {
        if (loggedOnce.TryAdd(template, true)) logger.LogInformation(template, arguments);
    }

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
    private async Task RecoverAtStartupAsLeaderAsync(CancellationToken cancellationToken)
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

    // The loops of the scheduler leader, by name. Evaluated once, at worker start, as the loops were before. A loop that is not
    // here and not one of the four every worker runs (Worker.AddSupportLoops) is never started: SchedulerLeadershipLoopListTests
    // pins the list against the Run*Async methods of this class and of WorkerUpkeepLoops.
    internal List<(string Name, Func<CancellationToken, Task> Run)> SchedulerLoops()
    {
        var scheduled = new List<(string, Func<CancellationToken, Task>)>();
        if (!schedulerEnabled) return scheduled;
        scheduled.Add((nameof(RunSchedulerAsync), RunSchedulerAsync));
        scheduled.Add((nameof(RunPolicyMaintenanceAsync), RunPolicyMaintenanceAsync));
        if (configuration.GetValue("Worker:JobRetention:Enabled", true)) scheduled.Add((nameof(upkeep.RunJobRetentionAsync), upkeep.RunJobRetentionAsync));
        if (configuration.GetValue("Worker:IssueRetention:Enabled", true)) scheduled.Add((nameof(upkeep.RunIssueRetentionAsync), upkeep.RunIssueRetentionAsync));
        if (configuration.GetValue("Worker:IssueSync:Enabled", true)) scheduled.Add((nameof(upkeep.RunIssueSyncAsync), upkeep.RunIssueSyncAsync));
        scheduled.Add((nameof(upkeep.RunWebhookUpkeepAsync), upkeep.RunWebhookUpkeepAsync));
        scheduled.Add((nameof(RunLaneWaitAlertsAsync), RunLaneWaitAlertsAsync));
        scheduled.Add((nameof(upkeep.RunExternalEffectSweepAsync), upkeep.RunExternalEffectSweepAsync));
        if (configuration.GetValue("Worker:JobFailureAlerts:Enabled", true)) scheduled.Add((nameof(upkeep.RunJobFailureAlertsAsync), upkeep.RunJobFailureAlertsAsync));
        if (configuration.GetValue("Worker:ProductModelScan:Enabled", true)) scheduled.Add((nameof(upkeep.RunProductModelScanAsync), upkeep.RunProductModelScanAsync));
        if (configuration.GetValue("Worker:ReturnCardColumns:Enabled", true)) scheduled.Add((nameof(upkeep.RunReturnCardColumnsRepairAsync), upkeep.RunReturnCardColumnsRepairAsync));
        scheduled.Add((nameof(upkeep.RunProductWarrantyRepairAsync), upkeep.RunProductWarrantyRepairAsync));
        return scheduled;
    }

    private void AddSchedulerLoops(List<Task> loops, CancellationToken stoppingToken)
    {
        if (!schedulerEnabled) return;
        loops.Add(RunSchedulerLeadershipAsync([.. SchedulerLoops().Select(loop => loop.Run)], stoppingToken));
    }

    private async Task RunSchedulerLeadershipAsync(IReadOnlyList<Func<CancellationToken, Task>> scheduled, CancellationToken stoppingToken)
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
}
