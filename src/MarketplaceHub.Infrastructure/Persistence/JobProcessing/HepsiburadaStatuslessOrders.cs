using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The orders of a Hepsiburada paid-order page that name no status, or one the panel does not know.
internal static class HepsiburadaStatuslessOrders
{
    // A listed line the stored order does not have. One record per line, open until the panel has that line (CloseArrivedAsync): a read
    // of the order without it proves nothing, so the closings that go by the order (OrderRefusalNotes) do not know its key.
    internal const string MissingLineCode = "HEPSIBURADA_ORDER_LINE_MISSING";
    internal const string MissingLinePrefix = "order-line-missing:";

    // The issues of one page of the paid-order list. A listed line the panel already holds is not asked for: the list repeats it on
    // every read. An order the panel has short of a listed line is named with that line and read by its number.
    internal static async Task<IReadOnlyList<AdapterPageIssue>> IssuesAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyList<RemoteOrder> items,
        DateTimeOffset anchor, CancellationToken cancellationToken)
    {
        var listed = Unread(items, anchor).Select(order => order.ExternalOrderId).Distinct(StringComparer.Ordinal).ToArray();
        return listed.Length == 0 ? [] : HepsiburadaOrdersWithoutStatus(items, anchor, await PanelLinesAsync(db, tenantId, connectionId, listed, cancellationToken));
    }

    internal static string Key(Guid connectionId, AdapterPageIssue issue) => issue.Code == MissingLineCode
        ? $"{MissingLinePrefix}{connectionId}:{issue.Identity}"
        : $"order-contract:{connectionId}:{issue.Identity}:{issue.Code}";

    // The open records of the lines the panel was short of: each one closes once the panel has its line, by whatever read, or no longer
    // has the order (the list then names the whole order). The orders still short of a line are returned. Saved by the caller.
    internal static async Task<IReadOnlySet<string>> CloseArrivedAsync(AppDbContext db, TimeProvider clock, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var prefix = $"{MissingLinePrefix}{connectionId}:";
        var open = await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.Code == MissingLineCode && x.Status != IssueStatus.Resolved && x.DedupeKey.StartsWith(prefix))
            .ToListAsync(cancellationToken);
        var shortOf = new HashSet<string>(StringComparer.Ordinal);
        if (open.Count == 0) return shortOf;
        var named = open.Select(issue => (Issue: issue, Parts: issue.DedupeKey[prefix.Length..].Split(':', 2))).ToList();
        var inPanel = await PanelLinesAsync(db, tenantId, connectionId, named.Select(item => item.Parts[0]).Distinct(StringComparer.Ordinal).ToArray(), cancellationToken);
        foreach (var (issue, parts) in named)
            if (inPanel.TryGetValue(parts[0], out var lines) && !HepsiburadaOrderLineMatcher.Holds(lines, parts[1])) shortOf.Add(parts[0]);
            else IssueRecorder.Close(issue, clock.GetUtcNow());
        return shortOf;
    }

    // The lines of those of the orders the panel has, by order number.
    private static async Task<Dictionary<string, IEnumerable<OrderLine>>> PanelLinesAsync(AppDbContext db, Guid tenantId, Guid connectionId, string[] numbers, CancellationToken cancellationToken)
    {
        var orders = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && numbers.Contains(x.ExternalOrderId))
            .Select(x => new { x.Id, x.ExternalOrderId }).ToListAsync(cancellationToken);
        var orderIds = orders.Select(x => x.Id).ToArray();
        var lines = (await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && orderIds.Contains(x.OrderId)).ToListAsync(cancellationToken)).ToLookup(x => x.OrderId);
        return orders.ToDictionary(x => x.ExternalOrderId, x => lines[x.Id], StringComparer.Ordinal);
    }

    // inPanel: the lines of the listed orders the panel has, by order number.
    internal static IReadOnlyList<AdapterPageIssue> HepsiburadaOrdersWithoutStatus(IReadOnlyList<RemoteOrder> items, DateTimeOffset anchor,
        IReadOnlyDictionary<string, IEnumerable<OrderLine>>? inPanel = null)
    {
        var issues = new List<AdapterPageIssue>();
        foreach (var order in Unread(items, anchor).GroupBy(order => order.ExternalOrderId, StringComparer.Ordinal))
            if (inPanel?.GetValueOrDefault(order.Key) is { } held)
                issues.AddRange(order.SelectMany(item => item.Lines.Select(line => (Item: item, Line: line)))
                    .Where(listed => !HepsiburadaOrderLineMatcher.Holds(held, listed.Line)).DistinctBy(listed => listed.Line.ExternalLineId)
                    .Select(listed => new AdapterPageIssue(MissingLineCode, $"{order.Key}:{listed.Line.ExternalLineId}", Message(listed.Item, listed.Line), order.Key)));
            else issues.Add(Adapters.RefusedOrders.Issue(order.Key, Message(order.First(), null), order.Key));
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

    // missing: the listed line the panel's order does not have; null for an order the panel does not have at all.
    private static string Message(RemoteOrder order, RemoteOrderLine? missing)
    {
        var how = string.IsNullOrWhiteSpace(order.LifecycleStatus) ? "durum bilgisi olmadan" : $"panelin tanımadığı bir durumla ({order.LifecycleStatus.Trim()})";
        return missing is null ? $"Hepsiburada {order.ExternalOrderId} numaralı siparişi {how} listeledi; sipariş numarasıyla yeniden okunacak."
            : $"Hepsiburada {order.ExternalOrderId} numaralı siparişin panelde olmayan ürününü ({missing.Sku}) {how} listeledi; sipariş numarasıyla yeniden okunuyor, ürün panele gelince bu kayıt kapanır.";
    }
}
