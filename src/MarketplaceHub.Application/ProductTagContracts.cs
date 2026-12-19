using System.Text;

namespace MarketplaceHub.Application;

// Ürün etiketleri: a tag's name as the owner types it, and its identity key (owner, 16 Dec 2026: "Şal" and "Sal" are
// separate tags). The name is trimmed, every run of white space becomes one space and it is stored in composed form (NFC).
// Two names are the same tag only when they differ by
//   - letter case, with the Turkish pairs: İ/i are one letter and I/ı are one letter ("IŞIK" is "ışık", "İnce" is "ince");
//     "I" is not "i", so "MINI" (mını) and "mini" are two tags;
//   - white space at the ends or repeated inside;
//   - Unicode normalisation form ("ş" as one character or as "s" + a combining cedilla).
// Everything else makes another tag: an accent ("Şal" / "Sal", "Kış" / "Kis"), a punctuation mark or a symbol ("40+" / "40",
// "Penye-Bluz" / "Penye Bluz"). The tags have their own key: CatalogKeyNormalizer.Key (accents and punctuation folded) is
// the catalogue's and is not changed. The key never reads the machine's culture.
public static class ProductTagNamePolicy
{
    public const int MaxLength = 60;
    public const int MaxTagsPerFilter = 20;
    public const int MaxTagsPerRequest = 50;
    public const int MaxProductsPerRequest = 2000;

    private const char CombiningDotAbove = '\u0307';

    public static string Display(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name.Trim())
        {
            if (char.IsWhiteSpace(ch)) { if (builder.Length > 0 && builder[^1] != ' ') builder.Append(' '); }
            else builder.Append(ch);
        }
        var display = builder.ToString();
        // Half a surrogate pair cannot be normalised (Normalize throws); Problem refuses such a name.
        return IsWellFormed(display) ? display.Normalize(NormalizationForm.FormC) : display;
    }

    // The upper case of the stored name, one character at a time with the invariant simple mapping (one UTF-16 unit in, one
    // out, so the key is never longer than the name), except the four Turkish letters: i → İ, ı → I, İ and I stay. "i" + a
    // combining dot above (what a lower-casing outside Turkish makes of "İ", and it looks like "i") is İ too. The migration
    // ProductTagNameKeyExact computes the same key in SQL for the tags stored before it.
    public static string Key(string? name)
    {
        var display = Display(name);
        var builder = new StringBuilder(display.Length);
        for (var index = 0; index < display.Length; index++)
        {
            var ch = display[index];
            switch (ch)
            {
                case 'i':
                    builder.Append('İ');
                    if (index + 1 < display.Length && display[index + 1] == CombiningDotAbove) index++;
                    break;
                case 'ı': builder.Append('I'); break;
                case 'İ' or 'I': builder.Append(ch); break;
                default: builder.Append(char.ToUpperInvariant(ch)); break;
            }
        }
        return builder.ToString();
    }

    // The Turkish message for a name that cannot be a tag; null when it can. "At least one letter or digit" stays after
    // 16 Dec 2026: punctuation now counts for the key ("40+" is not "40"), but a name of punctuation or symbols alone
    // ("+", "---", "★★★") is still refused.
    public static string? Problem(string? name)
    {
        var display = Display(name);
        if (display.Length == 0) return "Etiket adı boş olamaz.";
        if (display.Length > MaxLength) return $"Etiket adı en fazla {MaxLength} karakter olabilir.";
        if (display.Any(IsInvisible) || !IsWellFormed(display)) return "Etiket adında görünmeyen karakter olamaz.";
        if (!display.Any(char.IsLetterOrDigit)) return "Etiket adı en az bir harf veya rakam içermeli.";
        return null;
    }

    // Control characters and Unicode's Format category (zero-width space and joiners, the byte order mark, direction marks,
    // the soft hyphen): none is seen, each counts for the key and Trim() keeps them, so a name holding one would be a second
    // tag that looks exactly like another ("Bluz" and "Bl<U+200B>uz").
    private static bool IsInvisible(char ch) => char.IsControl(ch) || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format;

    private static bool IsWellFormed(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (!char.IsSurrogate(value[index])) continue;
            if (!char.IsHighSurrogate(value[index]) || index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1])) return false;
            index++;
        }
        return true;
    }
}

// GET /products?tags=<id,id>&tagMatch=all: the list keeps the models that carry any (default) or all of the given tags.
// "none" among them is Etiketsiz (owner, 19 Dec 2026): the models that carry no tag. It is picked like a tag: with any, a row
// without a tag or with one of the others; with all, no row (none is both).
public sealed record ProductTagFilter(IReadOnlyList<Guid> TagIds, bool MatchAll, bool Untagged = false)
{
    public const string UntaggedToken = "none";

    public string CacheKey => $"{(MatchAll ? "all" : "any")}:{(Untagged ? "none," : "")}{string.Join(',', TagIds.Order())}";

    // Null when no tag is asked; ArgumentException (400) for an id that is not one or too many tags.
    public static ProductTagFilter? Parse(string? tags, string? tagMatch)
    {
        if (string.IsNullOrWhiteSpace(tags)) return null;
        var ids = new List<Guid>();
        var untagged = false;
        foreach (var part in tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(part, UntaggedToken, StringComparison.OrdinalIgnoreCase)) { untagged = true; continue; }
            if (!Guid.TryParse(part, out var id)) throw new ArgumentException("Etiket filtresi geçersiz.", nameof(tags));
            if (!ids.Contains(id)) ids.Add(id);
        }
        if (ids.Count == 0 && !untagged) return null;
        if (ids.Count > ProductTagNamePolicy.MaxTagsPerFilter) throw new ArgumentException($"En fazla {ProductTagNamePolicy.MaxTagsPerFilter} etiketle filtrelenebilir.", nameof(tags));
        var all = tagMatch?.Trim().ToUpperInvariant() switch
        {
            null or "" or "ANY" => false,
            "ALL" => true,
            _ => throw new ArgumentException("Etiket eşleşmesi 'any' ya da 'all' olmalı.", nameof(tagMatch))
        };
        return new(ids, all, untagged);
    }
}

// A tag as a list row shows it.
public sealed record ProductTagChipView(Guid Id, string Name);
// A tag with the number of products list rows (models) that carry it.
public sealed record ProductTagView(Guid Id, string Name, int ModelCount, DateTimeOffset UpdatedAt);
// UntaggedModelCount: the products list rows (models) that carry no tag, the rows the Etiketsiz filter keeps.
public sealed record ProductTagListView(IReadOnlyList<ProductTagView> Items, int UntaggedModelCount);
public sealed record SaveProductTagCommand(string? Name);
public sealed record ProductTagDeletedView(Guid Id, int RemovedModelCount);
// Birleştir (a rename onto another tag's name, after the owner's confirmation): every model that carries the tag of the path
// carries IntoTagId too, and the tag of the path is deleted. The tag that stays keeps its own name.
public sealed record ProductTagMergeCommand(Guid? IntoTagId);
// The tag that stayed, with its new count; MergedTagId is the deleted one, AddedModelCount the models it newly reached.
public sealed record ProductTagMergeResult(ProductTagView Tag, Guid MergedTagId, int AddedModelCount);
// Adds and removes tags on the models of the given cards in one transaction (a card stands for its whole model, as a row of
// the list does). A tag both added and removed is refused.
public sealed record ProductTagAssignmentCommand(IReadOnlyList<Guid>? ProductIds, IReadOnlyList<Guid>? AddTagIds, IReadOnlyList<Guid>? RemoveTagIds);
public sealed record ProductTagAssignmentResult(int ModelCount, int AddedCount, int RemovedCount);
