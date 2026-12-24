using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// What the panel says of the whole send that follows a PTT AVM partial one its check did not prove (PriceStockService,
// PttAvmPartialVariantPolicy). goes: whether that send is queued; with the connection's automatic price and stock sends off it is not,
// and nothing sends it by itself later, so the owner is told how to.
internal static class PttAvmWholeResend
{
    private const string Held = "Otomatik fiyat ve stok gönderimi kapalı olduğu için ürün bütün olarak yeniden gönderilmedi; "
        + "gönderimi açtıktan sonra Stok ve Fiyatı Yeniden Gönder ile gönderin.";

    internal static string UnsafeTail(bool goes) => "PttAVM'de yalnız değişen varyantı göndermek bu bağlantıda kalıcı olarak kapatıldı"
        + (goes ? "; ürünler tüm varyantları, güncel stok ve fiyatlarıyla yeniden gönderiliyor." : $". {Held}");

    internal static string UnprovenTail(PttAvmPartialVerdict verdict, bool goes) => (verdict == PttAvmPartialVerdict.Unreadable, goes) switch
    {
        (true, true) => "Sonuç bilinmiyor; ürün ailesi bütün olarak (tüm varyantlar ve fiyatlarıyla) yeniden gönderiliyor.",
        (true, false) => $"Sonuç bilinmiyor. {Held}",
        (false, true) => "Ürün ailesi güvenli tarafta kalmak için bütün olarak yeniden gönderiliyor.",
        (false, false) => Held
    };

    internal static string UnknownNotice(IReadOnlyList<string> productCodes, bool goes) =>
        $"PttAVM'de {string.Join(", ", productCodes.Take(5))} ürününe yalnız stoğu değişen varyant gönderildi, ancak gönderimden sonra ürün "
        + "PttAVM'den okunamadı; sonuç bilinmiyor. "
        + (goes ? "Ürün tüm varyantları, güncel stok ve fiyatlarıyla yeniden gönderiliyor." : Held);

    internal static string UnsafeNotice(IReadOnlyList<string> productCodes, bool goes) =>
        $"PttAVM'de {string.Join(", ", productCodes.Take(5))} ürününe yalnız stoğu değişen varyant fiyatsız gönderildi ve kontrol, "
        + "PttAVM'nin gönderilmeyen varyantları veya fiyatları değiştirdiğini gösterdi. "
        + (goes ? "Ürün tüm varyantları, güncel stok ve fiyatlarıyla yeniden gönderiliyor." : Held)
        + " Bu bağlantıda PttAVM gönderimleri artık hep tüm varyant listesiyle gidiyor.";
}
