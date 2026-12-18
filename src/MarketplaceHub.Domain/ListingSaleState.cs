using System.Linq.Expressions;

namespace MarketplaceHub.Domain;

// One rule for every marketplace: a listing that is approved and listed may still be closed to sale there (Trendyol
// onSale=false, Hepsiburada isSalable=false, n11 saleStatus other than On_Sale, Pazarama productStatus 10, PTT AVM
// Aktif=false, Shopify DRAFT/ARCHIVED). The sale state sits next to the publication state and never changes it, so the
// price/stock sends that check the publication state are not affected. Unknown (null) is never inferred.
public static class ListingSaleState
{
    public const string OnSale = "ON_SALE";
    public const string OffSale = "OFF_SALE";

    // Why the marketplace says it is closed, when its answer names it. StockZero means the same answer showed no stock
    // (Hepsiburada's StockIsLessThanOrEqualToZero, n11 Out_Of_Stock, a Trendyol variant with quantity 0).
    public const string StockZero = "STOCK_ZERO";
    public const string PriceZero = "PRICE_ZERO";
    public const string BySeller = "BY_SELLER";
    public const string Suspended = "SUSPENDED";
    public const string Locked = "LOCKED";
    public const string Frozen = "FROZEN";
    public const string Blacklisted = "BLACKLISTED";
    public const string Archived = "ARCHIVED";
    public const string Draft = "DRAFT";
    public const string BeforeSale = "BEFORE_SALE";
    // Not a closing: the reason kept beside no state where the marketplace's own status names the product active and says nothing
    // of a sale (Shopify ACTIVE: RemoteCatalogVariant.ListedActive). Only the sale-status switch reads it (SaleStatusPlatform.ShowsRequest).
    public const string ListedActive = "LISTED_ACTIVE";

    public static string? From(bool? onSale) => onSale switch { true => OnSale, false => OffSale, null => null };

    public static bool IsOffSale(string? state) => state == OffSale;

    // Closed for a reason other than zero stock (or for a reason the marketplace does not name): what the products
    // list's "Satışa Kapalı" filter finds. A listing closed only because its stock is 0 is found by the stock filter.
    // KATALOG-10: written once as an expression; the products filter runs it in the database, the views compile it.
    public static readonly Expression<Func<string?, string?, bool>> ClosedBeyondStockRule = (state, reason) => state == OffSale && reason != StockZero;
    private static readonly Func<string?, string?, bool> ClosedBeyondStockCompiled = ClosedBeyondStockRule.Compile();
    public static bool ClosedBeyondStock(string? state, string? reason) => ClosedBeyondStockCompiled(state, reason);

    // The closures beyond a stock of 0 by their named reason (owner, 6 Nov 2026: a variant closed only for a stock of 0
    // reads as on sale on every screen). A closure without a named reason is left out; callers count it as the rest.
    public static IReadOnlyDictionary<string, int> ClosedBeyondStockReasonCounts(IEnumerable<(string? State, string? Reason)> links) =>
        links.Where(link => ClosedBeyondStock(link.State, link.Reason) && !string.IsNullOrWhiteSpace(link.Reason))
            .GroupBy(link => link.Reason!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
}
