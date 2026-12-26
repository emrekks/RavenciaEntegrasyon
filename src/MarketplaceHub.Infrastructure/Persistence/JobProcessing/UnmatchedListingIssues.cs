using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The warnings about a listing the marketplace no longer has: "no panel product for this listing" (PRODUCT_MAPPING_UNMATCHED), a
// product the import could not store (PRODUCT_IMPORT_FAILED) and a listing whose codes stand on several panel products
// (PRODUCT_BARCODE_CONFLICT). They do not close by age (owner, 25 Dec 2026; the last two since 26 Dec); a whole catalog read that gives neither the product nor the variant a warning
// names shows there is nothing left to match. A listing that is still there keeps its warning, archived and draft ones too.
internal static class UnmatchedListingIssues
{
    // How a code clash's sentence names its listing: "(ilan {id})".
    public const string ConflictListingStart = "(ilan ";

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
        var unmatched = $"{OrphanedOperationalIssues.Unmatched}{connectionId}:";
        var failed = $"{ImportFailedKeyPrefix}{connectionId}:";
        var conflict = $"product-sync-barcode-conflict:{connectionId}:";
        var open = await db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved
                && (x.Code == OrphanedOperationalIssues.MappingUnmatchedCode && x.DedupeKey.StartsWith(unmatched)
                    || x.Code == OrphanedOperationalIssues.ImportFailedCode && x.DedupeKey.StartsWith(failed)
                    || x.Code == OrphanedOperationalIssues.BarcodeConflictCode && x.DedupeKey.StartsWith(conflict)))
            .Select(x => new { x.Id, x.Code, x.DedupeKey, x.Summary })
            .ToListAsync(cancellationToken);
        var gone = open.Where(issue => ListingOf(issue.Code, issue.DedupeKey, issue.Summary) is { } listing && !seen.Contains(listing)).Select(issue => issue.Id).ToArray();
        if (gone.Length == 0) return 0;
        return await db.OperationalIssues
            .Where(x => x.TenantId == tenantId && gone.Contains(x.Id) && x.Status != IssueStatus.Resolved)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, IssueStatus.Resolved)
                .SetProperty(x => x.ResolutionKind, OperationalIssueKinds.ResolvedAuto)
                .SetProperty(x => x.ResolvedAt, now.ToUniversalTime()), cancellationToken);

        string? ListingOf(string code, string key, string summary) => code switch
        {
            OrphanedOperationalIssues.MappingUnmatchedCode => ListingId(key[unmatched.Length..]),
            OrphanedOperationalIssues.ImportFailedCode => key[failed.Length..] is var product && !product.StartsWith(NoIdSubject, StringComparison.Ordinal) ? product : null,
            _ => ConflictListing(summary)
        };
    }

    public const string ImportFailedKeyPrefix = "product-sync-import:";
    // The subject of a product that came without an id ("missing:{hash}"): no later read can be told to be the same product.
    public const string NoIdSubject = "missing:";

    // The listing a code clash names; null in a sentence from before 24 Nov 2026, which names none.
    private static string? ConflictListing(string summary)
    {
        var start = summary.LastIndexOf(ConflictListingStart, StringComparison.Ordinal);
        var end = start < 0 ? -1 : summary.LastIndexOf(')');
        return end > start + ConflictListingStart.Length ? CatalogImportService.Short(summary[(start + ConflictListingStart.Length)..end], 256) : null;
    }

    // The marketplace id a key ends with; null when it ends with a panel variant (PttAvmProductMapping.UnmatchedKey).
    private static string? ListingId(string subject) =>
        subject.StartsWith("ptt:", StringComparison.Ordinal) ? subject["ptt:".Length..]
        : Guid.TryParseExact(subject, "N", out _) ? null
        : subject;
}
