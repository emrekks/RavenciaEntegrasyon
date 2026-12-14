using System.Text.Json.Nodes;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// The request bodies of the standard price/stock build (Trendyol, Hepsiburada, Shopify), apart from the build itself.
internal sealed partial class PriceInventoryComposer
{
    // Trendyol: {"items":[{barcode, quantity?, salePrice?, listPrice?}]}. The document allows a line with only the stock
    // or only the prices; the prices always go together.
    internal static string TrendyolPayload(IReadOnlyList<PriceInventoryPushLine> lines)
    {
        var items = new JsonArray();
        foreach (var line in lines)
        {
            var item = new JsonObject { ["barcode"] = line.Barcode };
            if (!line.QuantityOmitted) item["quantity"] = checked((int)Math.Min((decimal)int.MaxValue, line.Quantity));
            if (!line.PriceOmitted)
            {
                item["salePrice"] = line.SalePrice;
                item["listPrice"] = line.ListPrice;
            }
            items.Add(item);
        }
        return new JsonObject { ["items"] = items }.ToJsonString();
    }

    // Hepsiburada: {"merchantId", "items":[{hepsiburadaSku, merchantSku, price?, availableStock?}]}; a listing Hepsiburada
    // fulfils carries no stock, and a stock change alone carries no price (the listing upload updates the fields it is
    // given).
    internal static string HepsiburadaPayload(string merchantId, IReadOnlyList<PriceInventoryPushLine> lines)
    {
        var items = new JsonArray();
        foreach (var line in lines)
        {
            var item = new JsonObject { ["hepsiburadaSku"] = line.HepsiburadaSku, ["merchantSku"] = line.MerchantSku };
            if (!line.PriceOmitted) item["price"] = line.SalePrice;
            if (!line.QuantityOmitted) item["availableStock"] = checked((int)Math.Min((decimal)int.MaxValue, line.Quantity));
            items.Add(item);
        }
        return new JsonObject { ["merchantId"] = merchantId, ["items"] = items }.ToJsonString();
    }

    // Shopify: {"items":[{barcode, variantId, quantity, salePrice?, listPrice?}]}; a stock change alone carries no price,
    // so the variant's price is not written again (productVariantsBulkUpdate is skipped).
    internal static string ShopifyPayload(IReadOnlyList<PriceInventoryPushLine> lines)
    {
        var items = new JsonArray();
        foreach (var line in lines)
        {
            var item = new JsonObject { ["barcode"] = line.Barcode, ["variantId"] = line.ExternalVariantId, ["quantity"] = checked((int)Math.Min((decimal)int.MaxValue, line.Quantity)) };
            if (!line.PriceOmitted)
            {
                item["salePrice"] = line.SalePrice;
                item["listPrice"] = line.ListPrice;
            }
            items.Add(item);
        }
        return new JsonObject { ["items"] = items }.ToJsonString();
    }
}
