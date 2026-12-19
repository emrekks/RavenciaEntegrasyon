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

    // A send that adds variants to a card already on Trendyol (ProductPublicationDraft.AddsToListing) joins its live content, where a
    // value left out of the request may not hold (Trendyol does not document it): it stops with the first left-out value's refusal,
    // as an update that sends the attribute list does (review of 19 Dec 2026). Only a card wholly new there goes without the value.
    public static string? AddingToListing(ProductPublicationDraft draft) =>
        draft.AddsToListing && draft.LeftOutValues.Count > 0 ? draft.LeftOutValues[0] : null;

    private static string Label(string attribute, string value)
    {
        var name = attribute.Trim();
        var text = value.Trim();
        return text.Length == 0 ? name : name.Length == 0 ? text : $"{name}: {text}";
    }
}
