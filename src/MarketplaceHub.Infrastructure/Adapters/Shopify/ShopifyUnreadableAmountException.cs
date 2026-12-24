using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.Shopify;

// An order amount Shopify sent without a value the panel can read: the order is refused, never stored with 0. Its code says
// which amount it was, so Okunamayan Siparişler and the issue name it (OrderQuarantinePolicy.Reason).
internal sealed class ShopifyUnreadableAmountException(string field) : FormatException($"Shopify order amount '{field}' is missing or unreadable.")
{
    public string Code { get; } = field switch
    {
        "currentTotalPriceSet" => OrderQuarantinePolicy.TotalUnreadable,
        "currentTotalDiscountsSet" or "totalDiscountsSet" => OrderQuarantinePolicy.DiscountUnreadable,
        "totalRefundedSet" => OrderQuarantinePolicy.RefundUnreadable,
        _ => RefusedOrders.IssueCode
    };

    // The refusal of an order the mapper could not take: its code, and why in words that end the owner's sentence.
    public static (string Code, string Why) Refusal(Exception exception) => (exception as ShopifyUnreadableAmountException)?.Code switch
    {
        OrderQuarantinePolicy.TotalUnreadable => (OrderQuarantinePolicy.TotalUnreadable, "siparişin toplam tutarı okunamadı."),
        OrderQuarantinePolicy.DiscountUnreadable => (OrderQuarantinePolicy.DiscountUnreadable, "siparişin indirim tutarı okunamadı."),
        OrderQuarantinePolicy.RefundUnreadable => (OrderQuarantinePolicy.RefundUnreadable, "siparişteki bir iadenin tutarı okunamadı."),
        _ => (RefusedOrders.IssueCode, "yanıtta beklenen bir alan eksik veya okunamadı.")
    };
}
