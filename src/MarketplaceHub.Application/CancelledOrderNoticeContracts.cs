namespace MarketplaceHub.Application;

// "Sipariş İptal Edildi" (owner, 28 Nov 2026): a cancellation the owner must know about reaches the bell through the same
// shared rows as the "Yeni Sipariş" notices (ops.panel_notifications, UserId null, server key "cancelled-orders:", listed
// by GET /notifications/new-orders with a limit of its own). One notification per store (connection) and job run.
//
// Announced once per order, from its stored state before and after a read inside UpsertOrderCore (never from memory):
// - cancelled whole: the stored status moved into CancelledStatuses from a status the owner already had as work
//   (anything but awaiting payment): an order cancelled while PAYMENT_PENDING was never announced as new and is not
//   announced cancelled either; an order first seen already cancelled is not announced.
// - "Kısmi İptal": the Siparişler İptal card's own rule (DashboardReadService.CancellationRows and the PartialCancel list
//   filter): an order not cancelled whole with a line whose stored CancelledQuantity is above zero. Announced the first
//   time its stored cancelled quantity goes from zero to above zero, under the same "already work" rule. Later lines
//   cancelled of the same order are not announced again; cancelling the rest of it later announces it as cancelled.
// Not announced either: a run of a first full import or a full read, a store whose order read has not caught up
// (NewOrderNoticePolicy.CaughtUpCursor without LastSuccessAt), and an order placed more than MaximumOrderAge ago.
// An order with an issued sale invoice gets a note that the invoice needs the owner (the scan InvoiceAdjustmentTracking
// .FlagAdjustmentsAsync raises INVOICE_ADJUSTMENT_REQUIRED for it and stays the only source of truth; nothing here
// touches an invoice).
public static class CancelledOrderNoticePolicy
{
    public const string KeyPrefix = "cancelled-orders:";
    public const string Title = "Sipariş İptal Edildi";
    public const string ActionLabel = "İptallere Git";
    public const string SingleActionLabel = "Siparişe Git";
    // The Siparişler page's İptal tab, and its Kısmi İptal tab for partial cancellations alone.
    public const string CancelledTabHref = "/orders?status=CANCELLED";
    public const string PartialTabHref = "/orders?status=PARTIALLY_CANCELLED";
    public static readonly TimeSpan MaximumOrderAge = TimeSpan.FromDays(30);
    public const int ListLimit = 20;

    // Whole cancellation, as DashboardRevenuePolicy.CancelledStatuses (the İptal card) reads it.
    public static readonly IReadOnlyList<string> CancelledStatuses = ["CANCELLED", "CANCELED"];

    public static string ClientKey(Guid connectionId, Guid runId) => $"{KeyPrefix}{connectionId:N}:{runId:N}";

    public static bool IsCancelled(string? derivedStatus) =>
        derivedStatus is not null && CancelledStatuses.Contains(derivedStatus.Trim().ToUpperInvariant());

    // The owner already had the order as work: stored before this read and not awaiting payment (nor cancelled already).
    public static bool WasWork(string? previous) =>
        previous is not null && !string.Equals(previous.Trim(), NewOrderNoticePolicy.PaymentPending, StringComparison.OrdinalIgnoreCase) && !IsCancelled(previous);

    public static bool BecameCancelled(string? previous, string? current) => WasWork(previous) && IsCancelled(current);

    public static bool BecamePartlyCancelled(string? previous, string? current, decimal cancelledBefore, decimal cancelledAfter) =>
        WasWork(previous) && !IsCancelled(current) && cancelledBefore <= 0m && cancelledAfter > 0m;

    public static bool IsRecent(DateTimeOffset orderedAt, DateTimeOffset now) => now - orderedAt.ToUniversalTime() <= MaximumOrderAge;

    // "Trendyol: 2 sipariş iptal edildi, 1 siparişte kısmi iptal. 1 siparişin kesilmiş faturası incelemenizi bekliyor."
    // A single order names its number as the order list shows it. No " · " in it (the bell cuts the text there).
    public static string Message(string platformName, int cancelled, int partial, string? singleOrderNumber, int invoiced)
    {
        var parts = new List<string>();
        if (cancelled > 0) parts.Add($"{cancelled} sipariş iptal edildi");
        if (partial > 0) parts.Add(cancelled > 0 ? $"{partial} siparişte kısmi iptal" : $"{partial} siparişte kısmi iptal var");
        var text = $"{platformName}: {string.Join(", ", parts)}";
        if (!string.IsNullOrWhiteSpace(singleOrderNumber)) text += $", sipariş {singleOrderNumber.Trim()}";
        text += ".";
        if (invoiced > 0)
            text += singleOrderNumber is not null && cancelled + partial == 1
                ? " Kesilmiş faturası için e-Arşiv iptali veya iade faturası gerekiyor."
                : $" {invoiced} siparişin kesilmiş faturası için e-Arşiv iptali veya iade faturası gerekiyor.";
        return text;
    }

    public static string Href(int cancelled, string? singleOrderNumber) =>
        !string.IsNullOrWhiteSpace(singleOrderNumber) ? $"/orders?search={Uri.EscapeDataString(singleOrderNumber.Trim())}"
        : cancelled > 0 ? CancelledTabHref : PartialTabHref;
}
