using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The steps of the API's hourly leftover sweep (ARC-004): unreferenced old files handed to the purge, purged files off disk
// and out of their rows, replaced keys, deleted connections' settings, uncommitted uploads and the picture archive's orphans.
// The hosted service decides when each step runs, on its own scope, and logs the totals; the steps are installation-wide
// housekeeping on purpose (no tenant filter, as the sweeps they call). A step on its own never needs the others.
public sealed class LeftoverSweep(AppDbContext db, IPrivateFileStorage storage, ProductMediaArchiveStore archive, ProductMediaRenditions? renditions = null)
{
    internal static readonly TimeSpan StuckFileAge = TimeSpan.FromDays(3);

    public Task<int> MarkOrphanFilesAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        FileAssetReferences.MarkOrphansAsync(db, now, cancellationToken);

    public async Task<int> PurgeFilesAsync(DateTimeOffset now, ILogger logger, CancellationToken cancellationToken)
    {
        var result = await PurgedFileRetention.SweepAsync(db, storage, logger, now, cancellationToken, renditions);
        // A file that stays for days does not go by itself (a permission, a damaged disk): that is an error, not a passing fault.
        if (result.Failed > 0)
            logger.Log(result.FailedSince < now - StuckFileAge ? LogLevel.Error : LogLevel.Warning,
                "Leftover sweep: {Failed} purged files could not be deleted and keep their rows; the longest waiting one was marked at {Since:u}. They are tried again on the next pass.", result.Failed, result.FailedSince);
        return result.Purged;
    }

    public Task<int> RemoveReplacedKeysAsync(CancellationToken cancellationToken) =>
        ConnectionLeftovers.RemoveRevokedCredentialsAsync(db, cancellationToken);

    public Task<int> RemoveDeletedConnectionsAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        ConnectionLeftovers.SweepDeletedConnectionsAsync(db, now, cancellationToken);

    // Old temporary upload files: a saved row's file whose rename failed is renamed (an Error, since the upload answered
    // while its file kept the temporary name), a never-saved one is removed. A file a row records is never deleted.
    public async Task<int> SweepStagedAsync(DateTimeOffset now, ILogger logger, CancellationToken cancellationToken)
    {
        var result = await storage.SweepStagedAsync(now - PrivateFileStorage.StagedMaximumAge,
            (relativePath, token) => db.FileAssets.AcrossTenants("FileAsset@LeftoverSweep.SweepStagedAsync").AsNoTracking().AnyAsync(x => x.RelativePath == relativePath, token), cancellationToken);
        if (result.Completed > 0 || result.Kept > 0)
            logger.LogError("Leftover sweep: {Completed} saved uploads still had their temporary name and were renamed now; {Kept} could not be renamed and stay on disk.", result.Completed, result.Kept);
        return result.Removed;
    }

    // The picture archive's copies of pictures whose rows the purge (or a reset) removed, batch after batch, at most 20,000
    // records an hour (a factory reset of a large catalogue empties within the hour).
    public async Task<int> RemoveArchiveOrphansAsync(CancellationToken cancellationToken)
    {
        var total = 0;
        for (var batch = 0; batch < 40; batch++)
        {
            var removed = await ProductMediaArchiveService.RemoveOrphansAsync(db, archive, null, 500, cancellationToken);
            total += removed;
            if (removed < 500) break;
        }
        return total;
    }
}
