using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Worker;

public sealed partial class Worker
{
    private async Task RunSchedulerAsync(CancellationToken stoppingToken)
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

            if (!stoppingToken.IsCancellationRequested)
                await Task.Delay(schedulerScanInterval, stoppingToken);
        }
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

    // The policy passes (default upgrades, switching off product and write automation) do not need to run
    // every scheduler tick: they run every five minutes, the default upgrades once an hour. The startup
    // recovery runs them all once before the first scheduling pass.
    private Task RunPolicyMaintenanceAsync(CancellationToken stoppingToken)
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

    // Runs a maintenance pass every period (first after firstPassAfter when given, else after one period) until
    // shutdown. A failed pass is logged and the loop goes on, also when it failed with a cancellation that did not
    // come from the shutdown (a library timeout surfacing as TaskCanceledException): such a pass used to end the
    // loop for good, silently, until the worker restarted.
    // KUYRUK-5: each pass is timed and each failed pass counted under the loop's name (maintenance.pass.duration /
    // maintenance.pass.failures), so a loop that keeps failing or has stopped running shows in the metrics.
    internal static async Task RunPeriodicAsync(TimeSpan? firstPassAfter, TimeSpan period, Func<CancellationToken, Task> pass, Action<Exception> onFailure, CancellationToken stoppingToken, string loop = "unnamed")
    {
        try
        {
            firstPassAfter = PeriodicMemory.FirstDelay(loop, firstPassAfter, period, DateTimeOffset.UtcNow);
            if (firstPassAfter is { } delay) await Task.Delay(delay, stoppingToken);
            using var timer = new PeriodicTimer(period);
            if (firstPassAfter is not null) await RunPassAsync(loop, pass, onFailure, stoppingToken);
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await RunPassAsync(loop, pass, onFailure, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private static async Task RunPassAsync(string loop, Func<CancellationToken, Task> pass, Action<Exception> onFailure, CancellationToken stoppingToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var outcome = "succeeded";
        try
        {
            await pass(stoppingToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            outcome = "failed";
            MarketplaceHub.Infrastructure.Telemetry.MarketplaceHubTelemetry.MaintenancePassFailures.Add(1, new System.Diagnostics.TagList { { "loop", loop } });
            onFailure(exception);
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            if (outcome != "cancelled") PeriodicMemory.Passed(loop, DateTimeOffset.UtcNow);
            MarketplaceHub.Infrastructure.Telemetry.MarketplaceHubTelemetry.MaintenancePassDuration.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds,
                new System.Diagnostics.TagList { { "loop", loop }, { "outcome", outcome } });
        }
    }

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
