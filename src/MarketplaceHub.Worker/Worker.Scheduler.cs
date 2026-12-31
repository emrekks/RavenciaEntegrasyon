namespace MarketplaceHub.Worker;

internal sealed partial class Worker
{
    // The loops of the scheduler leader, by name. Evaluated once, at worker start, as the loops were before. A loop that is not
    // here and not one of the three every worker runs (Worker.AddSupportLoops) is never started: SchedulerLeadershipLoopListTests
    // pins the list against the Run*Async methods of this class, of SchedulerLeaderLoops and of WorkerUpkeepLoops.
    internal List<(string Name, Func<CancellationToken, Task> Run)> SchedulerLoops()
    {
        var scheduled = new List<(string, Func<CancellationToken, Task>)>();
        if (!schedulerEnabled) return scheduled;
        scheduled.Add((nameof(leaderLoops.RunSchedulerAsync), leaderLoops.RunSchedulerAsync));
        scheduled.Add((nameof(leaderLoops.RunPolicyMaintenanceAsync), leaderLoops.RunPolicyMaintenanceAsync));
        scheduled.Add((nameof(leaderLoops.RunTenantReopeningAsync), leaderLoops.RunTenantReopeningAsync));
        scheduled.Add((nameof(leaderLoops.RunConnectionOpeningsAsync), leaderLoops.RunConnectionOpeningsAsync));
        scheduled.Add((nameof(leaderLoops.RunConnectedStoreCatchUpAsync), leaderLoops.RunConnectedStoreCatchUpAsync));
        scheduled.Add((nameof(leaderLoops.RunTenantDeletionAsync), leaderLoops.RunTenantDeletionAsync));
        // Second worker (SkippedReaps): one reaper across the worker copies, the leader's (Worker.AddSupportLoops).
        scheduled.Add((nameof(lanes.RunLeaseReaperAsync), lanes.RunLeaseReaperAsync));
        if (configuration.GetValue("Worker:JobRetention:Enabled", true)) scheduled.Add((nameof(upkeep.RunJobRetentionAsync), upkeep.RunJobRetentionAsync));
        if (configuration.GetValue("Worker:IssueRetention:Enabled", true)) scheduled.Add((nameof(upkeep.RunIssueRetentionAsync), upkeep.RunIssueRetentionAsync));
        if (configuration.GetValue("Worker:IssueSync:Enabled", true)) scheduled.Add((nameof(upkeep.RunIssueSyncAsync), upkeep.RunIssueSyncAsync));
        scheduled.Add((nameof(upkeep.RunWebhookUpkeepAsync), upkeep.RunWebhookUpkeepAsync));
        scheduled.Add((nameof(lanes.RunLaneWaitAlertsAsync), lanes.RunLaneWaitAlertsAsync));
        scheduled.Add((nameof(upkeep.RunExternalEffectSweepAsync), upkeep.RunExternalEffectSweepAsync));
        if (configuration.GetValue("Worker:JobFailureAlerts:Enabled", true)) scheduled.Add((nameof(upkeep.RunJobFailureAlertsAsync), upkeep.RunJobFailureAlertsAsync));
        if (configuration.GetValue("Worker:Push:Enabled", true)) scheduled.Add((nameof(upkeep.RunPushNotificationsAsync), upkeep.RunPushNotificationsAsync));
        if (configuration.GetValue("Worker:ProductModelScan:Enabled", true)) scheduled.Add((nameof(upkeep.RunProductModelScanAsync), upkeep.RunProductModelScanAsync));
        if (configuration.GetValue("Worker:ReturnCardColumns:Enabled", true)) scheduled.Add((nameof(upkeep.RunReturnCardColumnsRepairAsync), upkeep.RunReturnCardColumnsRepairAsync));
        scheduled.Add((nameof(upkeep.RunProductWarrantyRepairAsync), upkeep.RunProductWarrantyRepairAsync));
        return scheduled;
    }

    private void AddSchedulerLoops(List<Task> loops, CancellationToken stoppingToken)
    {
        if (!schedulerEnabled) return;
        loops.Add(leaderLoops.RunSchedulerLeadershipAsync([.. SchedulerLoops().Select(loop => loop.Run)], stoppingToken));
    }
}
