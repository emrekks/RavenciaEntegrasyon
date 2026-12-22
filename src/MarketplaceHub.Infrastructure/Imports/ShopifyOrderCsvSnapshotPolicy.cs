using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Imports;

internal static class ShopifyOrderCsvSnapshotPolicy
{
    private const string ImportKey = "shopifyCsvImport";
    private static readonly string[] AmountKeys = ["grossTotal", "netTotal", "discountAmount", "currency", "unitPrice"];

    // The file's amounts are kept as a fallback for a read without amounts, as one set (gross = net + discount) with their
    // currency: a complete set replaces the kept one, clearAmounts drops it (a newer file gave only a part, or the order has
    // an invoice), and otherwise the kept one stays (a file that says nothing about amounts).
    public static string ImportCustomer(
        string currentJson,
        string? customerName,
        string? email,
        string? phone,
        string? financialStatus,
        string? fulfillmentStatus,
        string? paymentMethod,
        decimal? grossTotal,
        decimal? netTotal,
        decimal? discountAmount,
        string? currency,
        DateTimeOffset importedAt,
        bool clearAmounts = false)
    {
        var root = ParseObject(currentJson);
        Set(root, "customerName", customerName);
        Set(root, "email", email);
        Set(root, "phone", phone);
        var marker = root[ImportKey] as JsonObject ?? new JsonObject();
        marker["source"] = "SHOPIFY_CSV";
        marker["importedAt"] = importedAt.ToString("O", CultureInfo.InvariantCulture);
        Set(marker, "financialStatus", financialStatus);
        Set(marker, "fulfillmentStatus", fulfillmentStatus);
        Set(marker, "paymentMethod", paymentMethod);
        var complete = grossTotal is not null && netTotal is not null && discountAmount is not null;
        if (complete || clearAmounts)
            foreach (var key in AmountKeys) marker.Remove(key);
        if (complete)
        {
            Set(marker, "grossTotal", grossTotal);
            Set(marker, "netTotal", netTotal);
            Set(marker, "discountAmount", discountAmount);
            Set(marker, "currency", currency);
        }
        root[ImportKey] = marker;
        return root.ToJsonString();
    }

    // The snapshot without the amounts a file kept in it (an order's set or a line's unit price); its other marks stay.
    public static string WithoutAmounts(string snapshotJson)
    {
        if (!HasImport(snapshotJson)) return snapshotJson;
        var root = ParseObject(snapshotJson);
        var marker = (JsonObject)root[ImportKey]!;
        var dropped = false;
        foreach (var key in AmountKeys) dropped |= marker.Remove(key);
        return dropped ? root.ToJsonString() : snapshotJson;
    }

    // Two snapshots that differ only in the import marker's time say the same thing.
    public static bool SameIgnoringImportTime(string left, string? right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal)) return true;
        static string Stripped(string? json)
        {
            var root = ParseObject(json);
            if (root[ImportKey] is JsonObject marker) marker.Remove("importedAt");
            return root.ToJsonString();
        }
        return string.Equals(Stripped(left), Stripped(right), StringComparison.Ordinal);
    }

    public static string ImportAddress(string currentJson, ShopifyOrderCsvAddress address)
    {
        var root = ParseObject(currentJson);
        Set(root, "name", address.Name);
        Set(root, "street", address.Street);
        Set(root, "address1", address.Address1);
        Set(root, "address2", address.Address2);
        Set(root, "company", address.Company);
        Set(root, "city", address.City);
        Set(root, "zip", address.Zip);
        Set(root, "province", address.Province);
        Set(root, "country", address.Country);
        Set(root, "phone", address.Phone);
        return root.ToJsonString();
    }

    // keepStoredPrice: the file says nothing about money, so the unit price an earlier file kept stays.
    public static string ImportLine(string? currentJson, ShopifyOrderCsvLine imported, DateTimeOffset importedAt, bool keepStoredPrice = false)
    {
        var root = ParseObject(currentJson);
        var marker = new JsonObject
        {
            ["source"] = "SHOPIFY_CSV",
            ["importedAt"] = importedAt.ToString("O", CultureInfo.InvariantCulture),
            ["title"] = imported.Title
        };
        Set(marker, "sku", imported.Sku);
        Set(marker, "unitPrice", imported.UnitPrice ?? (keepStoredPrice ? ImportedAmount(currentJson, "unitPrice") : null));
        root[ImportKey] = marker;
        return root.ToJsonString();
    }

    public static string MergeRemoteSnapshot(string remoteJson, string? existingJson)
    {
        var remote = ParseNode(remoteJson);
        var existing = ParseNode(existingJson);
        return MergeMissing(remote, existing)?.ToJsonString() ?? "{}";
    }

    public static bool HasImport(string? snapshotJson)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(snapshotJson) ? "{}" : snapshotJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(ImportKey, out var marker)
                && marker.ValueKind == JsonValueKind.Object
                && marker.TryGetProperty("source", out var source)
                && source.GetString() == "SHOPIFY_CSV";
        }
        catch (JsonException) { return false; }
    }

    public static string? ImportedText(string? snapshotJson, string property)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(snapshotJson) ? "{}" : snapshotJson);
            if (document.RootElement.TryGetProperty(ImportKey, out var marker)
                && marker.ValueKind == JsonValueKind.Object
                && marker.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        }
        catch (JsonException) { }
        return null;
    }

    public static decimal? ImportedAmount(string? snapshotJson, string property)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(snapshotJson) ? "{}" : snapshotJson);
            if (document.RootElement.TryGetProperty(ImportKey, out var marker)
                && marker.ValueKind == JsonValueKind.Object
                && marker.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetDecimal(out var amount))
                return amount;
        }
        catch (JsonException) { }
        return null;
    }

    // The kept amounts where they stand in for a read's, else null. They do only for a read without amounts (all 0), or for one
    // that does not add up and names the same sale. A read that adds up (gross = net + discount) is the marketplace's own
    // answer and always wins; a kept set that is incomplete, does not add up or is not in the read's currency is never used.
    public static (decimal Gross, decimal Discount, decimal Net)? StandInAmounts(string? importedSnapshot, string remoteCurrency, decimal remoteGross, decimal remoteDiscount, decimal remoteNet)
    {
        if (!HasImport(importedSnapshot)
            || ImportedAmount(importedSnapshot, "grossTotal") is not { } gross
            || ImportedAmount(importedSnapshot, "discountAmount") is not { } discount
            || ImportedAmount(importedSnapshot, "netTotal") is not { } net
            || gross != net + discount
            || !string.Equals(ImportedText(importedSnapshot, "currency"), remoteCurrency, StringComparison.OrdinalIgnoreCase))
            return null;
        var remoteMissing = remoteGross == 0 && remoteDiscount == 0 && remoteNet == 0;
        var remoteIncomplete = remoteGross != remoteNet + remoteDiscount
            && (remoteNet == net || remoteGross == net)
            && remoteDiscount == discount;
        return remoteMissing || remoteIncomplete ? (gross, discount, net) : null;
    }

    public static string? PreserveRemoteSku(string remoteValue, OrderLine existing) =>
        (string.IsNullOrWhiteSpace(remoteValue) || string.Equals(remoteValue, "SHOPIFY-LINE", StringComparison.OrdinalIgnoreCase))
            && HasImport(existing.SourceSnapshotJson)
            ? ImportedText(existing.SourceSnapshotJson, "sku") ?? existing.Sku
            : remoteValue;

    public static string PreserveRemoteTitle(string remoteValue, OrderLine existing) =>
        (string.IsNullOrWhiteSpace(remoteValue) || string.Equals(remoteValue.Trim(), "Shopify ürünü", StringComparison.OrdinalIgnoreCase))
            && HasImport(existing.SourceSnapshotJson)
            ? ImportedText(existing.SourceSnapshotJson, "title") ?? existing.TitleSnapshot
            : remoteValue;

    private static JsonObject ParseObject(string? json) => ParseNode(json) as JsonObject ?? new JsonObject();

    private static JsonNode? ParseNode(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try { return JsonNode.Parse(json); }
        catch (JsonException) { return new JsonObject(); }
    }

    private static JsonNode? MergeMissing(JsonNode? remote, JsonNode? existing)
    {
        if (existing is null) return remote?.DeepClone();
        if (IsEmpty(remote)) return existing.DeepClone();
        if (remote is JsonObject remoteObject && existing is JsonObject existingObject)
        {
            var merged = (JsonObject)remoteObject.DeepClone();
            foreach (var (key, existingValue) in existingObject)
            {
                if (!merged.TryGetPropertyValue(key, out var remoteValue)) merged[key] = existingValue?.DeepClone();
                else if (remoteValue is JsonObject && existingValue is JsonObject)
                    merged[key] = MergeMissing(remoteValue, existingValue);
                else if (IsEmpty(remoteValue) && !IsEmpty(existingValue)) merged[key] = existingValue?.DeepClone();
            }
            return merged;
        }
        return remote?.DeepClone();
    }

    private static bool IsEmpty(JsonNode? node) => node is null
        || node is JsonValue value && value.TryGetValue<string>(out var text) && string.IsNullOrWhiteSpace(text);

    private static void Set(JsonObject target, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) target[key] = value.Trim();
    }

    private static void Set(JsonObject target, string key, decimal? value)
    {
        if (value is not null) target[key] = value.Value;
    }
}
