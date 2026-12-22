using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// T-2 (29 Oct 2026, live): a Hepsiburada claim read carries no vatRate; the line came back at 0% and overwrote the
// 10% the order read had stored. A rate the marketplace did not send is unknown (null), never 0.
public sealed class OrderLineVatRateTests
{
    [Fact]
    public void AHepsiburadaClaimWithoutVatRateLeavesTheRateUnknown()
    {
        const string payload = """
        {
          "claimNumber": "032985701", "status": "AwaitingAction", "claimDate": "2026-09-28T12:15:00Z",
          "orderDate": "2026-09-20T10:00:00Z", "orderNumber": "0414141341", "lineItemId": "line-17", "merchantSku": "merchant-sku-17",
          "productName": "Test Product", "quantity": 1, "price": { "amount": 25.50, "currency": "TRY" }
        }
        """;

        var line = Assert.Single(HepsiburadaJsonMapper.OrderFromReturnClaim(payload)!.Lines);
        Assert.Null(line.VatRate);

        var withRate = Assert.Single(HepsiburadaJsonMapper.OrderFromReturnClaim(payload.Replace("\"quantity\": 1", "\"quantity\": 1, \"vatRate\": 10", StringComparison.Ordinal))!.Lines);
        Assert.Equal(10m, withRate.VatRate);
    }

    [Fact]
    public void AHepsiburadaOrderLineWithoutVatRateLeavesTheRateUnknown()
    {
        using var json = JsonDocument.Parse("""
        {
          "id": "line-20", "orderNumber": "HB-2026-20", "orderDate": "2026-09-29T09:15:00Z",
          "merchantSku": "SELLER-20", "name": "Test product", "quantity": 1,
          "unitPrice": { "currency": "TRY", "amount": 10.0 }
        }
        """);

        Assert.Null(Assert.Single(HepsiburadaJsonMapper.PaidOrderLine(json.RootElement).Lines).VatRate);
    }

    [Fact]
    public void AnN11LineWithoutVatRateLeavesTheRateUnknown()
    {
        const string page = """
            {"page":0,"totalPages":1,"content":[{
              "orderNumber":"203872347999","id":"112999455244999",
              "lines":[{"orderLineId":"L1","quantity":1,"productName":"Bluz","stockCode":"BLZ-1","price":100,"sellerInvoiceAmount":100,"totalSellerDiscountPrice":0}],
              "packageHistories":[{"createdDate":1724274054460,"status":"Created"}],"lastModifiedDate":1724323386203,"shipmentPackageStatus":"Created"}]}
            """;

        Assert.Null(Assert.Single(Assert.Single(N11OrderMapper.Packages(page).Items).Lines).VatRate);
    }

    // The mapper and the invoice gate judge the same text alike: a rate the mapper could not read is never invoiced as 0 (n11) or as the
    // rate of the package's other line (Trendyol), but at the product card's, else not at all.
    [Theory]
    [InlineData("20,00", null)]
    [InlineData("20.00", 20.0)]
    public void ARateWrittenAsTextIsInvoicedOnlyWhenTheMapperReadIt(string text, double? expected)
    {
        var n11 = Assert.Single(Assert.Single(N11OrderMapper.Packages($$"""
            {"page":0,"totalPages":1,"content":[{
              "orderNumber":"203872347999","id":"112999455244999",
              "lines":[{"orderLineId":"L1","quantity":1,"productName":"Bluz","stockCode":"BLZ-1","price":100,"vatRate":"{{text}}","sellerInvoiceAmount":100,"totalSellerDiscountPrice":0}],
              "packageHistories":[{"createdDate":1724274054460,"status":"Created"}],"lastModifiedDate":1724323386203,"shipmentPackageStatus":"Created"}]}
            """).Items).Lines);
        var trendyol = Assert.Single(MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping.TrendyolJsonMapper.Orders($$"""
            {"content":[{"id":"pkg-1","orderNumber":"ord-1","orderDate":1760000000000,"currencyCode":"TRY","status":"Created","lastModifiedDate":1760000000000,"lines":[
              {"lineId":"line-1","stockCode":"SKU-1","productName":"Ürün","quantity":1,"lineItemPrice":120,"vatRate":"{{text}}"},
              {"lineId":"line-2","stockCode":"SKU-2","productName":"Ürün 2","quantity":1,"lineItemPrice":120,"vatRate":10}]}]}
            """).Items).Lines[0];

        foreach (var (platform, line) in new[] { ("N11", n11), ("TRENDYOL", trendyol) })
        {
            Assert.Equal((decimal?)expected, InvoiceIssuePolicy.ResolveLineVatRate(platform, line.SourceSnapshotJson, line.VatRate ?? 0m, null));
            Assert.Equal((decimal?)expected ?? 1m, InvoiceIssuePolicy.ResolveLineVatRate(platform, line.SourceSnapshotJson, line.VatRate ?? 0m, 1m));
        }
    }

    [Fact]
    public void APazaramaItemWithoutVatRateLeavesTheRateUnknown()
    {
        using var json = JsonDocument.Parse("""
        {"data":[{"orderId":"3099b7db-6a35-498d-a45a-4f6dd57a2ecb","orderNumber":283534307,"orderDate":"2026-02-17 17:23","orderAmount":7,"currency":"TL",
          "items":[{"orderItemId":"a1","orderItemStatus":3,"quantity":1,
            "salePrice":{"currency":"TL","value":7},"totalPrice":{"currency":"TL","value":7},
            "product":{"name":"ürün","stockCode":"212","code":"testurunu001"}}]}]}
        """);

        var order = PazaramaOrderMapper.Page(json.RootElement, 100).Items.Single();

        Assert.Null(Assert.Single(order.Lines).VatRate);
    }

    [Theory]
    // Hepsiburada: the order line's own JSON, under either spelling.
    [InlineData("HEPSIBURADA", """{"id":"1","merchantSku":"S"}""", true)]
    [InlineData("HEPSIBURADA", """{"id":"1","vatRate":10}""", false)]
    [InlineData("HEPSIBURADA", """{"id":"1","VatRate":0}""", false)]
    [InlineData("HEPSIBURADA", """{"id":"1","vatRate":null}""", true)]
    // n11: the package line.
    [InlineData("N11", """{"orderLineId":"1","price":100}""", true)]
    [InlineData("N11", """{"orderLineId":"1","vatRate":20}""", false)]
    // A rate written as text counts only when the platform's mapper reads it (RemoteNumberText); "20,00" was stored as 0.
    [InlineData("N11", """{"orderLineId":"1","vatRate":"20.00"}""", false)]
    [InlineData("N11", """{"orderLineId":"1","vatRate":"20,00"}""", true)]
    [InlineData("TRENDYOL", """{"lineId":"1","vatRate":"20,00"}""", true)]
    [InlineData("PAZARAMA", """{"orderItemId":"a1","product":{"vatRate":"20,00"}}""", true)]
    [InlineData("PTTAVM", """{"LineItemId":"1","KdvOrani":"20,00"}""", true)]
    [InlineData("SHOPIFY", """{"id":"1","taxLines":[{"rate":"0,2"}]}""", true)]
    [InlineData("SHOPIFY", """{"id":"1","taxLines":[{"rate":"2e-1"}]}""", true)]
    [InlineData("HEPSIBURADA", """{"id":"1","vatRate":"20,00"}""", false)]
    [InlineData("HEPSIBURADA", """{"id":"1","vatRate":"2,000"}""", true)]
    // Pazarama: the item's product carries the rate.
    [InlineData("PAZARAMA", """{"orderItemId":"a1","product":{"name":"x"}}""", true)]
    [InlineData("PAZARAMA", """{"orderItemId":"a1","vatRate":10}""", true)]
    [InlineData("PAZARAMA", """{"orderItemId":"a1","product":{"vatRate":10}}""", false)]
    // PTT AVM: the line's fields as text, empty ones left out.
    [InlineData("PTTAVM", """{"LineItemId":"1"}""", true)]
    [InlineData("PTTAVM", """{"LineItemId":"1","KdvOrani":"10"}""", false)]
    [InlineData("PTTAVM", """{"LineItemId":"1","KdvOrani":"on"}""", true)]
    // Shopify: the line's taxLines list, every tax line with a numeric rate.
    [InlineData("SHOPIFY", """{"id":"1"}""", true)]
    [InlineData("SHOPIFY", """{"id":"1","taxLines":[]}""", true)]
    [InlineData("SHOPIFY", """{"id":"1","taxLines":[{"rate":0.2},{"title":"x"}]}""", true)]
    [InlineData("SHOPIFY", """{"id":"1","taxLines":{"rate":0.2}}""", false)]
    [InlineData("SHOPIFY", """{"id":"1","taxLines":[{"rate":0.18},{"rate":0.02}]}""", false)]
    [InlineData("SHOPIFY", """{"id":"1","taxLines":[{"rate":0}]}""", false)]
    // O1 (5 Nov 2026): a line without a raw snapshot, with an empty one or one that cannot be read reports no rate:
    // unknown, never the rate it was stored with (0 included).
    [InlineData("HEPSIBURADA", null, true)]
    [InlineData("N11", "{}", true)]
    [InlineData("PAZARAMA", "not json", true)]
    [InlineData("TRENDYOL", "[]", true)]
    public void TheInvoiceGateStopsALineWhoseMarketplaceDidNotReportItsVatRate(string platformCode, string? snapshot, bool unknown) =>
        Assert.Equal(unknown, InvoiceIssuePolicy.IsLineVatRateUnknown(platformCode, snapshot));

    // O1: an unreported rate is taken from the product card; with neither, the line has no rate and nothing is issued.
    [Theory]
    [InlineData("""{"id":"1","vatRate":10}""", null, 10.0)]
    [InlineData("""{"id":"1","vatRate":10}""", 20.0, 10.0)]
    [InlineData("""{"id":"1"}""", 20.0, 20.0)]
    [InlineData(null, 1.0, 1.0)]
    [InlineData("""{"id":"1"}""", null, null)]
    [InlineData(null, null, null)]
    // Scan 25 Nov 2026 (A-10): a card rate the panel does not take (an imported 0.1, an old 18) is unknown too: the
    // invoice stops ("KDV Oranı Bilinmiyor") instead of going out with it.
    [InlineData("""{"id":"1"}""", 18.0, null)]
    [InlineData(null, 0.1, null)]
    [InlineData(null, 8.0, 8.0)]
    [InlineData(null, 0.0, 0.0)]
    public void AnUnreportedLineRateComesFromTheProductCardAndIsNeverZeroByDefault(string? snapshot, double? cardRate, double? expected)
    {
        var resolved = InvoiceIssuePolicy.ResolveLineVatRate("HEPSIBURADA", snapshot, storedLineVatRate: snapshot is null ? 0m : 10m, productCardVatRate: (decimal?)cardRate);
        Assert.Equal((decimal?)expected, resolved);
    }

    // 22 Dec 2026, live: a Hepsiburada line stored at 0 from a return claim, its JSON later reporting 10. Neither rate, nor the
    // card's, is taken when the two differ: the invoice stops.
    [Theory]
    [InlineData("HEPSIBURADA", """{"id":"1","vatRate":10}""", 0.0, true)]
    [InlineData("HEPSIBURADA", """{"id":"1","vatRate":"20,00"}""", 20.0, false)]
    [InlineData("HEPSIBURADA", """{"id":"1","VatRate":0}""", 0.0, false)]
    [InlineData("TRENDYOL", """{"lineId":"1","vatRate":10.0}""", 20.0, true)]
    [InlineData("N11", """{"orderLineId":"1","vatRate":"20.00"}""", 20.0, false)]
    [InlineData("PAZARAMA", """{"product":{"vatRate":10}}""", 0.0, true)]
    [InlineData("PTTAVM", """{"KdvOrani":"10"}""", 10.0, false)]
    [InlineData("SHOPIFY", """{"taxLines":[{"rate":0.08},{"rate":0.02}]}""", 10.0, false)]
    [InlineData("SHOPIFY", """{"taxLines":[{"rate":0.1}]}""", 0.1, true)]
    public void AStoredRateThatIsNotTheReportedOneIsNeverInvoiced(string platformCode, string snapshot, double stored, bool conflict)
    {
        Assert.Equal(conflict, InvoiceIssuePolicy.IsLineVatRateConflicting(platformCode, snapshot, (decimal)stored));
        Assert.Equal(conflict ? null : (decimal?)stored, InvoiceIssuePolicy.ResolveLineVatRate(platformCode, snapshot, (decimal)stored, 10m));
    }

    [Fact]
    public void TheRefusalSaysTheRateIsUnknownOnTheCardToo() =>
        Assert.Contains("KDV Oranı Bilinmiyor", InvoiceIssuePolicy.LineVatRateUnknownFor("TRENDYOL").Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("TRENDYOL", "Trendyol")]
    [InlineData("HEPSIBURADA", "Hepsiburada")]
    [InlineData("N11", "N11")]
    [InlineData("PAZARAMA", "Pazarama")]
    [InlineData("PTTAVM", "PttAVM")]
    [InlineData("SHOPIFY", "Shopify")]
    public void TheRefusalNamesTheMarketplaceThatLeftTheRateOut(string platformCode, string name)
    {
        var refusal = InvoiceIssuePolicy.LineVatRateUnknownFor(platformCode);

        Assert.Equal(InvoiceIssuePolicy.LineVatRateUnknownCode, refusal.Code);
        Assert.StartsWith($"{name} siparişin", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Trendyol", InvoiceIssuePolicy.DescribeValidationCode(InvoiceIssuePolicy.LineVatRateUnknownCode), StringComparison.Ordinal);
    }
}
