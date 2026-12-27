using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>
/// What an order line, as the marketplace sent it (OrderLine.SourceSnapshotJson), says of its stored unit price: whether it is the price
/// before or after the seller's discount, and whether the customer is known to have paid it. Read with the meaning the order mappers give
/// the same fields. A field that is missing, cannot be read or is not the stored price leaves it unknown, and the unit is not invoiced at
/// that price (InvoiceRemovedUnitsPolicy).
/// </summary>
internal static class OrderLineDiscountEvidence
{
    // What the marketplace's totals hold of removed units, as its order mapper builds them; what its line's price is; and whether the line
    // says the customer paid it.
    private sealed record Marketplace(InvoiceTotalsReading Totals, Func<JsonElement, decimal, InvoicePriceBasis> Basis, Func<JsonElement, bool> PaidAtItsPrice);

    private static readonly IReadOnlyDictionary<string, Marketplace> Marketplaces = new Dictionary<string, Marketplace>(StringComparer.Ordinal)
    {
        // Live, 27 Dec 2026: the stored price is the one after the discount on every line, and the lines add up to the amount paid (all 1917
        // discounted packages without a cancellation or return). A cancelled line keeps its price and discount (all 78 such packages).
        // The total discount is the seller's and Trendyol's together; older reads name the two discount and tyDiscount.
        [PlatformCodes.Trendyol] = new(new(false, false, false, true), TrendyolBasis, line =>
            NoneOf(line, "lineTotalDiscount", "lineSellerDiscount", "discount", "lineTyDiscount", "tyDiscount")
            && (Says(line, "lineTotalDiscount") || Says(line, "lineSellerDiscount", "discount") && Says(line, "lineTyDiscount", "tyDiscount"))),
        // The price is what the customer paid, merchantDiscount already taken off. Live, 27 Dec 2026: the prices are the order's amount on all
        // 103 orders without a cancellation, 89 of them with such a discount, and the payment record on all 96 that have one; no cancelled line lost
        // its price or discount. So a discount on the line is no reason to doubt it.
        [PlatformCodes.Hepsiburada] = new(new(false, true, false, true), HepsiburadaBasis, _ => true),
        // sellerInvoiceAmount is what the seller bills for the line; n11's own discount (mallDiscount) is not the seller's.
        [PlatformCodes.N11] = new(new(false, false, false, false), (line, price) => Before(line, price, "price"), line =>
            NoneOf(line, "sellerDiscount", "sellerCouponDiscount", "totalSellerDiscountPrice")
            && (Amount(line, "sellerInvoiceAmount") is { } billed ? billed == Amount(line, "price") * Amount(line, "quantity") : Says(line, "totalSellerDiscountPrice"))),
        // PazaramaOrderMapper (hasLiveItem) and PttAvmOrderMapper (hasLiveLine) leave a cancelled line out of every total.
        [PlatformCodes.Pazarama] = new(new(true, false, false, false), (line, price) => Before(line, price, "salePrice"), line =>
            NoneOf(line, "discountAmount") && Says(line, "discountAmount")
            && Amount(line, "totalPrice") is { } paid && paid == Amount(line, "salePrice") * Amount(line, "quantity")),
        // The mapper adds IndirimToplam (PTT AVM's and the store's discount together, then each) back to the amount paid. Nothing reads the
        // documented couponAmount: with one on the line, neither its price nor a total is what the customer paid.
        [PlatformCodes.PttAvm] = new(new(true, false, false, false), (line, _) => IsZero(line, "couponAmount") == false ? InvoicePriceBasis.HidesDiscount
            : Amount(line, "KdvDahilToplamTutar") is null ? InvoicePriceBasis.Unknown : InvoicePriceBasis.BeforeDiscount, line =>
            NoneOf(line, "IndirimToplam", "IndirimPttavm", "IndirimTedarikci") && Says(line, "IndirimToplam")),
        // Shopify's totals are the current ones, and a returned unit is put back with its share of the original discount. Its line is read
        // without its discounts, so it says nothing of them; its price has the VAT added where the store's prices are without it.
        [PlatformCodes.Shopify] = new(new(true, false, true, false), (line, _) =>
            Is(line, "originalUnitPriceSet") ? InvoicePriceBasis.BeforeDiscount : InvoicePriceBasis.Unknown, _ => false)
    };

    // A marketplace not listed is taken at its worst: nothing of it is known, so nothing opens.
    private static readonly Marketplace Unknown = new(new(true, true, true, false), (_, _) => InvoicePriceBasis.Unknown, _ => false);

    private static Marketplace Of(string? platformCode) => platformCode is not null && Marketplaces.TryGetValue(platformCode, out var known) ? known : Unknown;

    public static InvoiceTotalsReading Reading(string? platformCode) => Of(platformCode).Totals;

    /// <param name="unitPrice">The line's stored price (OrderLine.UnitPrice).</param>
    public static (InvoicePriceBasis Basis, bool PaidAtItsPrice) Read(string? platformCode, string? snapshotJson, decimal unitPrice)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson)) return default;
        try
        {
            using var document = JsonDocument.Parse(snapshotJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return default;
            var basis = Of(platformCode).Basis(document.RootElement, unitPrice);
            return (basis, basis is InvoicePriceBasis.BeforeDiscount or InvoicePriceBasis.AfterDiscount && Of(platformCode).PaidAtItsPrice(document.RootElement));
        }
        catch (JsonException) { return default; }
    }

    // The kind of the very field the mapper took the price from.
    private static InvoicePriceBasis TrendyolBasis(JsonElement line, decimal price)
    {
        var field = TrendyolUnitPrice.Fields.FirstOrDefault(name => Amount(line, name) is not null);
        return field is null || !Same(Amount(line, field), price) ? InvoicePriceBasis.Unknown
            : TrendyolUnitPrice.GrossFields.Contains(field) ? InvoicePriceBasis.BeforeDiscount : InvoicePriceBasis.AfterDiscount;
    }

    // price and unitPrice are one amount wherever both come; a line total that is another amount than its units' price leaves it unknown.
    private static InvoicePriceBasis HepsiburadaBasis(JsonElement line, decimal price)
    {
        decimal?[] stated = [Amount(line, "price"), Amount(line, "unitPrice")];
        var total = Amount(line, "totalPrice");
        return stated.Any(amount => amount is not null) && stated.All(amount => amount is null || Same(amount, price))
            && (total is null || Amount(line, "quantity") is { } quantity && Math.Abs(total.Value - price * quantity) <= 0.01m)
            ? InvoicePriceBasis.AfterDiscount : InvoicePriceBasis.Unknown;
    }

    private static InvoicePriceBasis Before(JsonElement line, decimal price, string name) => Same(Amount(line, name), price) ? InvoicePriceBasis.BeforeDiscount : InvoicePriceBasis.Unknown;

    // Prices are stored with four decimals.
    private static bool Same(decimal? amount, decimal price) => amount is { } value && Math.Abs(value - price) <= 0.0001m;

    // At least one of the fields is there and is 0.
    private static bool Says(JsonElement line, params ReadOnlySpan<string> names)
    {
        foreach (var name in names) if (IsZero(line, name) == true) return true;
        return false;
    }

    // None of the fields holds anything but 0; one that cannot be read counts as a discount.
    private static bool NoneOf(JsonElement line, params ReadOnlySpan<string> names)
    {
        foreach (var name in names) if (IsZero(line, name) == false) return false;
        return true;
    }

    // Null when the field is not there or empty.
    private static bool? IsZero(JsonElement line, string name) =>
        !RemoteFields.TryFindIgnoringCase(line, out var value, name) || value.ValueKind == JsonValueKind.Null ? null : AllZero(value);

    // A number, or an object of numbers ({"amount": 0, "currency": "TRY"}, {"unitPrice": {…}, "totalPrice": {…}}) with at least one in it.
    private static bool AllZero(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return RemoteJson.Decimal(value) == 0m;
        var amounts = value.EnumerateObject().Where(property => property.Value.ValueKind == JsonValueKind.Object || RemoteJson.Decimal(property.Value) is not null).ToList();
        return amounts.Count > 0 && amounts.All(property => AllZero(property.Value));
    }

    private static bool Is(JsonElement line, string name) => RemoteFields.TryFindIgnoringCase(line, out var value, name) && value.ValueKind == JsonValueKind.Object;

    private static decimal? Amount(JsonElement line, string name) => !RemoteFields.TryFindIgnoringCase(line, out var value, name) ? null
        : value.ValueKind == JsonValueKind.Object ? RemoteJson.Decimal(value, "value") ?? RemoteJson.Decimal(value, "amount") : RemoteJson.Decimal(value);
}
