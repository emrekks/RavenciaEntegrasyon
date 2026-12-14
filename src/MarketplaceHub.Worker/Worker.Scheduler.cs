using System.Collections.Concurrent;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Worker.WorkerPeriodic;

namespace MarketplaceHub.Worker;

internal sealed partial class Worker
{
    private readonly ConcurrentDictionary<string, bool> loggedOnce = new(StringComparer.Ordinal);

    // A start-up line that a restarted loop would repeat is written once per process.
    private void LogOnce(string template, params object?[] arguments)
    {
        if (loggedOnce.TryAdd(template, true)) logger.LogInformation(template, arguments);
    }

    // The loops of the scheduler leader, by name. Evaluated once, at worker start, as the loops were before. A loop that is not
    // here and not one of the four every worker runs (Worker.AddSupportLoops) is never started: SchedulerLeadershipLoopListTests
    // pins the list against the Run*Async methods of this class, of SchedulerLeaderLoops and of WorkerUpkeepLoops.
    internal List<(string Name, Func<CancellationToken, Task> Run)> SchedulerLoops()
    {
        var scheduled = new List<(string, Func<CancellationToken, Task>)>();
        if (!schedulerEnabled) return scheduled;
        scheduled.Add((nameof(leaderLoops.RunSchedulerAsync), leaderLoops.RunSchedulerAsync));
        scheduled.Add((nameof(leaderLoops.RunPolicyMaintenanceAsync), leaderLoops.RunPolicyMaintenanceAsync));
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
        loops.Add(leaderLoops.RunSchedulerLeadershipAsync([.. SchedulerLoops().Select(loop => loop.Run)], stoppingToken));
    }

    // Worker lanes step 1: every minute each lane's queue wait is compared with its target; a miss that lasts opens the lane's
    // operational issue, ten minutes back within target close it (LaneWaitMonitor, LaneWaitAlarm).
    private Task RunLaneWaitAlertsAsync(CancellationToken stoppingToken)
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
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Resolving the open lane wait alerts failed");
        }
    }
}
