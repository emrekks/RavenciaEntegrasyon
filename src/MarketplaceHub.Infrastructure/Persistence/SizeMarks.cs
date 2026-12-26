using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The marks that tell two sizes apart and that the shared key drops (CatalogKeyNormalizer): 36" (inch) is not 36, 90+ is not 90,
// 36½ is not 36. Only these; a space, a dash or an accent never makes another value, and a mark elsewhere ("Pamuk + Keten",
// "%100 Pamuk") says nothing.
internal static class SizeMarks
{
    // The marks of a name, in order; empty for a name without any.
    public static string Of(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var marks = new StringBuilder();
        for (var index = 0; index < name.Length; index++)
        {
            var previous = index > 0 ? name[index - 1] : ' ';
            var mark = name[index] switch
            {
                '"' or '″' or '”' or '“' when char.IsDigit(previous) => '"',
                '\'' when char.IsDigit(previous) && index + 1 < name.Length && name[index + 1] == '\'' => '"',
                '+' when char.IsLetterOrDigit(previous) && (index + 1 == name.Length || !char.IsLetterOrDigit(name[index + 1])) => '+',
                '½' or '¼' or '¾' or '<' or '>' => name[index],
                _ => '\0'
            };
            if (mark != '\0') marks.Append(mark);
        }
        return marks.ToString();
    }

    public static bool Same(string? left, string? right) => string.Equals(Of(left), Of(right), StringComparison.Ordinal);

    // The mappings of one panel value the send chooses from (25-2). The newest is the owner's choice; when the list holds the same name
    // with other marks and the panel value's own size is mapped too (36 and 36" for the panel's 36), only that size is left. A panel value
    // of another name (36 inç, or Lacivert sent as Navy) says nothing of the mark: the owner's newest choice stays.
    public static IReadOnlyList<AttributeValueMapping> OwnSize(IReadOnlyList<AttributeValueMapping> usable, Func<AttributeValueMapping, string> name, string? panelValue)
    {
        var newest = usable.OrderByDescending(mapping => mapping.VerifiedAt ?? DateTimeOffset.MinValue).ThenByDescending(mapping => mapping.Id).FirstOrDefault();
        if (newest is null || panelValue is null || Same(name(newest), panelValue)) return usable;
        var key = CatalogKeyNormalizer.Key(name(newest), 320);
        if (CatalogKeyNormalizer.Key(panelValue, 320) != key) return usable;
        var own = usable.Where(mapping => CatalogKeyNormalizer.Key(name(mapping), 320) == key && Same(name(mapping), panelValue)).ToList();
        return own.Count > 0 ? own : usable;
    }

    // The panel value a variant's option names: the one written alike; without one, the only one that differs in nothing but the inch
    // mark (option 34, value 34"). The panel keeps the two under one key, so it cannot hold a second value for the other spelling. Any
    // other difference (34/36, 34+, 34½) is another size, and several candidates name none.
    public static AttributeValue? OptionValue(IEnumerable<AttributeValue> values, Guid attributeId, string label)
    {
        var own = values.Where(value => value.AttributeId == attributeId).ToList();
        if (own.FirstOrDefault(value => Plain(value.Value) == Plain(label)) is { } same) return same;
        var bare = WithoutInch(label);
        return own.Where(value => WithoutInch(value.Value) == bare).Take(2).ToList() is [var only] ? only : null;

        static string Plain(string value) => value.Trim().ToUpperInvariant();
    }

    private static string WithoutInch(string value)
    {
        var text = value.Trim().ToUpperInvariant().Replace("''", "\"", StringComparison.Ordinal);
        var bare = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
            if (text[index] is not ('"' or '″' or '”' or '“') || index == 0 || !char.IsDigit(text[index - 1])) bare.Append(text[index]);
        return bare.ToString().Trim();
    }

    // A listing's value without the quotes around it; the inch mark of a size (36") closes no quote and stays.
    public static string Unquoted(string? value)
    {
        var text = value?.Trim() ?? "";
        var bare = text.Trim('"', '“', '”').Trim();
        var inches = bare.Length > 0 && char.IsDigit(bare[^1]) && text.Length > bare.Length && text.StartsWith(bare, StringComparison.Ordinal) && !char.IsWhiteSpace(text[bare.Length]);
        return inches ? text[..(bare.Length + 1)] : bare;
    }

    // The shared key and the marks: one string for the names that are one value.
    public static string ValueKey(string name) => $"{CatalogKeyNormalizer.Key(name, 320)}\n{Of(name)}";
}
