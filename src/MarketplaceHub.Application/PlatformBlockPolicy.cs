using System.Globalization;

namespace MarketplaceHub.Application;

// A marketplace that refuses the server itself (tenant plan 5.2): its gateway answers with a page instead of the service, or it counts
// requests per IP and this one's count is full. Every workspace goes out from the same address, so what one meets the others meet too.
public static class PlatformBlockPolicy
{
    // The reason of a store that waits because others were refused, before their code. It is told apart from a refusal the store met itself:
    // only the latter is evidence (PlatformBlocks).
    public const string SharedPrefix = "SHARED:";
    private const string BlockedSuffix = "_GATEWAY_BLOCKED";
    // A quota the marketplace counts per IP (Hepsiburada's catalog, HepsiburadaCatalogShare.NamedForCatalog); ends like every quota refusal.
    public const string IpQuotaSuffix = "_IP_RATE_LIMITED";
    public const string KeyPrefix = JobFailureAlertPolicy.KeyPrefix + "platform-block:";
    public const string Title = "Pazaryeri Sunucuyu Engelliyor";
    public const string Href = "/integrations";
    public const string ActionLabel = "Entegrasyonlara Git";

    // The store whose refusal told asks again first; those that wait with it this much later.
    public static readonly TimeSpan OthersLater = TimeSpan.FromMinutes(5);

    public static bool IsGatewayBlock(string? code) => code is not null && !IsShared(code) && code.EndsWith(BlockedSuffix, StringComparison.Ordinal);
    public static bool IsIpQuota(string? code) => code is not null && !IsShared(code) && code.EndsWith(IpQuotaSuffix, StringComparison.Ordinal);
    public static bool IsShared(string? reason) => reason is not null && reason.StartsWith(SharedPrefix, StringComparison.Ordinal);

    // Once a marketplace and Istanbul day, and once more when the block turns out to be everybody's.
    public static string ClientKey(string platformCode, bool shared, DateTimeOffset now) =>
        $"{KeyPrefix}{platformCode}:{now.ToOffset(TurkeyClock.Offset).ToString("yyyyMMdd", CultureInfo.InvariantCulture)}:{(shared ? "all" : "own")}";

    public static string Message(string marketplace, bool shared) =>
        (shared
            ? $"{marketplace} birden çok firmanın isteğini aynı anda geri çeviriyor; engel sunucunun adresine konmuş görünüyor. Firmaların bu istekleri en çok 20 dakika bekletilip yeniden denenir."
            : $"{marketplace} mağazanın isteklerini güvenlik geçidinde geri çeviriyor. İstekler 15 dakika sonra yeniden denenir.")
        + $" Bir saatten uzun sürerse {marketplace} destek ekibine \"Entegrasyon sunucumuzun IP adresi engellenmiş, izinli listeye alınmasını istiyoruz\" diye yaz.";
}
