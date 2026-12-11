using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;

namespace MarketplaceHub.Infrastructure.Persistence;

// The quantity the stock send would put on a marketplace now, by the same rules its composer uses
// (PriceInventoryComposer and the platform composers): the MAIN location's available stock less the offer's safety
// stock, never below 0, whole units, and the platform's cap (Trendyol 20,000, PTT AVM's maximum). The marketplace
// comparison compares the marketplace's number with this, so a difference means "a send would change it", never a rounding.
public static class PanelStockExpectation
{
    public static decimal Quantity(string platformCode, decimal available, decimal safetyStock) => platformCode switch
    {
        PlatformCodes.Trendyol => TrendyolStockRules.Quantity(InventoryProjection.ChannelPublishable(available, safetyStock)),
        PlatformCodes.N11 => N11PriceInventoryRules.Quantity(available - safetyStock),
        PlatformCodes.Pazarama => PazaramaPriceInventoryRules.Quantity(available - safetyStock),
        PlatformCodes.PttAvm => PttAvmPriceInventoryRules.Quantity(available - safetyStock),
        // Hepsiburada and Shopify go through the standard composer: decimal.Floor of the publishable quantity.
        _ => decimal.Floor(InventoryProjection.ChannelPublishable(available, safetyStock))
    };
}
