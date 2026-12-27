using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Sold without a discount" is what the marketplace's own line says; a missing or unreadable field says nothing (review, 27 Dec 2026).
public sealed class OrderLineDiscountEvidenceTests
{
    [Theory]
    [InlineData("TRENDYOL", """{"lineTotalDiscount":0,"lineTyDiscount":0.00}""", true)]
    [InlineData("TRENDYOL", """{"lineSellerDiscount":0,"lineTyDiscount":0}""", true)]
    [InlineData("TRENDYOL", """{"discount":0,"tyDiscount":0}""", true)]
    [InlineData("TRENDYOL", """{"lineSellerDiscount":0}""", false)]
    [InlineData("TRENDYOL", """{"lineSellerDiscount":0,"lineTyDiscount":null}""", false)]
    [InlineData("TRENDYOL", """{"lineTotalDiscount":0,"lineTyDiscount":5}""", false)]
    [InlineData("TRENDYOL", """{"lineTotalDiscount":20}""", false)]
    [InlineData("N11", """{"price":50,"quantity":2,"sellerInvoiceAmount":100,"mallDiscount":10}""", true)]
    [InlineData("N11", """{"price":50,"quantity":2,"sellerInvoiceAmount":90}""", false)]
    [InlineData("N11", """{"price":50,"quantity":2,"sellerInvoiceAmount":100,"sellerCouponDiscount":3}""", false)]
    [InlineData("N11", """{"price":50,"quantity":2,"totalSellerDiscountPrice":0}""", true)]
    [InlineData("N11", """{"price":50,"quantity":2}""", false)]
    [InlineData("HEPSIBURADA", """{"merchantDiscount":{"unitPrice":{"amount":0,"currency":"TRY"},"totalPrice":{"amount":0,"currency":"TRY"}},"hbDiscount":{"unitPrice":{"amount":9}}}""", true)]
    [InlineData("HEPSIBURADA", """{"TotalMerchantDiscount":{"amount":0.0,"currency":"TRY"}}""", true)]
    [InlineData("HEPSIBURADA", """{"merchantDiscount":{"unitPrice":{"amount":4,"currency":"TRY"},"totalPrice":{"amount":0,"currency":"TRY"}}}""", false)]
    [InlineData("HEPSIBURADA", """{"merchantDiscount":{"unitPrice":{"amount":"4.00"},"totalPrice":{"amount":0}}}""", false)]
    [InlineData("HEPSIBURADA", """{"merchantDiscount":{},"price":{"amount":10}}""", false)]
    [InlineData("HEPSIBURADA", """{"hbDiscount":{"unitPrice":{"amount":0}}}""", false)]
    [InlineData("PAZARAMA", """{"discountAmount":{"value":0},"salePrice":{"value":50},"totalPrice":{"value":100},"quantity":2}""", true)]
    [InlineData("PAZARAMA", """{"discountAmount":{"value":0},"salePrice":{"value":50},"totalPrice":{"value":90},"quantity":2}""", false)]
    [InlineData("PAZARAMA", """{"salePrice":{"value":50},"totalPrice":{"value":100},"quantity":2}""", false)]
    [InlineData("PTTAVM", """{"IndirimToplam":"0","IndirimPttavm":"0.00"}""", true)]
    [InlineData("PTTAVM", """{"IndirimToplam":"0","IndirimTedarikci":"5"}""", false)]
    [InlineData("PTTAVM", """{"IndirimToplam":"0,00"}""", false)]
    [InlineData("PTTAVM", """{"KdvDahilToplamTutar":"100"}""", false)]
    [InlineData("SHOPIFY", """{"discount":0,"totalDiscount":0}""", false)]
    [InlineData("BASKA", """{"discount":0,"discountAmount":0,"IndirimToplam":0}""", false)]
    [InlineData("PTTAVM", "[]", false)]
    [InlineData("PTTAVM", "{", false)]
    [InlineData("PTTAVM", null, false)]
    [InlineData(null, """{"IndirimToplam":"0"}""", false)]
    public void Only_a_line_that_says_so_had_no_discount(string? platformCode, string? line, bool plain) =>
        Assert.Equal(plain, OrderLineDiscountEvidence.SoldWithoutDiscount(platformCode, line));
}
