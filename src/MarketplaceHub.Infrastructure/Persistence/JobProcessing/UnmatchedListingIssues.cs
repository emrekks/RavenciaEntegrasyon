using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The "no panel product for this listing" warnings (PRODUCT_MAPPING_UNMATCHED) of listings the marketplace no longer has. The
// warnings do not close by age (owner, 25 Dec 2026); a whole catalog read that gives neither the product nor the variant a warning
// names shows there is nothing left to match. A listing that is still there keeps its warning, archived and draft ones too.
internal static class UnmatchedListingIssues
{
    // The product and variant ids of the catalog pages one run read. Whole: the pages are the scan's, from its first on without a
    // gap; a scan another attempt began has pages this run never saw, so it says nothing of a listing that is missing.
    internal sealed class Seen
    {
        private readonly HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        private int lastPage;
        private bool gap;

        public bool Whole => !gap && ids.Count > 0;

        public void AddPage(int pageNumber, IEnumerable<RemoteCatalogProduct> products)
        {
            // The same page read again (its answer could not be saved) is no gap.
            if (pageNumber != lastPage && pageNumber != lastPage + 1) gap = true;
            lastPage = pageNumber;
            foreach (var product in products)
            {
                ids.Add(CatalogImportService.Short(product.ExternalProductId, 256));
                foreach (var variant in product.Variants) ids.Add(CatalogImportService.Short(variant.ExternalVariantId, 256));
            }
        }

        public bool Contains(string listingId) => ids.Contains(listingId);
    }

    public static async Task<int> ResolveGoneAsync(AppDbContext db, Guid tenantId, Guid connectionId, Seen seen, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!seen.Whole) return 0;
        var prefix = $"{OrphanedOperationalIssues.Unmatched}{connectionId}:";
        var open = await db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Code == OrphanedOperationalIssues.MappingUnmatchedCode && x.Status != IssueStatus.Resolved && x.DedupeKey.StartsWith(prefix))
            .Select(x => new { x.Id, x.DedupeKey })
            .ToListAsync(cancellationToken);
        var gone = open.Where(issue => ListingId(issue.DedupeKey[prefix.Length..]) is { } listing && !seen.Contains(listing)).Select(issue => issue.Id).ToArray();
        if (gone.Length == 0) return 0;
        return await db.OperationalIssues
            .Where(x => x.TenantId == tenantId && gone.Contains(x.Id) && x.Status != IssueStatus.Resolved)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, IssueStatus.Resolved)
                .SetProperty(x => x.ResolutionKind, OperationalIssueKinds.ResolvedAuto)
                .SetProperty(x => x.ResolvedAt, now.ToUniversalTime()), cancellationToken);
    }

    // The marketplace id a key ends with; null when it ends with a panel variant (PttAvmProductMapping.UnmatchedKey).
    private static string? ListingId(string subject) =>
        subject.StartsWith("ptt:", StringComparison.Ordinal) ? subject["ptt:".Length..]
        : Guid.TryParseExact(subject, "N", out _) ? null
        : subject;
}
