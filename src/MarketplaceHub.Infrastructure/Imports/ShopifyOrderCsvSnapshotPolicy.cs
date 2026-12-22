using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Imports;

internal static class ShopifyOrderCsvSnapshotPolicy
{
    private const string ImportKey = "shopifyCsvImport";

    // The marker holds what the file said about the order's people and state. The file's amounts go into the order's columns
    // and nowhere else: what a later read says about them is what counts.
    public static string ImportCustomer(
        string currentJson,
        string? customerName,
        string? email,
        string? phone,
        string? financialStatus,
        string? fulfillmentStatus,
        string? paymentMethod,
        DateTimeOffset importedAt)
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
        root[ImportKey] = marker;
        return root.ToJsonString();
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

    public static string ImportLine(string? currentJson, ShopifyOrderCsvLine imported, DateTimeOffset importedAt)
    {
        var root = ParseObject(currentJson);
        var marker = new JsonObject
        {
            ["source"] = "SHOPIFY_CSV",
            ["importedAt"] = importedAt.ToString("O", CultureInfo.InvariantCulture),
            ["title"] = imported.Title
        };
        Set(marker, "sku", imported.Sku);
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
}
