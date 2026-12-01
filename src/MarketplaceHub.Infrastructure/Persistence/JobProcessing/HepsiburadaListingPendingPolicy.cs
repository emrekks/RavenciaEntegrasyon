using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// A Hepsiburada product Hepsiburada has matched or holds in its catalog process, whose listing the listing service has
// not shown yet (MarketplaceVariantLinkHealth.ListingPending): no price or stock goes to it until a listing read sees it.
internal static class HepsiburadaListingPendingPolicy
{
    // Hepsiburada's documented answer for a product in matched or catalog progress status (Katalog Sürecinde, Ön Katalog
    // Eşleşen: "Can not update product in matched or in catalog progress status", hepsiburada-api-son.md :634-643).
    private const string CatalogProcessMessage = "CAN NOT UPDATE PRODUCT IN MATCHED OR IN CATALOG PROGRESS STATUS";

    public static bool SaysInCatalogProcess(RemoteOperationLine line) =>
        new[] { line.ErrorCode }.Concat(line.Reasons ?? []).Any(text => text?.ToUpperInvariant().Contains(CatalogProcessMessage, StringComparison.Ordinal) == true);

    // A link (healthy, suspect, refused or unverified) of a product Hepsiburada holds in its catalog process waits for its
    // listing: the refusals it got meanwhile (ListingNotFound) said nothing about the code. A code no longer known
    // (NOT_FOUND) is left to the scans.
    public static bool MarkPending(MarketplaceVariantLink link, DateTimeOffset now)
    {
        if (link.HealthStatus is MarketplaceVariantLinkHealth.ListingPending or MarketplaceVariantLinkHealth.NotFound) return false;
        link.HealthStatus = MarketplaceVariantLinkHealth.ListingPending;
        link.HealthReason = MarketplaceVariantLinkHealth.ListingPendingReason;
        link.HealthChangedAt = now;
        link.Version++;
        return true;
    }
}
