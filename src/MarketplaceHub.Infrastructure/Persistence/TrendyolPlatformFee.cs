using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MarketplaceHub.Infrastructure.Persistence;

// How a Trendyol package stands to the lower "Bugün Kargoda" platform service fee. Unmarked: Trendyol gave it no such mark.
// SameDay: marked and handed to the carrier on the day it was ordered. Late: marked but handed over on a later day.
// ShippingUnknown: marked, and its hand-over is not known (not shipped yet, or not read).
internal enum TrendyolSameDay { Unmarked, SameDay, Late, ShippingUnknown }

// What an order's customer snapshot says of that fee, and the package it says it of: the snapshot is one package's.
internal sealed record TrendyolFeeMark(TrendyolSameDay State, string? Package)
{
    public static readonly TrendyolFeeMark None = new(TrendyolSameDay.Unmarked, null);

    // Another package of a marked order has a hand-over of its own that the snapshot does not tell. A record that names no
    // package is the order's one package.
    public TrendyolSameDay Of(string? package) =>
        State == TrendyolSameDay.Unmarked || string.IsNullOrWhiteSpace(package) || package == Package ? State : TrendyolSameDay.ShippingUnknown;
}

// The one rule of Trendyol's platform service fee per sale package, used by the payout estimate (PayoutBuilder.Estimate), the
// reports' estimate (ReportCosts.TrendyolServiceFee) and the split of a payout's invoice (ReportFeeAllocation):
// - 5.99 TL (4.99 + VAT) when Trendyol marked the package SameDayShipping with fastDelivery=true on its Türkiye storefront
//   AND it was handed to the carrier on the day it was ordered; 13.19 TL (10.99 + VAT) otherwise; 10.99 TL without VAT on
//   the Azerbaijan storefront.
// - The day is the Istanbul calendar day of both times. Live, the 28 Türkiye-Körfez payouts of 17 Sep - 21 Dec 2026: with it
//   all 9 payouts that hold marked packages (58 of them) come out to the kuruş. By the mark alone 78000004 and 79000011
//   are 7.20 short (one package each, handed over the next day); by UTC days 79000008, 79000009, 79000010 and 79000011 are
//   7.20 to 64.80 over (orders of 00:00-03:00 Istanbul fall on the day before).
// - Nothing is inferred from a missing field: without fastDelivery=true, a storefront or a hand-over the package stands at
//   the regular fee. The order list's "Bugün Kargoda" badge (OrderSnapshotReader.RowMarks) is only a label and is laxer.
// - No cross-border package has the lower fee: the 22 on live that Trendyol writes SameDayShipping on carry
//   fastDelivery=false, and the seven billed so far paid the regular one (six on Avrupa payout 79000002, 72 x 13.19, a Gulf
//   one on 79000011).
internal static class TrendyolPlatformFee
{
    private const string SameDayType = "SameDayShipping";
    private const string TurkeyStoreFront = "TR";

    // The fields of a customer snapshot (jsonb "c") that Of reads, as a small JSON text.
    internal const string SnapshotFields =
        "jsonb_build_object('fastDeliveryType', c->'fastDeliveryType', 'fastDelivery', c->'fastDelivery', 'shipmentPackageId', c->'shipmentPackageId', 'packageHistories', c->'packageHistories')::text";

    // typed: the fee the shop typed for its store (OwnStoreCosts), in place of all three. Only an estimate passes it: the split and the
    // match of a real invoice (ReportFeeAllocation, PayoutBuilder.WithServiceFeeRegions) go by what Trendyol bills.
    internal static decimal PerPackage(TrendyolSameDay sameDay, bool azerbaijan = false, decimal? typed = null) =>
        typed is { } own ? own
        : azerbaijan ? ReportCosts.AzerbaijanServiceFeePerOrder
        : sameDay == TrendyolSameDay.SameDay ? ReportCosts.SameDayPlatformServiceFeePerOrder
        : ReportCosts.PlatformServiceFeePerOrder;

    // An order's fee: each of its sale packages at its own.
    internal static decimal PerOrder(IReadOnlyList<TrendyolSameDay> packages, bool azerbaijan = false, decimal? typed = null) =>
        packages.Sum(package => PerPackage(package, azerbaijan, typed));

    // customerJson: the order's customer snapshot, or only its SnapshotFields. orderedAt: the real instant of the order
    // (Order.OrderedAt; Trendyol's orderDate itself is Turkey wall-clock).
    internal static TrendyolFeeMark Of(string? customerJson, string? storeFrontCode, DateTimeOffset orderedAt)
    {
        if (customerJson is null || !string.Equals(storeFrontCode?.Trim(), TurkeyStoreFront, StringComparison.OrdinalIgnoreCase)) return TrendyolFeeMark.None;
        using var document = JsonDocument.Parse(customerJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("fastDeliveryType", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != SameDayType
            || !root.TryGetProperty("fastDelivery", out var fast) || fast.ValueKind != JsonValueKind.True) return TrendyolFeeMark.None;
        var package = root.TryGetProperty("shipmentPackageId", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String ? id.ToString() : null;
        return new(ShippedAt(root) is not { } shippedAt ? TrendyolSameDay.ShippingUnknown
            : Day(shippedAt) == Day(orderedAt) ? TrendyolSameDay.SameDay : TrendyolSameDay.Late, package);
    }

    // The marked orders among the numbers given (an order not here is unmarked). Only the marked Türkiye orders' few fields
    // leave the database: live, 22 Dec 2026, every order of the paid payouts read whole was 8.6 MB and 75 ms, this
    // is 25 kB and 38 ms. strpos comes before the JSON is parsed (parsing them all took 174 ms).
    internal static async Task<Dictionary<(Guid ConnectionId, string OrderNumber), TrendyolFeeMark>> MarksAsync(AppDbContext db, Guid tenantId, Guid[] connections, string[] orderNumbers,
        CancellationToken cancellationToken)
    {
        if (connections.Length == 0 || orderNumbers.Length == 0) return [];
        const string sql = $"""
            WITH marked AS MATERIALIZED (
                SELECT o."ConnectionId", o."OrderNumber", o."StoreFrontCode", o."OrderedAt", o."CustomerSnapshotJson" AS t
                FROM sales.orders o
                WHERE o."TenantId" = @tenant AND o."ConnectionId" = ANY(@connections) AND o."OrderNumber" = ANY(@numbers)
                    AND o."StoreFrontCode" = '{TurkeyStoreFront}' AND strpos(o."CustomerSnapshotJson", '{SameDayType}') > 0),
            parsed AS MATERIALIZED (
                SELECT marked.*, CASE WHEN pg_input_is_valid(t, 'jsonb') THEN t::jsonb END AS c FROM marked)
            SELECT "ConnectionId", "OrderNumber", "StoreFrontCode", "OrderedAt", {SnapshotFields} AS "Snapshot"
            FROM parsed
            WHERE jsonb_typeof(c) = 'object'
            """;
        var orders = await db.Database.SqlQueryRaw<MarkedOrder>(sql,
                new NpgsqlParameter("tenant", tenantId),
                new NpgsqlParameter("connections", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = connections },
                new NpgsqlParameter("numbers", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = orderNumbers })
            .ToListAsync(cancellationToken);
        return orders.Select(order => (Key: (order.ConnectionId, order.OrderNumber), Mark: Of(order.Snapshot, order.StoreFrontCode, order.OrderedAt)))
            .Where(order => order.Mark.State != TrendyolSameDay.Unmarked)
            .GroupBy(order => order.Key).ToDictionary(group => group.Key, group => group.First().Mark);
    }

    // By order, its sale packages: those Trendyol's settlement wrote a sale of (what Hakediş counts), or the order's current
    // packages that are not cancelled when they are more (a part not settled yet). Live, 22 Dec 2026, every
    // Trendyol order with a live package has exactly one, and those with a sale record have one package there too.
    internal static Func<ReportOrderRow, IReadOnlyList<string?>> SalePackages(ReportInput input)
    {
        var sold = (input.Finance?.Rows ?? []).Where(row => row.Source == TrendyolFinanceRequestContract.Settlements && row.OrderNumber is not null && ReportFeeAllocation.IsSale(row.RequestedType))
            .GroupBy(row => (row.ConnectionId, row.OrderNumber!)).ToDictionary(group => group.Key, group => group.Select(row => row.ShipmentPackageId).Distinct(StringComparer.Ordinal).ToList());
        var current = input.Packages.Where(package => package.Status != ShipmentPackageStatus.Cancelled)
            .GroupBy(package => package.OrderId).ToDictionary(group => group.Key, group => group.Select(package => package.Number).ToList());
        return order =>
        {
            var sales = sold.GetValueOrDefault((order.ConnectionId, order.OrderNumber)) ?? [];
            var packages = current.GetValueOrDefault(order.Id) ?? [];
            // With neither read the order still went out in one package.
            return packages.Count > sales.Count ? packages : sales.Count > 0 ? sales : [null];
        };
    }

    private sealed class MarkedOrder
    {
        public Guid ConnectionId { get; init; }
        public string OrderNumber { get; init; } = "";
        public string? StoreFrontCode { get; init; }
        public DateTimeOffset OrderedAt { get; init; }
        public string Snapshot { get; init; } = "";
    }

    private static DateOnly Day(DateTimeOffset instant) => DateOnly.FromDateTime(instant.ToOffset(TurkeyClock.Offset).DateTime);

    // The first "Shipped" entry of the package's own history: createdDate is real UTC epoch milliseconds (unlike orderDate).
    // The panel's status history is not read: it holds when the panel saw the status, up to days later (8 of 154 delivered
    // marked orders fell on another day on live, 22 Dec 2026).
    private static DateTimeOffset? ShippedAt(JsonElement snapshot)
    {
        if (!snapshot.TryGetProperty("packageHistories", out var histories) || histories.ValueKind != JsonValueKind.Array) return null;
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
