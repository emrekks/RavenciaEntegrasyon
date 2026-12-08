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

    // How long an approval check whose every waiting product is in Hepsiburada's catalog process waits before reading the
    // trackingId again: half the time it has waited, between 30 minutes and 6 hours (a few reads a day). The answer does
    // not change meanwhile; a listing read or the check's 7-day deadline settles it (review of 2 Dec 2026, item 7).
    public static TimeSpan CatalogProcessRecheck(TimeSpan waited) => TimeSpan.FromMinutes(Math.Clamp(waited.TotalMinutes / 2, 30, 360));

    public static bool SaysInCatalogProcess(RemoteOperationLine line) =>
        new[] { line.ErrorCode }.Concat(line.Reasons ?? []).Any(text => text?.ToUpperInvariant().Contains(CatalogProcessMessage, StringComparison.Ordinal) == true);

    // A link (healthy, suspect, refused or unverified) of a product Hepsiburada holds in its catalog process waits for its
    // listing: the refusals it got meanwhile (ListingNotFound) said nothing about the code. A code no longer known
    // (NOT_FOUND) is left to the scans.
    public static bool MarkPending(MarketplaceVariantLink link, DateTimeOffset now)
    {
        if (link.HealthStatus is MarketplaceVariantLinkHealth.ListingPending or MarketplaceVariantLinkHealth.NotFound or MarketplaceVariantLinkHealth.Unlinked) return false;
        link.HealthStatus = MarketplaceVariantLinkHealth.ListingPending;
        link.HealthReason = MarketplaceVariantLinkHealth.ListingPendingReason;
        link.HealthChangedAt = now;
        link.BumpVersion();
        return true;
    }

    // Hepsiburada refused the product (or answered what the panel cannot read) while its link waited for the listing: the
    // wait ends as a refused code with the reason (left out of bulk sends, shown), never pending for ever.
    public static bool EndPending(MarketplaceVariantLink link, string? reason, DateTimeOffset now)
    {
        if (link.HealthStatus != MarketplaceVariantLinkHealth.ListingPending) return false;
        link.HealthStatus = MarketplaceVariantLinkHealth.Rejected;
        link.HealthReason = Truncate($"Hepsiburada onayı sonuçlanmadı: {reason ?? "ürün reddedildi"}");
        link.HealthChangedAt = now;
        link.BumpVersion();
        return true;
    }

    // How long a link may wait for its listing: the approval check's own window. A link still waiting after it becomes
    // SUSPECT with that reason (the nightly listing verification), so it is sent again and judged like any other.
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);
    public const string WindowExpiredReason = "Hepsiburada onay süresi (7 gün) içinde satış listesinde görülmedi.";

    private static string Truncate(string value) => value.Length <= 200 ? value : value[..200];
}
