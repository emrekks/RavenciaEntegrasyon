using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Worker;

// Big job 4, F1: the scheduler and the upkeep loops run on the scheduler leader only (SchedulerLeadership: a PostgreSQL session
// advisory lock). Every worker still leases and runs jobs, watches its health, reaps leases and listens for notifications.
// Worker:Leadership:Enabled=false (or a database that is not PostgreSQL) gives this worker the loops without a lock, as before.
public sealed partial class Worker
{
    private readonly SchedulerLeadershipSettings leadershipSettings = SchedulerLeadershipSettings.From(configuration);
    private SchedulerLeadership? leadership;
    private bool leadershipResolved;
    // The startup recovery (RecoverAtStartupAsync) runs once per process, by the first worker that is the leader.
    private bool startupRecoveryDone;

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
    // to the worker that is, and does it itself when it takes the lock over (SchedulerLeadership.RunAsync's onAcquired).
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
                TouchHealthFile();
                return;
            }
        }
        startupRecoveryDone = true;
        await RecoverAtStartupAsync(cancellationToken);
    }

    // The loops of the scheduler leader. Evaluated once, at worker start, as the loops were before.
    private void AddSchedulerLoops(List<Task> loops, CancellationToken stoppingToken)
    {
        if (!schedulerEnabled) return;
        var scheduled = new List<Func<CancellationToken, Task>> { RunSchedulerAsync, RunPolicyMaintenanceAsync };
        if (configuration.GetValue("Worker:JobRetention:Enabled", true)) scheduled.Add(RunJobRetentionAsync);
        if (configuration.GetValue("Worker:IssueRetention:Enabled", true)) scheduled.Add(RunIssueRetentionAsync);
        if (configuration.GetValue("Worker:IssueSync:Enabled", true)) scheduled.Add(RunIssueSyncAsync);
        scheduled.Add(RunWebhookUpkeepAsync);
        scheduled.Add(RunLaneWaitAlertsAsync);
        scheduled.Add(RunExternalEffectSweepAsync);
        if (configuration.GetValue("Worker:JobFailureAlerts:Enabled", true)) scheduled.Add(RunJobFailureAlertsAsync);
        if (configuration.GetValue("Worker:ProductModelScan:Enabled", true)) scheduled.Add(RunProductModelScanAsync);
        if (configuration.GetValue("Worker:ReturnCardColumns:Enabled", true)) scheduled.Add(RunReturnCardColumnsRepairAsync);
        scheduled.Add(RunProductWarrantyRepairAsync);
        loops.Add(RunSchedulerLeadershipAsync(scheduled, stoppingToken));
    }

    private async Task RunSchedulerLeadershipAsync(List<Func<CancellationToken, Task>> scheduled, CancellationToken stoppingToken)
    {
        var election = await LeadershipAsync();
        if (election is null)
        {
            await Task.WhenAll(scheduled.Select(loop => loop(stoppingToken)));
            return;
        }
        await election.RunAsync(scheduled, async token =>
        {
            if (startupRecoveryDone) return;
            startupRecoveryDone = true;
            await RecoverAtStartupAsync(token);
        }, stoppingToken);
    }
}
