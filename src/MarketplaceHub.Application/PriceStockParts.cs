namespace MarketplaceHub.Application;

// "Platformlarda Güncelle" with the price alone (review of 18 Dec 2026, F3). Only a marketplace whose adapter sends a price
// line without its stock (PlatformProfile.TakesPriceWithoutStock: Trendyol) gets the price alone; everywhere else the panel
// stock goes with the price. Hepsiburada: the adapter writes price and stock through inventory-uploads, whose model requires
// availableStock beside price (offline hepsiburada-api-son.md :3805, :6380-6384), so a price-only line there would be
// refused; Hepsiburada's own price-only endpoint (price-uploads) is not used by the adapter.
public static class PriceStockParts
{
    // Whether the stock goes: when it was picked, or with a picked price on a marketplace that takes no price alone.
    public static bool Stock(string platformCode, bool price, bool stock) => stock || price && !StockResendPolicy.TakesPriceAlone(platformCode);
}
