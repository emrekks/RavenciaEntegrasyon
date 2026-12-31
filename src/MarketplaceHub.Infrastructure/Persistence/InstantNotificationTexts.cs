using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// What InstantNotificationService tells the owner about a webhook that is closed, or that the external write switches keep
// from being opened or closed. platform is the marketplace's display name; closedSwitch is the write switch that is off
// (ServerSwitch or ConnectionSwitch), null with both on.
internal static class InstantNotificationTexts
{
    public const string ServerSwitch = "sunucuda";
    public const string ConnectionSwitch = "bağlantıda";
    private const string OrdersMeanwhile = "siparişler bu sürede düzenli kontrolle gelir";

    // What a note after Pasife Al (active: false) or activation says, as a code the screen titles it by; null without a note.
    public static string? NoticeCode(bool active, string? notice) =>
        notice is null ? null : active ? WebhookNoticeCodes.NotOpened : notice == InstantNotificationService.HepsiburadaPauseNote ? WebhookNoticeCodes.ByHand : WebhookNoticeCodes.NotClosed;

    // Webhook'u Aç / Kapat with the external writes off; action: "açılmadı", "kapatılmadı".
    public static string Refused(string platform, string action, string closedSwitch) => closedSwitch == ServerSwitch
        ? $"Sunucuda dış yazma kapalı olduğu için webhook {platform}'da {action}. Bu anahtar Entegrasyonlar sayfasından açılamaz; sunucu ayarında açıldıktan sonra yeniden deneyin."
        : $"{platform} bağlantısında dış yazma kapalı olduğu için webhook {platform}'da {action}. Entegrasyonlar sayfasından dış yazma anahtarını açıp yeniden deneyin.";

    // Pasife Al with the external writes off. Trendyol sets a webhook passive; Shopify's would be removed.
    public static string NotPaused(string platform, bool setsPassive, string closedSwitch) =>
        $"{platform} webhook'u {(setsPassive ? "pasife alınmadı" : "kapatılmadı")}: {closedSwitch} dış yazma kapalı. Bağlantı pasifken gelen bildirimler yine işlenmez; dış yazma açılınca panel saatte bir yeniden dener.";

    // Activation that did not open the webhook Pasife Al closed; failure: null while the external writes are off.
    // first: a new store's first webhook (NewStoreWebhook), which nothing had closed.
    public static string NotResumed(string platform, string? failure, string? closedSwitch, bool first = false) => failure is not null
        ? $"{platform} webhook'u {(first ? "" : "yeniden ")}açılamadı. Neden: {failure.TrimEnd('.')}. Webhook bölümünden Webhook'u Aç'a basın; panel saatte bir yeniden dener, {OrdersMeanwhile}."
        : $"{platform} webhook'u {(first ? "" : "yeniden ")}açılmadı: {closedSwitch} dış yazma kapalı. Dış yazma açılınca panel saatte bir yeniden dener; {OrdersMeanwhile}.";

    // A new store's webhook, before the marketplace is asked: read only when that call was cut off midway.
    public static string Opening(string platform) => $"{platform} webhook'u mağazayla birlikte açılıyor; yarıda kalırsa panel saatte bir yeniden dener.";

    // A registration the panel has as open that the marketplace no longer has (missing) or holds only in part / passive.
    // retried: the hourly upkeep opens it once the writes are on (a Trendyol webhook that is gone is left to the owner).
    public static string NotReopened(string platform, bool missing, bool retried, string closedSwitch) =>
        $"{platform}'da bu bildirim kaydı {(missing ? "bulunamadı" : "eksik ya da durdurulmuş")}; {closedSwitch} dış yazma kapalı olduğu için panel yeniden açmıyor. "
        + (retried ? "Dış yazma açılınca panel saatte bir yeniden dener" : "Dış yazmayı açtıktan sonra webhook'u kapatıp yeniden açın") + $"; {OrdersMeanwhile}.";

    // The marketplace no longer has the webhook the panel opened (Trendyol): only the owner opens it anew.
    public static string Gone(string platform, string? closedSwitch) => closedSwitch is not null
        ? NotReopened(platform, missing: true, retried: false, closedSwitch)
        : $"{platform}'da bu bildirim kaydı bulunamadı. Webhook bölümünden Webhook'u Kapat'a, sonra Webhook'u Aç'a basın; {OrdersMeanwhile}.";

    // The writes are on again but the marketplace did not take the opening: the note the closed switch left says why instead.
    public static string NotRestored(string platform, string? failure) =>
        $"{platform}'da eksik ya da durdurulmuş bildirim kaydı yeniden açılamadı. Neden: {(failure ?? $"{platform}'a ulaşılamadı").TrimEnd('.')}. Panel saatte bir yeniden dener; {OrdersMeanwhile}.";

    // A registration the panel has as open, by its state. removesSubscriptions: the marketplace removes a failing webhook
    // (Shopify) instead of setting it passive (Trendyol), and the hourly upkeep makes a removed one again.
    public static string Registered(string platform, bool removesSubscriptions, string state, bool healthy, int readMinutes, string? closedSwitch) => state switch
    {
        "MISSING" or "PASSIVE" when closedSwitch is not null => NotReopened(platform, state == "MISSING", retried: state == "PASSIVE" || removesSubscriptions, closedSwitch),
        "MISSING" => $"{platform}'da bu bildirim kaydı bulunamadı; kapatıp yeniden açabilirsiniz.",
        "PASSIVE" when removesSubscriptions => $"{platform} bildirim aboneliklerinin bir kısmını kaldırmış; panel bir saat içinde yeniden oluşturur.",
        "PASSIVE" => $"{platform} bildirimleri durdurmuş; panel bir saat içinde yeniden açar.",
        "WAITING" when !healthy => $"Henüz bildirim gelmedi: webhook açıldıktan sonra gelen sipariş için {platform}'dan bildirim gelmedi. Siparişler düzenli kontrolle {readMinutes} dakikada bir gelmeye devam ediyor.",
        "WAITING" => $"Henüz bildirim gelmedi; {platform} ilk yeni siparişte ya da sipariş değişikliğinde bildirim gönderir. O zamana kadar sipariş kontrolü {readMinutes} dakikada bir yapılıyor.",
        "QUIET" => $"Son siparişin bildirimi {platform}'dan gelmedi; sipariş kontrolü {readMinutes} dakikada bir sürüyor.",
        _ => $"Bildirimler düzenli geliyor; sipariş kontrolü yedek olarak {readMinutes} dakikada bir yapılıyor."
    };

    // The webhook Pasife Al closed: opened again with the connection, by Webhook'u Aç or by the hourly retry.
    public static string Paused(string platform, bool connectionActive, string? closedSwitch) => (connectionActive, closedSwitch is not null) switch
    {
        (true, true) => NotResumed(platform, null, closedSwitch),
        (true, false) => $"{platform} webhook'u yeniden açılamadı. Webhook bölümünden Webhook'u Aç'a basın; panel saatte bir yeniden dener, {OrdersMeanwhile}.",
        (false, true) => $"{platform} webhook'u bağlantı pasife alınırken kapatıldı. Bağlantı yeniden etkinleşince panel webhook'u dış yazma açıksa kendiliğinden açar; şu an {closedSwitch} dış yazma kapalı.",
        _ => $"{platform} webhook'u bağlantı pasife alınırken kapatıldı. Bağlantı yeniden etkinleşince panel webhook'u kendiliğinden açar."
    };

    // Hepsiburada's definition is made by hand; missed: an order came without its notification, silent: none for a while.
    public static string HepsiburadaStatus(string state, bool missed, bool silent) => state switch
    {
        "WAITING" when missed => "Bilgiler hazırlandıktan sonra gelen sipariş için Hepsiburada'dan bildirim gelmedi; Hepsiburada'ya tanımın bu adres ve şifreyle yapıldığını sorun. Siparişler düzenli kontrolle gelmeye devam ediyor.",
        "WAITING" => "Bilgiler hazırlandığından beri yeni sipariş gelmedi; Hepsiburada adresi tanımladıysa ilk siparişle bildirim gelir. O zamana kadar siparişler düzenli kontrolle gelir.",
        "QUIET" => "Son bildirimden sonra gelen sipariş için Hepsiburada'dan bildirim gelmedi; siparişler düzenli kontrolle gelmeye devam ediyor. Hepsiburada'dan webhook tanımını kontrol etmesini isteyin.",
        _ when silent => "Bildirimler çalışıyor; son bildirimden bu yana yeni sipariş gelmedi. Sipariş kontrolü yedek olarak 8 dakikada bir yapılıyor.",
        _ => "Bildirimler geliyor; sipariş kontrolü yedek olarak 8 dakikada bir yapılıyor."
    };
}
