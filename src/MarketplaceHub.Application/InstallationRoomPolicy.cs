using System.Globalization;

namespace MarketplaceHub.Application;

// Whether the server has room for one more workspace (tenant plan 5.3). Past a limit no new workspace is opened; nothing that runs is
// stopped. A figure that could not be read is unknown: it is shown as such and stops nothing.
public static class InstallationRoomPolicy
{
    public const string Disk = "DISK";
    public const string Backup = "BACKUP";
    public const string Queue = "QUEUE";
    public const string Connections = "CONNECTIONS";

    public const string LimitKeyPrefix = "Platform:Room:";
    // What the installation says of its workspaces: only a platform administrator sees these notices (PanelNotificationService).
    public const string KeyPrefix = "platform:";
    public const string StalledPrefix = KeyPrefix + "orders:";
    public const string SetupPrefix = KeyPrefix + "setup:";
    public const string FullPrefix = KeyPrefix + "limit:";
    public const string FirstSignInPrefix = KeyPrefix + "first-sign-in:";
    public const string StoreElsewherePrefix = KeyPrefix + "store-used-elsewhere:";
    public const string DeletedPrefix = KeyPrefix + "deleted:";
    private const string RoomPrefix = KeyPrefix + "room:";

    public const string Title = "Yeni Firma Alımı Durdu";
    public const string StalledTitle = "Siparişler Okunmuyor";
    public const string SetupTitle = "Mağaza Kurulumu Tamamlanmadı";
    public const string ProductsFullTitle = "Ürün Sınırı Doldu";
    public const string StorageFullTitle = "Dosya Alanı Doldu";
    public const string FirstSignInTitle = "Firma Sahibi İlk Kez Girdi";
    public const string StoreElsewhereTitle = "Bir Mağaza İki Firmada Bağlı";
    public const string DeletedTitle = "Firma Kalıcı Olarak Silindi";
    public const string ServerHref = "/admin/sunucu";
    public const string ServerActionLabel = "Sunucu Sayfasını Aç";
    public const string FirmActionLabel = "Firmayı Aç";

    // An older sign-in is no news; shorter than the notices are kept, so a notice that was removed is never written a second time.
    public static readonly TimeSpan FirstSignInNews = TimeSpan.FromDays(3);

    // Every key of this policy but the server's own figures is about one workspace.
    public static bool IsFirmKey(string clientKey) => clientKey.StartsWith(KeyPrefix, StringComparison.Ordinal) && !clientKey.StartsWith(RoomPrefix, StringComparison.Ordinal);

    // Its window in the Admin Paneli.
    public static string FirmHref(Guid tenantId) => $"/admin?firma={tenantId:D}";
    public static Guid? FirmOf(string? href) => href?.Split("?firma=") is [_, var id] && Guid.TryParse(id, out var firm) ? firm : null;

    // Percent; of the queue the seconds 95 of 100 of the installation's own jobs start within (the last half hour).
    public static double DefaultLimitOf(string code) => code switch { Queue => 5, Connections => 80, _ => 70 };

    public static bool IsOver(double? value, double limit) => value > limit;

    // Once a figure and Istanbul day.
    public static string ClientKey(string code, DateTimeOffset now) => $"{RoomPrefix}{code}:{Day(now)}";
    public static string StalledClientKey(Guid tenantId, DateTimeOffset now) => $"{StalledPrefix}{tenantId:N}:{Day(now)}";
    // Once a store, step and week (NewStoreStalls).
    public static string SetupClientKey(Guid connectionId, string step, DateTimeOffset now) => $"{SetupPrefix}{connectionId:N}:{step}:{now.UtcTicks / TimeSpan.TicksPerDay / 7}";
    // Once a limit: a bigger package that fills up as well is told again. What stays full is told again once a week, when the notice is removed.
    public static string FullClientKey(Guid tenantId, string what, long limit) => $"{FullPrefix}{tenantId:N}:{what}:{limit}";
    public static string FirstSignInClientKey(Guid tenantId) => $"{FirstSignInPrefix}{tenantId:N}";

    public static string Message(string code, double value, double limit)
    {
        var culture = CultureInfo.GetCultureInfo("tr-TR");
        var (now, most) = (value.ToString("0.#", culture), limit.ToString("0.#", culture));
        return (code switch
        {
            Disk => $"Sunucunun diski %{now} dolu; sınır %{most}.",
            Backup => $"Google Drive yedek alanı %{now} dolu; sınır %{most}.",
            Connections => $"Veritabanı bağlantılarının %{now} kadarı kullanılıyor; sınır %{most}.",
            _ => $"Senin işlerin kuyrukta {now} saniye bekliyor; sınır {most} saniye."
        }) + " Değer sınırın altına inene kadar yeni firma açılamaz; açık olanlar çalışmaya devam eder.";
    }

    // It names the workspace and its marketplaces, never an order or a buyer.
    public static string StalledMessage(string workspace, IReadOnlyCollection<string> marketplaces) =>
        $"{workspace} firmasında yeni sipariş okuması durdu: {string.Join(", ", marketplaces)}. Firmayı açınca hata nedeni görünür.";

    // One sentence a step of NewStoreSetupSteps; count: how many sizes it is about, 0 for a whole store.
    public static string SetupMessage(string workspace, string marketplace, string step, int count) =>
        $"{workspace} firmasının {marketplace} mağazasında " + step switch
        {
            NewStoreSetupSteps.Opening => "bağlantı iki saattir açılamadı.",
            NewStoreSetupSteps.Reads => "ilk okuma (siparişler, iadeler ya da listeler) bitmedi ya da durdu.",
            NewStoreSetupSteps.Products => "ürünler bir gündür okunup eşleşmedi; stok ve fiyat gönderimi bu yüzden başlamadı.",
            NewStoreSetupSteps.Offers => $"eşleşmiş {Sizes(count)} varyantın stok ve fiyat gönderimi açılmadı.",
            NewStoreSetupSteps.Approval => "ilk gönderim sahibini bekliyor: fiyatı yarıya inen ya da ikiye katlanan ürün var.",
            NewStoreSetupSteps.FirstSend => "ilk stok ve fiyat gönderimi zamanı geçtiği hâlde başlamadı.",
            NewStoreSetupSteps.Unsent => $"{Sizes(count)} varyantın stoğu ve fiyatı bir gündür gitmedi.",
            _ => "anlık sipariş bildirimi açılamadı; siparişler yalnız zamanlı okumayla geliyor."
        };

    private static string Sizes(int count) => count.ToString("N0", CultureInfo.GetCultureInfo("tr-TR"));

    public static string ProductsFullMessage(string workspace, int limit) =>
        $"{workspace} paketindeki {limit.ToString("N0", CultureInfo.GetCultureInfo("tr-TR"))} ürünün hepsini kullanıyor; yeni ürün ekleyemez. Yer açmak için paketini büyüt ya da bu firmaya özel sınır ver.";
    public static string StorageFullMessage(string workspace, int limitGb) =>
        $"{workspace} paketindeki {limitGb} GB dosya alanını doldurdu; yeni görsel yükleyemez. Yer açmak için paketini büyüt ya da bu firmaya özel sınır ver.";
    public static string FirstSignInMessage(string workspace, string owner) => $"{owner}, {workspace} firmasına ilk kez giriş yaptı.";

    private static string Day(DateTimeOffset now) => now.ToOffset(TurkeyClock.Offset).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
}

// What a newly connected store goes through until it runs like any other (NewStoreStalls).
public static class NewStoreSetupSteps
{
    public const string Opening = "OPENING";
    public const string Reads = "READS";
    public const string Products = "PRODUCTS";
    public const string Offers = "OFFERS";
    public const string Approval = "APPROVAL";
    public const string FirstSend = "FIRST_SEND";
    public const string Unsent = "UNSENT";
    public const string Webhook = "WEBHOOK";
}
