using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// The marketplace's required category attributes a product update cannot fill (owner, 23 Dec 2026): an empty one stops only the
// request that needs it. A composer given this object notes them and builds on; given none (Yayınla, the publish check) it refuses on
// the first, as a new product never goes without them. The update composer then decides by what the pick sends: a request
// without attributes goes, the one that needs them is held (Held) or, with nothing else to send, refused (Refusal).
internal sealed class RequiredAttributeGaps
{
    private readonly List<string> unmapped = [];
    private readonly List<string> empty = [];

    private bool vatMissing;

    public bool Any => unmapped.Count > 0 || empty.Count > 0 || vatMissing;

    // Hepsiburada's package carries the product model's KDV rate (OfferModelVat): without one it waits as for an empty attribute.
    public void VatMissing() => vatMissing = true;

    public void Unmapped(string attribute) => Add(unmapped, attribute);

    // A field no panel attribute is mapped to is empty on every variant too: it keeps the first, more useful reason.
    public void Empty(IEnumerable<string> attributes)
    {
        foreach (var attribute in attributes)
            if (!unmapped.Contains(attribute.Trim())) Add(empty, attribute);
    }

    internal const string DeliveryEmptyMessage = "Teslimat Süresi gönderilemedi: ürün kartında teslimat süresi yok. Ürün kartına teslimat süresini girip tekrar deneyin.";

    // whole: the request carries the whole product (Hepsiburada's package, a card Trendyol has not approved yet); else it is
    // the attribute list alone, which the marketplace takes only complete. rest: why nothing else of the pick could go either
    // (the delivery time picked beside it is empty too), so both reasons are named at once.
    public ServiceResult<ProductUpdateDraft> Refusal(string platform, bool whole, string? rest = null) => ServiceResult<ProductUpdateDraft>.Fail(Code,
        (whole ? $"{platform} bu değişikliği ürünün bütün bilgileriyle alır; " : $"{platform} kategori özelliklerini yalnız tam listeyle alır; ") + $"{Reason} gönderilmedi. {ToDo}{(rest is null ? "" : $" {rest}")}", 422);

    // Ürün Adı or Açıklama sent from the Ürünler list, where Hepsiburada still gets the whole package (HepsiburadaNarrowContent.BulkEnabled):
    // the same stop, saying where they go on their own.
    public ServiceResult<ProductUpdateDraft> ListPackageRefusal() => ServiceResult<ProductUpdateDraft>.Fail(Code,
        $"Ürünler listesinden güncellemede ürün bilgileri Hepsiburada'ya tek pakette gider; {Reason} gönderilmedi. {ToDo} Ürün Adı ve Açıklama, ürünün düzenleme ekranındaki Hızlı Güncelle ile tek başına gider.", 422);

    private string Code => empty.Count > 0 ? "REQUIRED_ATTRIBUTE_MISSING" : unmapped.Count > 0 ? "REQUIRED_ATTRIBUTE_MAPPING_REQUIRED" : OfferModelVat.RequiredCode;

    public ProductUpdateHeld HeldAttributes() =>
        new($"Kategori Özellikleri gönderilmedi, {Reason} liste tamamlanmıyor. Seçilen öteki bilgiler gidiyor. {ToDo}", [ProductUpdateFields.Attributes]) { Code = Code };

    public ProductUpdateHeld HeldPackage(IReadOnlyList<string> fields) =>
        new($"Ürün bilgileri gönderilmedi, tek pakette gidiyor ve {Reason} paket tamamlanmıyor. Yalnız Teslimat Süresi gidiyor. {ToDo}", fields) { Code = Code };

    // "Menşei zorunlu ve boş olduğu için", "Kumaş zorunlu ve eşlenmemiş olduğu için"
    private string Reason => string.Join(", ", new[] { Named(empty, "zorunlu ve boş"), Named(unmapped, "zorunlu ve eşlenmemiş"), vatMissing ? "KDV Oranı girilmemiş" : null }.OfType<string>()) + " olduğu için";

    private string ToDo => string.Join(" ", new[] { AttributesToDo, vatMissing ? "Ürünü açıp KDV Oranı seçip kaydedin." : null }.OfType<string>());

    private string? AttributesToDo => (empty.Count > 0, unmapped.Count > 0) switch
    {
        (true, true) => "Boş alanı ürünün Kategori Özellikleri'nde doldurun, eşlenmemişi Eşleştirmeler › Kategori Eşleme'de eşleyin.",
        (true, false) => "Ürünün Kategori Özellikleri'nde doldurun.",
        (false, false) => null,
        _ => "Eşleştirmeler › Kategori Eşleme'de eşleyin."
    };

    private static string? Named(List<string> names, string state) => names.Count == 0 ? null : $"{string.Join(", ", names)} {state}";

    private static void Add(List<string> names, string attribute)
    {
        if (!names.Contains(attribute.Trim())) names.Add(attribute.Trim());
    }
}
