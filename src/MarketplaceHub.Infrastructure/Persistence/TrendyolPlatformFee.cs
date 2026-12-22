using System.Text.Json;
using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// How a Trendyol order stands to the lower "Bugün Kargoda" platform service fee. Unmarked: Trendyol gave it no such mark.
// SameDay: marked and handed to the carrier on the day it was ordered. Late: marked but handed over on a later day.
// ShippingUnknown: marked, and its hand-over is not known (not shipped yet, or not read).
internal enum TrendyolSameDay { Unmarked, SameDay, Late, ShippingUnknown }

// The one rule of Trendyol's platform service fee per package, used by the payout estimate (PayoutBuilder.Estimate), the
// reports' estimate (ReportCosts.TrendyolServiceFee) and the split of a payout's invoice (ReportFeeAllocation):
// - 5.99 TL (4.99 + VAT) when Trendyol marked the package SameDayShipping AND it was handed to the carrier on the day it
//   was ordered; 13.19 TL (10.99 + VAT) otherwise; 10.99 TL without VAT on the Azerbaijan storefront.
// - The day is the Istanbul calendar day of both times. Live, the 28 Türkiye-Körfez payouts of 17 Sep - 21 Dec 2026: with it
//   all 9 payouts that hold marked packages (58 of them) come out to the kuruş. By the mark alone 78687485 and 79889871
//   are 7.20 short (one package each, handed over the next day); by UTC days 79538065, 79689616, 79840150 and 79889871 are
//   7.20 to 64.80 over (orders of 00:00-03:00 Istanbul fall on the day before).
// - A package whose hand-over is not known is never taken as same-day: it stands at the regular fee until it is known.
// - The cross-border packages Trendyol writes SameDayShipping on carry fastDelivery=false (all 22 on live). The seven
//   billed so far paid the regular fee: six on Avrupa payout 79153977 (72 x 13.19), a Gulf one on 79889871. RowMarks leaves
//   them unmarked.
internal static class TrendyolPlatformFee
{
    internal static decimal PerPackage(TrendyolSameDay sameDay, bool azerbaijan = false) =>
        azerbaijan ? ReportCosts.AzerbaijanServiceFeePerOrder
        : sameDay == TrendyolSameDay.SameDay ? ReportCosts.SameDayPlatformServiceFeePerOrder
        : ReportCosts.PlatformServiceFeePerOrder;

    // customerJson: the order's customer snapshot, or only its fastDeliveryType, fastDelivery and packageHistories fields.
    // orderedAt: the real instant of the order (Order.OrderedAt; Trendyol's orderDate itself is Turkey wall-clock).
    internal static TrendyolSameDay Of(string? customerJson, DateTimeOffset orderedAt)
    {
        if (customerJson is null || !OrderSnapshotReader.SameDayShipping(customerJson)) return TrendyolSameDay.Unmarked;
        if (ShippedAt(customerJson) is not { } shippedAt) return TrendyolSameDay.ShippingUnknown;
        return Day(shippedAt) == Day(orderedAt) ? TrendyolSameDay.SameDay : TrendyolSameDay.Late;
    }

    // The orders of the stores that pay the same-day fee, among the numbers given.
    internal static async Task<HashSet<(Guid ConnectionId, string OrderNumber)>> SameDayOrdersAsync(AppDbContext db, Guid tenantId, Guid[] connections, string[] orderNumbers,
        CancellationToken cancellationToken)
    {
        var result = new HashSet<(Guid, string)>();
        foreach (var chunk in orderNumbers.Chunk(2_000))
        {
            var orders = await db.Orders.AsNoTracking()
                .Where(order => order.TenantId == tenantId && connections.Contains(order.ConnectionId) && chunk.Contains(order.OrderNumber))
                .Select(order => new { order.ConnectionId, order.OrderNumber, order.OrderedAt, order.CustomerSnapshotJson })
                .ToListAsync(cancellationToken);
            result.UnionWith(orders.Where(order => Of(order.CustomerSnapshotJson, order.OrderedAt) == TrendyolSameDay.SameDay)
                .Select(order => (order.ConnectionId, order.OrderNumber)));
        }
        return result;
    }

    private static DateOnly Day(DateTimeOffset instant) => DateOnly.FromDateTime(instant.ToOffset(TurkeyClock.Offset).DateTime);

    // The first "Shipped" entry of the package's own history: createdDate is real UTC epoch milliseconds (unlike orderDate).
    // The panel's status history is not read: it holds when the panel saw the status, up to days later (8 of 154 delivered
    // marked orders fell on another day on live, 22 Dec 2026).
    private static DateTimeOffset? ShippedAt(string customerJson)
    {
        using var document = JsonDocument.Parse(customerJson);
        if (!document.RootElement.TryGetProperty("packageHistories", out var histories) || histories.ValueKind != JsonValueKind.Array) return null;
        long? first = null;
        foreach (var entry in histories.EnumerateArray())
            if (entry.ValueKind == JsonValueKind.Object
                && entry.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
                && string.Equals(status.GetString()?.Trim(), "Shipped", StringComparison.OrdinalIgnoreCase)
                && entry.TryGetProperty("createdDate", out var created) && created.ValueKind == JsonValueKind.Number && created.TryGetInt64(out var at)
                && at > 0 && at <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() && (first is null || at < first))
                first = at;
        return first is { } milliseconds ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null;
    }
}
