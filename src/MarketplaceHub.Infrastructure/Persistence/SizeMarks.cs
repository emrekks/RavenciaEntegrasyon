using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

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
    }

    // The panel value of a variant's option (OptionValue) and the marketplace values it may go as, told by the variant's own size, not by
    // the panel value's spelling: the panel's one value 34" may be mapped to the marketplace's 34 and to its 34". Found by the inch
    // mark alone (InchOnly) it goes only as a value written like the variant's size. Found alike it keeps the owner's mapping,
    // except when the card has the other spelling too (BothSizes): then never as that one, so 34 and 34" never go as one value. Nor
    // when the marketplace's own list has the value written like the size (listed, ListedAlikeAsync): 34" is not sent as 34 where 34" is there.
    internal sealed record OptionMatch(AttributeValue Value, string Label, bool InchOnly, bool BothSizes)
    {
        public bool LabelDecides => InchOnly || BothSizes;
        // The name the marketplace values are compared with, and the text a free field takes.
        public string Name => InchOnly ? Label.Trim() : Value.Value;
        public bool Takes(string name, bool listed = false) => InchOnly ? Alike(name) : !(BothSizes || listed) || !OtherInch(name, Label);
        public bool Alike(string name) => WithoutInch(name) == WithoutInch(Label) && Same(name, Label);
        public bool OtherSpelling(string name) => OtherInch(name, Label);
        // The refusal says that the variant's own size is what has to be mapped (PublicationValueRefusal.Option).
        public bool OwnSizeUnmapped(ServiceError? error) => error?.Code == OptionRefusal || InchOnly && error?.Code == PublicationValueRefusal.Code;
    }

    // The refusal of a size mapped only to the other spelling while the marketplace lists its own.
    public const string OptionRefusal = "OPTION_VALUE_MAPPING_REQUIRED";

    // Whether the marketplace's current list has the value written like the variant's size while a mapping points at the other spelling
    // (panel 34" mapped to 34, and the list has 34"). Asked only then. A mapping counts only in the current list, so without a list there
    // is no mapped value either and the send stops before this, as for any unmapped value.
    public static async Task<bool> ListedAlikeAsync(AppDbContext db, Guid tenantId, Guid connectionId, string scope, OptionMatch? match, IEnumerable<string> mapped, PublicationSharedReads? shared, CancellationToken cancellationToken)
    {
        if (match is null or { LabelDecides: true } || !mapped.Any(match.OtherSpelling)) return false;
        var names = await db.ReferenceListEntriesOf(tenantId).AsNoTracking()
            .Where(item => item.ConnectionId == connectionId && item.ResourceType == "ATTRIBUTE_VALUES" && item.SnapshotScopeExternalId == scope && item.SnapshotIsCurrent && item.IsActive)
            .Select(item => item.Name)
            .ToListAsync(shared, cancellationToken);
        return names.Any(match.Alike);
    }

    public static OptionMatch? Option(IEnumerable<AttributeValue> values, Guid attributeId, VariantOptionRow option, IEnumerable<VariantOptionRow> card)
    {
        if (OptionValue(values, attributeId, option.ValueLabel) is not { } value) return null;
        return new(value, option.ValueLabel, Plain(value.Value) != Plain(option.ValueLabel), card.Any(row => Plain(row.Label) == Plain(option.Label) && OtherInch(row.ValueLabel, option.ValueLabel)));
    }

    private static bool OtherInch(string left, string right) => WithoutInch(left) == WithoutInch(right) && !Same(left, right);

    private static string Plain(string value) => value.Trim().ToUpperInvariant();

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
