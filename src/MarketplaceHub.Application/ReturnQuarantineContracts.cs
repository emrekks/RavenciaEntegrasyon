namespace MarketplaceHub.Application;

// İade karantinası (scan 4 Dec 2026, B8): a return claim the return read cannot take in no longer stops the whole read.
// It gets one row (sales.return_quarantine) with its marketplace, store, claim number, the refusal's code and Turkish
// reason, when it was first and last seen and how often a read found it unreadable; the read stores the other claims and
// moves its cursor. Shown in İadeler › Okunamayan İadeler (owner and administrators):
// - WAITING: refused; a later claim read that lists the claim again tries it, and where the marketplace reads a claim by
//   its number (Trendyol) the claim read reads it again by that number first, at most hourly (ReturnReadService);
// - RESOLVED: a later read took the claim (stored it, or found it closed on the marketplace and kept it out as usual).
// Nothing here writes to a marketplace, repairs the record or makes a state up from a missing field.
public static class ReturnQuarantinePolicy
{
    public const string Waiting = "WAITING";
    public const string Resolved = "RESOLVED";
    public static readonly IReadOnlyList<string> Statuses = [Waiting, Resolved];
    // The list shows the rows resolved in this window when asked for them.
    public static readonly TimeSpan ResolvedWindow = TimeSpan.FromDays(30);
    // A resolved row is removed this long after it resolved (JobRetentionService).
    public static readonly TimeSpan ResolvedRetention = TimeSpan.FromDays(90);
    public const string Href = "/returns/unreadable";

    // The mapper's refusal of one claim of a Trendyol claim page (the page itself was readable).
    public const string ClaimContractInvalid = "RETURN_CLAIM_CONTRACT_INVALID";
    // A claim without an order (or claim) number (Trendyol, N11, Pazarama): skipped as it always was (counted with the run's
    // skipped records), never quarantined: nothing ties it to an order, and no row could say more about it.
    public const string ClaimWithoutOrder = "RETURN_CLAIM_WITHOUT_ORDER";
    // A claim whose own record broke its storing (a field of the wrong shape); the other claims were stored.
    public const string ClaimIngestInvalid = "RETURN_CLAIM_INGEST_INVALID";

    public static string StatusLabel(string status) => status switch
    {
        Waiting => "Bekliyor",
        Resolved => "Çözüldü",
        _ => status
    };

    // The refusal codes in plain Turkish; an unknown code keeps a general text.
    public static string Reason(string? code) => code?.Trim() switch
    {
        ClaimContractInvalid => "Pazaryeri iade kaydında bir alan beklenen biçimde değil (tarih, durum ya da ürün satırı).",
        ClaimIngestInvalid => "İade kaydı okunurken bir alanı işlenemedi; diğer iadeler kaydedildi.",
        "HEPSIBURADA_CLAIM_CONTRACT_INVALID" => "Hepsiburada talep kaydında sipariş ve ürün satırı bağlantısı için gerekli alanlar eksik.",
        _ => "Pazaryeri iade kaydı eksik ya da tutarsız olduğu için iade içeri alınamadı."
    };

    // Whether a page issue goes to the quarantine: an unexpected broken record, not a claim skipped on purpose.
    public static bool Quarantines(string? code) => code != ClaimWithoutOrder;

    // What a row shows: RESOLVED when a later read took it.
    public static bool IsOpen(string status) => status != Resolved;
}

public sealed record ReturnQuarantineView(
    Guid Id,
    Guid ConnectionId,
    string PlatformCode,
    string? StoreName,
    string ExternalClaimId,
    string ReasonCode,
    string Reason,
    string Status,
    string StatusLabel,
    int AttemptCount,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? SeenAt,
    DateTimeOffset? ResolvedAt,
    Guid? ReturnClaimId);

// openCount: open rows; unseenCount: open rows nobody marked "Görüldü" (the problem count).
public sealed record ReturnQuarantinePageView(IReadOnlyList<ReturnQuarantineView> Items, int OpenCount, int UnseenCount);

public sealed record ReturnQuarantineCountView(int OpenCount, int UnseenCount);

public sealed record ReturnQuarantineSeenCommand(IReadOnlyList<Guid>? Ids)
{
    public const int Maximum = 200;
}

public sealed record ReturnQuarantineSeenResult(int Marked);
