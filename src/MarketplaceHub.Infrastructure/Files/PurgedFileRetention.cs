using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Files;

// Removes from disk the stored files a delete, a data reset or the orphan sweep left without an owner row (Status
// PURGE_PENDING), then the file_assets row itself once no row points at it (owner, 12 Nov 2026: a row whose file is
// gone keeps nothing worth having); remote image links (no file) only lose their row. Before a file goes, the owner
// rows are checked again (FileAssetReferences.NotReferenced): an upload that reused the file meanwhile takes it back.
// A row an archived picture row still points at stays as DELETED. The files a Paneli Tamamen Sıfırla left
// (PanelFactoryResetService.FileDropStatus) leave no record either.
// A row is closed only once its file is gone: each file is deleted and its row saved on its own, and a file the disk would
// not delete keeps its row, and the day it was marked, for the next pass. A pass asks for each file once, purges at most
// BatchSize files and reads at most PagesPerPass pages: the longest waiting first, and its last page at random from the rest, so
// however many files fail, those behind them are still reached within some passes.
public static class PurgedFileRetention
{
    public const string DeletedStatus = "DELETED";
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    // Short grace so a reset still being committed or read is not raced.
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(15);
    internal const int BatchSize = 200;
    internal const int PagesPerPass = 4;
    private const int RowBatchSize = 5000;
    // The files named one by one in a pass's log; the totals (LeftoverSweep) count them all.
    internal const int LoggedFailures = 20;

    // Purged: files gone with their row closed. Failed: files the disk would not delete; their rows stay. FailedSince: when the
    // longest waiting one of those was marked, over all tenants and per tenant (null when nothing failed).
    public sealed record Result(int Purged, int Failed, DateTimeOffset? FailedSince = null, IReadOnlyDictionary<Guid, DateTimeOffset>? FailedByTenant = null);

    public static async Task<Result> SweepAsync(AppDbContext db, IPrivateFileStorage storage, ILogger logger, DateTimeOffset now, CancellationToken cancellationToken, ProductMediaRenditions? renditions = null)
    {
        var cutoff = now - Grace;
        var waiting = db.FileAssets.AcrossTenants("FileAsset@PurgedFileRetention.SweepAsync")
            .Where(x => (x.Status == OperationalDataMaintenanceService.PurgePendingStatus || x.Status == PanelFactoryResetService.FileDropStatus) && x.ArchivedAt != null && x.ArchivedAt <= cutoff);
        var purged = 0;
        var failed = 0;
        var failedByTenant = new Dictionary<Guid, DateTimeOffset>();
        (DateTimeOffset MarkedAt, Guid Id)? last = null;
        for (var page = 1; page <= PagesPerPass && purged < BatchSize; page++)
        {
            var next = last is { } seen ? waiting.Where(x => x.ArchivedAt > seen.MarkedAt || (x.ArchivedAt == seen.MarkedAt && x.Id.CompareTo(seen.Id) > 0)) : waiting;
            var ordered = page < PagesPerPass ? next.OrderBy(x => x.ArchivedAt).ThenBy(x => x.Id) : next.OrderBy(_ => EF.Functions.Random());
            var assets = await ordered.Take(BatchSize - purged).ToListAsync(cancellationToken);
            if (assets.Count == 0) break;
            last = (assets[^1].ArchivedAt!.Value, assets[^1].Id);
            var reclaimed = await ReclaimReferencedAsync(db, assets.Where(x => x.Status == OperationalDataMaintenanceService.PurgePendingStatus).Select(x => x.Id).ToArray(), cancellationToken);
            foreach (var asset in assets.Where(asset => !reclaimed.Contains(asset.Id)))
            {
                var refusal = HasFile(asset.Classification, asset.MimeType) ? await DeleteFilesAsync(storage, renditions, asset, cancellationToken) : null;
                if (refusal is PrivateFileBoundaryException)
                    // A path outside the tenant's folder is never deleted; the row is closed so it is not retried, and not counted. The
                    // path is logged: once the row is gone nothing else says where the file is.
                    logger.LogWarning(refusal, "Purged file {AssetId} of tenant {TenantId} names a path outside its folder ({Path}); nothing was deleted and its row is closed.", asset.Id, asset.TenantId, asset.RelativePath);
                else if (refusal is not null)
                {
                    if (failed++ < LoggedFailures)
                        logger.LogWarning(refusal, "Purged file {AssetId} of tenant {TenantId} ({Path}) could not be deleted; its row stays for the next pass.", asset.Id, asset.TenantId, asset.RelativePath);
                    if (!failedByTenant.TryGetValue(asset.TenantId, out var since) || asset.ArchivedAt < since) failedByTenant[asset.TenantId] = asset.ArchivedAt!.Value;
                    continue;
                }
                if (asset.Status == PanelFactoryResetService.FileDropStatus) db.FileAssets.Remove(asset);
                else asset.Status = DeletedStatus;
                // The file is gone: its row follows at once, a shutdown included.
                await db.SaveChangesAsync(CancellationToken.None);
                if (refusal is null) purged++;
            }
            db.ChangeTracker.Clear();
        }
        await RemoveDeletedRowsAsync(db, cancellationToken);
        return failed == 0 ? new Result(purged, 0) : new Result(purged, failed, failedByTenant.Values.Min(), failedByTenant);
    }

    // Null: the file is gone. Otherwise why it may still be there.
    private static async Task<Exception?> DeleteFilesAsync(IPrivateFileStorage storage, ProductMediaRenditions? renditions, FileAsset asset, CancellationToken cancellationToken)
    {
        try
        {
            // A product photo takes its thumbnails with it; they go first, so a photo whose thumbnails stay is still whole.
            if (renditions is not null && asset.Classification == "PRODUCT_MEDIA") renditions.Delete(asset.TenantId, asset.Id);
            await storage.DeleteAsync(asset.TenantId, asset.RelativePath, cancellationToken);
            return null;
        }
        catch (IOException exception) { return exception; }
        catch (UnauthorizedAccessException exception) { return exception; }
    }

    // The rows whose file is gone and that no row points at any more: the ones this sweep closed and those earlier sweeps
    // kept as DELETED.
    public static Task<int> RemoveDeletedRowsAsync(AppDbContext db, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync($"""
            DELETE FROM ops.file_assets f
            WHERE f."Id" IN (
                SELECT f."Id" FROM ops.file_assets f
                WHERE f."Status"='{DeletedStatus}' AND {FileAssetReferences.NoRowPointsAt}
                LIMIT {RowBatchSize})
            """, cancellationToken);

    // A file marked for purge that an owner row points at again (an upload reused it after it was marked) goes back to
    // ACTIVE. A product photo whose content an unarchived twin holds keeps its ArchivedAt (one active row per content).
    private static async Task<HashSet<Guid>> ReclaimReferencedAsync(AppDbContext db, Guid[] ids, CancellationToken cancellationToken)
    {
        if (ids.Length == 0) return [];
        var referenced = await db.Database.SqlQueryRaw<Guid>($"""
            SELECT f."Id" AS "Value" FROM ops.file_assets f
            WHERE f."Id"=ANY(@ids) AND NOT ({FileAssetReferences.NotReferenced})
            """, new NpgsqlParameter("ids", ids)).ToListAsync(cancellationToken);
        if (referenced.Count == 0) return [];
        await db.Database.ExecuteSqlRawAsync($"""
            UPDATE ops.file_assets f SET "Status"='{FileAssetReferences.ActiveStatus}',
                "ArchivedAt"=CASE WHEN f."Classification"='PRODUCT_MEDIA' AND EXISTS (
                    SELECT 1 FROM ops.file_assets t WHERE t."TenantId"=f."TenantId" AND t."Sha256"=f."Sha256"
                      AND t."Classification"='PRODUCT_MEDIA' AND t."ArchivedAt" IS NULL AND t."Id"<>f."Id") THEN f."ArchivedAt" ELSE NULL END
            WHERE f."Id"=ANY(@ids)
            """, [new NpgsqlParameter("ids", referenced.ToArray())], cancellationToken);
        foreach (var asset in db.FileAssets.Local.Where(x => referenced.Contains(x.Id)).ToList()) db.Entry(asset).State = EntityState.Detached;
        return referenced.ToHashSet();
    }

    private static bool HasFile(string classification, string mimeType) =>
        !string.Equals(classification, "PRODUCT_MEDIA_URL", StringComparison.Ordinal) && !string.Equals(mimeType, "image/remote", StringComparison.Ordinal);
}
