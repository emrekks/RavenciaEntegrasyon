using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The orders of a Hepsiburada paid-order page that name no status, or one the panel does not know.
internal static class HepsiburadaStatuslessOrders
{
    // The issues of one page of the paid-order list. A listed line the panel already holds is not asked for again: the list repeats
    // it on every read, and the record would open and close each time. An order the panel has short of that line is.
    internal static async Task<IReadOnlyList<AdapterPageIssue>> IssuesAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyList<RemoteOrder> items,
        DateTimeOffset anchor, TimeProvider clock, CancellationToken cancellationToken)
    {
        var listed = Unread(items, anchor).Select(order => order.ExternalOrderId).Distinct(StringComparer.Ordinal).ToArray();
        if (listed.Length == 0) return [];
        var orders = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && listed.Contains(x.ExternalOrderId))
            .Select(x => new { x.Id, x.ExternalOrderId }).ToListAsync(cancellationToken);
        var orderIds = orders.Select(x => x.Id).ToArray();
        var lines = (await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && orderIds.Contains(x.OrderId)).ToListAsync(cancellationToken)).ToLookup(x => x.OrderId);
        var inPanel = orders.ToDictionary(x => x.ExternalOrderId, x => lines[x.Id], StringComparer.Ordinal);
        var issues = HepsiburadaOrdersWithoutStatus(items, anchor, inPanel);
        // The read by number took the order without the line: the same line is named again only once a week is over
        // (RefusedOrderRetryInterval), not every half hour.
        var keys = issues.Where(issue => inPanel.ContainsKey(issue.Identity)).Select(issue => Key(connectionId, issue)).ToArray();
        if (keys.Length == 0) return issues;
        var since = clock.GetUtcNow() - OrderIngestionService.RefusedOrderRetryInterval;
        var settled = await db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && keys.Contains(x.DedupeKey) && x.Status == IssueStatus.Resolved && x.ResolvedAt > since)
            .ToDictionaryAsync(x => x.DedupeKey, x => x.Summary, StringComparer.Ordinal, cancellationToken);
        return issues.Where(issue => settled.GetValueOrDefault(Key(connectionId, issue)) != issue.Message).ToList();
    }

    internal static string Key(Guid connectionId, AdapterPageIssue issue) => $"order-contract:{connectionId}:{issue.Identity}:{issue.Code}";

    // inPanel: the lines of the listed orders the panel has, by order number.
    internal static IReadOnlyList<AdapterPageIssue> HepsiburadaOrdersWithoutStatus(IReadOnlyList<RemoteOrder> items, DateTimeOffset anchor,
        IReadOnlyDictionary<string, IEnumerable<OrderLine>>? inPanel = null)
    {
        var issues = new List<AdapterPageIssue>();
        foreach (var order in Unread(items, anchor).GroupBy(order => order.ExternalOrderId, StringComparer.Ordinal))
        {
            var held = inPanel?.GetValueOrDefault(order.Key);
            var missing = held is null ? null : order.SelectMany(item => item.Lines).Where(line => !HepsiburadaOrderLineMatcher.Holds(held, line)).ToList();
            if (missing is { Count: 0 }) continue;
            issues.Add(Adapters.RefusedOrders.Issue(order.Key, Message(order.First(), missing), order.Key));
        }
        return issues;
    }

    // The paid-order list carries Open and Unpacked orders only; an item that names no status at all is unknown, not another
    // status, so it is not passed over in silence: its order is named in an issue and read by its number, whose answer says
    // what it is (without a status there either it is stored as İnceleme Gerekli). An order listed with a status the panel does
    // not know may be one to ship: it goes the same way. The known statuses the paid list is not read for (packaged, shipped,
    // delivered, cancelled, returned, ClaimCreated) stay out without a word: the package, cancellation and claim reads bring
    // those. An item older than the import window stays out.
    private static IEnumerable<RemoteOrder> Unread(IReadOnlyList<RemoteOrder> items, DateTimeOffset anchor) =>
        items.Where(order => order.OrderedAt >= HepsiburadaOrderHistoryPolicy.InitialWindowStart(anchor)
            && (string.IsNullOrWhiteSpace(order.LifecycleStatus)
                ? order.Lines.Any(line => string.IsNullOrWhiteSpace(line.RawStatus))
                : HepsiburadaJsonMapper.CancellationStatusOf(order.LifecycleStatus) == "UNKNOWN"));

    // missing: the listed lines the panel's order does not have; null for an order the panel does not have at all.
    private static string Message(RemoteOrder order, List<RemoteOrderLine>? missing)
    {
        var subject = missing is null ? "siparişi"
            : $"siparişin panelde olmayan ürününü ({string.Join(", ", missing.Select(line => line.Sku).Distinct(StringComparer.Ordinal))})";
        var how = string.IsNullOrWhiteSpace(order.LifecycleStatus) ? "durum bilgisi olmadan" : $"panelin tanımadığı bir durumla ({order.LifecycleStatus.Trim()})";
        return $"Hepsiburada {order.ExternalOrderId} numaralı {subject} {how} listeledi; sipariş numarasıyla yeniden okunacak.";
    }
}
