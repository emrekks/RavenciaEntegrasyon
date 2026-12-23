using System.Globalization;

namespace MarketplaceHub.Application;

// "İlerleme yok" for "Stok ve Fiyat Kontrolü" (22 Dec 2026; the order reads' own rule is OrderReadStallPolicy, audit OPS-010).
// A scheduled deep run of Trendyol paused on refusals held every hourly check back for 26 hours and nothing showed it: no job
// had failed. A connection's check is a problem (one RECONCILE_STALLED record, OperationalIssueSync) when
// - a run paused by itself (refusals, a batch that could not go), or was ended by the sweep after waiting for the owner, and
//   no check completed since; or
// - its schedule is on and no check completed for longer than Threshold, whatever the reason (a run left paused by hand, a
//   scheduler that starts nothing, slots skipped behind another run or a full read quota).
public static class ReconcileStallPolicy
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");
    private const string EndedSuffix = "karar verilmediği için kapatıldı.";
    private const string ResumeHint = " Devam Et aynı partiyi yeniden gönderir.";
    // The run's PauseReason holds 500 characters; the suffix must survive the cut.
    private const int ReasonLimit = 400;

    // Sub-daily: three intervals, at least four hours. Measured on live (7-21 Dec 2026): hourly connections completed a check
    // at least every 2 h 10 min but once (4 h 51 min). Daily and weekly: their interval and six hours for the run itself.
    public static TimeSpan? Threshold(string frequency) =>
        FullStockReconcilePolicy.IntervalHours(frequency) is { } hours ? TimeSpan.FromHours(Math.Max(4, hours * 3))
        : frequency switch
        {
            FullStockReconcilePolicy.Daily => TimeSpan.FromHours(30),
            FullStockReconcilePolicy.Weekly => TimeSpan.FromHours(7 * 24 + 6),
            _ => null
        };

    // A slot skipped for one of these did not run though it should have; any other skip (writes off, passive, nothing to
    // send) is the flow's own answer, not a stall.
    public static bool SkipIsStall(string? reason) =>
        reason is FullStockReconcilePolicy.SkippedOpenRunReason or FullStockReconcilePolicy.SkippedQuotaReason
        || reason?.StartsWith(FullStockReconcilePolicy.StartFailedPrefix, StringComparison.Ordinal) == true;

    // The reason of a paused run the sweep ended: why it paused, kept, and that it was closed.
    public static string EndedReason(string pauseReason, int minutes)
    {
        var reason = Core(pauseReason);
        return $"{(reason.Length > ReasonLimit ? reason[..ReasonLimit] : reason)}; {Duration(minutes)} {EndedSuffix}";
    }

    public static bool EndedBySweep(string? reason) => reason?.EndsWith(EndedSuffix, StringComparison.Ordinal) == true;

    public static string EndedMessage(int minutes, int left) =>
        $"Duraklatılan stok ve fiyat kontrolü {Duration(minutes)} karar verilmediği için kapatıldı{(left > 0 ? $"; {left.ToString("N0", Turkish)} teklif gönderilmeden kaldı" : "")}; sonraki zamanlanmış kontrol kendiliğinden başlar.";

    // endsAfterMinutes: when the sweep ends the run itself; null: it waits for the owner.
    public static string PausedSummary(string? reason, int? endsAfterMinutes) =>
        $"Stok ve fiyat kontrolü duraklatıldı{Because(reason)}. Nedenine bakın; Devam Et kalanları gönderir, "
        + $"{(endsAfterMinutes is { } minutes ? $"karar vermezseniz {Duration(minutes)} sonra kendiliğinden kapanır" : "Çalışmayı Bitir kontrolü kapatır")}.";

    public static string EndedSummary(string? reason) =>
        $"Stok ve fiyat kontrolü yarıda kaldı{Because(reason)}. Nedenlerine İşlem Takibi'nde bakın; sonraki kontrol kendiliğinden başlar.";

    public static string StalledSummary(TimeSpan since, bool waitsForOwner) =>
        $"Stok ve fiyat kontrolü {(long)Math.Floor(since.TotalHours)} saattir tamamlanmadı; "
        + (waitsForOwner ? "duraklatılmış kontrolü Devam Et ya da Çalışmayı Bitir ile sonuçlandırın." : "nedeni için bağlantının Veri Eşitleme satırına bakın.");

    private static string Duration(int minutes) => minutes % 60 == 0 ? $"{minutes / 60} saat" : $"{minutes} dakika";

    private static string Core(string reason) => reason.Replace(ResumeHint, "", StringComparison.Ordinal).Trim().TrimEnd('.');

    private static string Because(string? reason) =>
        string.IsNullOrWhiteSpace(reason) || Core(reason) is not { Length: > 0 } core ? "" : $": {char.ToLower(core[0], Turkish)}{core[1..]}";
}
