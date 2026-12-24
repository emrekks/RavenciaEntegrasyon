using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MarketplaceHub.Infrastructure.Persistence;

// A queued Shopify publication may wait for hours, and its payload holds the prices and the stock of the moment it was queued.
// Before it goes out these three values are taken per SKU from the payload composed now; everything else stays as queued.
internal static class ShopifyFreshOffer
{
    private static readonly string[] Fields = ["price", "compareAtPrice", "inventoryQuantity"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // The adapter skips the write of a product whose payload_hash metafield equals the one sent (UnchangedPublicationLines), so
    // a payload whose values moved carries a hash of its own.
    public static string Apply(string queuedPayloadJson, string currentPayloadJson)
    {
        if (JsonNode.Parse(queuedPayloadJson) is not JsonObject queued || JsonNode.Parse(currentPayloadJson) is not JsonObject current) return queuedPayloadJson;
        var fresh = Variants(current).GroupBy(Sku, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var variant in Variants(queued))
        {
            if (Sku(variant) is not { Length: > 0 } sku || !fresh.TryGetValue(sku, out var now)) continue;
            foreach (var field in Fields)
            {
                if (variant.ContainsKey(field) == now.ContainsKey(field) && JsonNode.DeepEquals(variant[field], now[field])) continue;
                if (now.ContainsKey(field)) variant[field] = now[field]?.DeepClone();
                else variant.Remove(field);
                changed = true;
            }
        }
        if (!changed) return queuedPayloadJson;
        var hash = (queued["metafields"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(field => field["key"]?.GetValue<string>() == ShopifyProductPublicationComposer.PayloadHashMetafieldKey);
        if (hash is not null) hash["value"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(queued.ToJsonString(JsonOptions))));
        return queued.ToJsonString(JsonOptions);
    }

    private static IEnumerable<JsonObject> Variants(JsonObject root) => (root["variants"] as JsonArray)?.OfType<JsonObject>() ?? [];

    private static string Sku(JsonObject variant) => variant["sku"] is JsonValue value && value.TryGetValue<string>(out var sku) ? sku.Trim() : "";
}
