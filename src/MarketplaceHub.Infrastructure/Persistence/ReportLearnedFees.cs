using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The service fee a Hepsiburada store really pays, learned from its own accounting records: Share of what the customer paid,
// PerOrder its mean in lira. The tariff's 13.19 TL an order is not what Hepsiburada charges: live (Oct-Dec 2026, 168 orders of two
// firms) every order paid 0.87 % of its payment, and 4 of them a 13.19 TL processing fee on top.
internal sealed record ReportLearnedFee(decimal Share, decimal PerOrder);

internal static class ReportLearnedFees
{
    public const int Days = 60;
    private const string Payment = "Payment";
    private const string Return = "Return";

    // Of an order's records: what the customer paid and the service fees taken, net of their refunds.
    internal sealed record OrderFees(Guid ConnectionId, decimal Paid, decimal Fees, bool Returned);

    // By store, over its orders without a return that were charged a fee; a store with fewer of them than the price hints ask for keeps the
    // tariff (ReportPriceAssumptions.MinimumOrders). A returned order says nothing of the share: its fee was given back in part.
    public static Dictionary<Guid, ReportLearnedFee> Learn(IEnumerable<OrderFees> orders) => orders
        .Where(order => order is { Returned: false, Paid: > 0m, Fees: > 0m })
        .GroupBy(order => order.ConnectionId)
        .Where(store => store.Count() >= ReportPriceAssumptions.MinimumOrders)
        .ToDictionary(store => store.Key, store => new ReportLearnedFee(store.Sum(order => order.Fees) / store.Sum(order => order.Paid), store.Sum(order => order.Fees) / store.Count()));

    public static async Task<Dictionary<Guid, ReportLearnedFee>> ReadAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> hepsiburadaStores, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (hepsiburadaStores.Count == 0) return [];
        var stores = hepsiburadaStores.ToArray();
        var since = now.ToUniversalTime().AddDays(-Days);
        var types = ReportPriceAssumptions.HepsiburadaServiceFeeTypes.Append(Payment).Append(Return).ToArray();
        var fees = ReportPriceAssumptions.HepsiburadaServiceFeeTypes.ToArray();
        return Learn(await db.MarketplaceFinanceTransactions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && stores.Contains(x.ConnectionId) && x.Source == HepsiburadaFinanceSyncJobHandler.Source && x.TransactionDate >= since
                && x.OrderNumber != null && x.TransactionType != null && types.Contains(x.TransactionType) && (x.Currency == null || x.Currency == PayoutBuilder.Lira))
            .GroupBy(x => new { x.ConnectionId, x.OrderNumber })
            .Select(order => new OrderFees(order.Key.ConnectionId,
                order.Sum(x => x.TransactionType == Payment ? x.Credit - x.Debt : 0m),
                order.Sum(x => fees.Contains(x.TransactionType!) ? x.Debt - x.Credit : 0m),
                order.Any(x => x.TransactionType == Return)))
            .ToListAsync(cancellationToken));
    }
}
