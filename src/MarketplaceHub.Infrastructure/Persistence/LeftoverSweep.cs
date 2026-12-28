using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The steps of the API's hourly leftover sweep (ARC-004): unreferenced old files handed to the purge, purged files off disk
// and out of their rows, replaced keys, deleted connections' settings, uncommitted uploads and the picture archive's orphans.
// The hosted service decides when each step runs, on its own scope, and logs the totals; the steps are installation-wide
// housekeeping on purpose (no tenant filter, as the sweeps they call). A step on its own never needs the others.
public sealed class LeftoverSweep(AppDbContext db, IPrivateFileStorage storage, ProductMediaArchiveStore archive, ProductMediaRenditions? renditions = null, StoreClaims? storeClaims = null)
{
    // Runs the steps unless another API copy is sweeping now (SingleCopyWork.LeftoverSweep). False: it is.
    public Task<bool> TryAloneAsync(Func<CancellationToken, Task> steps, CancellationToken cancellationToken) =>
        SingleCopyWork.TryRunAsync(db, SingleCopyWork.LeftoverSweep, steps, cancellationToken);

    public Task<int> MarkOrphanFilesAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        FileAssetReferences.MarkOrphansAsync(db, now, cancellationToken);

    public async Task<int> PurgeFilesAsync(DateTimeOffset now, ILogger logger, CancellationToken cancellationToken)
    {
        var result = await PurgedFileRetention.SweepAsync(db, storage, logger, now, cancellationToken, renditions);
        // A file that stays for days does not go by itself (a permission, a damaged disk): that is an error, not a passing fault,
        // and a problem record on the panel.
        if (result.Failed > 0)
            logger.Log(result.FailedSince < now - StuckFileIssue.Age ? LogLevel.Error : LogLevel.Warning,
                "Leftover sweep: {Failed} purged files could not be deleted and keep their rows; the longest waiting one was marked at {Since:u}. They are tried again on the next pass.", result.Failed, result.FailedSince);
        await StuckFileIssue.ReviewAsync(db, result.FailedByTenant ?? new Dictionary<Guid, DateTimeOffset>(), now, cancellationToken);
        return result.Purged;
    }

    public Task<int> RemoveReplacedKeysAsync(CancellationToken cancellationToken) =>
        ConnectionLeftovers.RemoveRevokedCredentialsAsync(db, cancellationToken);

    public Task<int> RemoveDeletedConnectionsAsync(CancellationToken cancellationToken) =>
        ConnectionLeftovers.SweepDeletedConnectionsAsync(db, cancellationToken);

    // The stores tested before the installation's store directory was there.
    public async Task<int> EnterTestedStoresAsync(CancellationToken cancellationToken) =>
        storeClaims is null ? 0 : await storeClaims.EnterTestedStoresAsync(cancellationToken);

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
    // records an hour (a factory reset of a large catalogue empties within the hour). One whose file the disk would not delete
    // keeps its record for the next pass.
    public async Task<int> RemoveArchiveOrphansAsync(DateTimeOffset now, ILogger logger, CancellationToken cancellationToken)
    {
        var total = 0;
        var refused = 0;
        var refusedByTenant = new Dictionary<Guid, DateTimeOffset>();
        for (var batch = 0; batch < 40; batch++)
        {
            var pass = await ProductMediaArchiveService.RemoveOrphansAsync(db, archive, null, 500, now, logger, cancellationToken);
            total += pass.Removed;
            refused += pass.Refused;
            foreach (var (tenantId, since) in pass.RefusedByTenant)
                if (!refusedByTenant.TryGetValue(tenantId, out var earlier) || since < earlier) refusedByTenant[tenantId] = since;
            if (pass.Removed + pass.Refused < 500) break;
        }
        if (refused > 0)
            logger.Log(refusedByTenant.Values.Min() < now - StuckFileIssue.Age ? LogLevel.Error : LogLevel.Warning,
                "Leftover sweep: {Refused} archived pictures of removed rows could not be deleted and keep their records; the first refusal was at {Since:u}. They are tried again on the next pass.", refused, refusedByTenant.Values.Min());
        await StuckFileIssue.ReviewAsync(db, refusedByTenant, now, cancellationToken);
        return total;
    }
}
