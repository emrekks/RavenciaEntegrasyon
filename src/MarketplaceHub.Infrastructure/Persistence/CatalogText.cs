using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The catalog's text helpers: keys, codes, LIKE escaping and the parsers of user-typed types and statuses (CatalogService).
internal static class CatalogText
{
    // Shared catalog key (CatalogKeyNormalizer) for codes, names and option keys; attribute values allow 320.
    internal static string Normalize(string value) => CatalogKeyNormalizer.Key(value);

    internal static string NormalizeValue(string value) => CatalogKeyNormalizer.Key(value, 320);

    internal static string? NormalizeBarcode(string? value) => CatalogKeyNormalizer.Key(value) is { Length: > 0 } key ? key : null;

    internal static string[] LookupKeys(string? value, int maximum = CatalogKeyNormalizer.DefaultMaximum) => CatalogKeyNormalizer.LookupKeys(value, maximum);

    // Attribute codes are identifiers chosen by the user, not matching keys; they keep their old form.
    internal static string NormalizeCode(string value) => value.Trim().ToUpperInvariant();

    internal static string NormalizeRequirementRole(string? value) => string.Equals(value?.Trim(), "OPTION", StringComparison.OrdinalIgnoreCase) ? "OPTION" : "ATTRIBUTE";

    internal static bool IsWebColorAttributeName(string? value)
    {
        var normalized = value?.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal).ToUpperInvariant();
        return normalized is "WEBCOLOR" or "WEBCOLOUR" or "WEBRENK";
    }

    internal const string LikeEscape = "\\";

    internal static string EscapeLike(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    internal static string? NullTrim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static string Signature(IReadOnlyDictionary<string, string>? options) => VariantOptionSignature.Build(options, empty: "-");

    internal static bool TryAttributeType(string value, out AttributeDataType result)
    {
        result = value.Trim().ToUpperInvariant() switch
        {
            "TEXT" => AttributeDataType.Text,
            "NUMBER" => AttributeDataType.Number,
            "SINGLE_SELECT" => AttributeDataType.SingleSelect,
            "MULTI_SELECT" => AttributeDataType.MultiSelect,
            "BOOLEAN" => AttributeDataType.Boolean,
            _ => (AttributeDataType)(-1)
        };
        return Enum.IsDefined(result);
    }

    // A defined status NAME in any case (surrounding blanks allowed): Enum.TryParse alone would also take a number ("7",
    // "-1", "2") or a comma list ("Archived, Active"), and an undefined value would reach products.Status.
    internal static bool TryProductStatus(string value, out ProductStatus result)
    {
        if (Enum.GetNames<ProductStatus>().Contains(value.Trim(), StringComparer.OrdinalIgnoreCase)) return Enum.TryParse(value, true, out result);
        result = default;
        return false;
    }

    // KATALOG-4: the status a product create or save asks for. Null keeps the card's (a create: draft); ACTIVE, ARCHIVED or
    // DRAFT in any case; any other text is refused rather than read as a draft.
    internal const string StatusInvalidMessage = "Durum ACTIVE, ARCHIVED veya DRAFT olmalıdır.";

    internal static bool TryParseEditorStatus(string? value, out ProductStatus? status)
    {
        status = null;
        if (value is null) return true;
        switch (value.Trim().ToUpperInvariant())
        {
            case "ACTIVE": status = ProductStatus.Active; return true;
            case "ARCHIVED": status = ProductStatus.Archived; return true;
            case "DRAFT": status = ProductStatus.Draft; return true;
            default: return false;
        }
    }

    internal static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];
}
