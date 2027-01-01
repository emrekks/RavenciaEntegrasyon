namespace MarketplaceHub.Application;

// Owner rule (18 Nov 2026): "Özel Fiyat açık değilse paneli kullanacak". The rules of the panel price an offer follows.
public static class PanelPriceOfferPolicy
{
    // The platforms whose missing offers are opened at the panel price: every marketplace. Since the owner's decision of
    // 18 Nov 2026 every stock send carries the price in force on every marketplace (InForce), so the price an opened
    // offer's first stock send carries is the panel's by rule, on n11, Pazarama and PTT AVM as everywhere else.
    public static bool OpensOffers(string? platformCode) =>
        (platformCode ?? "").Trim().ToUpperInvariant() is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.Shopify or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm;

    // Platforms that take a sale price only (the web's SALE_PRICE_ONLY_PLATFORMS): their offers keep list = sale.
    public static bool TakesListPrice(string? platformCode) =>
        (platformCode ?? "").Trim().ToUpperInvariant() is not (PlatformCodes.Hepsiburada or PlatformCodes.PttAvm);

    // The panel price of a variant as CatalogPricePolicy reads it: the variant's own above zero, else its card's. The list
    // price is the variant's, else the card's, else the sale price; a list price below the sale price is no price to
    // send (null: unknown stays unknown). Rounded to two decimals as the panel stores prices.
    public static (decimal ListPrice, decimal SalePrice)? PanelPrices(string? platformCode, decimal? variantSalePrice, decimal? productSalePrice, decimal? variantListPrice, decimal? productListPrice)
    {
        if (CatalogPricePolicy.EffectiveSalePrice(null, variantSalePrice, productSalePrice) is not { } sale) return null;
        var list = variantListPrice is > 0 ? variantListPrice.Value : productListPrice is > 0 ? productListPrice.Value : sale;
        if (list < sale) return null;
        if (!TakesListPrice(platformCode)) list = sale;
        return (decimal.Round(list, 4, MidpointRounding.ToEven), decimal.Round(sale, 4, MidpointRounding.ToEven));
    }

    // Owner rule of 18 Nov 2026 ("stokla beraber fiyatı da gönderelim"): the price a send carries for an offer. Özel Fiyat
    // on (false): the offer's own price. Otherwise the saved panel price (the variant's, else its card's); without a saved
    // panel price, the offer's stored price (the value read from the marketplace), never a made-up one. Null: the price in
    // force cannot be sent (a saved panel price with a list price below the sale price, or an offer price of 0); the
    // caller sends the stock alone where the marketplace takes it, or refuses the line.
    public sealed record PriceInForce(decimal ListPrice, decimal SalePrice, bool FromPanel);

    public static PriceInForce? InForce(string? platformCode, bool? followsPanelPrice, decimal offerListPrice, decimal offerSalePrice, decimal? variantSalePrice, decimal? productSalePrice, decimal? variantListPrice, decimal? productListPrice)
    {
        var panelSaved = variantSalePrice is > 0 || productSalePrice is > 0;
        if (followsPanelPrice != false && panelSaved)
            return PanelPrices(platformCode, variantSalePrice, productSalePrice, variantListPrice, productListPrice) is { } panel ? new(panel.ListPrice, panel.SalePrice, true) : null;
        if (offerSalePrice <= 0 || offerListPrice < offerSalePrice) return null;
        return new(offerListPrice, offerSalePrice, false);
    }

    // Owner rule of 18 Nov 2026: the panel price a variant first read from a marketplace takes (that marketplace's sale and
    // list price; a list price below the sale price or missing is the sale price). Null when the marketplace gave no
    // sale price above zero: nothing is written.
    public static (decimal ListPrice, decimal SalePrice)? ImportedPanelPrices(decimal? remoteSalePrice, decimal? remoteListPrice)
    {
        var sale = remoteSalePrice is > 0 ? remoteSalePrice.Value : remoteSalePrice is null && remoteListPrice is > 0 ? remoteListPrice.Value : 0m;
        if (sale <= 0) return null;
        var list = remoteListPrice is { } listPrice && listPrice >= sale ? listPrice : sale;
        return (decimal.Round(list, 2, MidpointRounding.AwayFromZero), decimal.Round(sale, 2, MidpointRounding.AwayFromZero));
    }

    // The same where the panel price is kept without VAT (the model's KDV Dahil mi: Hayır; owner, 1 Jan 2027: the customer's price stays the
    // marketplace's). A marketplace reports its price with VAT, so the panel price is the net that grosses up to it again. Null too when the
    // model has no rate: what to take off is unknown, nothing is written.
    public static (decimal ListPrice, decimal SalePrice)? ImportedPanelPrices(decimal? remoteSalePrice, decimal? remoteListPrice, decimal? modelVatRate, string? modelVatInclusion)
    {
        if (ImportedPanelPrices(remoteSalePrice, remoteListPrice) is not { } gross || !ChannelOfferPricePolicy.IsVatExcluded(modelVatInclusion)) return ImportedPanelPrices(remoteSalePrice, remoteListPrice);
        if (modelVatRate is null) return null;
        var sale = ChannelOfferPricePolicy.StoredFromGross(gross.SalePrice, modelVatRate, modelVatInclusion, null);
        return (Math.Max(sale, ChannelOfferPricePolicy.StoredFromGross(gross.ListPrice, modelVatRate, modelVatInclusion, null)), sale);
    }

    // Whether the panel price of a model is kept with its VAT: what an offer opened at, or pulled to, the panel price carries.
    public static string PanelVatInclusion(string? modelVatInclusion) =>
        ChannelOfferPricePolicy.IsVatExcluded(modelVatInclusion) ? ChannelOfferPricePolicy.VatExcluded : ChannelOfferPricePolicy.VatIncluded;

    // Beside it: an offer kept without VAT whose model has no KDV rate, so what to add is unknown.
    public const string PriceVatUnknownNote = "Fiyat gönderilmedi: bu mağazadaki fiyat KDV hariç ve ürün modelinin KDV oranı girilmemiş; yalnız stok gitti. Ürünü açıp KDV Oranı seçip kaydedin.";
    public const string PriceNotSentNote = "Fiyat gönderilmedi: geçerli panel fiyatı yok (boş, 0 ya da liste fiyatı satış fiyatından küçük); yalnız stok gitti.";

    // Whether an offer's stored price is pulled to the panel price when a panel price is saved (owner decision of 18 Nov
    // 2026, one rule: the price on screen is the price that goes). Özel Fiyat on (false) keeps its own; any other offer, a
    // choice never stored (null) included, takes the panel price, also when the panel price is saved for the first time.
    public static bool FollowsOnPanelChange(bool? followsPanelPrice, bool panelPriceWasSaved) =>
        followsPanelPrice != false;
}
