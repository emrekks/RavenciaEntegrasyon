namespace MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;

/// <summary>
/// Where an order line's unit price comes from: the first of Fields the line has. That is what the customer paid for a unit (after the
/// seller's and Trendyol's discount) or, where only those come, the price before them (GrossFields). The order mapper and
/// OrderLineDiscountEvidence read by the same list.
/// </summary>
internal static class TrendyolUnitPrice
{
    public static readonly string[] Fields = ["lineItemPrice", "lineUnitPrice", "lineGrossAmount", "price", "amount"];
    public static readonly string[] GrossFields = ["lineGrossAmount", "amount"];
}
