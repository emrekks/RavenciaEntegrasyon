using System.Globalization;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// The one rule that keeps a variant out of every price/stock send by what its link last read (owner, 20 and 21 Dec 2026). The event
// send, the 15-minute catch-up, the hourly and nightly checks, the full reconcile and the offer write model all build through the
// composer (StandardPriceInventoryBuild), which asks this for every row; a send from the panel ("Stok ve Fiyatı Gönder", a send for
// one variant included) leaves the row out with its reason (Note) instead of failing on it at the marketplace.
// - Every marketplace: a sale closure under which the marketplace refuses every price and stock write (SaleClosedPriceStock).
// - A marketplace that sends only confirmed links (PlatformProfile.SendsOnlyConfirmedLinks; Trendyol):
//   - no link row, one the owner removed (UNLINKED) or a code typed by hand that no catalog read has confirmed yet (UNVERIFIED;
//     a link an import or a read made is confirmed by its making): NotLinked, "Eşleşmedi";
//   - a link the marketplace no longer knows: broken by the scans (NOT_FOUND) or answered "not found" by a single-code lookup
//     since it was last seen: NotFound, "Bulunamadı (son görülme <gün>)". Never "deleted": the panel cannot tell why;
//   - a sale closure named in PlatformProfile.SaleReasonsNotSent (Trendyol: archived): "Satışa Kapalı".
//   A suspect link (one signal only), a closure for a stock of 0 and an unknown sale state still go.
// Nothing is written: a later catalog read that sees the listing (MarketplaceVariantLinkHealth.MarkSeen moves LastSeenAt past the
// lookup and clears NOT_FOUND) and names it on sale lets the next send carry it again. A link the owner removed comes back only by
// his own action, as before. Linked variants on sale are untouched, also those without a platform price record (they still go at
// the panel's prices).
public static class ListingSendHold
{
    // The note code of a send from the panel that had nothing else to carry for one of the reasons below (a blacklist keeps
    // SaleClosedPriceStock.Code).
    public const string Code = "PRICE_STOCK_LISTING_HELD";
    public const string NotLinked = "NOT_LINKED";
    public const string NotFound = "NOT_FOUND";

    // Why the variant's link keeps it out of a send; null: it goes. saleOpening: the send a "Satışa Aç" owes before it unarchives the
    // listing (PriceInventoryJobPayload.SaleOpening): the archive is what the owner opens, so it does not hold that send.
    public static string? Reason(string? platformCode, MarketplaceVariantLink? link, bool saleOpening = false)
    {
        if (link is not null && SaleClosedPriceStock.Refuses(platformCode, link.SaleState, link.SaleStateReason)) return link.SaleStateReason;
        if (PlatformProfile.TryOfIgnoreCase(platformCode) is not { SendsOnlyConfirmedLinks: true } profile) return null;
        if (link is null || link.HealthStatus is MarketplaceVariantLinkHealth.Unlinked or MarketplaceVariantLinkHealth.Unverified) return NotLinked;
        if (link.HealthStatus == MarketplaceVariantLinkHealth.NotFound || NotFoundSinceSeen(link)) return NotFound;
        return !saleOpening && ListingSaleState.IsOffSale(link.SaleState) && link.SaleStateReason is { Length: > 0 } reason && profile.SaleReasonsNotSent.Contains(reason, StringComparer.Ordinal)
            ? reason : null;
    }

    // A single-code lookup answered "not found" after the link was last seen.
    public static bool NotFoundSinceSeen(MarketplaceVariantLink link) =>
        link.LastLookupOutcome == MarketplaceListingLookupOutcome.NotFound && link.LastLookupAt is { } asked && (link.LastSeenAt is not { } seen || asked > seen);

    public static bool IsRefusal(string? platformCode, string reason) =>
        PlatformProfile.TryOfIgnoreCase(platformCode)?.SaleReasonsRefusingPriceStock.Contains(reason, StringComparer.Ordinal) == true;

    // The row code: a refusal keeps the blacklist's code.
    public static string RowCode(string? platformCode, string reason) => IsRefusal(platformCode, reason) ? SaleClosedPriceStock.Code : Code;

    // The state as the owner reads it: "Trendyol'da Eşleşmedi", "Trendyol'da Bulunamadı (son görülme 20.12.2026)",
    // "Trendyol'da Satışa Kapalı (arşivde)".
    public static string Label(string? platformCode, string reason, DateTimeOffset? lastSeenAt)
    {
        var on = On(platformCode);
        return reason switch
        {
            NotLinked => $"{on} Eşleşmedi",
            NotFound => $"{on} Bulunamadı (son görülme {(lastSeenAt is { } seen ? Day(seen) : "bilinmiyor")})",
            _ => $"{on} Satışa Kapalı ({ReasonText(reason)})"
        };
    }

    // One row of a send from the panel: a refusal keeps its own words (SaleClosedPriceStock.Note).
    public static string Note(string? platformCode, string reason, DateTimeOffset? lastSeenAt) =>
        IsRefusal(platformCode, reason) ? SaleClosedPriceStock.Note(platformCode, reason) : $"{Label(platformCode, reason, lastSeenAt)}; fiyat ve stok gönderilmez.";

    // A send that carried nothing else: which variants it left out and why, by state. Only refusals: the blacklist's own words.
    public static string SkippedNote(string? platformCode, IReadOnlyCollection<(string Sku, string Reason, DateTimeOffset? LastSeenAt)> held)
    {
        if (held.All(x => IsRefusal(platformCode, x.Reason))) return SaleClosedPriceStock.SkippedNote(platformCode, [.. held.Select(x => x.Sku)]);
        var groups = held.GroupBy(x => IsRefusal(platformCode, x.Reason) ? $"{On(platformCode)} Kara Listede" : x.Reason == NotFound ? $"{On(platformCode)} Bulunamadı" : Label(platformCode, x.Reason, null))
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Key}: {Codes([.. group.Select(x => x.Sku)], 20)}");
        return $"Fiyat ve stok gönderilmedi. {string.Join(". ", groups)}.";
    }

    private static string On(string? platformCode)
    {
        var name = PlatformProfile.TryOfIgnoreCase(platformCode)?.DisplayName ?? "Pazaryeri";
        // Turkish locative after the last sound: n11'de, PTT AVM'de, Trendyol'da, Hepsiburada'da, Shopify'da, Pazarama'da.
        return name.EndsWith("11", StringComparison.Ordinal) || name.EndsWith("AVM", StringComparison.Ordinal) ? $"{name}'de" : $"{name}'da";
    }

    private static string Day(DateTimeOffset value) => value.ToOffset(TurkeyClock.Offset).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

    private static string ReasonText(string reason) => reason switch
    {
        ListingSaleState.Archived => "arşivde",
        ListingSaleState.Blacklisted => "kara liste",
        ListingSaleState.Locked => "kilitli",
        _ => "satışa kapalı"
    };

    private static string Codes(IReadOnlyCollection<string> codes, int shown)
    {
        var distinct = codes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return string.Join(", ", distinct.Take(shown)) + (distinct.Count > shown ? $" ve {TurkishNumber.Count(distinct.Count - shown)} ürün daha" : "");
    }
}
