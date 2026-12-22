using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// TrendyolPlatformFee: which package pays the "Bugün Kargoda" fee, and the split of a payout's invoices by it.
public sealed class TrendyolPlatformFeeTests
{
    private static readonly Guid Store = Guid.NewGuid();

    private static DateTimeOffset Istanbul(int month, int day, int hour, int minute) => new DateTimeOffset(2026, month, day, hour, minute, 0, TimeSpan.FromHours(3)).ToUniversalTime();

    internal static string Snapshot(DateTimeOffset? shippedAt, string fastDelivery = "true", string package = "1") =>
        $$"""{"fastDeliveryType":"SameDayShipping","fastDelivery":{{fastDelivery}},"shipmentPackageId":"{{package}}","packageHistories":[{"createdDate":1,"status":"Created"}{{(shippedAt is { } at ? $$""",{"createdDate":{{at.ToUnixTimeMilliseconds()}},"status":"Shipped"}""" : "")}}]}""";

    [Fact]
    public void A_marked_package_pays_the_lower_fee_only_when_handed_over_on_its_order_day()
    {
        static TrendyolSameDay State(string? snapshot, DateTimeOffset ordered, string? storeFront = "TR") => TrendyolPlatformFee.Of(snapshot, storeFront, ordered).State;
        // Live orders 11809380666, 11729626839 and 11820840571.
        Assert.Equal(TrendyolSameDay.SameDay, State(Snapshot(Istanbul(11, 10, 14, 28)), Istanbul(11, 10, 7, 28)));
        Assert.Equal(TrendyolSameDay.Late, State(Snapshot(Istanbul(10, 21, 14, 21)), Istanbul(10, 20, 12, 15)));
        Assert.Equal(TrendyolSameDay.Late, State(Snapshot(Istanbul(11, 13, 13, 57)), Istanbul(11, 12, 11, 52)));
        Assert.Equal(TrendyolSameDay.Unmarked, State("{}", Istanbul(11, 10, 7, 28)));
        Assert.Equal(TrendyolSameDay.Unmarked, State(null, Istanbul(11, 10, 7, 28)));
        // Only fastDelivery=true marks it: false (live, the cross-border packages), null and no field at all do not.
        Assert.All(new[] { "false", "null", "\"true\"" }, flag => Assert.Equal(TrendyolSameDay.Unmarked, State(Snapshot(Istanbul(11, 10, 14, 28), flag), Istanbul(11, 10, 7, 28))));
        Assert.Equal(TrendyolSameDay.Unmarked, State(Snapshot(Istanbul(11, 10, 14, 28)).Replace("\"fastDelivery\":true,", "", StringComparison.Ordinal), Istanbul(11, 10, 7, 28)));
        // Another storefront, or one that is not known, has no lower fee whatever the flag says.
        Assert.All(new[] { "SA", "AE", "BG", "GR", "RO", "AZ", "", null }, storeFront => Assert.Equal(TrendyolSameDay.Unmarked, State(Snapshot(Istanbul(11, 10, 14, 28)), Istanbul(11, 10, 7, 28), storeFront)));

        Assert.Equal((5.99m, 13.19m, 13.19m, 13.19m), (TrendyolPlatformFee.PerPackage(TrendyolSameDay.SameDay), TrendyolPlatformFee.PerPackage(TrendyolSameDay.Late),
            TrendyolPlatformFee.PerPackage(TrendyolSameDay.ShippingUnknown), TrendyolPlatformFee.PerPackage(TrendyolSameDay.Unmarked)));
        Assert.All(Enum.GetValues<TrendyolSameDay>(), state => Assert.Equal(10.99m, TrendyolPlatformFee.PerPackage(state, azerbaijan: true)));
    }

    [Fact]
    public void The_mark_is_its_own_packages_and_another_package_of_the_order_is_not_known()
    {
        var mark = TrendyolPlatformFee.Of(Snapshot(Istanbul(11, 10, 14, 28), package: "P-1"), "TR", Istanbul(11, 10, 7, 28));
        Assert.Equal((TrendyolSameDay.SameDay, TrendyolSameDay.ShippingUnknown, TrendyolSameDay.SameDay), (mark.Of("P-1"), mark.Of("P-2"), mark.Of(null)));
        Assert.Equal(19.18m, TrendyolPlatformFee.PerOrder([mark.Of("P-1"), mark.Of("P-2")]));
        Assert.Equal(21.98m, TrendyolPlatformFee.PerOrder([mark.Of("P-1"), mark.Of("P-2")], azerbaijan: true));
        Assert.Equal(TrendyolSameDay.Unmarked, TrendyolFeeMark.None.Of("P-1"));
        // Trendyol sends the number as a JSON number.
        Assert.Equal("3812345678", TrendyolPlatformFee.Of("""{"fastDeliveryType":"SameDayShipping","fastDelivery":true,"shipmentPackageId":3812345678}""", "TR", Istanbul(11, 10, 7, 28)).Package);
    }

    [Fact]
    public void The_day_is_the_istanbul_calendar_day()
    {
        static TrendyolSameDay State(string snapshot, DateTimeOffset ordered) => TrendyolPlatformFee.Of(snapshot, "TR", ordered).State;
        // 23:30 and 00:30 Istanbul are one UTC day but two Istanbul days; 00:30 and 14:00 the other way round.
        Assert.Equal(TrendyolSameDay.Late, State(Snapshot(Istanbul(11, 11, 0, 30)), Istanbul(11, 10, 23, 30)));
        Assert.Equal(TrendyolSameDay.SameDay, State(Snapshot(Istanbul(11, 11, 14, 0)), Istanbul(11, 11, 0, 30)));
        Assert.Equal(TrendyolSameDay.SameDay, State(Snapshot(Istanbul(11, 10, 23, 59)), Istanbul(11, 10, 23, 30)));
    }

    [Theory]
    [InlineData("""{"fastDeliveryType":"SameDayShipping","fastDelivery":true}""")]
    [InlineData("""{"fastDeliveryType":"SameDayShipping","fastDelivery":true,"packageHistories":null}""")]
    [InlineData("""{"fastDeliveryType":"SameDayShipping","fastDelivery":true,"packageHistories":[{"status":"Shipped"},{"status":"Shipped","createdDate":"x"},{"status":"Shipped","createdDate":0},5]}""")]
    [InlineData("""{"fastDeliveryType":"SameDayShipping","fastDelivery":true,"packageHistories":[{"status":"Delivered","createdDate":1762770480000}]}""")]
    public void A_hand_over_that_is_not_known_is_never_taken_as_same_day(string snapshot) =>
        Assert.Equal(TrendyolSameDay.ShippingUnknown, TrendyolPlatformFee.Of(snapshot, "TR", Istanbul(11, 10, 7, 28)).State);

    // The 9 live payouts with marked packages: packages, same-day ones, what Trendyol billed.
    [Theory]
    [InlineData("78619772", 60, 1, 784.20)]
    [InlineData("78687485", 35, 1, 454.45)]
    [InlineData("79184295", 86, 7, 1083.94)]
    [InlineData("79332591", 56, 1, 731.44)]
    [InlineData("79390131", 57, 4, 723.03)]
    [InlineData("79538065", 54, 1, 705.06)]
    [InlineData("79689616", 83, 6, 1051.57)]
    [InlineData("79840150", 146, 9, 1860.94)]
    [InlineData("79889871", 92, 26, 1026.28)]
    public void Every_package_of_a_live_payout_gets_exactly_its_tariff(string payout, int packages, int sameDay, double billed)
    {
        var total = (decimal)billed;
        var (lines, marked) = Payout(payout, packages, sameDay);
        // Billed on one invoice, and on three as live payouts are: the shares of each invoice add up to it either way.
        foreach (var amounts in new[] { new[] { total }, [13.19m, 26.38m, total - 39.57m] })
        {
            var split = ReportFeeAllocation.SplitAll(amounts.Select((amount, index) => Fee($"SF-{index}", payout, amount)).ToList(), lines, marked);
            Assert.All(split, x => Assert.Equal(x.Invoice.Debt, x.Shares!.Sum(share => share.Debt - share.Credit)));
            Assert.All(ByOrder(split), share => Assert.Equal(marked.ContainsKey((Store, share.Key)) ? 5.99m : 13.19m, share.Value));
        }
    }

    [Fact]
    public void A_remainder_the_tariff_does_not_explain_is_spread_by_tariff_and_the_shares_still_add_up()
    {
        // Live 78995937: 51 packages, 52 fees on three invoices (13.19 + 13.19 + 659.50), here with one same-day package.
        var (lines, marked) = Payout("78995937", 51, 1);
        var split = ReportFeeAllocation.SplitAll([Fee("A", "78995937", 13.19m), Fee("B", "78995937", 13.19m), Fee("C", "78995937", 652.30m)], lines, marked);

        var shares = ByOrder(split);
        Assert.Equal(678.68m, shares.Values.Sum());
        Assert.All(split, x => Assert.Equal(x.Invoice.Debt, x.Shares!.Sum(share => share.Debt - share.Credit)));
        // 678.68 / 665.49 of the tariff each: 6.11 and 13.45, to within a kuruş.
        Assert.All(shares, share => Assert.InRange(share.Value, marked.ContainsKey((Store, share.Key)) ? 6.10m : 13.45m, marked.ContainsKey((Store, share.Key)) ? 6.12m : 13.46m));
    }

    [Fact]
    public void A_credit_invoice_gives_the_fee_back_by_the_same_tariff()
    {
        // 5.99 + 2 x 13.19 billed, then 13.19 given back: each order keeps its tariff's part of what is left.
        var (lines, marked) = Payout("PO", 3, 1);
        var split = ReportFeeAllocation.SplitAll([Fee("A", "PO", 32.37m), Fee("B", "PO", -13.19m)], lines, marked);

        Assert.Equal([32.37m, -13.19m], split.Select(x => x.Shares!.Sum(share => share.Debt - share.Credit)));
        Assert.All(split[1].Shares!, share => Assert.True(share is { Debt: 0m, Credit: > 0m }));
        Assert.Equal([3.55m, 7.81m, 7.82m], ByOrder(split).Values.Order());
        // All of it back leaves nothing on any order.
        Assert.All(ByOrder(ReportFeeAllocation.SplitAll([Fee("A", "PO", 32.37m), Fee("B", "PO", -32.37m)], lines, marked)), share => Assert.Equal(0m, share.Value));
        // A credit alone (its bill on another payout) is shared the same way.
        Assert.Equal([5.99m, 13.19m, 13.19m], ReportFeeAllocation.SplitAll([Fee("B", "PO", -32.37m)], lines, marked)[0].Shares!.Select(share => share.Credit).Order());
    }

    [Fact]
    public void An_invoice_smaller_than_a_kurus_a_package_takes_no_kurus_from_any_order()
    {
        for (var packages = 2; packages <= 12; packages++)
            for (var sameDay = 0; sameDay <= packages / 2; sameDay++)
            {
                var (lines, marked) = Payout("PO", packages, sameDay);
                decimal[] amounts = [13.19m, 0.01m, 0.03m, 5.99m, 0.02m, 0.05m, 0m, -0.01m, -0.04m, 26.38m];
                var split = ReportFeeAllocation.SplitAll(amounts.Select((amount, index) => Fee($"SF-{index:D2}", "PO", amount)).ToList(), lines, marked);
                Assert.Equal(amounts, split.Select(x => x.Shares!.Sum(share => share.Debt - share.Credit)));
                Assert.All(split, x => Assert.All(x.Shares!, share => Assert.True((share.Debt - share.Credit) * Math.Sign(x.Invoice.Debt - x.Invoice.Credit) >= 0m)));
                Assert.All(split.Where(x => x.Invoice.Debt == x.Invoice.Credit), x => Assert.All(x.Shares!, share => Assert.Equal((0m, 0m), (share.Debt, share.Credit))));
            }
    }

    [Fact]
    public void Each_package_of_an_order_weighs_by_its_own_fee()
    {
        // O-0 went out in two packages, the marked one the same day; O-1 in one.
        List<ReportPayoutLine> lines = [Line("PO", "O-0"), Line("PO", "O-0") with { ShipmentPackageId = "P-SECOND" }, Line("PO", "O-0"), Line("PO", "O-1")];
        var shares = ByOrder(ReportFeeAllocation.SplitAll([Fee("A", "PO", 32.37m)], lines, new Dictionary<(Guid, string), TrendyolFeeMark> { [(Store, "O-0")] = Mark("O-0") }));
        Assert.Equal((19.18m, 13.19m), (shares["O-0"], shares["O-1"]));
    }

    [Fact]
    public void Only_the_orders_sold_on_a_payout_with_a_turkish_platform_fee_are_looked_up()
    {
        List<ReportPayoutLine> lines = [Line("PO", "O-0"), Line("PO", "O-0"), Line("PO", "O-R") with { RequestedType = "Return" }, Line("AZ", "O-1"), Line("TAX", "O-2")];
        Assert.Equal(["O-0"], ReportFeeAllocation.TariffOrders([Fee("A", "PO", 13.19m), Fee("B", "AZ", 10.99m, "AZ-Platform Hizmet Bedeli"), Fee("C", "PO", 5m, "Uluslararası Hizmet Bedeli"),
            Fee("D", "TAX", 1m, "E-ticaret Stopajı", MarketplaceFinanceCategories.Stoppage)], lines));
    }

    [Fact]
    public void Azerbaijans_invoice_the_international_fee_and_the_withholding_tax_do_not_look_at_the_same_day_orders()
    {
        List<ReportPayoutLine> lines = [Line("PO", "O-0"), Line("PO", "O-1")];
        Dictionary<(Guid, string), TrendyolFeeMark> marked = new() { [(Store, "O-0")] = Mark("O-0") };
        decimal[] Shares(string type, string category, decimal amount) =>
            [.. ReportFeeAllocation.Split(Fee("X", "PO", amount, type, category), lines, marked)!.OrderBy(share => share.OrderNumber, StringComparer.Ordinal).Select(share => share.Debt)];

        Assert.Equal([10.99m, 10.99m], Shares("AZ-Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 21.98m));
        Assert.Equal([6m, 6m], Shares("Uluslararası Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 12m));
        Assert.Equal([1m, 1m], Shares("E-ticaret Stopajı", MarketplaceFinanceCategories.Stoppage, 2m));
        // Amounts that do not divide evenly come out the same with and without the marked order.
        List<ReportPayoutLine> three = [Line("PO", "O-0"), Line("PO", "O-1"), Line("PO", "O-2")];
        foreach (var (type, category, amount) in new[] { ("AZ-Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 32.97m), ("AZ-Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 43.96m),
            ("AZ-Uluslararası Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 52.61m), ("Uluslararası Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 304.79m), ("E-ticaret Stopajı", MarketplaceFinanceCategories.Stoppage, 297.71m) })
        {
            var third = Math.Round(amount / 3m, 2);
            var shares = ReportFeeAllocation.Split(Fee("X", "PO", amount, type, category), three, marked)!.Select(share => (share.OrderNumber, share.Debt)).ToList();
            Assert.Equal(ReportFeeAllocation.Split(Fee("X", "PO", amount, type, category), three)!.Select(share => (share.OrderNumber, share.Debt)), shares);
            // As the equal split gave them: the kuruş left over on the first order.
            Assert.Equal([("O-0", amount - 2 * third), ("O-1", third), ("O-2", third)], shares);
        }
        Assert.Equal([5.99m, 13.19m], Shares("Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 19.18m));
    }

    private static Dictionary<string, decimal> ByOrder(IEnumerable<(ReportFinanceRow Invoice, IReadOnlyList<ReportFinanceRow>? Shares)> split) =>
        split.SelectMany(x => x.Shares!).GroupBy(share => share.OrderNumber!).ToDictionary(group => group.Key, group => group.Sum(share => share.Debt - share.Credit));

    private static TrendyolFeeMark Mark(string order) => new(TrendyolSameDay.SameDay, $"P-{order}");

    private static (List<ReportPayoutLine> Lines, Dictionary<(Guid, string), TrendyolFeeMark> SameDay) Payout(string payout, int packages, int sameDay) =>
        (Enumerable.Range(0, packages).Select(index => Line(payout, $"O-{index}")).ToList(), Enumerable.Range(0, sameDay).ToDictionary(index => (Store, $"O-{index * 2}"), index => Mark($"O-{index * 2}")));

    private static ReportPayoutLine Line(string payout, string order) => new(Store, payout, order, $"P-{order}", "Sale", "Türkiye", 0m, 100m);

    private static ReportFinanceRow Fee(string id, string payout, decimal amount, string type = "Platform Hizmet Bedeli", string category = MarketplaceFinanceCategories.ServiceFee) => new()
    {
        ConnectionId = Store,
        Source = TrendyolFinanceRequestContract.OtherFinancials,
        ExternalId = id,
        RequestedType = TrendyolFinanceCategorizer.DeductionInvoices,
        TransactionType = type,
        Category = category,
        PaymentOrderId = payout,
        Debt = Math.Max(0m, amount),
        Credit = Math.Max(0m, -amount)
    };
}
