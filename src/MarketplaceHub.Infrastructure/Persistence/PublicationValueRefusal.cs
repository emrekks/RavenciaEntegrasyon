namespace MarketplaceHub.Infrastructure.Persistence;

// The refusal a publication composer gives for a panel value it cannot send: one text for Trendyol, Hepsiburada, N11 and Pazarama,
// naming the field and the value in plain words. All but Trendyol refuse it whether the marketplace field is required or optional; Trendyol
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

    // A variant's option whose text is no active value of the panel's list: there is nothing to map yet, so the variants are what is fixed.
    // field: the store's field, named when the panel attribute feeds several.
    public static string OptionOutsideList(string option, string value, string? field = null) =>
        $"{(field is null ? "" : $"'{field}' alanı: ")}'{Label(option, value)}' seçeneği panelin etkin değerleri arasında yok. Ürün Varyantları adımında listeden bir değer seçin ya da bu değeri listeye ekleyin.";

    // A variant's option that cannot go. match: the panel value found for it by the inch mark alone (SizeMarks.Option: 34 for the panel's 34"),
    // with no mapping of the variant's own size; the panel holds the two under one value, so the mapping is what is fixed, never the list.
    public static string Option(string platform, VariantOptionRow option, SizeMarks.OptionMatch? match, string? field = null) => match is null
        ? OptionOutsideList(option.Label, option.ValueLabel, field)
        : $"{(field is null ? "" : $"'{field}' alanı: ")}'{Label(option.Label, option.ValueLabel)}' için {platform} değer eşlemesi yok; bu beden panelde '{match.Value.Value.Trim()}' değeriyle duruyor. "
            + $"{WherePrefix} {platform} listesindeki '{option.ValueLabel.Trim()}' değeriyle de eşleyin.";

    // The refusal of a send that would delete values Trendyol may hold (PublicationLeftOutHistory): every one named, comma separated
    // (owner, 19 Dec 2026: the second, Koleksiyon, was not shown), and why it stops: the list the send writes replaces Trendyol's.
    public static string WouldDelete(string platform, IReadOnlyList<PublicationLeftOutValue> values)
    {
        var labels = string.Join(", ", values.Select(value => $"'{Label(value.Attribute, value.Value)}'"));
        var why = values.Any(value => value.Stale) ? "eşlenmemiş ya da eşlemesi güncel değil" : "eşlenmemiş";
        return $"{labels} {platform}'da kayıtlı olabilir ve bu gönderimle silinirdi: panelde {platform} değeri {why}. "
            + $"{WherePrefix} {(values.Count == 1 ? "bir" : "birer")} güncel {platform} değeriyle eşleyin.";
    }

    // An update summary's line for a card that goes without such values (ProductUpdatePreviewService): a yellow warning there.
    public const string LeftOutCode = "ATTRIBUTE_VALUE_LEFT_OUT";
    public static string LeftOutNotice(string platform, IEnumerable<PublicationLeftOutValue> values) =>
        $"{platform}'a gönderilmeyecek (eşlenmemiş): {string.Join(", ", values.Select(LeftOutLabel))}";

    // The values a send goes without, as the owner reads them: "Ürün Detayı: Yıkamalı".
    public static string LeftOutLabel(PublicationLeftOutValue value) => Label(value.Attribute, value.Value);

    private static string Label(string attribute, string value)
    {
        var name = attribute.Trim();
        var text = value.Trim();
        return text.Length == 0 ? name : name.Length == 0 ? text : $"{name}: {text}";
    }
}
