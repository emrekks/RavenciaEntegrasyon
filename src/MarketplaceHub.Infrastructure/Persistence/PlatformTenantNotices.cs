using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// What "Firmaya Bildir" writes to a workspace's own bell: one fixed text per kind of problem, the same the administrator reads before it is sent.
// It names the marketplace and a number, nothing else.
public static class PlatformTenantNotices
{
    // The same problem of the same store is told once in this time.
    public static readonly TimeSpan Pause = TimeSpan.FromHours(12);
    public const string ActionLabel = "İşe Git";

    internal sealed record Text(string Title, string Message, string Category, string Href);

    // "admin-request:{kind}:{store or -}:"; the bell's rows of one sending add its second and their reader.
    internal static string KeyOf(string kind, Guid? connectionId) => $"{PanelNotificationPolicy.AdminRequestKeyPrefix}{kind}:{(connectionId is { } id ? id.ToString("N") : "-")}:";

    // Null: the workspace has nothing to do about it, or it is told in another way.
    internal static Text? Of(string kind, Guid? connectionId, string? platformCode, int count, string? code = null)
    {
        var provider = platformCode is not null && !OrderReadStallPolicy.MarketplacePlatforms.Contains(platformCode);
        var store = provider ? "Trendyol E-Faturam" : MarketplaceDisplayNames.Of(platformCode, "Pazaryeri");
        string Connection(string tab) => connectionId is { } id ? $"/integrations?baglanti={id:D}&sekme={tab}" : "/integrations";
        // The invoice provider: an account, no store.
        if (provider)
            return kind switch
            {
                PlatformProblemKinds.KeyRejected => new($"{store} Bilgileri Yenilenmeli",
                    $"{store} kayıtlı e-posta ve parolanızı artık kabul etmiyor; fatura kesilemiyor. Bilgilerinizi Entegrasyonlar'da yeniden girin.", "CONNECTION", Connection("magaza")),
                PlatformProblemKinds.StoreTestFailed => new($"{store} Bağlantısı Çalışmıyor", $"{store} hesabınızın bağlantı testi geçmedi. Bilgilerini Entegrasyonlar'da kontrol edip Bağlantıyı Test Et'e basın.", "CONNECTION", Connection("magaza")),
                PlatformProblemKinds.StoreUntested => new($"{store} Bağlantısı Test Edilmedi", $"{store} hesabınız test edilmediği için fatura kesilemiyor. Entegrasyonlar'da Bağlantıyı Test Et'e basın.", "CONNECTION", Connection("magaza")),
                PlatformProblemKinds.StoreElsewhere => new($"{store} Hesabı Başka Bir Çalışma Alanında Kayıtlı",
                    $"Bu {store} hesabı panelde başka bir çalışma alanında kayıtlı olduğu için burada açılamıyor. Doğru hesabın bilgilerini girin.", "CONNECTION", Connection("magaza")),
                PlatformProblemKinds.AccessMissing => new($"{store} Hesabının Yetkisi Eksik",
                    $"{store} bu hesapla bazı işlemlere izin vermiyor. Hesabın yetkisini açın, sonra Entegrasyonlar'da Bağlantıyı Test Et'e basın.", "CONNECTION", Connection("magaza")),
                _ => null
            };
        // The two lists open on what the line counts: the refusals that stand, the invoices that wait to be looked at.
        const string problems = "/jobs?sekme=sorunlar";
        string sends = $"/jobs?sekme=loglar&kayit=gonderimler&ret={kind}&magaza={connectionId:D}", invoices = $"/invoices?tab=REVIEW&platforms={platformCode}";
        return kind switch
        {
            PlatformProblemKinds.KeyRejected => new($"{store} Anahtarı Yenilenmeli",
                $"{store} kayıtlı anahtarınızı artık kabul etmiyor; bu mağazada aktarım çalışmıyor. Yeni anahtarı {store} panelinizden alıp Entegrasyonlar'da girin.", "CONNECTION", Connection("magaza")),
            PlatformProblemKinds.StoreTestFailed => new($"{store} Bağlantısı Çalışmıyor", $"{store} mağazanızın bağlantı testi geçmedi. Bilgilerini Entegrasyonlar'da kontrol edip Bağlantıyı Test Et'e basın.", "CONNECTION", Connection("magaza")),
            PlatformProblemKinds.StoreUntested => new($"{store} Bağlantısı Test Edilmedi", $"{store} mağazanız test edilmediği için siparişleri okunmuyor. Entegrasyonlar'da Bağlantıyı Test Et'e basın.", "CONNECTION", Connection("magaza")),
            PlatformProblemKinds.StoreElsewhere => new($"{store} Mağazası Başka Bir Hesapta Kayıtlı",
                $"Bu {store} mağazası panelde başka bir çalışma alanında kayıtlı olduğu için burada açılamıyor. Doğru mağazanın bilgilerini girin.", "CONNECTION", Connection("magaza")),
            PlatformProblemKinds.AccessMissing => new($"{store} Hesabının İzni Eksik",
                $"{store} bu anahtarla bazı bilgilere erişim vermiyor. {store} panelinizde anahtarın izinlerini açın, sonra Entegrasyonlar'da Bağlantıyı Test Et'e basın.", "CONNECTION", Connection("magaza")),
            PlatformProblemKinds.SendsHeld => new("Gönderimler Siparişleri Bekliyor",
                "Mağazalarınızın siparişleri okunamadığı için stok, fiyat ve ürün gönderimi başlamadı. Entegrasyonlar'da bağlantılarınızı kontrol edin.", "CONNECTION", "/integrations"),
            PlatformProblemKinds.OrdersUnreadable => new($"{count} Sipariş İçeri Alınamadı", $"{store} mağazanızda {count} sipariş panele alınamadı. Nedenini ve yapılacağı Okunamayan Siparişler'de görün.", "ORDER", "/orders/unreadable"),
            PlatformProblemKinds.ReturnsUnreadable => new($"{count} İade İçeri Alınamadı", $"{store} mağazanızda {count} iade panele alınamadı. Nedenini ve yapılacağı Okunamayan İadeler'de görün.", "RETURN", "/returns/unreadable"),
            PlatformProblemKinds.PriceRejected => new($"{store}: {count} Fiyat Reddedildi", $"{store} {count} bedenin fiyatını kabul etmedi; orada eski fiyat duruyor. Nedenini Loglar'da görüp fiyatı düzeltin.", "PRODUCT", sends),
            PlatformProblemKinds.StockRejected => new($"{store}: {count} Stok Reddedildi", $"{store} {count} bedenin stoğunu kabul etmedi; orada eski stok duruyor. Nedenini Loglar'da görün.", "PRODUCT", sends),
            PlatformProblemKinds.PriceStockRejected => new($"{store}: {count} Fiyat ve Stok Reddedildi", $"{store} {count} bedenin fiyatını ve stoğunu kabul etmedi; orada eskileri duruyor. Nedenini Loglar'da görün.", "PRODUCT", sends),
            PlatformProblemKinds.SendsFailed => new($"{store}: Stok ve Fiyat Gönderimi Tamamlanamadı", $"{store} mağazanıza {count} stok ve fiyat gönderimi tamamlanamadı. Nedenini Sorunlar'da görün.", "PRODUCT", problems),
            PlatformProblemKinds.StockDifference => new($"{store}: {count} Bedende Stok Farkı",
                $"{store} mağazanızda {count} bedenin stoğu paneldekinden farklı. Farkı Pazaryeri Karşılaştırması'nda görüp gönderin.", "PRODUCT", "/jobs?sekme=pazaryeri-karsilastirma"),
            PlatformProblemKinds.ProductSendFailed => new($"{store}: {count} Ürün Gönderimi Tamamlanamadı", $"{store} mağazanıza {count} ürün gönderimi tamamlanamadı. Nedenini Sorunlar'da görün.", "PRODUCT", problems),
            PlatformProblemKinds.InvoiceProblem when code == PlatformProblemCodes.ToCorrect => new($"{store}: {count} Fatura Düzeltme Bekliyor",
                $"{store} siparişlerinizde {count} fatura, iptal ya da iadeden önce kesilmiş. Faturayı iptal edin ya da iade faturası kesin, sonra Faturalar'da çözüldü olarak işaretleyin.", "INVOICE", invoices),
            PlatformProblemKinds.InvoiceProblem => new($"{store}: {count} Faturada Sorun", $"{store} siparişlerinizden {count} fatura kesilemedi, pazaryerine iletilemedi ya da düzeltme bekliyor. Faturalar'da görün.", "INVOICE", invoices),
            PlatformProblemKinds.ListingMissing => new($"{store}: {count} İlan Bulunamadı", $"{store} mağazanızda {count} ürünün ilanı bulunamadı; stok ve fiyatı gitmiyor. Sorunlar'da görün.", "PRODUCT", problems),
            PlatformProblemKinds.OfferUnsendable => new($"{store}: {count} Ürün Gönderilemiyor", $"{count} ürünün stok ve fiyatı {store} mağazanıza gönderilemiyor. Nedenini Sorunlar'da görün.", "PRODUCT", problems),
            PlatformProblemKinds.OrderLineUnmatched => new($"{count} Sipariş Satırı Eşleşmedi", $"{store} siparişlerinizde {count} satır paneldeki bir ürünle eşleşmedi; stoğu düşmedi. Sorunlar'da eşleştirin.", "ORDER", problems),
            PlatformProblemKinds.StockShortfall => new($"{count} Üründe Stok Yetersiz", $"{count} üründe elinizdekinden çok satış var. Sorunlar'da görün.", "PRODUCT", problems),
            PlatformProblemKinds.WorkFailed => new($"{count} İş Tamamlanamadı", $"{count} iş tamamlanamadı ve sizden karar bekliyor. Sorunlar'da görün.", "JOB", problems),
            _ => null
        };
    }
}
