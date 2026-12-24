namespace MarketplaceHub.Application;

// Which picks of "Platformlarda Güncelle" Hepsiburada gets in a narrow request: the identity (hbSku, merchantSku) and the picked fields
// alone, so an empty required attribute (Menşei) holds none of them (owner: Görseller 12 Dec 2026, Ürün Adı and Açıklama 23 Dec 2026).
// Source: the product update's own description, offline hepsiburada-api-son.md:2817, asks for only the fields to change so that
// Hepsiburada's enriched values are not overwritten; its request table (:2722-2737) lists productName, productDescription and
// image1-image10 as fields of one item, and its sample carries them together. A pick with any other field goes as the whole package.
public static class HepsiburadaNarrowContent
{
    // Sahibin tek ürün denemesi görülünce açılır (23 Aralık 2026). Until then Ürün Adı and Açıklama go narrow only from the product's own
    // editor; a send from the Ürünler list keeps the whole package. The web keeps the same value (hepsiburada-narrow-content.ts).
    public const bool BulkEnabled = false;

    // Görseller alone goes narrow from both, as since 12 Dec 2026.
    public static bool Goes(IReadOnlySet<string> codes, bool bulk) => IsNarrow(codes) && (!bulk || BulkEnabled || codes.Count == 1 && codes.Contains(ProductUpdateFields.Images));

    public static bool WaitsForBulk(IReadOnlySet<string> codes, bool bulk) => IsNarrow(codes) && !Goes(codes, bulk);

    private static bool IsNarrow(IReadOnlySet<string> codes) =>
        codes.Count > 0 && codes.All(code => code is ProductUpdateFields.Title or ProductUpdateFields.Description or ProductUpdateFields.Images);
}
