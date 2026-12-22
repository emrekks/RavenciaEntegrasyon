using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The Returns page shows the amounts the marketplace wrote for the returned lines, never ones calculated from the
// order's totals (owner, 30 Oct 2026: Trendyol return 11700000003 reads Satış 1.598,00 · İndirim 80,98 · Faturalanmış 1.517,02).
public sealed class ReturnMarketplaceAmountsTests
{
    // Live order line snapshots of Trendyol order 11700000003 (trimmed to the amount fields).
    private const string TrendyolFirstLine = """{"quantity":1,"amount":799.00,"lineGrossAmount":799.00,"discount":40.49,"lineTotalDiscount":40.49,"discountDetails":[{"lineItemId":"6972938408","lineItemPrice":758.51,"lineItemDiscount":40.49}],"price":758.51,"lineUnitPrice":758.51}""";
    private const string TrendyolSecondLine = """{"quantity":1,"amount":799.00,"lineGrossAmount":799.00,"discount":40.49,"lineTotalDiscount":40.49,"discountDetails":[{"lineItemId":"6972938410","lineItemPrice":758.51,"lineItemDiscount":40.49}],"price":758.51,"lineUnitPrice":758.51}""";

    [Fact]
    public void Trendyol_return_reads_the_sale_discount_and_invoiced_amounts_trendyol_shows()
    {
        var lines = new[]
        {
            ReturnMarketplaceAmounts.Line("TRENDYOL", TrendyolFirstLine, 1, "claim-1"),
            ReturnMarketplaceAmounts.Line("TRENDYOL", TrendyolSecondLine, 1, "claim-1")
        };

        Assert.Equal(new ReturnAmountsView(799.00m, 40.49m, 758.51m, null), lines[0]);
        Assert.Equal(new ReturnAmountsView(1598.00m, 80.98m, 1517.02m, null), ReturnMarketplaceAmounts.Total(lines));
    }

    [Fact]
    public void Trendyol_whole_line_sums_its_units_as_trendyol_split_them()
    {
        const string line = """{"quantity":2,"amount":699.00,"discount":41.66,"price":657.34,"discountDetails":[{"lineItemPrice":657.33,"lineItemDiscount":41.67},{"lineItemPrice":657.34,"lineItemDiscount":41.66}]}""";

        Assert.Equal(new ReturnAmountsView(1398.00m, 83.33m, 1314.67m, null), ReturnMarketplaceAmounts.Line("TRENDYOL", line, 2, "c"));
        // One of the two units: the per-unit figures.
        Assert.Equal(new ReturnAmountsView(699.00m, 41.66m, 657.34m, null), ReturnMarketplaceAmounts.Line("TRENDYOL", line, 1, "c"));
    }

    // Scan 2 Dec 2026, SF-5: Trendyol's v2 line names only (trendyol-api-son.md, order line fields): lineGrossAmount for
    // amount, lineTotalDiscount for discount, lineUnitPrice for price, and per unit lineItemSellerDiscount +
    // lineItemTyDiscount for lineItemDiscount. A snapshot without the old names still shows Satış and İndirim.
    [Fact]
    public void Trendyol_return_reads_the_v2_line_names_without_the_old_ones()
    {
        const string single = """{"quantity":1,"lineGrossAmount":799.00,"lineTotalDiscount":40.49,"lineSellerDiscount":30.00,"discountDetails":[{"lineItemPrice":758.51,"lineItemSellerDiscount":30.00,"lineItemTyDiscount":10.49}],"lineUnitPrice":758.51}""";
        const string units = """{"quantity":2,"lineGrossAmount":699.00,"lineTotalDiscount":41.66,"lineUnitPrice":657.34,"discountDetails":[{"lineItemPrice":657.33,"lineItemSellerDiscount":41.67,"lineItemTyDiscount":0},{"lineItemPrice":657.34,"lineItemSellerDiscount":41.66,"lineItemTyDiscount":0}]}""";

        Assert.Equal(new ReturnAmountsView(799.00m, 40.49m, 758.51m, null), ReturnMarketplaceAmounts.Line("TRENDYOL", single, 1, "c"));
        Assert.Equal(new ReturnAmountsView(1398.00m, 83.33m, 1314.67m, null), ReturnMarketplaceAmounts.Line("TRENDYOL", units, 2, "c"));
        Assert.Equal(new ReturnAmountsView(699.00m, 41.66m, 657.34m, null), ReturnMarketplaceAmounts.Line("TRENDYOL", units, 1, "c"));
    }

    // An amount written as text with a comma stays unknown (RemoteJson's rule); before, "799,00" was shown as 79.900.
    [Fact]
    public void An_amount_written_as_text_is_read_with_a_dot_only()
    {
        Assert.Equal(new ReturnAmountsView(null, null, 758.51m, null),
            ReturnMarketplaceAmounts.Line("TRENDYOL", """{"quantity":1,"amount":"799,00","discount":"40,49","price":"758.51"}""", 1, "c"));
        Assert.Equal(new ReturnAmountsView(129.90m, null, null, null), ReturnMarketplaceAmounts.Line("N11", """{"quantity":1,"price":"129.90","sellerInvoiceAmount":"119,90"}""", 1, "c"));
    }

    [Fact]
    public void Trendyol_line_built_from_a_claim_knows_only_the_invoiced_price()
    {
        const string claimLine = """{"id":5750000001,"barcode":"RYP00117","price":442.21,"vatBaseAmount":10,"vatRate":10,"lineItems":null}""";

        Assert.Equal(new ReturnAmountsView(null, null, 442.21m, null), ReturnMarketplaceAmounts.Line("TRENDYOL", claimLine, 1, "c"));
    }

    // Owner, 1 Dec 2026: "Hepsiburada iade tutarı yazmıyor". A claim awaiting action has no refund yet, but its order line
    // carries the unit prices: Satış (merchantUnitPrice), İndirim (Hepsiburada's discount), Faturalanmış (unitPrice paid).
    [Fact]
    public void Hepsiburada_order_line_gives_sale_discount_and_invoiced_amounts_before_the_refund()
    {
        const string orderLine = """
            {"lineItemId":"1","quantity":2,"unitPrice":{"amount":596.25,"currency":"TRY"},"totalPrice":{"amount":1192.5,"currency":"TRY"},
             "merchantUnitPrice":{"amount":705,"currency":"TRY"},"hbDiscount":{"unitPrice":{"amount":108.75,"currency":"TRY"},"totalPrice":{"amount":217.5,"currency":"TRY"}},
             "merchantDiscount":{"unitPrice":{"amount":20,"currency":"TRY"}}}
            """;

        Assert.Equal(new ReturnAmountsView(705m, 108.75m, 596.25m, null), ReturnMarketplaceAmounts.Line("HEPSIBURADA", orderLine, 1, "714000001"));
        Assert.Equal(new ReturnAmountsView(1410m, 217.5m, 1192.5m, null), ReturnMarketplaceAmounts.Line("HEPSIBURADA", orderLine, 2, "714000001"));
        // Without merchantUnitPrice the sale price is the paid price plus Hepsiburada's discount (equal on every live line).
        const string older = """{"lineItemId":"1","unitPrice":{"amount":570,"currency":"TRY"},"hbDiscount":{"unitPrice":{"amount":145,"currency":"TRY"}}}""";
        Assert.Equal(new ReturnAmountsView(715m, 145m, 570m, null), ReturnMarketplaceAmounts.Line("HEPSIBURADA", older, 1, "714000001"));
        // A missing discount leaves the discount and the sale unknown; the paid price stays.
        Assert.Equal(new ReturnAmountsView(null, null, 570m, null), ReturnMarketplaceAmounts.Line("HEPSIBURADA", """{"unitPrice":{"amount":570}}""", 1, "714000001"));
        // Another currency, or no price at all: unknown, never guessed.
        Assert.Null(ReturnMarketplaceAmounts.Line("HEPSIBURADA", """{"unitPrice":{"amount":30,"currency":"USD"}}""", 1, "714000001"));
        Assert.Null(ReturnMarketplaceAmounts.Line("HEPSIBURADA", """{"lineItemId":"1"}""", 1, "714000001"));
    }

    [Fact]
    public void Hepsiburada_reads_the_claims_refund_amount_only_from_that_claim()
    {
        const string claim = """{"number":"714000001","status":"Refunded","quantity":1,"refundAmount":865.72,"refundCurrency":"TRY","priceAmount":865.72}""";

        Assert.Equal(new ReturnAmountsView(null, null, null, 865.72m), ReturnMarketplaceAmounts.Line("HEPSIBURADA", claim, 1, "714000001"));
        Assert.Null(ReturnMarketplaceAmounts.Line("HEPSIBURADA", claim, 1, "999999999"));
        // An order line (no claim number) says nothing about the refund.
        Assert.Null(ReturnMarketplaceAmounts.Line("HEPSIBURADA", """{"lineItemId":"1","totalPrice":{"amount":865.72}}""", 1, "714000001"));
    }

    // Owner, 25 Nov 2026: a Hepsiburada return read "İade Tutarı —" although the claim list carries refundAmount. The
    // claim's own amount is kept with the claim and shown on its line, whatever the line's snapshot is (an order line).
    [Fact]
    public void Hepsiburada_order_line_shows_the_refund_amount_kept_with_its_claim()
    {
        const string orderLine = """{"lineItemId":"1","unitPrice":{"amount":865.72},"totalPrice":{"amount":865.72}}""";

        Assert.Equal(new ReturnAmountsView(null, null, 865.72m, 865.72m), ReturnMarketplaceAmounts.Line("HEPSIBURADA", orderLine, 1, "714000001", 865.72m));
        Assert.Equal(new ReturnAmountsView(null, null, 865.72m, null), ReturnMarketplaceAmounts.Line("HEPSIBURADA", orderLine, 1, "714000001", null));
        // Scan 2 Dec 2026, SF-7: a snapshot of the claim is the claim as it was when the order was built from it; the
        // amount kept with the claim (its latest read) wins, and the snapshot's own is read only from a refunded claim
        // with a positive amount, as the claim read does.
        const string claim = """{"number":"714000001","status":"Refunded","refundAmount":500.00}""";
        Assert.Equal(865.72m, ReturnMarketplaceAmounts.Line("HEPSIBURADA", claim, 1, "714000001", 865.72m)?.RefundAmount);
        Assert.Equal(500.00m, ReturnMarketplaceAmounts.Line("HEPSIBURADA", claim, 1, "714000001")?.RefundAmount);
        Assert.Null(ReturnMarketplaceAmounts.Line("HEPSIBURADA", """{"number":"714000001","status":"Accepted","refundAmount":0}""", 1, "714000001"));
        Assert.Null(ReturnMarketplaceAmounts.Line("HEPSIBURADA", """{"number":"714000001","status":"Refunded","refundAmount":0}""", 1, "714000001"));
        // Review of 2 Dec 2026: an empty refundDate is no refund (the claim read's rule), and once the claim no longer reads
        // Refunded (the refund was taken back) the snapshot's old amount is not shown: unknown stays unknown.
        Assert.Null(ReturnMarketplaceAmounts.Line("HEPSIBURADA", """{"number":"714000001","status":"Refunded","refundDate":"","refundAmount":500.00}""", 1, "714000001"));
        Assert.Null(ReturnMarketplaceAmounts.Line("HEPSIBURADA", claim, 1, "714000001", null, claimRawStatus: "Accepted")?.RefundAmount);
        Assert.Equal(500.00m, ReturnMarketplaceAmounts.Line("HEPSIBURADA", claim, 1, "714000001", null, claimRawStatus: "Refunded")?.RefundAmount);
        // Next to the Trendyol figures the claim's refund is added, never in place of them.
        Assert.Equal(new ReturnAmountsView(799.00m, 40.49m, 758.51m, 758.51m), ReturnMarketplaceAmounts.Line("TRENDYOL", TrendyolFirstLine, 1, "c", 758.51m));
    }

    [Fact]
    public void N11_reads_the_line_figures_of_a_single_unit_and_only_the_sale_price_otherwise()
    {
        const string single = """{"quantity":1,"price":875,"sellerInvoiceAmount":875,"totalSellerDiscountPrice":0,"totalMallDiscountPrice":87.5}""";
        const string two = """{"quantity":2,"price":500,"sellerInvoiceAmount":900,"totalSellerDiscountPrice":100}""";

        Assert.Equal(new ReturnAmountsView(875m, 0m, 875m, null), ReturnMarketplaceAmounts.Line("N11", single, 1, "c"));
        Assert.Equal(new ReturnAmountsView(500m, null, null, null), ReturnMarketplaceAmounts.Line("N11", two, 1, "c"));
    }

    [Theory]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    [InlineData("SHOPIFY")]
    public void Platforms_without_return_amounts_stay_unknown(string platform) =>
        Assert.Null(ReturnMarketplaceAmounts.Line(platform, """{"price":100,"amount":120,"refundAmount":100}""", 1, "c"));

    [Fact]
    public void A_figure_one_line_lacks_is_unknown_for_the_whole_return()
    {
        var total = ReturnMarketplaceAmounts.Total([new ReturnAmountsView(799m, 40.49m, 758.51m, null), new ReturnAmountsView(null, null, 442.21m, null)]);

        Assert.Equal(new ReturnAmountsView(null, null, 1200.72m, null), total);
        Assert.Null(ReturnMarketplaceAmounts.Total([new ReturnAmountsView(799m, 40.49m, 758.51m, null), null]));
        Assert.Null(ReturnMarketplaceAmounts.Total([]));
        Assert.Null(ReturnMarketplaceAmounts.Line("TRENDYOL", "not json", 1, "c"));
        Assert.Null(ReturnMarketplaceAmounts.Line("TRENDYOL", null, 1, "c"));
    }
}
