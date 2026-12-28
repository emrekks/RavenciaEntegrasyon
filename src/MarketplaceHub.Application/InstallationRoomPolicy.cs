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
    public const int ListLimit = 20;
    public const string Title = "Yeni Kiracı Alımı Durdu";
    public const string StalledTitle = "Kiracının Siparişleri Okunmuyor";
    public const string Href = "/admin";
    public const string ActionLabel = "Admin Paneli'ne Git";

    // Percent; of the queue the seconds 95 of 100 of the installation's own jobs start within (the last half hour).
    public static double DefaultLimitOf(string code) => code switch { Queue => 5, Connections => 80, _ => 70 };

    public static bool IsOver(double? value, double limit) => value > limit;

    // Once a figure and Istanbul day.
    public static string ClientKey(string code, DateTimeOffset now) => $"{KeyPrefix}room:{code}:{Day(now)}";
    public static string StalledClientKey(Guid tenantId, DateTimeOffset now) => $"{KeyPrefix}orders:{tenantId:N}:{Day(now)}";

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
        }) + " Değer sınırın altına inene kadar yeni kiracı açılamaz; açık olanlar çalışmaya devam eder.";
    }

    // It names the workspace and its marketplaces, never an order or a buyer.
    public static string StalledMessage(string workspace, IReadOnlyCollection<string> marketplaces) =>
        $"{workspace} firmasında yeni sipariş okuması durdu: {string.Join(", ", marketplaces)}. Admin Paneli'nde firmayı açınca hata nedeni görünür.";

    private static string Day(DateTimeOffset now) => now.ToOffset(TurkeyClock.Offset).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
}
