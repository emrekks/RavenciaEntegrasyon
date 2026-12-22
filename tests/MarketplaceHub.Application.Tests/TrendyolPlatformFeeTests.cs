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

    internal static string Snapshot(DateTimeOffset? shippedAt, bool fastDelivery = true) =>
        $$"""{"fastDeliveryType":"SameDayShipping","fastDelivery":{{(fastDelivery ? "true" : "false")}},"packageHistories":[{"createdDate":1,"status":"Created"}{{(shippedAt is { } at ? $$""",{"createdDate":{{at.ToUnixTimeMilliseconds()}},"status":"Shipped"}""" : "")}}]}""";

    [Fact]
    public void A_marked_package_pays_the_lower_fee_only_when_handed_over_on_its_order_day()
    {
        // Live orders 11809380666, 11729626839 and 11820840571.
        Assert.Equal(TrendyolSameDay.SameDay, TrendyolPlatformFee.Of(Snapshot(Istanbul(11, 10, 14, 28)), Istanbul(11, 10, 7, 28)));
        Assert.Equal(TrendyolSameDay.Late, TrendyolPlatformFee.Of(Snapshot(Istanbul(10, 21, 14, 21)), Istanbul(10, 20, 12, 15)));
        Assert.Equal(TrendyolSameDay.Late, TrendyolPlatformFee.Of(Snapshot(Istanbul(11, 13, 13, 57)), Istanbul(11, 12, 11, 52)));
        Assert.Equal(TrendyolSameDay.Unmarked, TrendyolPlatformFee.Of("{}", Istanbul(11, 10, 7, 28)));
        Assert.Equal(TrendyolSameDay.Unmarked, TrendyolPlatformFee.Of(null, Istanbul(11, 10, 7, 28)));
        // A cross-border package carries the type with fastDelivery=false (live, SA, AE, BG, GR, RO).
        Assert.Equal(TrendyolSameDay.Unmarked, TrendyolPlatformFee.Of(Snapshot(Istanbul(11, 10, 14, 28), fastDelivery: false), Istanbul(11, 10, 7, 28)));

        Assert.Equal((5.99m, 13.19m, 13.19m, 13.19m), (TrendyolPlatformFee.PerPackage(TrendyolSameDay.SameDay), TrendyolPlatformFee.PerPackage(TrendyolSameDay.Late),
            TrendyolPlatformFee.PerPackage(TrendyolSameDay.ShippingUnknown), TrendyolPlatformFee.PerPackage(TrendyolSameDay.Unmarked)));
        Assert.All(Enum.GetValues<TrendyolSameDay>(), state => Assert.Equal(10.99m, TrendyolPlatformFee.PerPackage(state, azerbaijan: true)));
    }

    [Fact]
    public void The_day_is_the_istanbul_calendar_day()
    {
        // 23:30 and 00:30 Istanbul are one UTC day but two Istanbul days; 00:30 and 14:00 the other way round.
        Assert.Equal(TrendyolSameDay.Late, TrendyolPlatformFee.Of(Snapshot(Istanbul(11, 11, 0, 30)), Istanbul(11, 10, 23, 30)));
        Assert.Equal(TrendyolSameDay.SameDay, TrendyolPlatformFee.Of(Snapshot(Istanbul(11, 11, 14, 0)), Istanbul(11, 11, 0, 30)));
        Assert.Equal(TrendyolSameDay.SameDay, TrendyolPlatformFee.Of(Snapshot(Istanbul(11, 10, 23, 59)), Istanbul(11, 10, 23, 30)));
    }

    [Theory]
    [InlineData("""{"fastDeliveryType":"SameDayShipping"}""")]
    [InlineData("""{"fastDeliveryType":"SameDayShipping","packageHistories":null}""")]
    [InlineData("""{"fastDeliveryType":"SameDayShipping","packageHistories":[{"status":"Shipped"},{"status":"Shipped","createdDate":"x"},{"status":"Shipped","createdDate":0},5]}""")]
    [InlineData("""{"fastDeliveryType":"SameDayShipping","packageHistories":[{"status":"Delivered","createdDate":1762770480000}]}""")]
    public void A_hand_over_that_is_not_known_is_never_taken_as_same_day(string snapshot) =>
        Assert.Equal(TrendyolSameDay.ShippingUnknown, TrendyolPlatformFee.Of(snapshot, Istanbul(11, 10, 7, 28)));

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
            Assert.All(ByOrder(split), share => Assert.Equal(marked.Contains((Store, share.Key)) ? 5.99m : 13.19m, share.Value));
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
        Assert.All(shares, share => Assert.InRange(share.Value, marked.Contains((Store, share.Key)) ? 6.10m : 13.45m, marked.Contains((Store, share.Key)) ? 6.12m : 13.46m));
    }

    [Fact]
    public void Azerbaijans_invoice_the_international_fee_and_the_withholding_tax_do_not_look_at_the_same_day_orders()
    {
        List<ReportPayoutLine> lines = [Line("PO", "O-0"), Line("PO", "O-1")];
        HashSet<(Guid, string)> marked = [(Store, "O-0")];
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

    private static (List<ReportPayoutLine> Lines, HashSet<(Guid, string)> SameDay) Payout(string payout, int packages, int sameDay) =>
        (Enumerable.Range(0, packages).Select(index => Line(payout, $"O-{index}")).ToList(), Enumerable.Range(0, sameDay).Select(index => (Store, $"O-{index * 2}")).ToHashSet());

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
        Debt = amount
    };
}
