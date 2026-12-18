using System.Globalization;
using System.Text.Json;

namespace MarketplaceHub.Application;

public enum CatchUpDataKind { Orders, Returns, Questions, Payouts }

// How the activation's read of one data kind stands, from stored facts only: Read (it ended successfully; for questions
// and payouts also a completed read after the activation), Failed (its job ended without success and nothing read it
// since), Running (not finished yet; the note then says so).
// Unfinished: still not finished a week after the activation, when the note is made final.
public enum CatchUpReadState { Read, Failed, Running, Unfinished }

// One data kind of a re-activated connection. PauseStart: the kind's own last successful read before the activation (else
// the moment the connection was set passive). OldestReadable: how far back the activation's read reaches (null: no limit,
// it resumes from where it stopped).
public sealed record CatchUpPart(CatchUpDataKind Kind, CatchUpReadState State, DateTimeOffset PauseStart, DateTimeOffset? OldestReadable)
{
    // The part of the pause a successful read could not reach.
    public DateTimeOffset? UncoveredUntil => State == CatchUpReadState.Read && OldestReadable is { } reach && PauseStart < reach ? reach : null;
}

// A write job stopped with "Bağlantı pasif" while the connection was passive, grouped by its İşlem Takibi name.
public sealed record StoppedWriteGroup(string JobName, int Count);

// Each data kind's last successful read before an activation, kept when the connection is made active
// (MarketplaceConnectionService.SnapshotPauseAsync), because the activation's reads move those cursors right after.
public sealed record ReactivationPause(long Version, DateTimeOffset? DisabledAt, DateTimeOffset? Orders, DateTimeOffset? Returns, DateTimeOffset? Questions, DateTimeOffset? Payouts);

/// <summary>
/// The note after a passive connection was made active again (owner, 29 Nov 2026; review of 29 Nov). Once every read of
/// the activation has ended (or a day has passed), one shared bell notice per activation says, per data kind and only from
/// stored facts, what was read, what a read could not reach because the pause was longer than its lookback, what failed
/// and what is still running, and lists the write jobs stopped while passive, which are never sent again by themselves.
/// </summary>
public static class ReactivationCatchUpPolicy
{
    public const string KeyPrefix = "connection-catchup:";
    // The question and finance reads of an activation: their own key, outside the activation-bootstrap prefix that holds
    // the incremental order reads back while it has an open job.
    public const string ReadsPrefix = "activation-reads:";
    public const string PauseResource = "REACTIVATION_PAUSE";
    public const string DoneTitle = "Pasif Dönem Okuması Tamamlandı";
    public const string FailedTitle = "Pasif Dönem Okuması Eksik Kaldı";
    public const string RunningTitle = "Pasif Dönem Okuması Sürüyor";
    public const string ActionLabel = "İşlem Takibine Git";
    public const string ConnectionActionLabel = "Entegrasyona Git";
    public const string InactiveCode = "CONNECTION_INACTIVE";
    // Parts still running after this long are written as running instead of holding the note back; the same row is
    // turned into its final form when they end (one row per activation).
    public static readonly TimeSpan Deadline = TimeSpan.FromHours(24);
    // Parts still not finished this long after the activation are written as unfinished and the note is final.
    public static readonly TimeSpan FinalDeadline = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string ClientKey(Guid connectionId, long activationVersion) => $"{KeyPrefix}{connectionId:N}:{activationVersion.ToString(CultureInfo.InvariantCulture)}";

    public static string Serialize(ReactivationPause pause) => JsonSerializer.Serialize(pause, Json);

    public static ReactivationPause? ReadPause(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<ReactivationPause>(json, Json); }
        catch (JsonException) { return null; }
    }

    // The oldest moment each read of the activation reaches (null: no limit). Orders: the full order read's first window
    // (TrendyolOrderHistoryPolicy, HepsiburadaOrderHistoryPolicy, N11/Pazarama/PttAvm/ShopifyOrderHistoryPolicy). Returns:
    // the forced full return read (three months, Hepsiburada 30 days, Pazarama and n11 90 days, Shopify 180 days).
    // Questions: PlatformHistoryLimits (the question catch-up never goes further). Payouts: Trendyol resumes from its covered
    // range and n11 walks its settlement days to the oldest order (no limit); Hepsiburada reaches
    // FinanceGapPolicy.MaximumLookbackDays; Pazarama asks only about the orders the panel holds, so no further than the
    // order read (three months).
    public static DateTimeOffset? OldestReadable(string platformCode, CatchUpDataKind kind, DateTimeOffset activatedAt)
    {
        var platform = platformCode.Trim().ToUpperInvariant();
        return kind switch
        {
            CatchUpDataKind.Orders => platform switch
            {
                PlatformCodes.Hepsiburada => HepsiburadaOrderHistoryPolicy.InitialWindowStart(activatedAt),
                PlatformCodes.Trendyol => TrendyolOrderHistoryPolicy.StreamInitialStart(activatedAt),
                PlatformCodes.Shopify => ShopifyOrderHistoryPolicy.InitialWindowStart(activatedAt),
                PlatformCodes.N11 => activatedAt.AddMonths(-N11OrderHistoryPolicy.InitialLookbackMonths),
                PlatformCodes.Pazarama => activatedAt.AddMonths(-PazaramaOrderHistoryPolicy.InitialLookbackMonths),
                _ => activatedAt.AddMonths(-PttAvmOrderHistoryPolicy.InitialLookbackMonths)
            },
            CatchUpDataKind.Returns => platform switch
            {
                PlatformCodes.Hepsiburada => activatedAt - HepsiburadaReturnHistoryPolicy.InitialLookback,
                PlatformCodes.Shopify => activatedAt.AddDays(-180),
                PlatformCodes.N11 or PlatformCodes.Pazarama => activatedAt.AddDays(-90),
                _ => activatedAt.AddMonths(-3)
            },
            CatchUpDataKind.Questions => PlatformHistoryLimits.InitialStart(platform, PlatformHistoryKind.Questions, activatedAt),
            _ => platform switch
            {
                PlatformCodes.Hepsiburada => activatedAt.AddDays(-FinanceGapPolicy.MaximumLookbackDays),
                PlatformCodes.Pazarama => activatedAt.AddMonths(-PazaramaOrderHistoryPolicy.InitialLookbackMonths),
                _ => null
            }
        };
    }

    public static string KindLabel(CatchUpDataKind kind) => kind switch
    {
        CatchUpDataKind.Orders => "siparişler",
        CatchUpDataKind.Returns => "iadeler",
        CatchUpDataKind.Questions => "müşteri soruları",
        _ => "hakedişler"
    };

    public static string Title(IReadOnlyList<CatchUpPart> parts) =>
        parts.Any(part => part.State is CatchUpReadState.Failed or CatchUpReadState.Unfinished) ? FailedTitle
        : parts.Any(part => part.State == CatchUpReadState.Running) ? RunningTitle
        : DoneTitle;

    public static string Severity(IReadOnlyList<CatchUpPart> parts, IReadOnlyList<StoppedWriteGroup> stopped) =>
        parts.All(part => part.State == CatchUpReadState.Read && part.UncoveredUntil is null) && stopped.Count == 0
            ? PanelNotificationSeverities.Info
            : PanelNotificationSeverities.Warning;

    // No " · " (the bell cuts a message there).
    public static string Message(string platformName, IReadOnlyList<CatchUpPart> parts, IReadOnlyList<StoppedWriteGroup> stopped)
    {
        var since = parts.Count == 0 ? (DateTimeOffset?)null : parts.Min(part => part.PauseStart);
        var text = since is { } start
            ? $"{platformName} bağlantısı {Day(start)} tarihinden beri pasifti; etkinleştirmeden sonraki okumalar: "
            : $"{platformName} bağlantısı pasifti; etkinleştirmeden sonraki okumalar: ";
        text += string.Join("; ", parts.Select(Describe)) + ".";
        var count = stopped.Sum(group => group.Count);
        if (count > 0)
            text += $" Pasifken durdurulan {count} yazma işi ({string.Join(", ", stopped.Select(group => $"{group.JobName}: {group.Count}"))}) kendiliğinden yeniden gönderilmez;"
                + " İşlem Takibi'nde Durduruldu durumunda CONNECTION_INACTIVE koduyla listelenen bu işleri elle Tekrar Gönder ile gönderin (listede aynı pazaryerinin başka mağazalarının ya da daha eski dönemlerin işleri de görünebilir).";
        return text;
    }

    private static string Describe(CatchUpPart part)
    {
        var label = KindLabel(part.Kind);
        return part.State switch
        {
            CatchUpReadState.Failed => $"{label} okunamadı (İşlem Takibi'nden yeniden başlatın)",
            CatchUpReadState.Unfinished => $"{label} 7 gün içinde tamamlanmadı (İşlem Takibi'nden kontrol edin)",
            CatchUpReadState.Running => part.Kind == CatchUpDataKind.Payouts ? "hakedişler sıradaki finans okumasında tamamlanacak" : $"{label} hâlâ okunuyor",
            _ => part.UncoveredUntil is { } reach
                ? $"{label} {Day(reach)} sonrası okundu, {Day(part.PauseStart)}–{Day(reach)} arası okunamadı (bu okuma {Day(reach)} öncesine gidemiyor; pazaryeri panelinden kontrol edin)"
                : $"{label} okundu"
        };
    }

    // İşlem Takibi filtered to stopped write jobs (Yazma, Durduruldu, all time, the code, the marketplace); without any, the
    // connection's page. The page has no store filter, so the note says the list may hold more (Message).
    public static string Href(Guid connectionId, string platformCode, int stoppedCount) =>
        stoppedCount > 0
            ? $"/jobs?yon=yazma&statu=BLOCKED&aralik=tum&ara={InactiveCode}&platform={platformCode.Trim().ToLowerInvariant()}"
            : $"/integrations?baglanti={connectionId}";

    private static string Day(DateTimeOffset value) => value.ToOffset(TurkeyClock.Offset).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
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
