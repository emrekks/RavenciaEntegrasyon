using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// Pazaryeri Karşılaştırması, the fields beside the stock (owner, 2 Dec 2026): one cell per compared field of a variant.
// The panel side is what the send would carry for this connection; the marketplace side is the catalog read's value.
// Either side unknown is "Okunamadı" with its reason, never an empty or 0 value. The rules:
// - Prices: the price in force (PriceInventoryComposer.ComparisonPrices: Özel Fiyat or the panel price, the platform's
//   outbound VAT and rounding), two decimals. Shopify answers no compare-at price when list equals sale (the send leaves it
//   empty then), so its list price reads as the sale price.
// - Barcode, stock code: trimmed, case-insensitive.
// - Sale state: the panel's offer active is "Satışta"; the listing on sale, or closed only for a stock of 0, is "Satışta".
// - Name and description: the profile's override, else the card's (the publication composers' rule), trimmed;
//   Hepsiburada's name with the brand in front (TitleWithBrand). Compared after whitespace runs become one space; the
//   description also without HTML tags and with entities decoded. Case counts.
// - VAT, desi: numbers to two decimals (PTT AVM's desi goes rounded up, as its publication sends it).
// - Brand: Trendyol and Hepsiburada by the brand id of the verified brand mapping; n11, Pazarama and Shopify (vendor) by
//   name, case-insensitive. Category: the verified category mapping's id.
// - Variant values: the colour and the size each side names; a part only one side names is not compared.
// - Image count: the card's active pictures against the listing's images (an answer with none is unknown).
public static class MarketplaceComparisonCells
{
    public sealed record Panel(
        decimal? SalePrice,
        decimal? ListPrice,
        string? Barcode,
        string? Sku,
        bool OfferActive,
        string? Title,
        decimal? Vat,
        string? BrandName,
        string? BrandExternalId,
        string? CategoryExternalId,
        string? Colour,
        string? Size,
        int? ImageCount,
        decimal? Desi,
        string? Description,
        string? Workspace = null);

    public const int CellTextLimit = 300;

    public static MarketplaceComparisonCell Compare(string platformCode, string field, Panel panel, RemoteCatalogProduct product, RemoteCatalogVariant variant) => field switch
    {
        MarketplaceComparisonFields.SalePrice => Numbers(field, panel.SalePrice, Price(variant.SalePrice), 2),
        MarketplaceComparisonFields.ListPrice => Numbers(field, panel.ListPrice, Price(platformCode == PlatformCodes.Shopify ? variant.ListPrice ?? variant.SalePrice : variant.ListPrice), 2),
        MarketplaceComparisonFields.Barcode => Codes(field, panel.Barcode, variant.Barcode),
        MarketplaceComparisonFields.StockCode => Codes(field, panel.Sku, variant.Sku),
        MarketplaceComparisonFields.SaleState => SaleState(panel.OfferActive, variant),
        MarketplaceComparisonFields.Title =>
            Texts(field, platformCode == PlatformCodes.Hepsiburada && panel.Title is { } title && !string.IsNullOrWhiteSpace(panel.BrandName)
                ? HepsiburadaProductPublicationComposer.TitleWithBrand(title, panel.BrandName) : panel.Title, product.Title, html: false),
        MarketplaceComparisonFields.Vat => Numbers(field, panel.Vat, variant.VatRate, 2),
        MarketplaceComparisonFields.Brand => Brand(platformCode, panel, product),
        MarketplaceComparisonFields.Category => Mapped(field, panel.CategoryExternalId, product.CategoryExternalId),
        MarketplaceComparisonFields.VariantValues => VariantValues(panel.Colour, panel.Size, variant.Options),
        MarketplaceComparisonFields.ImageCount => Numbers(field, panel.ImageCount, product.ImageUrls.Count == 0 ? null : product.ImageUrls.Count, 0),
        MarketplaceComparisonFields.Desi => Numbers(field, platformCode == PlatformCodes.PttAvm && panel.Desi is { } desi ? Math.Ceiling(desi) : panel.Desi, variant.Desi, 2),
        MarketplaceComparisonFields.Description => Texts(field, panel.Description, product.Description, html: true),
        _ => Unknown(field, MarketplaceComparisonFields.UnavailableText)
    };

    // A price the answer gave as 0 is not a price (live, 2 Dec 2026: 46 Hepsiburada listings read with 0 against panel
    // prices of hundreds): unknown, never compared as 0.
    private static decimal? Price(decimal? value) => value is > 0 ? value : null;

    // n11 (PlatformProfile.SalePriceReadMayShowDiscount, owner 20 Dec 2026): a sale price the marketplace took and shows discounted
    // (MarketplaceComparisonPolicy.DiscountShown) is no difference: the cell keeps both values and says why the seller's own is unknown.
    public static void MarkDiscountShown(List<MarketplaceComparisonCell> cells, Panel panel, RemoteCatalogVariant variant, decimal? confirmedSale, decimal? confirmedList)
    {
        var index = cells.FindIndex(cell => cell.Field == MarketplaceComparisonFields.SalePrice && cell.Outcome == MarketplaceComparisonOutcomes.Different);
        if (index < 0 || !MarketplaceComparisonPolicy.DiscountShown(panel.SalePrice, panel.ListPrice, Price(variant.SalePrice), Price(variant.ListPrice), confirmedSale, confirmedList)) return;
        cells[index] = cells[index] with { Outcome = MarketplaceComparisonOutcomes.Unreadable, Note = MarketplaceComparisonNotes.MarketplaceDiscountShown };
    }

    // A row's outcome over its cells: a difference first, then an unknown, else the same.
    public static string RowOutcome(IReadOnlyCollection<MarketplaceComparisonCell> cells) =>
        cells.Any(cell => cell.Outcome == MarketplaceComparisonOutcomes.Different) ? MarketplaceComparisonOutcomes.Different
        : cells.Any(cell => cell.Outcome == MarketplaceComparisonOutcomes.Unreadable) ? MarketplaceComparisonOutcomes.Unreadable
        : MarketplaceComparisonOutcomes.Same;

    public static string? DifferingFields(IEnumerable<MarketplaceComparisonCell> cells)
    {
        var fields = cells.Where(cell => cell.Outcome == MarketplaceComparisonOutcomes.Different).Select(cell => cell.Field).ToList();
        return fields.Count == 0 ? null : $",{string.Join(',', fields)},";
    }

    private static MarketplaceComparisonCell Numbers(string field, decimal? panel, decimal? marketplace, int decimals)
    {
        var format = decimals == 0 ? "0" : "0.00";
        string? Text(decimal? value) => value?.ToString(format, CultureInfo.InvariantCulture);
        if (panel is null) return new(field, MarketplaceComparisonOutcomes.Unreadable, null, Text(marketplace), MarketplaceComparisonNotes.NoPanelValue);
        if (marketplace is null) return new(field, MarketplaceComparisonOutcomes.Unreadable, Text(panel), null, MarketplaceComparisonNotes.NoMarketplaceValue);
        var same = decimal.Round(panel.Value, decimals, MidpointRounding.AwayFromZero) == decimal.Round(marketplace.Value, decimals, MidpointRounding.AwayFromZero);
        return new(field, same ? MarketplaceComparisonOutcomes.Same : MarketplaceComparisonOutcomes.Different, Text(panel), Text(marketplace), null);
    }

    private static MarketplaceComparisonCell Numbers(string field, int? panel, int? marketplace, int decimals) => Numbers(field, (decimal?)panel, (decimal?)marketplace, decimals);

    private static MarketplaceComparisonCell Codes(string field, string? panel, string? marketplace)
    {
        var p = Clean(panel);
        var m = Clean(marketplace);
        if (p is null) return new(field, MarketplaceComparisonOutcomes.Unreadable, null, Short(m), MarketplaceComparisonNotes.NoPanelValue);
        if (m is null) return new(field, MarketplaceComparisonOutcomes.Unreadable, Short(p), null, MarketplaceComparisonNotes.NoMarketplaceValue);
        return new(field, string.Equals(p, m, StringComparison.OrdinalIgnoreCase) ? MarketplaceComparisonOutcomes.Same : MarketplaceComparisonOutcomes.Different, Short(p), Short(m), null);
    }

    private static MarketplaceComparisonCell Mapped(string field, string? panel, string? marketplace)
    {
        var p = Clean(panel);
        var m = Clean(marketplace);
        if (p is null) return new(field, MarketplaceComparisonOutcomes.Unreadable, null, Short(m), MarketplaceComparisonNotes.NoMapping);
        if (m is null) return new(field, MarketplaceComparisonOutcomes.Unreadable, Short(p), null, MarketplaceComparisonNotes.NoMarketplaceValue);
        return new(field, string.Equals(p, m, StringComparison.OrdinalIgnoreCase) ? MarketplaceComparisonOutcomes.Same : MarketplaceComparisonOutcomes.Different, Short(p), Short(m), null);
    }

    private static MarketplaceComparisonCell Brand(string platformCode, Panel panel, RemoteCatalogProduct product)
    {
        if (platformCode is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada) return Mapped(MarketplaceComparisonFields.Brand, panel.BrandExternalId, product.BrandExternalId);
        // Shopify's vendor is the brand the publication sends (the workspace's name when the card has none).
        var name = platformCode == PlatformCodes.Shopify ? Clean(panel.BrandName) ?? panel.Workspace : panel.BrandName;
        return Codes(MarketplaceComparisonFields.Brand, name, product.BrandName);
    }

    private static MarketplaceComparisonCell SaleState(bool offerActive, RemoteCatalogVariant variant)
    {
        const string onSale = "Satışta";
        const string closed = "Satışa Kapalı";
        var panel = offerActive ? onSale : closed;
        string? marketplace = variant.Archived ? closed
            : variant.SaleState == ListingSaleState.OnSale ? onSale
            : variant.SaleState == ListingSaleState.OffSale ? ListingSaleState.ClosedBeyondStock(variant.SaleState, variant.SaleStateReason) ? closed : onSale
            : null;
        if (marketplace is null) return new(MarketplaceComparisonFields.SaleState, MarketplaceComparisonOutcomes.Unreadable, panel, null, MarketplaceComparisonNotes.NoMarketplaceValue);
        return new(MarketplaceComparisonFields.SaleState, panel == marketplace ? MarketplaceComparisonOutcomes.Same : MarketplaceComparisonOutcomes.Different, panel, marketplace, null);
    }

    private static MarketplaceComparisonCell Texts(string field, string? panel, string? marketplace, bool html)
    {
        var p = NormaliseText(panel, html);
        var m = NormaliseText(marketplace, html);
        if (p is null) return new(field, MarketplaceComparisonOutcomes.Unreadable, null, Short(m), MarketplaceComparisonNotes.NoPanelValue);
        if (m is null) return new(field, MarketplaceComparisonOutcomes.Unreadable, Short(p), null, MarketplaceComparisonNotes.NoMarketplaceValue);
        return new(field, string.Equals(p, m, StringComparison.Ordinal) ? MarketplaceComparisonOutcomes.Same : MarketplaceComparisonOutcomes.Different, Short(p), Short(m), null);
    }

    private static MarketplaceComparisonCell VariantValues(string? panelColour, string? panelSize, IReadOnlyDictionary<string, string> options)
    {
        var (remoteColour, remoteSize) = MarketplaceComparisonPolicy.ColourAndSize(options);
        string? Text(string? colour, string? size) => colour is null && size is null ? null : string.Join(" / ", new[] { colour, size }.Where(x => x is not null));
        var panel = Text(Clean(panelColour), Clean(panelSize));
        var marketplace = Text(Clean(remoteColour), Clean(remoteSize));
        var parts = new List<bool>();
        if (Clean(panelColour) is { } pc && Clean(remoteColour) is { } rc) parts.Add(string.Equals(pc, rc, StringComparison.CurrentCultureIgnoreCase));
        if (Clean(panelSize) is { } ps && Clean(remoteSize) is { } rs) parts.Add(string.Equals(ps, rs, StringComparison.CurrentCultureIgnoreCase));
        if (panel is null) return new(MarketplaceComparisonFields.VariantValues, MarketplaceComparisonOutcomes.Unreadable, null, marketplace, MarketplaceComparisonNotes.NoPanelValue);
        if (parts.Count == 0) return new(MarketplaceComparisonFields.VariantValues, MarketplaceComparisonOutcomes.Unreadable, panel, marketplace, MarketplaceComparisonNotes.NoMarketplaceValue);
        return new(MarketplaceComparisonFields.VariantValues, parts.All(x => x) ? MarketplaceComparisonOutcomes.Same : MarketplaceComparisonOutcomes.Different, panel, marketplace, null);
    }

    private static MarketplaceComparisonCell Unknown(string field, string note) => new(field, MarketplaceComparisonOutcomes.Unreadable, null, null, note);

    private static readonly Regex Tags = new("<[^>]*>", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    // Whitespace runs as one space, trimmed; HTML tags dropped (as a space) and entities decoded first when html. Null: empty.
    public static string? NormaliseText(string? value, bool html)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = html ? WebUtility.HtmlDecode(Tags.Replace(value, " ")) : value;
        text = Spaces.Replace(text, " ").Trim();
        return text.Length == 0 ? null : text;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Short(string? value) => value is null ? null : value.Length <= CellTextLimit ? value : value[..(CellTextLimit - 1)] + "…";
}
