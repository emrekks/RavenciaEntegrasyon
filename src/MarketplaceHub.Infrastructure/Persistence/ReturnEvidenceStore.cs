using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// İadeler › the evidence file of a return (ARC-004): the bytes the endpoint already checked (size, real type) become one
// RETURN_EVIDENCE file of the tenant. The same bytes uploaded again are the same record, not a second file. Only the
// given tenant's records are looked at and written.
// The package's file space never refuses evidence (TenantQuotas). Two limits hold a new file instead: the evidence of the
// last 24 hours that belongs to no return decision yet is limited per firm (a file not attached by then goes with the
// leftover sweep, FileAssetReferences.OrphanAge), and a last part of the disk stays free.
public sealed class ReturnEvidenceStore(AppDbContext db, IPrivateFileStorage storage, TimeProvider timeProvider, ProductMediaArchiveStore files)
{
    public const long MaxUnattachedBytes = 1024L * 1024 * 1024;
    public const long MinFreeBytes = 5L * 1024 * 1024 * 1024;

    // Free space on the disk of the private files (the picture archive lies on the same volume); null when it cannot be
    // read, which refuses nothing. Tests replace it.
    internal Func<long?> FreeBytes { get; init; } = () => files.AvailableBytes();

    private async Task<ServiceError?> RefusalAsync(Guid tenantId, long adds, CancellationToken cancellationToken)
    {
        if (FreeBytes() is { } free && free - adds < MinFreeBytes)
            return new("EVIDENCE_STORAGE_LOW", "Sunucuda dosya alanı azaldığı için iade kanıtı şu anda kaydedilemiyor. Daha sonra yeniden deneyin; sürerse yazılımın yöneticisiyle görüşün.", 409);
        var since = timeProvider.GetUtcNow() - FileAssetReferences.OrphanAge;
        var waiting = await db.FileAssets.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Classification == "RETURN_EVIDENCE" && x.Status != FileAssetReferences.DeletedStatus && x.CreatedAt >= since
                && !db.ReturnEvidence.Any(evidence => evidence.TenantId == tenantId && evidence.FileAssetId == x.Id))
            .SumAsync(x => x.SizeBytes, cancellationToken);
        return waiting + adds <= MaxUnattachedBytes ? null
            : new("EVIDENCE_UNATTACHED_LIMIT", "Son 24 saatte yüklenip hiçbir iade kararıyla gönderilmeyen kanıtlar 1 GB sınırına ulaştı. Yüklediğiniz kanıtları iade kararıyla gönderin ya da 24 saat sonra yeniden deneyin.", 409);
    }

    public async Task<ServiceResult<FileAsset>> SaveAsync(Guid tenantId, byte[] bytes, string mimeType, string hash, string? originalNameSafe, long maximumBytes, CancellationToken cancellationToken)
    {
        // Two uploads of the same bytes at the same moment may both have been stored; the oldest record is the file from then on.
        var asset = await db.FileAssets.Where(x => x.TenantId == tenantId && x.Classification == "RETURN_EVIDENCE" && x.Sha256 == hash && x.ArchivedAt == null && x.Status == "ACTIVE")
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        if (asset is null)
        {
            if (await RefusalAsync(tenantId, bytes.LongLength, cancellationToken) is { } refusal) return new(null, refusal);
            var id = Guid.CreateVersion7();
            var extension = mimeType switch { "application/pdf" => ".pdf", "image/jpeg" => ".jpg", _ => ".png" };
            await using var buffer = new MemoryStream(bytes);
            // The file gets its final name only after its row is saved (disposing it uncommitted removes it).
            await using var staged = await storage.StageAsync(tenantId, $"{id:N}{extension}", mimeType, buffer, maximumBytes, cancellationToken);
            asset = new FileAsset
            {
                Id = id,
                TenantId = tenantId,
                Classification = "RETURN_EVIDENCE",
                RelativePath = staged.RelativePath,
                OriginalNameSafe = originalNameSafe,
                MimeType = mimeType,
                SizeBytes = bytes.LongLength,
                Sha256 = hash,
                Status = "ACTIVE",
                CreatedAt = timeProvider.GetUtcNow()
            };
            db.FileAssets.Add(asset);
            await db.SaveChangesAsync(cancellationToken);
            staged.Commit();
        }

        return ServiceResult<FileAsset>.Ok(asset);
    }
}
