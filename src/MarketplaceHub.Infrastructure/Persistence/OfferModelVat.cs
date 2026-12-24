using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The VAT rate a marketplace request carries is the product MODEL's, always (owner; guide 3.1: KDV is one of the model's fields).
// An offer row keeps the rate it was opened or imported with, and a KDV change on the model never reaches it, so no send
// reads the row's own: it works on the copy made here, whose rate is the model's. A model without a rate gives the copy none
// (null): a request that needs the rate stops and asks for it (RequiredCode), never a guess or 0.
internal static class OfferModelVat
{
    public const string RequiredCode = "VAT_RATE_REQUIRED";

    public static string RequiredMessage(string sku) => $"'{sku.Trim()}' için ürün modelinin KDV oranı girilmemiş; ürünü açıp KDV Oranı seçip kaydedin.";

    // Hepsiburada's product package without the rate: the dispatch time goes without it, or cannot go either (the card has none).
    public const string HeldPackageMessage = "Ürün bilgileri gönderilmedi, tek pakette gidiyor ve ürün modelinin KDV oranı girilmemiş. Yalnız Teslimat Süresi gidiyor. Ürünü açıp KDV Oranı seçip kaydedin.";
    public const string HeldPackageAloneMessage = "Hepsiburada bu değişikliği ürünün bütün bilgileriyle alır; ürün modelinin KDV oranı girilmemiş, ürün kartında teslimat süresi de yok. Ürünü açıp ikisini de girip kaydedin.";

    // PttAVM's price and stock: the panel sends its stock only with a price, and a product's sizes only together, so an unknown price
    // holds the stock and the sizes beside it (siblings) too.
    public static string PttAvmHeldMessage(string sku, bool siblings) =>
        $"'{sku.Trim()}' PttAVM'ye gönderilmedi: fiyat KDV hariç ve ürün modelinin KDV oranı girilmemiş. Ürünü açıp KDV Oranı seçip kaydedin. "
        + (siblings ? "Stok da gönderilmedi; aynı ürünün diğer bedenleri de bekliyor." : "Stok da gönderilmedi.");

    // The offer as a send reads it: a detached copy with the model's rate. The marks stay the row's.
    public static ChannelOffer Of(ChannelOffer offer, decimal? modelVatRate) => Copy(offer, offer.ListPrice, offer.SalePrice, modelVatRate);

    // The same for a composer's price rows, in place.
    public static void Apply(Dictionary<Guid, ChannelOffer> offers, decimal? modelVatRate)
    {
        foreach (var variantId in offers.Keys.ToList()) offers[variantId] = Of(offers[variantId], modelVatRate);
    }

    // Whether the price cannot be told: kept without VAT, and the rate to add is unknown.
    public static bool PriceUnknown(ChannelOffer offer, decimal? modelVatRate) => modelVatRate is null && ChannelOfferPricePolicy.IsVatExcluded(offer.VatInclusion);

    public static ChannelOffer Copy(ChannelOffer offer, decimal listPrice, decimal salePrice, decimal? vatRate) => new()
    {
        Id = offer.Id,
        TenantId = offer.TenantId,
        ConnectionId = offer.ConnectionId,
        VariantId = offer.VariantId,
        ListPrice = listPrice,
        SalePrice = salePrice,
        Currency = offer.Currency,
        VatRate = vatRate,
        VatInclusion = offer.VatInclusion,
        RoundingMode = offer.RoundingMode,
        SafetyStock = offer.SafetyStock,
        Status = offer.Status,
        PriceVersion = offer.PriceVersion,
        LastPriceHash = offer.LastPriceHash,
        LastStockProjectionVersion = offer.LastStockProjectionVersion,
        LastSentCode = offer.LastSentCode,
        LastSentQuantity = offer.LastSentQuantity,
        LastSentSalePrice = offer.LastSentSalePrice,
        LastSentListPrice = offer.LastSentListPrice,
        LastSentAt = offer.LastSentAt,
        FollowsPanelPrice = offer.FollowsPanelPrice,
        Version = offer.Version
    };
}

// What a send reads from a variant's card: the card's saved panel prices and its model's VAT rate.
internal readonly record struct CardPanelPrice(decimal? Sale, decimal? List, decimal? VatRate = null);
