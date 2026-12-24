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
    // Marks a partial cancellation in its record's label on the notice's card; the phone's line counts them apart (PushText).
    public const string PartialLabelSuffix = " (Kısmi İptal)";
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

    // One flowing sentence (owner, 18 Dec 2026): "2 Trendyol siparişi iptal edildi, 1 siparişte kısmi iptal var ve 3 adet ürün
    // stoğa geri eklendi; kesilmiş faturası için … gerekiyor." No order number: the card's subject row and its link carry it.
    // restoredUnits: the units this run's cancellations put back into panel stock, read from the stock ledger
    // (CancelledOrderNotice); 0 says the stock did not change, null (the read failed) says nothing about stock.
    public static string Message(string platformName, int cancelled, int partial, decimal? restoredUnits, int invoiced)
    {
        var text = cancelled > 0
            ? $"{cancelled} {platformName} siparişi iptal edildi{(partial > 0 ? $", {partial} siparişte kısmi iptal var" : "")}"
            : $"{Math.Max(1, partial)} {platformName} siparişinde kısmi iptal var";
        text += restoredUnits switch
        {
            > 0m => $" ve {NoticeTurkish.Quantity(restoredUnits.Value)} adet ürün stoğa geri eklendi",
            0m => " ve stok değişmedi",
            _ => ""
        };
        if (invoiced > 0)
            text += cancelled + partial == 1
                ? "; kesilmiş faturası için e-Arşiv iptali veya iade faturası gerekiyor"
                : $"; {invoiced} siparişin kesilmiş faturası için e-Arşiv iptali veya iade faturası gerekiyor";
        return text + ".";
    }

    // The detail's "Sonuç" (owner, 8 Dec 2026): the outcome of the cancellation itself, not the notice's warning tone (the
    // bell read every warning as partly done, although the job that stored it succeeded). Success tone only when units went
    // back and no invoice waits for the owner. One sentence, no " · " (owner, 18 Dec 2026).
    public static (string Value, string? Tone) Outcome(decimal? restoredUnits, int invoiced)
    {
        var value = "İptal işlendi" + restoredUnits switch
        {
            > 0m => $" ve {NoticeTurkish.Quantity(restoredUnits.Value)} adet stoğa eklendi",
            0m => ", stok değişmedi",
            _ => ""
        };
        if (invoiced > 0) value += "; fatura için işlem gerekiyor";
        return (value, restoredUnits > 0m && invoiced == 0 ? "success" : null);
    }

    // Why a cancelled line gave fewer units back to panel stock than were cancelled, from what is stored about it (the stock
    // return path, OrderIngestionService.ProjectOrderReservations, gives back only what the line took from stock). The first
    // reason that holds; null when none of them does (the detail then says only that nothing was added, never a guess).
    public static string? StockReturnShortNote(bool matched, bool hasStockItem, bool returnedEarlier, decimal shipped, bool hadShortfall, bool everTaken) =>
        !matched ? "Ürün eşleşmemiş"
        : !hasStockItem ? "Stok kaydı yok"
        : returnedEarlier ? "Daha önce eklenmişti"
        : shipped > 0m ? "Kargoya verilmişti"
        : hadShortfall ? "Stok yetmemişti"
        : !everTaken ? "Stoktan düşülmemişti"
        : null;

    public static string Href(int cancelled, string? singleOrderNumber) =>
        !string.IsNullOrWhiteSpace(singleOrderNumber) ? $"/orders?search={Uri.EscapeDataString(singleOrderNumber.Trim())}"
        : cancelled > 0 ? CancelledTabHref : PartialTabHref;
}
