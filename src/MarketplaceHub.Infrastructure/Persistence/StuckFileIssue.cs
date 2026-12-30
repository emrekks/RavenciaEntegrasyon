using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The problem record of files that should be gone and that the disk has refused to delete for more than three days (22 Dec
// 2026): one per tenant, for the purge (PurgedFileRetention) and the picture archive's orphans together. It opens only for a
// refusal a pass has just met, never for files merely waiting their turn, and closes once neither has an old one left.
internal static class StuckFileIssue
{
    public static readonly TimeSpan Age = TimeSpan.FromDays(3);
    public const string Code = "STORED_FILE_DELETE_STUCK";
    public const string Key = "stored-files:delete-stuck";
    public const string Summary = "Silinmesi gereken dosyalar 3 günden uzun süredir sunucu diskinden silinemiyor. "
        + "Teknik desteğe sunucudaki dosya klasörünün izinlerini ve diski kontrol ettirin; dosyalar silinince bu kayıt kendiliğinden kapanır.";

    // refused: per tenant, since when the longest waiting file this pass could not delete has been waiting.
    public static async Task ReviewAsync(AppDbContext db, IReadOnlyDictionary<Guid, DateTimeOffset> refused, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var limit = now - Age;
        var recorder = new IssueRecorder(db);
        var stuck = refused.Where(item => item.Value < limit).Select(item => item.Key).ToHashSet();
        var summary = stuck.Count == 0 ? Summary : PlatformContact.After(Summary, await PlatformContact.TextAsync(db, cancellationToken));
        foreach (var tenantId in stuck)
        {
            using var part = db.ServeTenant(tenantId);
            await recorder.RecordAsync(tenantId, Key, Code, summary, now, cancellationToken);
        }

        var open = await db.OperationalIssues.AcrossTenants("OperationalIssue@StuckFileIssue.ReviewAsync").AsNoTracking()
            .Where(issue => issue.TenantId != null && issue.Code == Code && issue.Status != IssueStatus.Resolved)
            .Select(issue => issue.TenantId!.Value).ToListAsync(cancellationToken);
        foreach (var tenantId in open.Where(tenantId => !stuck.Contains(tenantId)))
        {
            // A pass reads a bounded number of files, so what it did not meet is asked of the rows.
            var waiting = await db.FileAssets.AcrossTenants("FileAsset@StuckFileIssue.ReviewAsync").AnyAsync(x => x.TenantId == tenantId && x.ArchivedAt < limit
                    && (x.Status == OperationalDataMaintenanceService.PurgePendingStatus || x.Status == PanelFactoryResetService.FileDropStatus), cancellationToken)
                || await db.FileAssetArchives.AcrossTenants("FileAssetArchive@StuckFileIssue.ReviewAsync").AnyAsync(x => x.TenantId == tenantId
                    && x.FailureReason == ProductMediaArchiveService.DeleteRefused && x.UpdatedAt < limit, cancellationToken);
            if (waiting) continue;
            using var part = db.ServeTenant(tenantId);
            await recorder.ResolveAsync(tenantId, Key, now, cancellationToken, IssueResolveStamps.ResolvedAt | IssueResolveStamps.LastSeenAt);
        }
        await db.SaveChangesAsync(cancellationToken);
    }
}
