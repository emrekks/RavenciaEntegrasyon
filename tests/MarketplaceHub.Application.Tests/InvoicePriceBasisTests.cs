using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A line's price is only added up against a total of its own kind: before the discount against the gross, after it against what is paid
// (review, 27 Dec 2026). With round prices the two kinds meet by coincidence all the time, so these orders use nothing but round prices.
public sealed class InvoicePriceBasisTests
{
    private static string Number(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    private static InvoiceRemovalLine Read(string platform, string snapshot, decimal price, decimal ordered, decimal cancelled = 0, decimal returned = 0)
    {
        var (basis, paid) = OrderLineDiscountEvidence.Read(platform, snapshot, price);
        return new(Guid.NewGuid(), price, ordered, cancelled, returned, basis, paid);
    }

    // price: the field the customer's price of a unit comes in.
    private static RemoteOrder TrendyolPackage(int id, string price, int quantity, decimal gross, decimal discount)
    {
        var paid = Math.Round((gross * quantity - discount) / quantity, 2);
        return TrendyolJsonMapper.Orders($$$"""
            {"content":[{"id":{{{id}}},"shipmentPackageId":{{{id}}},"orderNumber":"T-1","orderDate":1766225000000,"lastModifiedDate":1766225000000,"currencyCode":"TRY","status":"Created",
             "packageGrossAmount":{{{Number(gross * quantity)}}},"packageTotalDiscount":{{{Number(discount)}}},"packageTotalPrice":{{{Number(gross * quantity - discount)}}},
             "lines":[{"lineId":{{{id}}},"quantity":{{{quantity}}},"{{{price}}}":{{{Number(paid)}}},"lineGrossAmount":{{{Number(gross)}}},"lineTotalDiscount":{{{Number(gross - paid)}}},"lineTyDiscount":0,
               "vatRate":20,"stockCode":"S{{{id}}}","productName":"Ürün {{{id}}}"}]}]}
            """).Items.Single();
    }

    // 3 for 2 (300 less 100) beside a cancelled one of 100, and 250 less 50 beside a cancelled one of 50: the prices paid add up to the kept units' gross.
    [Theory]
    [InlineData("lineItemPrice", 3, 100, 100, 100)]
    [InlineData("lineUnitPrice", 3, 100, 100, 100)]
    [InlineData("lineItemPrice", 1, 250, 50, 50)]
    [InlineData("lineUnitPrice", 1, 250, 50, 50)]
    public void A_trendyol_price_paid_is_never_taken_for_a_gross(string field, int quantity, int gross, int discount, int gone)
    {
        var (kept, cancelled) = (TrendyolPackage(1, field, quantity, gross, discount), TrendyolPackage(2, field, 1, gone, 0));
        var (sold, removed) = (kept.Lines[0], cancelled.Lines[0]);
        InvoiceRemovalLine[] lines = [Read("TRENDYOL", sold.SourceSnapshotJson!, sold.UnitPrice, quantity), Read("TRENDYOL", removed.SourceSnapshotJson!, removed.UnitPrice, 1, cancelled: 1)];
        Assert.All(lines, line => Assert.Equal(InvoicePriceBasis.AfterDiscount, line.Basis));
        var live = new InvoiceOrderTotals(kept.GrossAmount, kept.DiscountAmount, kept.NetAmount);
        var whole = new InvoiceOrderTotals(kept.GrossAmount + cancelled.GrossAmount, kept.DiscountAmount, kept.NetAmount + cancelled.NetAmount);
        var part = new InvoiceRemovedPart(lines[1].OrderLineId, InvoiceRemovalKind.Cancelled);
        foreach (var order in new[] { live, whole })
        {
            var policy = new InvoiceRemovedUnitsPolicy(lines, live, order, false, OrderLineDiscountEvidence.Reading("TRENDYOL"));
            Assert.Null(policy.Totals([part]));
            Assert.Null(policy.ExactWith(part, []));
            Assert.True(policy.DiscountKnown);
        }
    }

    // Hepsiburada's price is what the customer paid, whatever discount the line had: the prices are the amount.
    [Fact]
    public void A_hepsiburada_price_is_what_was_paid()
    {
        static InvoiceRemovalLine Line(int paid, int discount, decimal cancelled = 0, decimal returned = 0)
        {
            object Money(int amount) => new { amount, currency = "TRY" };
            var item = JsonSerializer.SerializeToElement(new { id = $"{paid}", merchantSku = "S", quantity = 1, status = "Open", unitPrice = Money(paid), totalPrice = Money(paid), merchantDiscount = new { unitPrice = Money(discount) } });
            Assert.True(HepsiburadaJsonMapper.TryMapLine(item, out var mapped, out var reason), reason);
            return Read("HEPSIBURADA", mapped!.SourceSnapshotJson!, mapped.UnitPrice, 1, cancelled, returned);
        }
        InvoiceRemovalLine[] lines = [Line(100, 100), Line(80, 20, cancelled: 1), Line(50, 50, returned: 1)];
        var policy = new InvoiceRemovedUnitsPolicy(lines, new(150, 0, 150), new(150, 0, 150), false, OrderLineDiscountEvidence.Reading("HEPSIBURADA"));
        Assert.Equal(new(180, 0, 180), policy.Totals([new(lines[1].OrderLineId, InvoiceRemovalKind.Cancelled)]));
        Assert.Equal(new(230, 0, 230), policy.Totals(InvoiceRemovedUnitsPolicy.Parts(lines)));
        // A discount beside prices that already left it out says the amounts are not understood.
        Assert.Null(new InvoiceRemovedUnitsPolicy(lines, new(150, 10, 140), new(150, 10, 140), false, OrderLineDiscountEvidence.Reading("HEPSIBURADA")).Totals(InvoiceRemovedUnitsPolicy.Parts(lines)));
    }

    // PTT AVM's coupon is in no field the mapper reads: an order with one on any line has an amount nobody knows.
    [Theory]
    [InlineData(0, true)]
    [InlineData(5, false)]
    public void A_ptt_avm_coupon_is_a_known_discount(int coupon, bool known)
    {
        static XElement Line(int id, int coupon) => new("SiparisUrun", new XElement("LineItemId", id), new XElement("ToplamIslemAdedi", 1), new XElement("KdvDahilToplamTutar", 100), new XElement("IndirimToplam", 0),
            new XElement("couponAmount", coupon), new XElement("SiparisDurumu", "tamamlandi"), new XElement("UrunBarkod", $"BRK-{id}"), new XElement("Urun", $"Ürün {id}"), new XElement("KdvOrani", 20));
        var order = PttAvmOrderMapper.Page(new XElement("Sonuc", new XElement("TedarikciSiparisKontrolV2", new XElement("SiparisNo", "PTT-1"), new XElement("IslemTarihi", "2026-12-20T10:00:00"),
            new XElement("SiparisUrunler", Line(1, coupon), Line(2, 0))))).Items.Single();
        InvoiceRemovalLine[] lines = [.. order.Lines.Select((line, index) => Read("PTTAVM", line.SourceSnapshotJson!, line.UnitPrice, 1, returned: index))];
        var totals = new InvoiceOrderTotals(order.GrossAmount, order.DiscountAmount, order.NetAmount);
        var policy = new InvoiceRemovedUnitsPolicy(lines, totals, totals, false, OrderLineDiscountEvidence.Reading("PTTAVM"));
        Assert.Equal(new(200, 0, 200), totals);
        Assert.Equal(known ? totals : null, policy.Totals([new(lines[1].OrderLineId, InvoiceRemovalKind.Returned)]));
        Assert.Equal(!known, policy.DiscountKnown);
    }

    // One product of the order: list price and discount of a unit, and its units.
    private sealed record Sold(decimal Price, decimal Discount, int Kept, int Cancelled, int Returned, decimal Coupon)
    {
        public int Units => Kept + Cancelled + Returned;
        public decimal Paid => Price - Discount - Coupon;
    }

    // What the marketplace sends of the order, as its mapper reads it. forgets: the cancelled units come with their discount set to 0.
    private static (InvoiceRemovalLine[] Lines, InvoiceOrderTotals Own, InvoiceOrderTotals Order, bool Elsewhere) Order(string platform, Sold[] sold, bool forgets, bool both, bool grossOnly)
    {
        decimal Known(Sold line) => forgets ? line.Discount * (line.Units - line.Cancelled) / line.Units : line.Discount;
        var (net, ownPrice) = (platform is "TRENDYOL" or "HEPSIBURADA" && !grossOnly, platform is "HEPSIBURADA");
        InvoiceRemovalLine[] lines = [.. sold.Select(line =>
        {
            var (price, discount) = (net ? line.Price - line.Discount : platform == "SHOPIFY" && forgets && line.Cancelled == line.Units ? 0m : line.Price, Known(line));
            object snapshot = platform switch
            {
                "TRENDYOL" when net => new { lineUnitPrice = price, lineGrossAmount = line.Price, lineTotalDiscount = line.Discount, lineTyDiscount = 0 },
                "TRENDYOL" => new { lineGrossAmount = line.Price, lineTotalDiscount = line.Discount, lineTyDiscount = 0 },
                "HEPSIBURADA" => new { quantity = line.Units, unitPrice = new { amount = price }, totalPrice = new { amount = price * line.Units }, merchantDiscount = new { unitPrice = new { amount = line.Discount } } },
                "N11" => new { price, quantity = line.Units, totalSellerDiscountPrice = discount * line.Units, sellerInvoiceAmount = (price - discount) * line.Units },
                "PAZARAMA" => new { quantity = line.Units, salePrice = new { value = price }, discountAmount = new { value = discount * line.Units }, totalPrice = new { value = (price - discount) * line.Units } },
                "PTTAVM" => new { ToplamIslemAdedi = line.Units, KdvDahilToplamTutar = (price - discount) * line.Units, IndirimToplam = discount * line.Units, couponAmount = line.Coupon * line.Units },
                _ => new { originalUnitPriceSet = new { shopMoney = new { amount = price } } }
            };
            return Read(platform, JsonSerializer.Serialize(snapshot), price, line.Units, line.Cancelled, line.Returned);
        })];
        InvoiceOrderTotals Total(Func<Sold, int> units, Func<Sold, decimal> discount)
        {
            var gross = sold.Sum(line => (ownPrice ? line.Price - line.Discount : line.Price) * units(line));
            var off = ownPrice ? 0m : sold.Sum(line => discount(line) * units(line));
            return new(gross, off, gross - off);
        }
        var live = Total(line => line.Kept + line.Returned, line => line.Discount);
        var all = Total(line => line.Units, Known);
        if (platform == "N11") return (lines, all, all, false);
        if (platform == "TRENDYOL") return (lines, live, both ? all with { DiscountAmount = sold.Sum(line => line.Discount * line.Units), PayableAmount = sold.Sum(line => line.Paid * line.Units) } : live,
            sold.Any(line => line.Cancelled > 0 && line.Discount > 0));
        if (platform != "SHOPIFY") return (lines, live, live, false);
        // Its current totals, and the returned units put back with their share of the order's discount.
        var (kept, whole, back) = (Total(line => line.Kept, line => line.Discount), Total(line => line.Units, line => line.Discount), sold.Sum(line => line.Price * line.Returned));
        var share = Math.Round(whole.DiscountAmount * back / whole.GrossAmount, 2);
        var current = new InvoiceOrderTotals(kept.GrossAmount + back, kept.DiscountAmount + share, kept.PayableAmount + back - share);
        return (lines, current, current, false);
    }

    [Theory]
    [InlineData("TRENDYOL", false)]
    [InlineData("TRENDYOL", true)] // Only the price before the discount in the line.
    [InlineData("HEPSIBURADA", false)]
    [InlineData("N11", false)]
    [InlineData("PAZARAMA", false)]
    [InlineData("PTTAVM", false)]
    [InlineData("SHOPIFY", false)]
    public void An_amount_given_is_what_the_customer_paid_for_the_chosen_units(string platform, bool grossOnly)
    {
        var random = new Random(27122026);
        decimal[] prices = [50, 100, 150, 200, 250, 300], discounts = [0, 0, 0, 10, 20, 50];
        var (given, discounted) = (0, 0);
        for (var run = 0; run < 20_000; run++)
        {
            var orderDiscounted = random.Next(2) == 0;
            Sold[] sold = [.. Enumerable.Range(0, random.Next(1, 5)).Select(_ =>
            {
                var price = prices[random.Next(prices.Length)];
                var discount = orderDiscounted ? Math.Min(discounts[random.Next(discounts.Length)], price - 25) : 0m;
                return new Sold(price, discount, random.Next(3), random.Next(4) == 0 ? 1 : 0, random.Next(3) == 0 ? 1 : 0, platform == "PTTAVM" && random.Next(8) == 0 ? 5 : 0);
            }).Where(line => line.Units > 0)];
            if (sold.All(line => line.Kept == 0)) continue;
            var (lines, own, order, elsewhere) = Order(platform, sold, random.Next(2) == 0, random.Next(2) == 0, grossOnly);
            var policy = new InvoiceRemovedUnitsPolicy(lines, own, order, elsewhere, OrderLineDiscountEvidence.Reading(platform));
            var parts = InvoiceRemovedUnitsPolicy.Parts(lines);
            for (var mask = 1; mask < 1 << parts.Count; mask++)
            {
                InvoiceRemovedPart[] included = [.. parts.Where((_, index) => (mask & 1 << index) != 0)];
                if (policy.Totals(included) is not { } totals) continue;
                var paid = sold.Zip(lines).Sum(pair => pair.First.Paid * (pair.First.Kept
                    + (included.Contains(new(pair.Second.OrderLineId, InvoiceRemovalKind.Cancelled)) ? pair.First.Cancelled : 0)
                    + (included.Contains(new(pair.Second.OrderLineId, InvoiceRemovalKind.Returned)) ? pair.First.Returned : 0)));
                if (Math.Abs(totals.PayableAmount - paid) > 0.01m)
                {
                    var chosen = included.Select(part => $"{Array.FindIndex(lines, line => line.OrderLineId == part.OrderLineId)} {part.Kind}");
                    Assert.Fail($"{platform}, run {run}: {totals.PayableAmount} for {paid}. {string.Join(" | ", sold.Select(line => line.ToString()))}; own {own}, order {order}; {string.Join(", ", chosen)}");
                }
                given++;
                if (sold.Any(line => line.Discount > 0)) discounted++;
            }
        }
        // The rule still opens something on every marketplace, and Hepsiburada's discounted orders too.
        Assert.True(given > 500, $"{platform}: {given} amounts given, {discounted} of them with a discount.");
        if (platform == "HEPSIBURADA") Assert.True(discounted > 500);
    }
}
