using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// An import that would bring more new products than the workspace may hold starts none of them (tenant plan 5.1): half an import leaves the
// stock of the other half unseen. Asked once, when the catalog is read and nothing is written yet; an import that began is never stopped.
internal static class ProductImportLimit
{
    public static async Task RefuseAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid importJobId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (db.Quotas is not { } quotas || await quotas.LimitsAsync(db, tenantId, cancellationToken) is not { } limits) return;
        if (await db.ProductImportSessions.AsNoTracking().Where(x => x.TenantId == tenantId && x.JobId == importJobId).Select(x => x.Phase).SingleAsync(cancellationToken) == "FINALIZING") return;
        var staged = db.ProductImportStagingRecords.AsNoTracking().Where(x => x.TenantId == tenantId && x.JobId == importJobId && x.State == "STAGED");
        var read = await staged.Select(x => x.ExternalProductId).Distinct().CountAsync(cancellationToken);
        if (await TenantQuotas.UsedAsync(db, tenantId, TenantQuotaKind.Products, now, cancellationToken) + read <= limits.Products) return;
        var added = await NewProductsAsync(db, tenantId, connectionId, staged, cancellationToken);
        if (await TenantQuotas.RefusalAsync(db, tenantId, TenantQuotaKind.Products, added, cancellationToken) is not { } full) return;
        // What was read goes with the refusal: a retry reads the catalog afresh, and nothing else would ever clear it.
        await db.ProductImportStagingRecords.Where(x => x.TenantId == tenantId && x.JobId == importJobId).ExecuteDeleteAsync(cancellationToken);
        await db.ProductImportSessions.Where(x => x.TenantId == tenantId && x.JobId == importJobId).ExecuteDeleteAsync(cancellationToken);
        throw new JobProcessingException(JobExecutionResult.Blocked(TenantQuotas.ReachedCode, $"{full} Hiçbir ürün aktarılmadı."));
    }

    // The products read that no card of the panel holds: by their own link, by a variant's link, or by a stock code or barcode, the way the
    // import itself finds a card (CatalogProductsOwningVariants). A marketplace may answer with one row a size (n11, Pazarama): the import
    // merges the rows of a product, so one size the panel holds is enough. The codes are read once, not product by product.
    private static async Task<int> NewProductsAsync(AppDbContext db, Guid tenantId, Guid connectionId, IQueryable<ProductImportStagingRecord> staged, CancellationToken cancellationToken)
    {
        var held = (await db.MarketplaceProductLinks.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId)
            .Select(x => x.ExternalId).ToListAsync(cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var variants = (await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId)
            .Select(x => x.ExternalId).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        var codes = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.SkuNormalized, x.BarcodeNormalized }).ToListAsync(cancellationToken);
        var skus = codes.Select(x => x.SkuNormalized).ToHashSet(StringComparer.Ordinal);
        var barcodes = codes.Select(x => x.BarcodeNormalized).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var row in staged.Select(x => new { x.ExternalProductId, x.SnapshotJson }).AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (held.Contains(row.ExternalProductId) || JsonSerializer.Deserialize<RemoteCatalogProduct>(row.SnapshotJson) is not { } snapshot) continue;
            if (!snapshot.Variants.Any(InPanel)) added.Add(row.ExternalProductId);
            else if (held.Add(row.ExternalProductId)) added.Remove(row.ExternalProductId);
        }
        return added.Count;

        bool InPanel(RemoteCatalogVariant variant) => variants.Contains(CatalogAttributeService.Short(variant.ExternalVariantId, 256))
            || CatalogKeyNormalizer.LookupKeys(string.IsNullOrWhiteSpace(variant.Sku) ? variant.Barcode ?? variant.ExternalVariantId : variant.Sku).Any(skus.Contains)
            || CatalogKeyNormalizer.LookupKeys(variant.Barcode).Any(barcodes.Contains);
    }
}
