using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The cost figures a workspace typed for one marketplace store (integration.store_cost_figures), as every costing reads them. Each is
// optional: null is the panel's own estimate. The one order of sources, for every reader:
// - commission: the marketplace's finance record, the rate on the order line, the typed rate, the store's average of the period, unknown;
// - cargo: the order's own record or invoice, the typed amount, what the panel learned or the marketplace's tariff;
// - service fee: the record, the typed fee, the panel's constant;
// - a return's way back: the record, then nothing when the shop said it does not pay it, else today's rule.
// The typed figures never touch what splits or matches a real invoice (ReportFeeAllocation, PayoutBuilder.WithServiceFeeRegions), the
// withholding tax or a VAT rate. The commission is typed as it is taken, VAT included: Hepsiburada's VAT is not added to it.
internal sealed record OwnStoreCosts(decimal? CommissionRate = null, decimal? Cargo = null, decimal? ServiceFee = null, decimal? ServiceFeeRate = null, bool? PaysReturnCargo = null)
{
    // One Trendyol parcel of a store that has never had a cargo invoice, while nothing is typed (owner, 30 Dec 2026): a new shop starts
    // with it instead of an unknown profit. Once an invoice was read it is never used again: a period or a day without a recent one is
    // unknown. The web's price calculator starts with the same amount (DEFAULT_CARGO).
    internal const decimal StartingTrendyolCargo = 100m;

    public static readonly OwnStoreCosts None = new();

    // A marketplace whose store may carry typed figures: any but an own shop, which has a form of its own (StoreOrderCosts).
    public static bool Takes(string? platformCode) => PlatformProfile.TryOf(platformCode) is { ShopEntersOrderCosts: false };

    // Whether the store's cargo is learned from its own cargo invoices (Trendyol); the others have a price list (ReportPlatformCosts).
    public static bool LearnsCargo(string platformCode) => Takes(platformCode) && !ReportPlatformCosts.Covers(platformCode);

    // Whether the marketplace's service fee is a share of the sale (n11, PTT AVM) and not an amount per order.
    public static bool FeeIsShare(string platformCode) => ReportPlatformCosts.ServiceFee(platformCode).OfSale > 0m;

    public bool PaysReturn => PaysReturnCargo ?? true;

    // A Trendyol parcel, one way: typed, else learned from the store's recent cargo invoices, else the starting amount of a store that never
    // had one; else unknown.
    public decimal? TrendyolCargo(decimal? learned, bool neverBilled) => Cargo ?? learned ?? (neverBilled ? StartingTrendyolCargo : null);

    // The same for a price not sold yet or a payout to come: what the store's invoices say today.
    public async Task<decimal?> TrendyolCargoAsync(AppDbContext db, Guid tenantId, Guid connectionId, DateTimeOffset now, CancellationToken cancellationToken) =>
        Cargo ?? (await ReportsService.CargoTariffAsync(db, tenantId, connectionId, now, cancellationToken))?.PerOrder
            ?? (await NeverBilledCargoAsync(db, tenantId, connectionId, cancellationToken) ? StartingTrendyolCargo : null);

    // Whether no cargo invoice of the store was ever read, neither its lines nor the invoice itself.
    public static async Task<bool> NeverBilledCargoAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        !await db.MarketplaceCargoInvoiceItems.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId, cancellationToken)
        && !await db.MarketplaceFinanceTransactions.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Category == MarketplaceFinanceCategories.Cargo, cancellationToken);

    // The typed commission of a kept sale; null when none is typed.
    public decimal? Commission(decimal keptAmount) => CommissionRate is { } rate ? MoneyRounding.Round(Math.Max(0m, keptAmount) * rate / 100m) : null;

    // The marketplace's service fee of one order: typed, else its tariff's.
    public (decimal PerOrder, decimal OfSale) FeeOf(string platformCode) =>
        ServiceFee is { } amount ? (amount, 0m) : ServiceFeeRate is { } share ? (0m, share / 100m) : ReportPlatformCosts.ServiceFee(platformCode);

    public bool TypedFee => ServiceFee is not null || ServiceFeeRate is not null;
    private bool Any => CommissionRate is not null || Cargo is not null || TypedFee || PaysReturnCargo is not null;

    public static OwnStoreCosts Of(StoreCostFigures row) => new(row.CommissionRate, row.Cargo, row.ServiceFee, row.ServiceFeeRate, row.PaysReturnCargo);

    // The stores of the workspace that have something typed, all of them or those named; a store that is not here has the estimates.
    public static async Task<IReadOnlyDictionary<Guid, OwnStoreCosts>> ForAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid>? connections, CancellationToken cancellationToken)
    {
        var rows = db.StoreCostFigures.AsNoTracking().Where(x => x.TenantId == tenantId);
        if (connections is not null)
        {
            var wanted = connections.ToArray();
            rows = rows.Where(x => wanted.Contains(x.ConnectionId));
        }
        return (await rows.ToListAsync(cancellationToken)).Select(row => (row.ConnectionId, Costs: Of(row))).Where(store => store.Costs.Any)
            .ToDictionary(store => store.ConnectionId, store => store.Costs);
    }

    public static async Task<OwnStoreCosts> ForStoreAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        (await ForAsync(db, tenantId, [connectionId], cancellationToken)).GetValueOrDefault(connectionId) ?? None;
}
