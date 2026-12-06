namespace MarketplaceHub.Application;

// "İlerleme yok" (audit OPS-010, 6 Dec 2026): a queue with no job in it looks healthy, so a scheduler that stopped queueing
// order reads, or reads that never finish, went unnoticed. A marketplace connection that is active and has its order read
// on is stalled when its new-order read (cursor ORDERS_HOT) has not completed for longer than its threshold.
// The threshold follows the connection's own cadence, never the number of orders (owner: few orders is normal; a read that
// finds nothing still completes and counts): three of its longest intervals (the thinned-out one when the read thins out
// while idle), at least 30 minutes. Measured on live (read-only, 14 days to 6 Dec 2026): completed hot reads every
// ~2.2 min (n11, Pazarama, PttAVM) and ~8.0-8.3 min (Trendyol, Hepsiburada, Shopify; webhook-stretched), p99 8.3 min; the
// longest gaps 12-18 min around deploys and one n11 gap of 76 min on 30 Nov — so 30 minutes rings on a real stop only.
public static class OrderReadStallPolicy
{
    public const string Resource = "ORDERS_HOT";
    public static readonly TimeSpan Minimum = TimeSpan.FromMinutes(30);
    public const int Intervals = 3;

    public static readonly string[] MarketplacePlatforms = ["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY"];

    public static TimeSpan Threshold(string platformCode, int intervalSeconds, bool idleBackoffEnabled, int? idleIntervalSeconds)
    {
        var longest = idleBackoffEnabled ? SyncCadencePolicy.IdleSeconds(platformCode, "ORDERS", intervalSeconds, idleIntervalSeconds) : intervalSeconds;
        var threshold = TimeSpan.FromSeconds((double)Math.Max(longest, intervalSeconds) * Intervals);
        return threshold < Minimum ? Minimum : threshold;
    }

    // Stalled when the last completed read is older than the threshold, counted from the connection's last re-enabling when
    // that is later (a connection off for a week is not stalled the minute it is back on). A connection whose hot read never
    // completed is not judged: its first import has its own progress on screen.
    public static bool IsStalled(DateTimeOffset? lastSuccessAt, DateTimeOffset? disabledAt, DateTimeOffset now, TimeSpan threshold) =>
        lastSuccessAt is { } success && now - (disabledAt is { } off && off > success ? off : success) > threshold;

    public static string Summary(string platformCode, DateTimeOffset lastSuccessAt, DateTimeOffset now) =>
        $"{AttentionNoticePolicy.PlatformName(platformCode)} yeni sipariş okuması {Minutes(now - lastSuccessAt)} dakikadır tamamlanmadı; siparişler panele gelmiyor olabilir. İş Takibi'nde kuyruğu ve bağlantının okuma geçmişini kontrol edin.";

    private static long Minutes(TimeSpan span) => (long)Math.Floor(span.TotalMinutes);
}
