using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// A listing the marketplace closed for a reason under which it refuses every price and stock write (PlatformProfile.
// SaleReasonsRefusingPriceStock; Trendyol: blacklisted). Owner, 20 Dec 2026: no send carries it while its link reads so: the event
// send, the 15-minute catch-up, the nightly and hourly checks and the offer write model all build through the composer, which leaves
// it out; a send from the panel ("Stok ve Fiyatı Gönder") leaves it out row by row and says why. Only the marketplace's own word
// counts: a link never read, or read without a reason, is unknown and still goes; a stock-zero listing still goes (an archived
// Trendyol listing, a not-found or an unconfirmed link is held by ListingSendHold, which asks this rule first).
// Nothing is written to the offer or its marks, so once a read no longer names the closure the next send (the nightly check's
// difference at the latest) carries the listing again.
public static class SaleClosedPriceStock
{
    // The note code of a send from the panel that had nothing else to carry, and of a failed send this rule closes
    // (PriceInventoryJobSupersession).
    public const string Code = "PRICE_STOCK_SALE_CLOSED";

    public static bool Refuses(string? platformCode, string? saleState, string? saleStateReason) =>
        ListingSaleState.IsOffSale(saleState) && saleStateReason is { Length: > 0 } reason
            && PlatformProfile.TryOfIgnoreCase(platformCode)?.SaleReasonsRefusingPriceStock.Contains(reason, StringComparer.Ordinal) == true;

    // The reason as the owner reads it: "Trendyol bu ürünü satışa kapattı (kara liste); güncellenemez."
    public static string Note(string? platformCode, string? saleStateReason = ListingSaleState.Blacklisted) =>
        $"{PlatformProfile.TryOfIgnoreCase(platformCode)?.DisplayName ?? "Pazaryeri"} bu ürünü satışa kapattı ({ReasonText(saleStateReason)}); güncellenemez.";

    // A send that carried nothing else: which variants it left out and why.
    public static string SkippedNote(string? platformCode, IReadOnlyCollection<string> skus) =>
        $"{Note(platformCode)} Fiyat ve stok gönderilmedi: {Codes(skus, 20)}.";

    // Several listings at once: "Trendyol şu ürünleri satışa kapattı (kara liste); fiyat ve stokları güncellenemez: A, B."
    public static string ListNote(string? platformCode, IReadOnlyCollection<string> codes, string? saleStateReason = ListingSaleState.Blacklisted) =>
        $"{PlatformProfile.TryOfIgnoreCase(platformCode)?.DisplayName ?? "Pazaryeri"} şu ürünleri satışa kapattı ({ReasonText(saleStateReason)}); fiyat ve stokları güncellenemez: {Codes(codes, 10)}.";

    private static string Codes(IReadOnlyCollection<string> codes, int shown)
    {
        var distinct = codes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return string.Join(", ", distinct.Take(shown)) + (distinct.Count > shown ? $" ve {TurkishNumber.Count(distinct.Count - shown)} ürün daha" : "");
    }

    private static string ReasonText(string? reason) => reason switch
    {
        ListingSaleState.Blacklisted => "kara liste",
        ListingSaleState.Locked => "kilitli",
        _ => "satışa kapalı"
    };
}
