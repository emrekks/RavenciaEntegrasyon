using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// One order of a platform other than Trendyol costed for the reports: what its marketplace's finance records charged it
// (ReportMarketplaceCharges), each amount apart, else the tariff's estimate (ReportPlatformCosts). The period's totals
// (ReportCosts) and the order's profit (ReportOrderProfit) both take it from here. Amounts are not rounded.
internal sealed record ReportPlatformOrderCost(ReportPlatformCosts.Estimate Cost, ReportOrderCharges Real, bool UnknownCarrier, bool UnstatedDesi, string DesiSource, bool TypedCargo = false)
{
    public static ReportPlatformOrderCost Of(ReportInput input, ReportBuilder.OrderFact order, IReadOnlyDictionary<Guid, string?> carriers)
    {
        var (desi, source) = Desi(input.Desi ?? ReportDesiInput.None, order);
        var carrier = carriers.GetValueOrDefault(order.Order.Id);
        var own = input.Own(order.Order.ConnectionId);
        // On a marketplace a part sent back travels back as a parcel of its own, as a whole order does (live: Hepsiburada billed two parcels on
        // both partial returns it had). An own shop says what a fully returned order costs it.
        var returned = order.Back > 0 && (order.Kept == 0m || PlatformProfile.TryOf(order.PlatformCode) is not { ShopEntersOrderCosts: true });
        var learned = input.LearnedFees?.GetValueOrDefault(order.Order.ConnectionId);
        var estimate = ReportPlatformCosts.For(order.PlatformCode, order.Amount, StoppageBase(order), returned, desi, carrier, Paid(order),
            input.StoreCosts?.GetValueOrDefault(order.Order.ConnectionId), input.OrderExtras.GetValueOrDefault(order.Order.Id)?.PaymentGateways, own,
            learned is null ? null : order.Lines.Sum(line => line.KeptAmount * CustomerShare(line)) * learned.Share);
        var charged = input.OrderCharges?.GetValueOrDefault(order.Order.Id) ?? ReportOrderCharges.None;
        // Any return, a partial one too, has its own way back and its own refunds: a record without them is short.
        var real = order.Back > 0 ? charged.WithReturn(own.PaysReturn) : charged;
        // The way out is billed and the way back is not yet: the record stands, one way more is estimated (the estimate is of two).
        var cargo = real.Cargo ?? (returned && own.PaysReturn && charged.Cargo is { } sent ? sent + estimate.Cargo / 2m : estimate.Cargo);
        return new(estimate with { Cargo = cargo, ServiceFee = real.ServiceFee ?? estimate.ServiceFee, Stoppage = real.Stoppage ?? estimate.Stoppage }, real,
            real.Cargo is null && own.Cargo is null && ReportPlatformCosts.UnknownCarrier(order.PlatformCode, carrier), real.Cargo is null && !estimate.CargoStated, source,
            real.Cargo is null && own.Cargo is not null);
    }

    // The order's own store entered no costs: its cargo and payment fee are unknown.
    public bool StoreCostsMissing => Cost.StoreCostsMissing;

    // What the customer paid: the order's amount without the marketplace's own discount. Multiplied before it is divided, so that a payment
    // of exactly 200 or 400 TL stays exact: the cargo bands begin there.
    public static decimal Paid(ReportBuilder.OrderFact order) =>
        order.Amount - order.Lines.Where(line => line.Row.UnitPrice + line.Row.PlatformDiscount > 0m)
            .Sum(line => line.PaidUnitPrice * line.Active * line.Row.PlatformDiscount / (line.Row.UnitPrice + line.Row.PlatformDiscount));

    // The customer's part of a line's price, the rest being the marketplace's own discount (only Hepsiburada states one).
    private static decimal CustomerShare(ReportBuilder.LineFact line) =>
        line.Row.UnitPrice + line.Row.PlatformDiscount is > 0m and var price ? line.Row.UnitPrice / price : 1m;

    // What the withholding tax is 1 % of: the kept domestic sale without its VAT and without the marketplace's own discount (live: on every
    // settled Hepsiburada order exactly 1 % of what the customer paid, VAT-free).
    private static decimal StoppageBase(ReportBuilder.OrderFact order) =>
        ReportBuckets.Abroad(order.Country) ? 0m : order.Lines.Sum(line => ReportCosts.VatFree(line) * CustomerShare(line));

    public static (decimal? Desi, string Source) Desi(ReportDesiInput desiInput, ReportBuilder.OrderFact order) => ReportParcelDesi.ForOrder(
        desiInput.DeclaredByOrder.TryGetValue(order.Order.Id, out var declared) ? declared : null,
        order.Lines.Select(line => (line.Row.Desi, line.Row.ProductId, line.Row.CategoryId, line.Active)), desiInput.Learned);
}
