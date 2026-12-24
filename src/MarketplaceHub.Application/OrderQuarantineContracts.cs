namespace MarketplaceHub.Application;

// Sipariş karantinası (owner, 3 Dec 2026): no marketplace order the panel refuses at its intake is lost silently. Every
// refused order whose number is readable and that the panel does not have gets one row (sales.order_quarantine), shown in
// Siparişler › Okunamayan Siparişler with its marketplace, store, number, the refusal's code and Turkish reason, when it was
// first and last seen, how often it was read again and its state:
// - WAITING: refused; the automatic re-reads (RejectedOrderRereadPolicy) try it again by its number;
// - REREAD_REQUESTED: the owner's "Yeniden Oku" queued a read of it by its number (a job; its end writes the result on
//   the row); an order read of the store that meets the row first reads it first;
// - EXHAUSTED: the automatic tries are used up; only "Yeniden Oku" (or a later refusal after the week) reads it again. It
//   leaves the list and the count once the owner marked it seen or 30 days passed without a sighting or a try;
// - NEEDS_REVIEW: no automatic read can bring it in (its package number belongs to another order); the owner looks at it;
// - RESOLVED: the order is stored. This follows the data: the import that stores it closes the row, and a row whose order
//   the panel has is shown and counted as resolved whatever its column says.
// Nothing here writes to a marketplace, repairs the record or makes a state up from a missing field.
// An open row the owner has not marked "Görüldü" counts as a problem (Entegrasyon Durumu's Sipariş cell, the navigation
// count); a new row raises one bell notice ("order-quarantine:{row id}"), never a second one for the same row.
public static class OrderQuarantinePolicy
{
    public const string Waiting = "WAITING";
    public const string RereadRequested = "REREAD_REQUESTED";
    public const string Exhausted = "EXHAUSTED";
    // An order no automatic read can bring in (its package number belongs to another order): it waits for the owner.
    public const string NeedsReview = "NEEDS_REVIEW";
    // "Yeniden Oku"'s answer: the read job was queued; its result shows on the row.
    public const string Queued = "QUEUED";
    // An exhausted row leaves the list and the count once the owner marked it seen or nothing happened to it for this long.
    public static readonly TimeSpan RetireAfter = TimeSpan.FromDays(30);
    public const string Resolved = "RESOLVED";
    public static readonly IReadOnlyList<string> Statuses = [Waiting, RereadRequested, Exhausted, NeedsReview, Resolved];
    public static readonly IReadOnlyList<string> OpenStatuses = [Waiting, RereadRequested, Exhausted, NeedsReview];

    // The state a new row starts in: a package number conflict is not read again by itself (manual review).
    public static string InitialStatus(string? reasonCode) => reasonCode?.Trim() == PackageIdConflict ? NeedsReview : Waiting;

    // The refusal of an order whose package number belongs to another order (OrderIngestionService).
    public const string PackageIdConflict = "ORDER_PACKAGE_ID_CONFLICT";

    // An order amount that came without a readable value (Shopify): the order is refused, never stored with 0.
    public const string TotalUnreadable = "ORDER_TOTAL_UNREADABLE";
    public const string DiscountUnreadable = "ORDER_DISCOUNT_UNREADABLE";
    public const string RefundUnreadable = "ORDER_REFUND_UNREADABLE";

    public const string KeyPrefix = "order-quarantine:";
    public const string Title = "Sipariş İçeri Alınamadı";
    public const string ActionLabel = "Okunamayan Siparişler";
    public const string Href = "/orders/unreadable";
    public const string Operation = "Sipariş okuma";
    // The bell keeps 20 entries per server kind (shared/notifications.ts historyLimit).
    public const int ListLimit = 20;

    public static string NoticeKey(Guid entryId) => $"{KeyPrefix}{entryId:N}";
    // The one summary notice per store for the orders refused before the quarantine existed (no notice each).
    public static string EarlierNoticeKey(Guid connectionId) => $"{KeyPrefix}earlier:{connectionId:N}";

    public static string StatusLabel(string status) => status switch
    {
        Waiting => "Bekliyor",
        RereadRequested => "Yeniden Okunacak",
        Exhausted => "Denemeler Bitti",
        NeedsReview => "Elle İnceleme Gerekir",
        Resolved => "Çözüldü",
        _ => status
    };

    // The refusal codes the intake records (adapter mappers and OrderIngestionService's integrity checks), in plain Turkish.
    // An unknown code keeps a general text; it is never shown as anything more specific than it is.
    public static string Reason(string? code) => code?.Trim() switch
    {
        "ORDER_PACKAGE_INVALID" => "Pazaryeri kaydında zorunlu bir alan eksik ya da okunamıyor (örneğin sipariş tarihi, para birimi, tutar, paket ya da ürün satırı).",
        TotalUnreadable => "Siparişin toplam tutarı okunamadı.",
        DiscountUnreadable => "Siparişin indirim tutarı okunamadı.",
        RefundUnreadable => "Siparişteki bir iadenin tutarı okunamadı.",
        "ORDER_PACKAGE_LINE_INVALID" => "Siparişin bir ürün satırı okunamadı.",
        "ORDER_CONTRACT_INVALID" => "Siparişte ürün satırı ya da paket bilgisi yok.",
        "ORDER_LINE_QUANTITY_INVARIANT_REJECTED" => "Bir sipariş satırının kimliği ya da adedi geçersiz.",
        "ORDER_LINE_COVERAGE_INVALID" => "Sipariş satırlarından biri hiçbir pakette yer almıyor.",
        "PACKAGE_QUANTITY_INVARIANT_REJECTED" => "Paket adetleri sipariş satırlarıyla tutmuyor.",
        "ORDER_PACKAGE_ID_CONFLICT" => "Siparişin paket numarası başka bir siparişe ait görünüyor; panel bunu kendiliğinden yeniden okumaz, elle inceleme gerekir.",
        "HEPSIBURADA_ORDER_CONTRACT_INVALID" => "Hepsiburada sipariş kaydı eksik ya da okunamıyor.",
        _ => "Pazaryeri kaydı eksik ya da tutarsız olduğu için sipariş içeri alınamadı."
    };

    // The bell's text: number and reason (the store is on the card's own line); no customer data (the row holds none).
    // A row that waits for the owner (InitialStatus) is not promised a re-read.
    public static string Message(string externalOrderId, string? reasonCode)
    {
        var next = InitialStatus(reasonCode) == NeedsReview ? "" : " Panel siparişi numarasıyla yeniden okuyacak.";
        var text = $"{externalOrderId} numaralı sipariş içeri alınamadı. Neden: {Reason(reasonCode)}{next}";
        return text.Length > 600 ? text[..600] : text;
    }

    // What a row shows: RESOLVED when its order is stored, whatever its column says.
    public static string Effective(string status, bool orderStored) => orderStored ? Resolved : status;
}

public sealed record OrderQuarantineView(
    Guid Id,
    Guid ConnectionId,
    string PlatformCode,
    string? StoreName,
    string ExternalOrderId,
    string ReasonCode,
    string Reason,
    string Status,
    string StatusLabel,
    int AttemptCount,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? SeenAt,
    DateTimeOffset? ResolvedAt,
    Guid? OrderId);

// openCount: open rows; unseenCount: open rows nobody marked "Görüldü" (the problem count).
public sealed record OrderQuarantinePageView(IReadOnlyList<OrderQuarantineView> Items, int OpenCount, int UnseenCount);

public sealed record OrderQuarantineCountView(int OpenCount, int UnseenCount);

// What "Yeniden Oku" did: RESOLVED (the order was already in the panel) or
// QUEUED (the read job was queued; JobId names it and the row shows its result).
public sealed record OrderQuarantineRereadResult(string Outcome, string Message, OrderQuarantineView Entry, Guid? JobId = null);

public sealed record OrderQuarantineSeenCommand(IReadOnlyList<Guid>? Ids)
{
    public const int Maximum = 200;
}

public sealed record OrderQuarantineSeenResult(int Marked);
