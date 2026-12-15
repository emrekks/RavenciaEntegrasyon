using System.Text;

namespace MarketplaceHub.Application;

// Ürün etiketleri: a tag's name as the owner types it, and its identity key. The name is trimmed and every run of white space
// becomes one space; the key is the catalog's one identity key (CatalogKeyNormalizer.Key: case, the Turkish İ/ı/I/i, accents
// and punctuation folded), so "penye bluz", "PENYE BLUZ" and "Penye-Bluz" are one tag, shown as first typed.
public static class ProductTagNamePolicy
{
    public const int MaxLength = 40;
    public const int MaxTagsPerFilter = 20;
    public const int MaxTagsPerRequest = 50;
    public const int MaxProductsPerRequest = 2000;

    public static string Display(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name.Trim())
        {
            if (char.IsWhiteSpace(ch)) { if (builder.Length > 0 && builder[^1] != ' ') builder.Append(' '); }
            else builder.Append(ch);
        }
        return builder.ToString();
    }

    public static string Key(string? name) => CatalogKeyNormalizer.Key(Display(name));

    // The Turkish message for a name that cannot be a tag; null when it can.
    public static string? Problem(string? name)
    {
        var display = Display(name);
        if (display.Length == 0) return "Etiket adı boş olamaz.";
        if (display.Length > MaxLength) return $"Etiket adı en fazla {MaxLength} karakter olabilir.";
        if (display.Any(IsInvisible)) return "Etiket adında görünmeyen karakter olamaz.";
        if (Key(display).Length == 0) return "Etiket adı en az bir harf veya rakam içermeli.";
        return null;
    }

    // Control characters and Unicode's Format category (zero-width space and joiners, the byte order mark, direction marks,
    // the soft hyphen): none is seen, the key reads each as a separator and Trim() keeps them, so a name holding one would be
    // a second tag that looks exactly like another ("Bluz" and "Bl<U+200B>uz").
    private static bool IsInvisible(char ch) => char.IsControl(ch) || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format;
}

// GET /products?tags=<id,id>&tagMatch=all: the list keeps the models that carry any (default) or all of the given tags.
public sealed record ProductTagFilter(IReadOnlyList<Guid> TagIds, bool MatchAll)
{
    public string CacheKey => $"{(MatchAll ? "all" : "any")}:{string.Join(',', TagIds.Order())}";

    // Null when no tag is asked; ArgumentException (400) for an id that is not one or too many tags.
    public static ProductTagFilter? Parse(string? tags, string? tagMatch)
    {
        if (string.IsNullOrWhiteSpace(tags)) return null;
        var ids = new List<Guid>();
        foreach (var part in tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Guid.TryParse(part, out var id)) throw new ArgumentException("Etiket filtresi geçersiz.", nameof(tags));
            if (!ids.Contains(id)) ids.Add(id);
        }
        if (ids.Count == 0) return null;
        if (ids.Count > ProductTagNamePolicy.MaxTagsPerFilter) throw new ArgumentException($"En fazla {ProductTagNamePolicy.MaxTagsPerFilter} etiketle filtrelenebilir.", nameof(tags));
        var all = tagMatch?.Trim().ToUpperInvariant() switch
        {
            null or "" or "ANY" => false,
            "ALL" => true,
            _ => throw new ArgumentException("Etiket eşleşmesi 'any' ya da 'all' olmalı.", nameof(tagMatch))
        };
        return new(ids, all);
    }
}

// A tag as a list row shows it.
public sealed record ProductTagChipView(Guid Id, string Name);
// A tag with the number of products list rows (models) that carry it.
public sealed record ProductTagView(Guid Id, string Name, int ModelCount, DateTimeOffset UpdatedAt);
public sealed record ProductTagListView(IReadOnlyList<ProductTagView> Items);
public sealed record SaveProductTagCommand(string? Name);
public sealed record ProductTagDeletedView(Guid Id, int RemovedModelCount);
// Adds and removes tags on the models of the given cards in one transaction (a card stands for its whole model, as a row of
// the list does). A tag both added and removed is refused.
public sealed record ProductTagAssignmentCommand(IReadOnlyList<Guid>? ProductIds, IReadOnlyList<Guid>? AddTagIds, IReadOnlyList<Guid>? RemoveTagIds);
public sealed record ProductTagAssignmentResult(int ModelCount, int AddedCount, int RemovedCount);
