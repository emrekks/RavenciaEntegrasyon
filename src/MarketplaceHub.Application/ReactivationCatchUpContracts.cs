using System.Globalization;

namespace MarketplaceHub.Application;

public enum CatchUpDataKind { Orders, Returns, Questions, Payouts }

// One data kind of a re-activated connection: the oldest moment the activation's reads reach back to (null: no limit,
// the read resumes from where it stopped) and, when the pause began before it, the part of the pause no read covers.
public sealed record CatchUpCoverage(CatchUpDataKind Kind, DateTimeOffset? OldestReadable, DateTimeOffset? UncoveredFrom, DateTimeOffset? UncoveredUntil)
{
    public bool FullyCovered => UncoveredFrom is null;
}

// A write job stopped with "Bağlantı pasif" while the connection was passive, grouped by its İşlem Takibi name.
public sealed record StoppedWriteGroup(string JobName, int Count);

/// <summary>
/// The note after a passive connection was made active again (owner, 29 Nov 2026): once the activation's reads have all
/// ended, one shared bell notice says what the catch-up covered and what it could not, by data kind, from stored facts only
/// (the pause start is the last successful order read before the pause, else the moment the connection was set passive;
/// the reach is each read's own lookback as the code reads it), and lists the write jobs stopped while passive, which are
/// never sent again by themselves ("elle Tekrar Gönder gerekir"). The same wording as the 70/80-day recovery-gap warning
/// of the sync policies: a read can only go back as far as its lookback.
/// </summary>
public static class ReactivationCatchUpPolicy
{
    public const string KeyPrefix = "connection-catchup:";
    public const string Title = "Pasif Dönem Okuması Tamamlandı";
    public const string ActionLabel = "İşlem Takibine Git";
    public const string ConnectionActionLabel = "Entegrasyona Git";
    public const string InactiveCode = "CONNECTION_INACTIVE";

    public static string ClientKey(Guid connectionId, long activationVersion) => $"{KeyPrefix}{connectionId:N}:{activationVersion.ToString(CultureInfo.InvariantCulture)}";

    // The oldest moment each read of the activation reaches (null: no limit; the kind is not read on this marketplace is
    // left out by Kinds). Orders: the full order read's first window (TrendyolOrderHistoryPolicy, HepsiburadaOrderHistoryPolicy,
    // N11/Pazarama/PttAvm/ShopifyOrderHistoryPolicy). Returns: the forced full return read (ReturnSyncState three months,
    // HepsiburadaReturnHistoryPolicy 30 days, Pazarama and n11 90 days, PTT AVM three months, Shopify 180 days). Questions:
    // PlatformHistoryLimits (the catch-up read of MarketplaceQuestionService never goes further). Payouts: Trendyol resumes
    // from its covered range and n11 re-walks its settlement days to the oldest order (no limit); Hepsiburada and Pazarama
    // reach FinanceGapPolicy.MaximumLookbackDays.
    public static DateTimeOffset? OldestReadable(string platformCode, CatchUpDataKind kind, DateTimeOffset activatedAt)
    {
        var platform = platformCode.Trim().ToUpperInvariant();
        return kind switch
        {
            CatchUpDataKind.Orders => platform switch
            {
                "HEPSIBURADA" => HepsiburadaOrderHistoryPolicy.InitialWindowStart(activatedAt),
                "TRENDYOL" => TrendyolOrderHistoryPolicy.StreamInitialStart(activatedAt),
                "SHOPIFY" => ShopifyOrderHistoryPolicy.InitialWindowStart(activatedAt),
                "N11" => activatedAt.AddMonths(-N11OrderHistoryPolicy.InitialLookbackMonths),
                "PAZARAMA" => activatedAt.AddMonths(-PazaramaOrderHistoryPolicy.InitialLookbackMonths),
                _ => activatedAt.AddMonths(-PttAvmOrderHistoryPolicy.InitialLookbackMonths)
            },
            CatchUpDataKind.Returns => platform switch
            {
                "HEPSIBURADA" => activatedAt - HepsiburadaReturnHistoryPolicy.InitialLookback,
                "SHOPIFY" => activatedAt.AddDays(-180),
                "N11" or "PAZARAMA" => activatedAt.AddDays(-90),
                _ => activatedAt.AddMonths(-3)
            },
            CatchUpDataKind.Questions => PlatformHistoryLimits.InitialStart(platform, PlatformHistoryKind.Questions, activatedAt),
            _ => platform is "HEPSIBURADA" or "PAZARAMA" ? activatedAt.AddDays(-FinanceGapPolicy.MaximumLookbackDays) : null
        };
    }

    // The data kinds the panel reads on the marketplace.
    public static IReadOnlyList<CatchUpDataKind> Kinds(string platformCode) => platformCode.Trim().ToUpperInvariant() switch
    {
        "TRENDYOL" or "HEPSIBURADA" or "N11" or "PAZARAMA" => [CatchUpDataKind.Orders, CatchUpDataKind.Returns, CatchUpDataKind.Questions, CatchUpDataKind.Payouts],
        _ => [CatchUpDataKind.Orders, CatchUpDataKind.Returns]
    };

    public static IReadOnlyList<CatchUpCoverage> Coverage(string platformCode, DateTimeOffset pauseStart, DateTimeOffset activatedAt) =>
        Kinds(platformCode).Select(kind =>
        {
            var oldest = OldestReadable(platformCode, kind, activatedAt);
            return oldest is { } reach && pauseStart < reach
                ? new CatchUpCoverage(kind, reach, pauseStart, reach)
                : new CatchUpCoverage(kind, oldest, null, null);
        }).ToList();

    public static string KindLabel(CatchUpDataKind kind) => kind switch
    {
        CatchUpDataKind.Orders => "siparişler",
        CatchUpDataKind.Returns => "iadeler",
        CatchUpDataKind.Questions => "müşteri soruları",
        _ => "hakedişler"
    };

    // "Trendyol bağlantısı 01.08.2026 tarihinden beri okunmuyordu; etkinleştirmeden sonraki okuma tamamlandı. ..." No " · "
    // (the bell cuts a message there).
    public static string Message(string platformName, DateTimeOffset pauseStart, IReadOnlyList<CatchUpCoverage> coverage, IReadOnlyList<StoppedWriteGroup> stopped)
    {
        var text = $"{platformName} bağlantısı {Day(pauseStart)} tarihinden beri okunmuyordu; etkinleştirmeden sonraki okuma tamamlandı.";
        var covered = coverage.Where(item => item.FullyCovered).Select(item => KindLabel(item.Kind)).ToList();
        var missing = coverage.Where(item => !item.FullyCovered).ToList();
        if (covered.Count > 0) text += $" Aradaki {Join(covered)} okundu.";
        if (missing.Count > 0)
            text += " Okunamayan dönem: " + string.Join("; ", missing.Select(item =>
                $"{KindLabel(item.Kind)} {Day(item.UncoveredFrom!.Value)}–{Day(item.UncoveredUntil!.Value)} arası (bu okuma en fazla {Day(item.OldestReadable!.Value)} tarihine kadar geri gidebiliyor; pazaryeri panelinden kontrol edin)")) + ".";
        var count = stopped.Sum(group => group.Count);
        if (count > 0)
            text += $" Pasifken durdurulan {count} işlem: {string.Join(", ", stopped.Select(group => $"{group.JobName} ({group.Count})"))}; kendiliğinden yeniden gönderilmez, İşlem Takibi'nden elle Tekrar Gönder gerekir.";
        return text;
    }

    public static string Severity(IReadOnlyList<CatchUpCoverage> coverage, IReadOnlyList<StoppedWriteGroup> stopped) =>
        coverage.Any(item => !item.FullyCovered) || stopped.Count > 0 ? PanelNotificationSeverities.Warning : PanelNotificationSeverities.Info;

    // İşlem Takibi filtered to the write jobs a passive connection stopped (Yazma, Durduruldu, all time, the code, the
    // marketplace); without any, the connection's page.
    public static string Href(Guid connectionId, string platformCode, int stoppedCount) =>
        stoppedCount > 0
            ? $"/jobs?yon=yazma&statu=BLOCKED&aralik=tum&ara={InactiveCode}&platform={platformCode.Trim().ToLowerInvariant()}"
            : $"/integrations/{connectionId}";

    private static string Day(DateTimeOffset value) => value.ToOffset(TurkeyClock.Offset).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

    private static string Join(IReadOnlyList<string> items) =>
        items.Count == 1 ? items[0] : $"{string.Join(", ", items.Take(items.Count - 1))} ve {items[^1]}";
}

/// <summary>
/// How far back a finance read whose last success is older than its fixed window goes (gap 2 of the passive-connection
/// study, 29 Nov 2026). Hepsiburada's accounting service and Pazarama's paymentAgreement document no oldest date
/// (hepsiburada-api-son.md "Muhasebe Önemli Bilgiler", pazarama-api-son.md:3666-3716); the reach is the panel's own
/// ceiling for the LookbackDays setting (180 days), never more.
/// </summary>
public static class FinanceGapPolicy
{
    public const int MaximumLookbackDays = 180;

    // The oldest moment the run reads: the fixed window, or back to a day before the last success when that is older,
    // never past MaximumLookbackDays.
    public static DateTimeOffset Since(DateTimeOffset now, int lookbackDays, DateTimeOffset? lastSuccessAt)
    {
        var fixedStart = now.AddDays(-lookbackDays);
        if (lastSuccessAt is not { } last) return fixedStart;
        var fromLast = last.ToUniversalTime().AddDays(-1);
        var floor = now.AddDays(-MaximumLookbackDays);
        if (fromLast >= fixedStart) return fixedStart;
        return fromLast < floor ? floor : fromLast;
    }
}
