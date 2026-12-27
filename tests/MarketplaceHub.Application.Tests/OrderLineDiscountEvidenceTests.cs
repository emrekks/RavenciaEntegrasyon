using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What kind of price a line has and whether the customer paid it is what the marketplace's own line says; a missing or unreadable field
// says nothing (review, 27 Dec 2026). The stored price is 50 here.
public sealed class OrderLineDiscountEvidenceTests
{
    private const string Unknown = nameof(InvoicePriceBasis.Unknown), Hidden = nameof(InvoicePriceBasis.HidesDiscount), Before = nameof(InvoicePriceBasis.BeforeDiscount), After = nameof(InvoicePriceBasis.AfterDiscount);

    [Theory]
    [InlineData("TRENDYOL", """{"lineItemPrice":50,"lineUnitPrice":60,"lineGrossAmount":70}""", After, false)]
    [InlineData("TRENDYOL", """{"lineUnitPrice":50.00,"lineGrossAmount":70,"price":50}""", After, false)]
    [InlineData("TRENDYOL", """{"price":50,"amount":70}""", After, false)]
    [InlineData("TRENDYOL", """{"lineGrossAmount":50,"price":40}""", Before, false)]
    [InlineData("TRENDYOL", """{"amount":50}""", Before, false)]
    [InlineData("TRENDYOL", """{"lineUnitPrice":49,"lineTotalDiscount":0}""", Unknown, false)]
    [InlineData("TRENDYOL", """{"vatRate":20,"lineTotalDiscount":0}""", Unknown, false)]
    [InlineData("TRENDYOL", """{"price":50,"lineTotalDiscount":0,"lineTyDiscount":0.00}""", After, true)]
    [InlineData("TRENDYOL", """{"price":50,"lineSellerDiscount":0,"lineTyDiscount":0}""", After, true)]
    [InlineData("TRENDYOL", """{"price":50,"discount":0,"tyDiscount":0}""", After, true)]
    [InlineData("TRENDYOL", """{"price":50,"lineSellerDiscount":0}""", After, false)]
    [InlineData("TRENDYOL", """{"price":50,"lineSellerDiscount":0,"lineTyDiscount":null}""", After, false)]
    [InlineData("TRENDYOL", """{"price":50,"lineTotalDiscount":0,"lineTyDiscount":5}""", After, false)]
    [InlineData("TRENDYOL", """{"price":50,"lineTotalDiscount":20}""", After, false)]
    [InlineData("N11", """{"price":50,"quantity":2,"sellerInvoiceAmount":100,"mallDiscount":10}""", Before, true)]
    [InlineData("N11", """{"price":50,"quantity":2,"sellerInvoiceAmount":90}""", Before, false)]
    [InlineData("N11", """{"price":50,"quantity":2,"sellerInvoiceAmount":100,"sellerCouponDiscount":3}""", Before, false)]
    [InlineData("N11", """{"price":50,"quantity":2,"totalSellerDiscountPrice":0}""", Before, true)]
    [InlineData("N11", """{"price":50,"quantity":2}""", Before, false)]
    [InlineData("N11", """{"price":60,"quantity":2,"totalSellerDiscountPrice":0}""", Unknown, false)]
    [InlineData("HEPSIBURADA", """{"unitPrice":{"amount":50,"currency":"TRY"},"merchantDiscount":{"unitPrice":{"amount":4,"currency":"TRY"}}}""", After, true)]
    [InlineData("HEPSIBURADA", """{"price":{"amount":50},"unitPrice":{"amount":50.00004},"totalPrice":{"amount":100},"quantity":2}""", After, true)]
    [InlineData("HEPSIBURADA", """{"price":{"amount":50},"unitPrice":{"amount":45}}""", Unknown, false)]
    [InlineData("HEPSIBURADA", """{"unitPrice":{"amount":50},"totalPrice":{"amount":90},"quantity":2}""", Unknown, false)]
    [InlineData("HEPSIBURADA", """{"totalPrice":{"amount":50},"quantity":1}""", Unknown, false)]
    [InlineData("PAZARAMA", """{"discountAmount":{"value":0},"salePrice":{"value":50},"totalPrice":{"value":100},"quantity":2}""", Before, true)]
    [InlineData("PAZARAMA", """{"discountAmount":{"value":0},"salePrice":{"value":50},"totalPrice":{"value":90},"quantity":2}""", Before, false)]
    [InlineData("PAZARAMA", """{"salePrice":{"value":50},"totalPrice":{"value":100},"quantity":2}""", Before, false)]
    [InlineData("PTTAVM", """{"KdvDahilToplamTutar":"50","IndirimToplam":"0","IndirimPttavm":"0.00","couponAmount":"0"}""", Before, true)]
    [InlineData("PTTAVM", """{"KdvDahilToplamTutar":"50","IndirimToplam":"0","couponAmount":"5"}""", Hidden, false)]
    [InlineData("PTTAVM", """{"KdvDahilToplamTutar":"50","IndirimToplam":"0","CouponAmount":"?"}""", Hidden, false)]
    [InlineData("PTTAVM", """{"KdvDahilToplamTutar":"50","IndirimToplam":"0","IndirimTedarikci":"5"}""", Before, false)]
    [InlineData("PTTAVM", """{"KdvDahilToplamTutar":"50","IndirimToplam":"0,00"}""", Before, false)]
    [InlineData("PTTAVM", """{"IndirimToplam":"0"}""", Unknown, false)]
    [InlineData("SHOPIFY", """{"originalUnitPriceSet":{"shopMoney":{"amount":"50"}},"totalDiscount":0}""", Before, false)]
    [InlineData("SHOPIFY", """{"totalDiscount":0}""", Unknown, false)]
    [InlineData("BASKA", """{"price":50,"discount":0,"IndirimToplam":0}""", Unknown, false)]
    [InlineData("PTTAVM", "[]", Unknown, false)]
    [InlineData("PTTAVM", "{", Unknown, false)]
    [InlineData("PTTAVM", null, Unknown, false)]
    [InlineData(null, """{"price":50}""", Unknown, false)]
    public void A_line_says_what_its_price_is(string? platformCode, string? line, string basis, bool paid) =>
        Assert.Equal((Enum.Parse<InvoicePriceBasis>(basis), paid), OrderLineDiscountEvidence.Read(platformCode, line, 50m));
}
