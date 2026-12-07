namespace MarketplaceHub.Worker;

// One step of a maintenance pass. Tolerated: its failure is logged (with the step's name) but does not fail the pass,
// the way the send log repair always ran ("a failure here is logged and never stops the cleanups below").
internal sealed record MaintenanceStep(string Name, Func<Task> Run, bool Tolerated = false);

// A maintenance pass made of independent steps (the hourly job retention pass): each step runs in its own try, so one
// failing cleanup is logged under its name and the other cleanups of that pass still run (audit ARC-008, 6 Dec 2026;
// before, the first failure skipped the rest of the hour). Stopping the worker still ends the pass at once. When a step
// that is not tolerated failed, the pass ends with MaintenanceStepsFailedException after the last step, naming the failed
// steps, so the loop's failure count (MaintenancePassFailures, tag loop) and its log still see it.
internal static class MaintenanceSteps
{
    public static async Task RunEachAsync(
        ILogger logger,
        string pass,
        IReadOnlyList<MaintenanceStep> steps,
        Action? afterFailedStep,
        CancellationToken stoppingToken)
    {
        List<string>? failed = null;
        foreach (var step in steps)
        {
            try
            {
                await step.Run();
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                if (step.Tolerated)
                    logger.LogError(exception, "{Pass}: step {Step} failed (tolerated, the pass is not failed for it); the other steps go on", pass, step.Name);
                else
                {
                    (failed ??= []).Add(step.Name);
                    logger.LogError(exception, "{Pass}: step {Step} failed; the other steps of the pass go on", pass, step.Name);
                }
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
