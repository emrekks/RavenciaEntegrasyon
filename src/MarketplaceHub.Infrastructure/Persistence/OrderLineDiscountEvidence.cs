using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>
/// Whether an order line, as the marketplace sent it (OrderLine.SourceSnapshotJson), says it was sold without a discount the seller's
/// invoice shows. Read with the meaning the order mappers give the same fields. A field that is missing or cannot be read is no "no
/// discount": the answer is false, and the unit is not invoiced at its full price (InvoiceRemovedUnitsPolicy).
/// </summary>
internal static class OrderLineDiscountEvidence
{
    // What the marketplace's totals hold of removed units, as its order mapper builds them, and what its line says of a discount.
    private sealed record Marketplace(InvoiceTotalsReading Totals, Func<JsonElement, bool> SoldWithoutDiscount);

    private static readonly IReadOnlyDictionary<string, Marketplace> Marketplaces = new Dictionary<string, Marketplace>(StringComparer.Ordinal)
    {
        // Per unit; the total one is the seller's and Trendyol's together. Older reads name them discount and tyDiscount.
        [PlatformCodes.Trendyol] = new(new(false, false, false), line => NoneOf(line, "lineTotalDiscount", "lineSellerDiscount", "discount", "lineTyDiscount", "tyDiscount")
            && (Says(line, "lineTotalDiscount") || Says(line, "lineSellerDiscount", "discount") && Says(line, "lineTyDiscount", "tyDiscount"))),
        // sellerInvoiceAmount is what the seller bills for the line; n11's own discount (mallDiscount) is not the seller's.
        [PlatformCodes.N11] = new(new(false, false, false), line => NoneOf(line, "sellerDiscount", "sellerCouponDiscount", "totalSellerDiscountPrice")
            && (Amount(line, "sellerInvoiceAmount") is { } billed ? billed == Amount(line, "price") * Amount(line, "quantity") : Says(line, "totalSellerDiscountPrice"))),
        // HepsiburadaOrderDiscountPolicy shares the order's discount out when a line of it is cancelled. Hepsiburada's own campaign
        // discount (hbDiscount) is paid to the seller and is not on the invoice.
        [PlatformCodes.Hepsiburada] = new(new(false, true, false), line => NoneOf(line, "merchantDiscount", "unitMerchantDiscount", "totalMerchantDiscount", "discountAmount")
            && Says(line, "merchantDiscount", "unitMerchantDiscount", "totalMerchantDiscount")),
        // PazaramaOrderMapper (hasLiveItem) and PttAvmOrderMapper (hasLiveLine) leave a cancelled line out of every total.
        [PlatformCodes.Pazarama] = new(new(true, false, false), line => NoneOf(line, "discountAmount") && Says(line, "discountAmount")
            && Amount(line, "totalPrice") is { } paid && paid == Amount(line, "salePrice") * Amount(line, "quantity")),
        // PTT AVM's and the store's discount together, then each.
        [PlatformCodes.PttAvm] = new(new(true, false, false), line => NoneOf(line, "IndirimToplam", "IndirimPttavm", "IndirimTedarikci") && Says(line, "IndirimToplam")),
        // Shopify's totals are the current ones, and a returned unit is put back with its share of the original discount. Its line is read
        // without its discounts, so it says nothing of them.
        [PlatformCodes.Shopify] = new(new(true, false, true), _ => false)
    };

    // A marketplace not listed is taken at its worst: nothing of it is known, so nothing opens.
    private static readonly Marketplace Unknown = new(new(true, true, true), _ => false);

    private static Marketplace Of(string? platformCode) => platformCode is not null && Marketplaces.TryGetValue(platformCode, out var known) ? known : Unknown;

    public static InvoiceTotalsReading Reading(string? platformCode) => Of(platformCode).Totals;

    public static bool SoldWithoutDiscount(string? platformCode, string? snapshotJson)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(snapshotJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && Of(platformCode).SoldWithoutDiscount(document.RootElement);
        }
        catch (JsonException) { return false; }
    }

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

    private static decimal? Amount(JsonElement line, string name) => !RemoteFields.TryFindIgnoringCase(line, out var value, name) ? null
        : value.ValueKind == JsonValueKind.Object ? RemoteJson.Decimal(value, "value") ?? RemoteJson.Decimal(value, "amount") : RemoteJson.Decimal(value);
}
