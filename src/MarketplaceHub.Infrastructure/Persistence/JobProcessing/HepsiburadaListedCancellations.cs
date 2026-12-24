using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// What Hepsiburada's cancelled-order list says about the panel's orders (moved from OrderReadService, 23 Dec 2026): which of the
// listed orders are still to be read, and the cancellation times the list gives their lines.
internal static class HepsiburadaListedCancellations
{
    // The listed orders still to read: open in the panel (a key of locallyCancelledLines, with the ids of its lines
    // already cancelled) and named with a line the panel does not show as cancelled, or with no line at all. A line
    // id the panel does not know keeps the order on the list, so a mismatch only costs a read as before. The latest
    // cancellations come first, so an order that keeps coming back cannot hold newer ones off the per-run reads.
    internal static IReadOnlyList<string> HepsiburadaCancellationsToRead(IEnumerable<RemoteCancelledOrderLine> listed, IReadOnlyDictionary<string, IReadOnlyCollection<string>> locallyCancelledLines, int maximum) =>
        listed
            .Where(line => locallyCancelledLines.TryGetValue(line.OrderNumber, out var cancelled)
                && (string.IsNullOrWhiteSpace(line.LineItemId) || !cancelled.Contains(line.LineItemId.Trim(), StringComparer.Ordinal)))
            .GroupBy(line => line.OrderNumber, StringComparer.Ordinal)
            .OrderByDescending(group => group.Max(line => line.CancelledAt))
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.Key)
            .Take(maximum)
            .ToArray();

    // The latest cancelDate the list gives each (order, line), in UTC; a line without an id or a time is left out.
    internal static IReadOnlyDictionary<(string OrderNumber, string LineItemId), DateTimeOffset> HepsiburadaListedCancelTimes(IEnumerable<RemoteCancelledOrderLine> listed) =>
        listed
            .Where(line => !string.IsNullOrWhiteSpace(line.LineItemId) && line.CancelledAt is not null)
            .GroupBy(line => (line.OrderNumber, LineItemId: line.LineItemId!.Trim()))
            .ToDictionary(group => group.Key, group => group.Max(line => line.CancelledAt!.Value).ToUniversalTime());

    // The order read again, each line the list names carrying the list's cancelDate as its cancellation time. A line
    // the list does not name, or names without a time, keeps what the read says: null, as Hepsiburada's order detail
    // gives no cancellation time.
    internal static RemoteOrder WithHepsiburadaListedCancelTimes(RemoteOrder remote, IEnumerable<RemoteCancelledOrderLine> listed)
    {
        var times = HepsiburadaListedCancelTimes(listed.Where(line => line.OrderNumber == remote.ExternalOrderId || line.OrderNumber == remote.OrderNumber));
        if (times.Count == 0) return remote;
        var byLine = times.ToDictionary(pair => pair.Key.LineItemId, pair => pair.Value, StringComparer.Ordinal);
        return remote with
        {
            Lines = [.. remote.Lines.Select(line => byLine.TryGetValue(line.ExternalLineId.Trim(), out var cancelledAt) ? line with { CancelledAt = cancelledAt } : line)]
        };
    }
}
