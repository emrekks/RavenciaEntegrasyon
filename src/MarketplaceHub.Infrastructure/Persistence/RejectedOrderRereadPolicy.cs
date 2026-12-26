using System.Text.Json;
using System.Text.Json.Serialization;

namespace MarketplaceHub.Infrastructure.Persistence;

// T2-O8: the Trendyol orders an integrity check refused (package quantities, line coverage, a read without lines or
// packages), or stored with a product line that could not be read, and the order stream has since moved past. Since
// 5 Nov 2026 also every marketplace's order a mapper refused while its number was readable (AdapterPageIssue.RereadOrderId:
// no order date, an unknown currency, a malformed package); a record without a readable number keeps only its issue. Each is read again by its number at most four times, 30 minutes,
// 2, 8 and 24 hours after the previous try (about a day and a half in all), three per order read, so a refusal never
// costs more than a handful of requests. Kept on the connection's ORDERS_REJECTED_REREAD cursor.
internal static class RejectedOrderRereadPolicy
{
    public const string CursorResource = "ORDERS_REJECTED_REREAD";
    public const int MaxPerRun = 3;
    // The cursor holds 4096 characters; an entry takes about 60.
    public const int MaxTracked = 40;
    public static readonly IReadOnlyList<TimeSpan> Delays = [TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(8), TimeSpan.FromHours(24)];

    public sealed record Entry(
        [property: JsonPropertyName("o")] string OrderId,
        [property: JsonPropertyName("n")] int Attempts,
        [property: JsonPropertyName("t")] DateTimeOffset NextAt);

    public static IReadOnlyList<Entry> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<Entry>>(json) ?? [])
                .Where(entry => !string.IsNullOrWhiteSpace(entry.OrderId))
                .ToList();
        }
        catch (JsonException) { return []; }
    }

    public static string? Serialize(IReadOnlyList<Entry> entries) => entries.Count == 0 ? null : JsonSerializer.Serialize(entries);

    // Orders refused now join the list for their first try; one already listed keeps its count, so being refused again
    // by a stream read does not start its tries over. Past the cap, the orders with the most tries go first.
    public static IReadOnlyList<Entry> Note(IReadOnlyList<Entry> entries, IEnumerable<string> refusedOrderIds, DateTimeOffset now) =>
        Note(entries, refusedOrderIds, now, out _);

    // The same, naming the orders the cap pushed off the list: they are not dropped silently, the caller records them
    // (OverflowIssueCode) so the owner sees which orders will not be read again by themselves.
    public static IReadOnlyList<Entry> Note(IReadOnlyList<Entry> entries, IEnumerable<string> refusedOrderIds, DateTimeOffset now, out IReadOnlyList<string> dropped)
    {
        // A spent entry whose week is over leaves the list, so the order may be noted again with its tries afresh.
        var listed = entries.Where(entry => !IsSpent(entry) || entry.NextAt > now).ToList();
        var known = listed.Select(entry => entry.OrderId).ToHashSet(StringComparer.Ordinal);
        foreach (var orderId in refusedOrderIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.Ordinal))
            if (known.Add(orderId)) listed.Add(new Entry(orderId, 0, now + Delays[0]));
        if (listed.Count <= MaxTracked)
        {
            dropped = [];
            return listed;
        }
        var kept = listed.OrderBy(entry => entry.Attempts).ThenByDescending(entry => entry.NextAt).Take(MaxTracked).ToList();
        var keptIds = kept.Select(entry => entry.OrderId).ToHashSet(StringComparer.Ordinal);
        // A spent entry pushed off was to be read no more anyway: it is not reported as lost.
        dropped = listed.Where(entry => !keptIds.Contains(entry.OrderId) && !IsSpent(entry)).Select(entry => entry.OrderId).ToList();
        return kept;
    }

    // Orders an open refusal notice names (MarketplaceJobProcessor.RefusedOrdersToRereadAsync): they waited already, so
    // their first try is due now. An order already listed keeps its entry; a full list takes no more.
    public static IReadOnlyList<Entry> Seed(IReadOnlyList<Entry> entries, IEnumerable<string> orderIds, DateTimeOffset now)
    {
        var listed = entries.ToList();
        var known = listed.Select(entry => entry.OrderId).ToHashSet(StringComparer.Ordinal);
        foreach (var orderId in orderIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()))
            if (listed.Count < MaxTracked && known.Add(orderId)) listed.Add(new Entry(orderId, 0, now));
        return listed;
    }

    // Orders the owner asked to read again (Okunamayan Siparişler › "Yeniden Oku", OrderQuarantinePolicy.RereadRequested):
    // due now. A listed one keeps its count but gets one more try even when its tries were used up; a full list makes room
    // by dropping the entry with the most tries (spent ones first), since the owner's request comes first.
    public static IReadOnlyList<Entry> Hurry(IReadOnlyList<Entry> entries, IEnumerable<string> orderIds, DateTimeOffset now)
    {
        var listed = entries.ToList();
        foreach (var orderId in orderIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.Ordinal))
        {
            var index = listed.FindIndex(entry => string.Equals(entry.OrderId, orderId, StringComparison.Ordinal));
            if (index >= 0)
            {
                listed[index] = listed[index] with { Attempts = Math.Min(listed[index].Attempts, Delays.Count - 1), NextAt = now };
                continue;
            }
            if (listed.Count >= MaxTracked)
                listed.Remove(listed.OrderByDescending(entry => entry.Attempts).ThenByDescending(entry => entry.NextAt).First());
            listed.Add(new Entry(orderId, 0, now));
        }
        return listed;
    }

    public const string OverflowIssueCode = "ORDER_REREAD_LIST_FULL";

    public static string OverflowSummary(IReadOnlyList<string> dropped) =>
        $"Yeniden okunacak sipariş listesi dolu ({MaxTracked} sipariş); {dropped.Count} sipariş listeye alınamadı ve kendiliğinden yeniden okunmayacak: {string.Join(", ", dropped.Take(20))}{(dropped.Count > 20 ? "…" : "")}. Bu siparişler pazaryerinde kontrol edilmeli.";

    public static IReadOnlyList<Entry> Due(IReadOnlyList<Entry> entries, DateTimeOffset now) => entries
        .Where(entry => !IsSpent(entry) && entry.NextAt <= now)
        .OrderBy(entry => entry.NextAt)
        .ThenBy(entry => entry.OrderId, StringComparer.Ordinal)
        .Take(MaxPerRun)
        .ToList();

    // An order that landed leaves the list; one still refused waits for its next try. After the last one it stays a week
    // as spent (read no more): a window read that refuses it again used to put it back with its tries started over, so a
    // record that stays broken was read again without end (review 2 Dec 2026, SF-2). Its refusal notice stays open, and
    // after the week it may be tried again, as the refusal notices are (RefusedOrderRetryInterval).
    public static IReadOnlyList<Entry> AfterRead(IReadOnlyList<Entry> entries, Entry read, bool stillRefused, DateTimeOffset now)
    {
        var rest = entries.Where(entry => !string.Equals(entry.OrderId, read.OrderId, StringComparison.Ordinal)).ToList();
        var tries = read.Attempts + 1;
        if (stillRefused) rest.Add(tries < Delays.Count
            ? read with { Attempts = tries, NextAt = now + Delays[tries] }
            : read with { Attempts = Delays.Count, NextAt = now + SpentHold });
        return rest;
    }

    // An order that was read whole but still lacks a line the marketplace lists (HepsiburadaStatuslessOrders): the list names it on every
    // read, so it is read by its number once a week, not on each of them. Its record stays open meanwhile.
    public static IReadOnlyList<Entry> AfterReadWithoutLine(IReadOnlyList<Entry> entries, Entry read, DateTimeOffset now) =>
        AfterRead(entries, read with { Attempts = Delays.Count - 1 }, stillRefused: true, now);

    // How long an order whose tries are used up stays on the list as spent.
    public static readonly TimeSpan SpentHold = TimeSpan.FromDays(7);

    public static bool IsSpent(Entry entry) => entry.Attempts >= Delays.Count;
}
