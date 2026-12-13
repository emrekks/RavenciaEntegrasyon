namespace MarketplaceHub.Worker;

// The periodic loop every maintenance and upkeep loop runs on (moved out of Worker unchanged): the first-pass delay remembered
// per loop name (PeriodicMemory), a timed pass per period, a failed pass logged and counted while the loop goes on.
internal static class WorkerPeriodic
{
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
}
