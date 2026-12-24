using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// L20-03: which failure of a model a retry answers. A model's PRODUCT_IMPORT_FAILED issues stay open while it keeps failing and open
// anew when it fails after it was stored, so the last opening names the failure: the same one is never tried twice, a new one is.
internal static class ProductImportFailureStart
{
    public static async Task<string> OfAsync(AppDbContext db, Guid tenantId, Guid connectionId, IEnumerable<string> failedSnapshots, string lookupKey, CancellationToken cancellationToken)
    {
        var keys = failedSnapshots.Select(ProductImportRetryPolicy.Read)
            .Where(snapshot => string.Equals(snapshot?.ProductMainId?.Trim(), lookupKey, StringComparison.Ordinal))
            .Select(snapshot => $"product-sync-import:{connectionId}:{CatalogAttributeService.Short(snapshot!.ExternalProductId, 256)}")
            .Distinct(StringComparer.Ordinal).ToArray();
        var opened = await db.OperationalIssues.AsNoTracking()
            .Where(issue => issue.TenantId == tenantId && keys.Contains(issue.DedupeKey) && issue.Status != IssueStatus.Resolved)
            .Select(issue => new { At = issue.ReopenedAt ?? issue.FirstSeenAt, issue.OpenCount })
            .ToListAsync(cancellationToken);
        var last = opened.OrderByDescending(issue => issue.At).ThenByDescending(issue => issue.OpenCount).FirstOrDefault();
        return last is null ? "0" : $"{last.At.ToUnixTimeMilliseconds()}-{last.OpenCount}";
    }
}
