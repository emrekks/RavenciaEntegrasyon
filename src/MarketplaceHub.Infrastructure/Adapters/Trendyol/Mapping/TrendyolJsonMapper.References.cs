using System.Text.Json;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;

public static partial class TrendyolJsonMapper
{
    public static IReadOnlyList<RemoteReferenceItem> References(string resourceType, string json, string? parentExternalId)
    {
        using var document = JsonDocument.Parse(json); var root = document.RootElement; var rows = new List<RemoteReferenceItem>();
        if (resourceType == "BRANDS")
        {
            // {"brands": [...]} (offline docs getBrands); a body without that list is a contract error, not 0 brands (18 Dec 2026).
            foreach (var item in root.ValueKind == JsonValueKind.Array ? root.EnumerateArray() : ReferenceList(root, "brands")) rows.Add(Reference(resourceType, item, "id", "name", null, 0, true));
        }
        else if (resourceType == "CATEGORY_ATTRIBUTES")
        {
            foreach (var item in ReferenceList(root, "categoryAttributes")) if (item.TryGetProperty("attribute", out var attribute)) rows.Add(new(resourceType,
                Text(attribute, "id"), parentExternalId, Text(attribute, "name"), Text(attribute, "name"), 0, true, true, item.GetRawText(),
                Bool(item, "required") || Bool(item, "isRequired"), Bool(item, "allowCustom") || Bool(item, "allowsCustomValue"),
                Bool(item, "allowMultipleAttributeValues") || Bool(item, "allowsMultipleValues")));
        }
        else if (resourceType == "ATTRIBUTE_VALUES")
        {
            // A page that states totalElements 0 needs no list; one that names neither says nothing about the values.
            var statedEmpty = root.ValueKind == JsonValueKind.Object && NullableLong(root, "totalElements") == 0;
            foreach (var item in statedEmpty ? Content(root) : ReferenceList(root, "content")) rows.Add(Reference(resourceType, item, "attributeValueId", "attributeValue", parentExternalId, 0, true));
        }
        else if (resourceType == "CATEGORIES") FlattenCategories(ReferenceList(root, "categories"), null, "", 0, rows);
        return rows;
    }

    // The list a reference answer documents (getCategoryTree, getBrands, getCategoryAttributes, getCategoryAttributeValues).
    // An answer without it is a contract error, never an empty list: the category's attributes would read as none, and an
    // answer of ?required=true without it as "no attribute is required" (26 Dec 2026). An empty list stays valid.
    private static JsonElement.ArrayEnumerator ReferenceList(JsonElement root, string field) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(field, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray()
            : throw new JsonException($"Trendyol reference answer has no {field} list.");

    private static void FlattenCategories(IEnumerable<JsonElement> categories, string? parentId, string parentPath, int depth, List<RemoteReferenceItem> rows)
    {
        foreach (var item in categories)
        {
            var id = Text(item, "id"); var name = Text(item, "name"); var path = parentPath.Length == 0 ? name : $"{parentPath} / {name}";
            var hasChildren = item.TryGetProperty("subCategories", out var children) && children.ValueKind == JsonValueKind.Array
            && children.GetArrayLength() > 0;
            rows.Add(new("CATEGORIES", id, parentId, name, path, depth, !hasChildren, true, item.GetRawText())); if (hasChildren) FlattenCategories(children.EnumerateArray(), id, path, depth + 1, rows);
        }
    }

    private static RemoteReferenceItem Reference(string type, JsonElement item, string idName, string nameName, string? parent, int depth, bool leaf)
    {
        var name = Text(item, nameName); return new(type, Text(item, idName), parent, name, name, depth, leaf, true, item.GetRawText());
    }
}
