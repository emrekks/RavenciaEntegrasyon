namespace MarketplaceHub.Infrastructure.Persistence;

// The refusal a publication composer gives for a panel value it cannot send: one text for Trendyol and Hepsiburada, naming
// the field and the value in plain words. Hepsiburada refuses it whether the marketplace field is required or optional; Trendyol
// refuses it on a required field and leaves an optional field's value out (owner, 19 Dec 2026; only a field the product leaves
// empty goes without a word anywhere), and the publish check in the web blocks or warns on exactly these values
// (publication-attribute-readiness.ts › checkFieldValues; the cases both run are in
// src/MarketplaceHub.Web/src/features/catalog/publication-value-rule.cases.json). Live 18 Dec 2026: an optional Ürün Detayı
// value ("Yıkamalı", "Bağlama Detaylı") without a mapping showed only a yellow warning, and three sends were refused.
// The unmapped text keeps the shape the editor's toast joins per attribute (publication-phrases.ts › missingMapping).
internal static class PublicationValueRefusal
{
    public const string Code = "ATTRIBUTE_VALUE_MAPPING_REQUIRED";

    private const string WherePrefix = "Eşleştirmeler › Kategori Eşleme'de kategorinin Kategori Özellikleri penceresinden bu panel değerini";

    // stale: the value has a mapping, but not to a value the marketplace's current list holds as active.
    public static string For(string platform, string attribute, string value, bool stale) =>
        stale ? Stale(platform, attribute, value) : Unmapped(platform, attribute, value);

    // "'Ürün Detayı: Yıkamalı' için doğrulanmış Trendyol değer eşlemesi yok. …"
    public static string Unmapped(string platform, string attribute, string value) =>
        $"'{Label(attribute, value)}' için doğrulanmış {platform} değer eşlemesi yok. {WherePrefix} bir {platform} değeriyle eşleyin.";

    // A mapping that points at a value the marketplace's current list no longer holds (or holds as inactive).
    public static string Stale(string platform, string attribute, string value) =>
        $"'{Label(attribute, value)}' için {platform} değer eşlemesi güncel değer listesinde yok veya değer artık etkin değil. "
        + $"{WherePrefix} güncel bir {platform} değeriyle yeniden eşleyin.";

    // One panel value mapped to several marketplace values where only one can go.
    public static string Ambiguous(string platform, string attribute, string value) =>
        $"'{Label(attribute, value)}' birden fazla {platform} değerine eşlenmiş. Ürün gönderimi için eşlemeyi tek bir karşılığa indirin.";

    // A typed value on a field that takes only the marketplace's list.
    public static string FreeValue(string attribute, string? typed) => string.IsNullOrWhiteSpace(typed)
        ? $"'{attribute}' serbest değer kabul etmiyor; doğrulanmış değer eşlemesi gerekir."
        : $"'{attribute}' serbest değer kabul etmiyor ('{typed.Trim()}'); listeden bir değer seçip eşleyin.";

    // The refusal of a send that would leave out values Trendyol may hold (PublicationLeftOutHistory), naming every one of them,
    // comma separated (owner, 19 Dec 2026: the second, Koleksiyon, was not shown). One value keeps its own text (For).
    public static string ForMany(string platform, IReadOnlyList<PublicationLeftOutValue> values)
    {
        if (values.Count == 1) return For(platform, values[0].Attribute, values[0].Value, values[0].Stale);
        static string Labels(IEnumerable<PublicationLeftOutValue> items) => string.Join(", ", items.Select(item => $"'{Label(item.Attribute, item.Value)}'"));
        var unmapped = values.Where(value => !value.Stale).ToList();
        var stale = values.Where(value => value.Stale).ToList();
        var said = new List<string>();
        if (unmapped.Count > 0) said.Add($"{Labels(unmapped)} için doğrulanmış {platform} değer eşlemesi yok.");
        if (stale.Count > 0) said.Add($"{Labels(stale)} için {platform} değer eşlemesi güncel değer listesinde yok veya değer artık etkin değil.");
        return $"{string.Join(" ", said)} {WherePrefix} birer güncel {platform} değeriyle eşleyin.";
    }

    private static string Label(string attribute, string value)
    {
        var name = attribute.Trim();
        var text = value.Trim();
        return text.Length == 0 ? name : name.Length == 0 ? text : $"{name}: {text}";
    }
}
