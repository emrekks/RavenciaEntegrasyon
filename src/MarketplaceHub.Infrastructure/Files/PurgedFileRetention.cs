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
// not delete keeps its row for a later pass, behind the other waiting files.
public static class PurgedFileRetention
{
    public const string DeletedStatus = "DELETED";
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    // Short grace so a reset still being committed or read is not raced.
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(15);
    private const int BatchSize = 200;
    private const int RowBatchSize = 5000;

    // Purged: files gone with their row closed. Failed: files the disk would not delete; their rows stay.
    public sealed record Result(int Purged, int Failed);

    public static async Task<Result> SweepAsync(AppDbContext db, IPrivateFileStorage storage, ILogger logger, DateTimeOffset now, CancellationToken cancellationToken, ProductMediaRenditions? renditions = null)
    {
        var cutoff = now - Grace;
        var assets = await db.FileAssets.AcrossTenants("FileAsset@PurgedFileRetention.SweepAsync")
            .Where(x => (x.Status == OperationalDataMaintenanceService.PurgePendingStatus || x.Status == PanelFactoryResetService.FileDropStatus) && x.ArchivedAt != null && x.ArchivedAt <= cutoff)
            .OrderBy(x => x.ArchivedAt).Take(BatchSize).ToListAsync(cancellationToken);
        var reclaimed = await ReclaimReferencedAsync(db, assets.Where(x => x.Status == OperationalDataMaintenanceService.PurgePendingStatus).Select(x => x.Id).ToArray(), cancellationToken);
        var purged = 0;
        var failed = 0;
        foreach (var asset in assets)
        {
            if (reclaimed.Contains(asset.Id)) continue;
            var refusal = HasFile(asset.Classification, asset.MimeType) ? await DeleteFilesAsync(storage, renditions, asset, cancellationToken) : null;
            if (refusal is PrivateFileBoundaryException)
                // A path outside the tenant's folder is never deleted; the row is closed so it is not retried, and not counted.
                logger.LogWarning(refusal, "Purged file {AssetId} of tenant {TenantId} names a path outside its folder; nothing was deleted and its row is closed.", asset.Id, asset.TenantId);
            else if (refusal is not null)
            {
                logger.LogWarning(refusal, "Purged file {AssetId} of tenant {TenantId} could not be deleted; its row stays for a later pass.", asset.Id, asset.TenantId);
                failed++;
                // To the back of the queue: files that keep failing never fill the batch and hold the others back.
                asset.ArchivedAt = now;
                await db.SaveChangesAsync(CancellationToken.None);
                continue;
            }
            if (asset.Status == PanelFactoryResetService.FileDropStatus) db.FileAssets.Remove(asset);
            else asset.Status = DeletedStatus;
            // The file is gone: its row follows at once, a shutdown included.
            await db.SaveChangesAsync(CancellationToken.None);
            if (refusal is null) purged++;
        }
        await RemoveDeletedRowsAsync(db, cancellationToken);
        return new Result(purged, failed);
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
