using System.Globalization;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;


internal static class N11PriceInventoryRules
{
    public const int MaxSkusPerRequest = 1000;
    public const int MaxQuantity = 999_999;
    public const string Integrator = "Ravencia";

    public static decimal Price(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    public static decimal Quantity(decimal available) => Math.Clamp(decimal.Floor(Math.Max(0, available)), 0, MaxQuantity);

    // n11 rejects comma decimals and more than two decimal places, so prices
    // are written as invariant numbers carrying exactly two decimals.
    public static string Payload(IReadOnlyList<PriceInventoryPushLine> lines)
    {
        var skus = new JsonArray();
        foreach (var line in lines)
        {
            var sku = new JsonObject { ["stockCode"] = line.Barcode };
            // A stock change alone carries no price: n11 updates only the fields a SKU carries.
            if (!line.PriceOmitted)
            {
                sku["listPrice"] = TwoDecimals(line.ListPrice);
                sku["salePrice"] = TwoDecimals(line.SalePrice);
            }
            // n11depom SKUs take a price update only ("yalnızca fiyat güncellemesi yapılabilir"): no quantity at all.
            if (!line.QuantityOmitted) sku["quantity"] = (int)Quantity(line.Quantity);
            sku["currencyType"] = "TL";
            skus.Add(sku);
        }
        return new JsonObject { ["payload"] = new JsonObject { ["integrator"] = Integrator, ["skus"] = skus } }.ToJsonString();
    }

    internal static decimal TwoDecimals(decimal value) =>
        decimal.Parse(Price(value).ToString("0.00", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
