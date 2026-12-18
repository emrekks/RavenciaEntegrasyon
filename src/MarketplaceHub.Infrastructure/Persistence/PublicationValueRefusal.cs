namespace MarketplaceHub.Infrastructure.Persistence;

// The refusal a publication composer gives for a panel value it cannot send: one text for Trendyol and Hepsiburada, naming
// the field and the value in plain words. The composers refuse it whether the marketplace field is required or optional
// (only a field the product leaves empty goes without a word), and the publish check in the web blocks exactly these
// values (publication-attribute-readiness.ts › checkFieldValues; the cases both run are in
// src/MarketplaceHub.Web/src/features/catalog/publication-value-rule.cases.json). Live 18 Dec 2026: an optional Ürün Detayı
// value ("Yıkamalı", "Bağlama Detaylı") without a mapping showed only a yellow warning, and three sends were refused.
// The unmapped text keeps the shape the editor's toast joins per attribute (publication-phrases.ts › missingMapping).
internal static class PublicationValueRefusal
{
    public const string Code = "ATTRIBUTE_VALUE_MAPPING_REQUIRED";

    // "'Ürün Detayı: Yıkamalı' için doğrulanmış Trendyol değer eşlemesi yok. …"
    public static string Unmapped(string platform, string attribute, string value) =>
        $"'{Label(attribute, value)}' için doğrulanmış {platform} değer eşlemesi yok. Eşleştirmeler › Kategori Eşleme'de kategorinin Kategori Özellikleri penceresinden bu panel değerini bir {platform} değeriyle eşleyin.";

    // A mapping that points at a value the marketplace's current list no longer holds (or holds as inactive).
    public static string Stale(string platform, string attribute, string value) =>
        $"'{Label(attribute, value)}' için {platform} değer eşlemesi güncel değer listesinde yok veya değer artık etkin değil. Eşleştirmeler › Kategori Eşleme'de kategorinin Kategori Özellikleri penceresinden bu panel değerini güncel bir {platform} değeriyle yeniden eşleyin.";

    // One panel value mapped to several marketplace values where only one can go.
    public static string Ambiguous(string platform, string attribute, string value) =>
        $"'{Label(attribute, value)}' birden fazla {platform} değerine eşlenmiş. Ürün gönderimi için eşlemeyi tek bir karşılığa indirin.";

    private static string Label(string attribute, string value)
    {
        var name = attribute.Trim();
        var text = value.Trim();
        return text.Length == 0 ? name : name.Length == 0 ? text : $"{name}: {text}";
    }
}
