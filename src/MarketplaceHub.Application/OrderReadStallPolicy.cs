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

    public static readonly string[] MarketplacePlatforms = [PlatformCodes.Trendyol, PlatformCodes.Hepsiburada, PlatformCodes.N11, PlatformCodes.Pazarama, PlatformCodes.PttAvm, PlatformCodes.Shopify];

    public static TimeSpan Threshold(string platformCode, int intervalSeconds, bool idleBackoffEnabled, int? idleIntervalSeconds)
    {
        var longest = idleBackoffEnabled ? SyncCadencePolicy.IdleSeconds(platformCode, "ORDERS", intervalSeconds, idleIntervalSeconds) : intervalSeconds;
        var threshold = TimeSpan.FromSeconds((double)Math.Max(longest, intervalSeconds) * Intervals);
        return threshold < Minimum ? Minimum : threshold;
    }

    // Stalled when the last completed read is older than the threshold, counted from the moment the read was last turned on
    // when that is later: the connection's activation (its newest activation import job, created when Aktifleştir switched it
    // on) or the order flow's switch (ConnectionSyncPolicy.EnabledAt). A connection off for a week is not stalled the minute it
    // is back on (review B1, 7 Dec 2026: PlatformConnection.DisabledAt is when it was switched OFF, kept after re-enabling,
    // and was wrongly used here). A connection whose hot read never completed is not judged here (null); the
    // caller skips one whose activation import is still running and gives the end of that import as the last read after it
    // (OrderReadStalls), so a new store whose orders never start to arrive is noticed.
    public static bool IsStalled(DateTimeOffset? lastSuccessAt, DateTimeOffset? activeSince, DateTimeOffset now, TimeSpan threshold) =>
        lastSuccessAt is { } success && now - Since(success, activeSince) > threshold;

    // The moment the stall is counted from: the later of the last completed read and the last switch-on.
    public static DateTimeOffset Since(DateTimeOffset lastSuccessAt, DateTimeOffset? activeSince) =>
        activeSince is { } on && on > lastSuccessAt ? on : lastSuccessAt;

    public static DateTimeOffset? Later(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null ? first : first > second ? first : second;

    public static string Summary(string platformCode, DateTimeOffset since, DateTimeOffset now) =>
        $"{AttentionNoticePolicy.PlatformName(platformCode)} yeni sipariş okuması {Minutes(now - since)} dakikadır tamamlanmadı; siparişler panele gelmiyor olabilir. İşlem Takibi'nde kuyruğu ve bağlantının okuma geçmişini kontrol edin.";

    private static long Minutes(TimeSpan span) => (long)Math.Floor(span.TotalMinutes);
}
