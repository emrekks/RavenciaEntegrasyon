namespace MarketplaceHub.Worker;

// A maintenance pass made of independent steps (the hourly job retention pass): each step runs in its own try, so one
// failing cleanup is logged and the other cleanups of that pass still run (audit ARC-008, 6 Dec 2026; before, the first
// failure skipped the rest of the hour). Stopping the worker still ends the pass at once. When a step failed, the pass
// ends with MaintenanceStepsFailedException after the last step, so the loop's failure count and log still see it.
internal static class MaintenanceSteps
{
    public static async Task RunEachAsync(
        ILogger logger,
        string pass,
        IReadOnlyList<(string Name, Func<Task> Run)> steps,
        Action? afterFailedStep,
        CancellationToken stoppingToken)
    {
        List<string>? failed = null;
        foreach (var (name, run) in steps)
        {
            try
            {
                await run();
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                (failed ??= []).Add(name);
                logger.LogError(exception, "{Pass}: step {Step} failed; the other steps of the pass go on", pass, name);
                afterFailedStep?.Invoke();
            }
        }
        if (failed is not null) throw new MaintenanceStepsFailedException(pass, failed, steps.Count);
    }
}

internal sealed class MaintenanceStepsFailedException(string pass, IReadOnlyList<string> failedSteps, int stepCount)
    : Exception($"{pass}: {failedSteps.Count} of {stepCount} step(s) failed: {string.Join(", ", failedSteps)}")
{
    public IReadOnlyList<string> FailedSteps { get; } = failedSteps;
}
