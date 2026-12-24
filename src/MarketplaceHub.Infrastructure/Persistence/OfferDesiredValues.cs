using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;

namespace MarketplaceHub.Infrastructure.Persistence;

// The values a price/stock send of an offer carries now, per platform: the one source of the desired values (offer write
// model, plan of 5 Dec 2026, phase F0). PriceInventoryComposer takes its quantities and prices from here, so the model's
// desired value and the request can never part; what the composer adds on top (marks, holds, first prices, the loop
// shield, settle without a request) is its decision, not the value.
// - Quantity: the MAIN location's available stock less the offer's safety stock, never below 0, whole units, with the
//   platform's cap (Trendyol 20,000, n11 999,999, PTT AVM's maximum).
// - Price: the price in force (PanelPriceOfferPolicy.InForce: Özel Fiyat, else the variant's or card's saved panel price,
//   else the offer's own), each platform's outbound VAT and rounding. Without a price in force: PriceKnown false and the
//   prices the line carries anyway (left out of the request).
// - PriceHash: the value of the price alone (rounded prices, currency, the VAT rate on PTT AVM's offer row), never its price version, so a
//   new version with the same value is the same desired price.
internal readonly record struct OfferDesired(string StockMode, decimal Quantity, decimal ListPrice, decimal SalePrice, bool PriceKnown, decimal? VatRate, string StockStamp, string PriceStamp)
{
    // The rate the price is marked with: the offer row's, as LastPriceHash. A KDV change on the model alone is no new price to
    // send; the new rate goes with the next send of the line (VatRate).
    public decimal? MarkVatRate { get; init; }
    public OfferLaneValue? PriceValue => PriceKnown ? OfferLaneValue.Price(SalePrice, ListPrice) : null;
    public string StockHash => Quantity.ToString("0.####", CultureInfo.InvariantCulture);
    public string? PriceHash => PriceKnown ? OfferDesiredValues.PriceValueHash(SalePrice, ListPrice, MarkVatRate) : null;
}

internal static class OfferDesiredValues
{
    // Trendyol, Hepsiburada and Shopify (the standard build). fulfilledByMarketplace: Hepsiburada keeps the listing's stock.
    public static OfferDesired Standard(string platformCode, ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards, InventoryItem inventory, bool? fulfilledByMarketplace)
    {
        var storedSale = PriceInventoryComposer.OutboundSalePrice(offer);
        var storedList = PriceInventoryComposer.OutboundListPrice(offer);
        var (list, sale, known) = PriceInventoryComposer.OutboundInForce(platformCode, offer, variant, cards, storedList, storedSale);
        var isTrendyol = string.Equals(platformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase);
        var publishable = Math.Max(0, inventory.Available - offer.SafetyStock);
        // C10: Trendyol stock is capped at 20,000; the capped quantity is what the payload (and its hash) carries.
        var quantity = isTrendyol ? TrendyolStockRules.Quantity(publishable) : decimal.Floor(publishable);
        var mode = PriceInventoryComposer.StandardOfferRefused(platformCode, offer, variant, cards) ? OfferLaneModes.Blocked
            : string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase) && fulfilledByMarketplace == true ? OfferLaneModes.NotApplicableDepot
            : OfferLaneModes.Send;
        return new(mode, quantity, list, sale, known, null, StockStamp(offer, inventory), PriceStamp(offer, variant, cards));
    }

    // n11: two-decimal prices with listPrice >= salePrice; n11depom keeps the stock of a SKU it stores.
    public static OfferDesired N11(ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards, InventoryItem inventory, bool depot)
    {
        var inForce = PriceInventoryComposer.PricedInForce(PlatformCodes.N11, offer, variant, cards);
        var (list, sale) = inForce is null ? (0m, 0m) : PriceInventoryComposer.N11Prices(inForce);
        var quantity = N11PriceInventoryRules.Quantity(inventory.Available - offer.SafetyStock);
        var mode = PriceInventoryComposer.N11OfferRefused(offer) ? OfferLaneModes.Blocked : depot ? OfferLaneModes.NotApplicableDepot : OfferLaneModes.Send;
        return new(mode, quantity, list, sale, sale > 0, null, StockStamp(offer, inventory), PriceStamp(offer, variant, cards));
    }

    // Pazarama: two-decimal prices with listPrice >= salePrice.
    public static OfferDesired Pazarama(ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards, InventoryItem inventory)
    {
        var (list, sale, known) = PriceInventoryComposer.PazaramaInForce(offer, variant, cards);
        var quantity = PazaramaPriceInventoryRules.Quantity(inventory.Available - offer.SafetyStock);
        var mode = !PriceInventoryComposer.IsTry(offer) ? OfferLaneModes.Blocked : OfferLaneModes.Send;
        return new(mode, quantity, list, sale, known, null, StockStamp(offer, inventory), PriceStamp(offer, variant, cards));
    }

    // PTT AVM: one VAT-inclusive price (no list price) with the model's VAT rate when PTT AVM takes it (else left
    // out: PTT AVM keeps the one it holds, and the stock still goes); it takes no stock
    // without a price above 1, so such an offer is blocked whole.
    public static OfferDesired PttAvm(ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards, InventoryItem inventory)
    {
        var sale = PriceInventoryComposer.PttAvmPriceInForce(offer, variant, cards);
        var vatRate = PttAvmPriceInventoryRules.VatRate(cards.GetValueOrDefault(variant.ProductId).VatRate);
        var quantity = PttAvmPriceInventoryRules.Quantity(inventory.Available - offer.SafetyStock);
        var refused = PriceInventoryComposer.PttAvmPriceRefused(offer, sale);
        return new(refused ? OfferLaneModes.Blocked : OfferLaneModes.Send, quantity, sale, sale, !refused, vatRate, StockStamp(offer, inventory), PriceStamp(offer, variant, cards)) { MarkVatRate = PttAvmPriceInventoryRules.VatRate(offer.VatRate) };
    }

    // Any platform, for a caller that is not the composer (the seeding pass). depot: the link's FulfilledByMarketplace.
    public static OfferDesired For(string platformCode, ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards, InventoryItem inventory, bool? depot) =>
        platformCode.Trim().ToUpperInvariant() switch
        {
            PlatformCodes.N11 => N11(offer, variant, cards, inventory, depot == true),
            PlatformCodes.Pazarama => Pazarama(offer, variant, cards, inventory),
            PlatformCodes.PttAvm => PttAvm(offer, variant, cards, inventory),
            var code => Standard(code, offer, variant, cards, inventory, depot)
        };

    public static string PriceValueHash(decimal sale, decimal list, decimal? vatRate) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{list:0.####}|{sale:0.####}|TRY|{vatRate:0.####}"))));

    // What the values were computed from, to see why a desired value moved (diagnostic only).
    private static string StockStamp(ChannelOffer offer, InventoryItem inventory) =>
        string.Create(CultureInfo.InvariantCulture, $"p{inventory.ProjectionVersion}|a{inventory.Available:0.####}|s{offer.SafetyStock:0.####}");

    private static string PriceStamp(ChannelOffer offer, ProductVariant variant, IReadOnlyDictionary<Guid, CardPanelPrice> cards)
    {
        var card = cards.GetValueOrDefault(variant.ProductId);
        return string.Create(CultureInfo.InvariantCulture,
            $"v{offer.PriceVersion}|o{offer.SalePrice:0.####}/{offer.ListPrice:0.####}|f{offer.FollowsPanelPrice}|vp{variant.DefaultSalePrice:0.####}/{variant.DefaultListPrice:0.####}|cp{card.Sale:0.####}/{card.List:0.####}");
    }
}
