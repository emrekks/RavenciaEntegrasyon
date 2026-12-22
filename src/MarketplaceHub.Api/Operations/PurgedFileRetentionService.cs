using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Api.Operations;

/// <summary>
/// Runs the hourly leftover sweep shortly after start and then every hour: unreferenced old files are handed to the
/// purge (<see cref="FileAssetReferences.MarkOrphansAsync"/>), purged files leave disk and their rows
/// (<see cref="PurgedFileRetention"/>), uploads never committed after a day leave disk, replaced keys and deleted connections' settings go (<see cref="ConnectionLeftovers"/>).
/// Each step runs on its own, so one failing does not hold the others back.
/// </summary>
public sealed class PurgedFileRetentionService(IServiceScopeFactory scopes, TimeProvider timeProvider, ILogger<PurgedFileRetentionService> logger) : BackgroundService
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, timeProvider, stoppingToken);
            using var timer = new PeriodicTimer(PurgedFileRetention.Interval, timeProvider);
            do await RunPassAsync(stoppingToken);
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    // One API copy sweeps at a time: during a rollover the old and the new copy run side by side, and two sweeps would pick the
    // same files. The copy that finds the other one sweeping leaves this pass to it. False: it did.
    internal async Task<bool> RunPassAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await SingleCopyWork.TryRunAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), SingleCopyWork.LeftoverSweep, SweepAsync, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Leftover sweep could not start; it is retried on the next tick.");
            return false;
        }
    }

    private async Task SweepAsync(CancellationToken stoppingToken)
    {
        var orphans = await StepAsync("orphan files", (sweep, now) => sweep.MarkOrphanFilesAsync(now, stoppingToken), stoppingToken);
        var purged = await StepAsync("purged files", (sweep, now) => sweep.PurgeFilesAsync(now, logger, stoppingToken), stoppingToken);
        var keys = await StepAsync("replaced keys", (sweep, _) => sweep.RemoveReplacedKeysAsync(stoppingToken), stoppingToken);
        var connections = await StepAsync("deleted connections", (sweep, now) => sweep.RemoveDeletedConnectionsAsync(now, stoppingToken), stoppingToken);
        var staged = await StepAsync("uncommitted files", (sweep, now) => sweep.SweepStagedAsync(now, logger, stoppingToken), stoppingToken);
        // The picture archive's copies of pictures whose rows the purge above (or a reset) removed, whether the archive
        // is switched on or not (ProductMediaArchiveService.RemoveOrphansAsync).
        var archived = await StepAsync("archived pictures of removed rows", (sweep, now) => sweep.RemoveArchiveOrphansAsync(now, logger, stoppingToken), stoppingToken);
        logger.LogInformation("Leftover sweep: {Orphans} unreferenced files marked for purge, {Purged} files purged, {Staged} uncommitted temporary files removed, {Keys} replaced keys deleted, {Connections} deleted connections removed, {Archived} archived pictures of removed rows deleted.",
            orphans, purged, staged, keys, connections, archived);
    }

    private async Task<int> StepAsync(string name, Func<LeftoverSweep, DateTimeOffset, Task<int>> step, CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await step(scope.ServiceProvider.GetRequiredService<LeftoverSweep>(), timeProvider.GetUtcNow());
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Leftover sweep step {Step} failed; it is retried on the next tick.", name);
            return 0;
        }
    }
}
