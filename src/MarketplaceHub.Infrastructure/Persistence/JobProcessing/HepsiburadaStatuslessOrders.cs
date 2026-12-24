using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// The orders of a Hepsiburada paid-order page that name no status.
internal static class HepsiburadaStatuslessOrders
{
    // The paid-order list carries Open and Unpacked orders only; an item that names no status at all is unknown, not another
    // status, so it is not passed over in silence: its order is named in an issue and read by its number, whose answer says
    // what it is (without a status there either it is stored as İnceleme Gerekli). An item older than the import window stays out.
    internal static IReadOnlyList<AdapterPageIssue> HepsiburadaOrdersWithoutStatus(IReadOnlyList<RemoteOrder> items, DateTimeOffset anchor) =>
        items.Where(order => string.IsNullOrWhiteSpace(order.LifecycleStatus) && order.OrderedAt >= HepsiburadaOrderHistoryPolicy.InitialWindowStart(anchor)
                && order.Lines.Any(line => string.IsNullOrWhiteSpace(line.RawStatus)))
            .Select(order => order.ExternalOrderId)
            .Distinct(StringComparer.Ordinal)
            .Select(orderNumber => Adapters.RefusedOrders.Issue(orderNumber, $"Hepsiburada {orderNumber} numaralı siparişi durum bilgisi olmadan listeledi; sipariş numarasıyla yeniden okunacak.", orderNumber))
            .ToList();
}
