using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// İadeler › the evidence file of a return (ARC-004): the bytes the endpoint already checked (size, real type) become one
// RETURN_EVIDENCE file of the tenant. The same bytes uploaded again are the same record, not a second file. Only the
// given tenant's records are looked at and written.
public sealed class ReturnEvidenceStore(AppDbContext db, IPrivateFileStorage storage, TimeProvider timeProvider)
{
    public async Task<FileAsset> SaveAsync(Guid tenantId, byte[] bytes, string mimeType, string hash, string? originalNameSafe, long maximumBytes, CancellationToken cancellationToken)
    {
        // Two uploads of the same bytes at the same moment may both have been stored; the oldest record is the file from then on.
        var asset = await db.FileAssets.Where(x => x.TenantId == tenantId && x.Classification == "RETURN_EVIDENCE" && x.Sha256 == hash && x.ArchivedAt == null && x.Status == "ACTIVE")
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        if (asset is null)
        {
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

        return asset;
    }
}
