namespace MarketplaceHub.Infrastructure.Persistence;

// One order of a platform other than Trendyol costed for the reports: what its marketplace's finance records charged it
// (ReportMarketplaceCharges), each amount apart, else the tariff's estimate (ReportPlatformCosts). The period's totals
// (ReportCosts) and the order's profit (ReportOrderProfit) both take it from here. Amounts are not rounded.
internal sealed record ReportPlatformOrderCost(ReportPlatformCosts.Estimate Cost, ReportOrderCharges Real, bool UnknownCarrier, bool UnstatedDesi, string DesiSource, bool TypedCargo = false)
{
    public static ReportPlatformOrderCost Of(ReportInput input, ReportBuilder.OrderFact order, IReadOnlyDictionary<Guid, string?> carriers, decimal keptVatFree)
    {
        var (desi, source) = Desi(input.Desi ?? ReportDesiInput.None, order);
        var carrier = carriers.GetValueOrDefault(order.Order.Id);
        var own = input.Own(order.Order.ConnectionId);
        var returned = order.Back > 0 && order.Kept == 0m;
        var estimate = ReportPlatformCosts.For(order.PlatformCode, order.Amount, keptVatFree, returned, desi, carrier, Paid(order),
            input.StoreCosts?.GetValueOrDefault(order.Order.ConnectionId), input.OrderExtras.GetValueOrDefault(order.Order.Id)?.PaymentGateways, own);
        var charged = input.OrderCharges?.GetValueOrDefault(order.Order.Id) ?? ReportOrderCharges.None;
        // Any return, a partial one too, has its own way back and its own refunds: a record without them is short.
        var real = order.Back > 0 ? charged.WithReturn(own.PaysReturn) : charged;
        return new(estimate with { Cargo = real.Cargo ?? estimate.Cargo, ServiceFee = real.ServiceFee ?? estimate.ServiceFee, Stoppage = real.Stoppage ?? estimate.Stoppage }, real,
            real.Cargo is null && own.Cargo is null && ReportPlatformCosts.UnknownCarrier(order.PlatformCode, carrier), real.Cargo is null && !estimate.CargoStated, source,
            real.Cargo is null && own.Cargo is not null);
    }

    // The order's own store entered no costs: its cargo and payment fee are unknown.
    public bool StoreCostsMissing => Cost.StoreCostsMissing;

    // What the customer paid: the order's amount without the marketplace's own discount.
    public static decimal Paid(ReportBuilder.OrderFact order) =>
        order.Amount - order.Lines.Where(line => line.Row.UnitPrice + line.Row.PlatformDiscount > 0m)
            .Sum(line => line.PaidUnitPrice * line.Active * line.Row.PlatformDiscount / (line.Row.UnitPrice + line.Row.PlatformDiscount));

    public static (decimal? Desi, string Source) Desi(ReportDesiInput desiInput, ReportBuilder.OrderFact order) => ReportParcelDesi.ForOrder(
        desiInput.DeclaredByOrder.TryGetValue(order.Order.Id, out var declared) ? declared : null,
        order.Lines.Select(line => (line.Row.Desi, line.Row.ProductId, line.Row.CategoryId, line.Active)), desiInput.Learned);
}
