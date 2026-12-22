using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// Which price/stock send-log rows are the marketplace's own refusal of that very row, and when a later one repeats it (review
// of 22 Dec 2026). An allow-list on purpose: a row counts only when its answer names one of the two refusals seen on live, the
// product or code unknown ("… barkod ile ürün bulunamadı", ListingNotFound) or the product closed for sale ("Satışa kapatılan
// ürünlerin fiyat stoğu güncellenemez."). Everything else is not one and keeps being sent and counted as before: a refused
// Trendyol price (its stock goes on without the price), a row never sent, a cut write, a failed upload, a request refused as a
// whole, Trendyol's 15-minute repeat refusal, an unknown result, and any answer not listed here.
public static class RefusedSendPolicy
{
    // How far back the last send of a row is looked for: the longest schedule (weekly) and a day.
    public static readonly TimeSpan RepeatLookback = TimeSpan.FromDays(8);

    // How long a refused value is held (RefusedBefore): the send log is read back this far.
    public static readonly TimeSpan HoldFor = HourlyReconcilePolicy.UnresolvedLookback;

    public sealed record Row(string Result, string? ErrorCode, string? ErrorMessage, string Barcode, decimal? Quantity, decimal? SalePrice, decimal? ListPrice);

    public static bool IsExplicit(string result, string? errorCode, string? errorMessage) =>
        result == PriceStockSendResults.Rejected
        && (MarketplaceVariantLinkHealth.MeansUnknownCode(errorCode, null) || MarketplaceVariantLinkHealth.MeansUnknownCode(null, errorMessage)
            // Judged by the marketplace's code alone: the panel's own message of a refused price quotes these words too.
            || errorCode?.Contains("atışa kapat", StringComparison.OrdinalIgnoreCase) == true);

    // The same row refused again: the same code and values, the same refusal. It says nothing new of the marketplace.
    public static bool Repeats(Row refused, Row? before) =>
        before is not null && IsExplicit(refused.Result, refused.ErrorCode, refused.ErrorMessage) && IsExplicit(before.Result, before.ErrorCode, before.ErrorMessage)
        && refused.Barcode == before.Barcode && refused.ErrorCode == before.ErrorCode
        && refused.Quantity == before.Quantity && refused.SalePrice == before.SalePrice && refused.ListPrice == before.ListPrice;

    // Whether sending the row now would repeat the refused request: every field that differs on the marketplace was carried by
    // it, and nothing it carried has changed on the panel since. A field it left out is not "the same".
    public static bool SameValues(Row refused, bool stockDiff, bool priceDiff, decimal? panelStock, decimal? panelSale, decimal? panelList)
    {
        var stockCarried = refused.Quantity is not null;
        var priceCarried = refused.SalePrice is not null;
        if (stockDiff && !stockCarried || priceDiff && !priceCarried) return false;
        return (!stockCarried || Same(MarketplaceComparisonFields.Stock, refused.Quantity, panelStock))
            && (!priceCarried || Same(MarketplaceComparisonFields.SalePrice, refused.SalePrice, panelSale) && Same(MarketplaceComparisonFields.ListPrice, refused.ListPrice, panelList));
    }

    // The hold of the hourly and the scheduled deep check: the variant's last send (within HoldFor) went with a full check, was
    // refused by the marketplace itself, and sending now would repeat it. How the run of that send ended does not matter. The
    // callers never hold a send that lowers the stock (HourlyReconcilePolicy.LowersStock).
    public static bool RefusedBefore(string trigger, Row last, bool stockDiff, bool priceDiff, decimal? panelStock, decimal? panelSale, decimal? panelList) =>
        trigger == PriceStockSendTriggers.FullReconcile && IsExplicit(last.Result, last.ErrorCode, last.ErrorMessage)
        && SameValues(last, stockDiff, priceDiff, panelStock, panelSale, panelList);

    private static bool Same(string field, decimal? sent, decimal? panel) => sent is { } s && panel is { } p && NightlyVerifyPolicy.Equal(field, s, p);
}
