namespace MarketplaceHub.Application;

// Sipariş karantinası (owner, 3 Dec 2026): no marketplace order the panel refuses at its intake is lost silently. Every
// refused order whose number is readable and that the panel does not have gets one row (sales.order_quarantine), shown in
// Siparişler › Okunamayan Siparişler with its marketplace, store, number, the refusal's code and Turkish reason, when it was
// first and last seen, how often it was read again and its state:
// - WAITING: refused; the automatic re-reads (RejectedOrderRereadPolicy) try it again by its number;
// - REREAD_REQUESTED: the owner's "Yeniden Oku" could not read it right away (the order read was busy or the marketplace
//   did not answer); the next order read of the store reads it first;
// - EXHAUSTED: the automatic tries are used up; only "Yeniden Oku" (or a later refusal after the week) reads it again;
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
    public const string Resolved = "RESOLVED";
    public static readonly IReadOnlyList<string> Statuses = [Waiting, RereadRequested, Exhausted, Resolved];
    public static readonly IReadOnlyList<string> OpenStatuses = [Waiting, RereadRequested, Exhausted];

    public const string KeyPrefix = "order-quarantine:";
    public const string Title = "Sipariş İçeri Alınamadı";
    public const string ActionLabel = "Okunamayan Siparişler";
    public const string Href = "/orders/unreadable";
    public const string Operation = "Sipariş okuma";
    // The bell keeps 20 entries per server kind (shared/notifications.ts historyLimit).
    public const int ListLimit = 20;

    public static string NoticeKey(Guid entryId) => $"{KeyPrefix}{entryId:N}";

    public static string StatusLabel(string status) => status switch
    {
        Waiting => "Bekliyor",
        RereadRequested => "Yeniden Okunacak",
        Exhausted => "Denemeler Bitti",
        Resolved => "Çözüldü",
        _ => status
    };

    // The refusal codes the intake records (adapter mappers and OrderIngestionService's integrity checks), in plain Turkish.
    // An unknown code keeps a general text; it is never shown as anything more specific than it is.
    public static string Reason(string? code) => code?.Trim() switch
    {
        "ORDER_PACKAGE_INVALID" => "Pazaryeri kaydında zorunlu bir alan eksik ya da okunamıyor (sipariş tarihi, para birimi, paket ya da ürün satırı).",
        "ORDER_PACKAGE_LINE_INVALID" => "Siparişin bir ürün satırı okunamadı.",
        "ORDER_CONTRACT_INVALID" => "Siparişte ürün satırı ya da paket bilgisi yok.",
        "ORDER_LINE_QUANTITY_INVARIANT_REJECTED" => "Bir sipariş satırının kimliği ya da adedi geçersiz.",
        "ORDER_LINE_COVERAGE_INVALID" => "Sipariş satırlarından biri hiçbir pakette yer almıyor.",
        "PACKAGE_QUANTITY_INVARIANT_REJECTED" => "Paket adetleri sipariş satırlarıyla tutmuyor.",
        "ORDER_PACKAGE_ID_CONFLICT" => "Siparişin paket numarası başka bir siparişe ait görünüyor.",
        "HEPSIBURADA_ORDER_CONTRACT_INVALID" => "Hepsiburada sipariş kaydı eksik ya da okunamıyor.",
        _ => "Pazaryeri kaydı eksik ya da tutarsız olduğu için sipariş içeri alınamadı."
    };

    // The bell's text: store, number and reason; no customer data (the row holds none).
    public static string Message(string? storeName, string platformName, string externalOrderId, string? reasonCode)
    {
        var store = string.IsNullOrWhiteSpace(storeName) ? platformName : storeName.Trim();
        var text = $"{store}: {externalOrderId} numaralı sipariş içeri alınamadı. Neden: {Reason(reasonCode)} Panel siparişi numarasıyla yeniden okuyacak.";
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

// What "Yeniden Oku" did: RESOLVED (the order is in the panel now), REFUSED (read, still refused, or not found),
// REREAD_REQUESTED (could not be read right now; the next order read reads it first).
public sealed record OrderQuarantineRereadResult(string Outcome, string Message, OrderQuarantineView Entry);

public sealed record OrderQuarantineSeenCommand(IReadOnlyList<Guid>? Ids)
{
    public const int Maximum = 200;
}

public sealed record OrderQuarantineSeenResult(int Marked);
