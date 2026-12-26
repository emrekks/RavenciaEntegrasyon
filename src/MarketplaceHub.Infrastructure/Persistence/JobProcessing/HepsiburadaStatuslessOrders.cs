using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

namespace MarketplaceHub.Infrastructure.Persistence;

// The orders of a Hepsiburada paid-order page that name no status, or one the panel does not know.
internal static class HepsiburadaStatuslessOrders
{
    // The paid-order list carries Open and Unpacked orders only; an item that names no status at all is unknown, not another
    // status, so it is not passed over in silence: its order is named in an issue and read by its number, whose answer says
    // what it is (without a status there either it is stored as İnceleme Gerekli). An item older than the import window stays out.
    // inPanel: the listed orders the panel already has (HepsiburadaOrdersWithUnknownStatus names those to look up).
    internal static IReadOnlyList<AdapterPageIssue> HepsiburadaOrdersWithoutStatus(IReadOnlyList<RemoteOrder> items, DateTimeOffset anchor, IReadOnlySet<string>? inPanel = null) =>
        items.Where(order => string.IsNullOrWhiteSpace(order.LifecycleStatus) && order.OrderedAt >= HepsiburadaOrderHistoryPolicy.InitialWindowStart(anchor)
                && order.Lines.Any(line => string.IsNullOrWhiteSpace(line.RawStatus)))
            .Select(order => order.ExternalOrderId)
            .Distinct(StringComparer.Ordinal)
            .Select(orderNumber => Adapters.RefusedOrders.Issue(orderNumber, $"Hepsiburada {orderNumber} numaralı siparişi durum bilgisi olmadan listeledi; sipariş numarasıyla yeniden okunacak.", orderNumber))
            .Concat(HepsiburadaOrdersWithUnknownStatus(items, anchor).Where(order => inPanel?.Contains(order.ExternalOrderId) != true)
                .Select(order => Adapters.RefusedOrders.Issue(order.ExternalOrderId,
                    $"Hepsiburada {order.ExternalOrderId} numaralı siparişi panelin tanımadığı bir durumla ({order.LifecycleStatus!.Trim()}) listeledi; sipariş numarasıyla yeniden okunacak.", order.ExternalOrderId)))
            .ToList();

    // An order listed with a status the panel does not know may be one to ship: it goes the same way. The known statuses the
    // paid list is not read for (packaged, shipped, delivered, cancelled, returned, ClaimCreated) stay out without a word:
    // the package, cancellation and claim reads bring those. One the panel already has is not asked for again: the list repeats the
    // status on every read, and the record would open and close each time.
    internal static IEnumerable<RemoteOrder> HepsiburadaOrdersWithUnknownStatus(IReadOnlyList<RemoteOrder> items, DateTimeOffset anchor) =>
        items.Where(order => !string.IsNullOrWhiteSpace(order.LifecycleStatus) && order.OrderedAt >= HepsiburadaOrderHistoryPolicy.InitialWindowStart(anchor)
                && HepsiburadaJsonMapper.CancellationStatusOf(order.LifecycleStatus) == "UNKNOWN")
            .DistinctBy(order => order.ExternalOrderId, StringComparer.Ordinal);
}
