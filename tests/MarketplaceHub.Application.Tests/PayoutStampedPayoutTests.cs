using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Thursday 3 Dec 2026, before Trendyol listed the day's payouts: their deductions, a sale and the region transfers
// already carried the payouts' ids. Trendyol paid Türkiye-Körfez 19,008.39 and Azerbaycan 80.07; the Hakediş showed
// 26,872.67 and 287.74 ("Tahmini"), the stamped records taken for paid and left out. Amounts as they were live (summed
// a kind at a time), ids and order numbers made up.
public sealed class PayoutStampedPayoutTests
{
    private static readonly DateOnly Today = new(2026, 12, 3);
    private static readonly Guid Store = Guid.CreateVersion7();
    private static readonly Dictionary<Guid, PayoutStore> Stores = new() { [Store] = new(Store, "TRENDYOL", "Mağaza", false) };
    private const string NextTr = "PO-TR-NEXT";
    private const string NextAz = "PO-AZ-NEXT";

    private static PayoutRow Settlement(string id, string category, decimal credit, decimal debt, decimal revenue, DateOnly due, string? payout = null, bool az = false) => new()
    {
        ConnectionId = Store,
        PlatformCode = "TRENDYOL",
        Source = TrendyolFinanceRequestContract.Settlements,
        ExternalId = id,
        RequestedType = category,
        Category = category,
        TransactionDate = PayoutBuilder.DayStart(due.AddDays(-30)),
        OrderNumber = $"O-{id}",
        ShipmentPackageId = $"P-{id}",
        Barcode = "B-1",
        Credit = credit,
        Debt = debt,
        SellerRevenue = revenue,
        PaymentOrderId = payout,
        PaymentDate = PayoutBuilder.DayStart(due),
        Country = az ? "Azerbaycan" : "Türkiye",
        Affiliate = az ? "TRENDYOLAZJV" : "TRENDYOLTR"
    };

    private static PayoutRow Deduction(string id, string type, string category, decimal debt, DateOnly due, string? payout, bool az = false) => new()
    {
        ConnectionId = Store,
        PlatformCode = "TRENDYOL",
        Source = TrendyolFinanceRequestContract.OtherFinancials,
        ExternalId = id,
        RequestedType = category == MarketplaceFinanceCategories.Stoppage ? "Stoppage" : TrendyolFinanceCategorizer.DeductionInvoices,
        TransactionType = type,
        Category = category,
        TransactionDate = PayoutBuilder.DayStart(due.AddDays(1)),
        InvoiceNumber = id,
        Debt = debt,
        PaymentOrderId = payout,
        PaymentDate = PayoutBuilder.DayStart(due),
        Country = "Türkiye",
        Affiliate = az ? "TRENDYOLAZJV" : "TRENDYOLTR"
    };

    private static PayoutRow Transfer(string id, decimal credit, decimal debt, DateOnly due, string payout, bool az) => new()
    {
        ConnectionId = Store,
        PlatformCode = "TRENDYOL",
        Source = MarketplaceFinanceSources.MoneyMovements,
        ExternalId = id,
        RequestedType = "WireTransfer",
        TransactionType = "Virman Ödemesi",
        Category = MarketplaceFinanceCategories.Transfer,
        TransactionDate = PayoutBuilder.DayStart(due),
        Credit = credit,
        Debt = debt,
        PaymentOrderId = payout,
        PaymentDate = PayoutBuilder.DayStart(due),
        Country = "Türkiye",
        Affiliate = az ? "TRENDYOLAZJV" : "TRENDYOLTR"
    };

    private static readonly DateOnly Dec3 = new(2026, 12, 3);

    private static PayoutRow[] Rows() =>
    [
        // Türkiye-Körfez: the sales due Thursday-Sunday, not stamped yet (27,928.70).
        Settlement("s1", MarketplaceFinanceCategories.Sale, 49312.77m, 0m, 39533.82m, Dec3),
        Settlement("s2", MarketplaceFinanceCategories.Discount, 0m, 761.14m, 602.13m, Dec3.AddDays(1)),
        Settlement("s3", MarketplaceFinanceCategories.Coupon, 0m, 244.13m, 192.95m, Dec3.AddDays(2)),
        Settlement("s4", MarketplaceFinanceCategories.Return, 0m, 13394.24m, 10810.04m, Dec3.AddDays(3)),
        // ... and those already carrying the coming payout's id.
        Settlement("s5", MarketplaceFinanceCategories.Sale, 685.30m, 0m, 653.78m, Dec3.AddDays(1), NextTr),
        Settlement("s6", MarketplaceFinanceCategories.Discount, 0m, 6.85m, 6.53m, Dec3.AddDays(1), NextTr),
        Deduction("d1", "Reklam Bedeli", MarketplaceFinanceCategories.Advertising, 1000m, new(2026, 11, 30), NextTr),
        Deduction("d2", "Yurtdışı Operasyon Iade Bedeli", MarketplaceFinanceCategories.OtherDeduction, 201.55m, new(2026, 12, 1), NextTr),
        Deduction("d3", "Kusurlu Ürün Faturası", MarketplaceFinanceCategories.OtherDeduction, 180m, new(2026, 12, 1), NextTr),
        Deduction("d4", "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 7139.42m, new(2026, 12, 2), NextTr),
        Deduction("d5", "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 98.34m, new(2026, 12, 2), NextTr),
        Deduction("d6", "Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 723.03m, new(2026, 12, 2), NextTr),
        Deduction("d7", "E-ticaret Stopajı", MarketplaceFinanceCategories.Stoppage, 323.56m, new(2026, 12, 2), NextTr),
        Transfer("t1", 98.34m, 0m, Dec3, NextTr, az: false),
        // A deduction billed the evening before with no payout's id: the payout left it out.
        Deduction("d8", "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 1286.84m, new(2026, 12, 2), null),
        // Azerbaycan: its sale due Thursday (323.25), its fees and two transfers to the Türkiye account stamped.
        Settlement("a1", MarketplaceFinanceCategories.Sale, 469.62m, 0m, 371.47m, Dec3, az: true),
        Settlement("a2", MarketplaceFinanceCategories.Discount, 0m, 57.01m, 45.09m, Dec3, az: true),
        Settlement("a3", MarketplaceFinanceCategories.Coupon, 0m, 3.96m, 3.13m, Dec3, az: true),
        Deduction("e1", "AZ-Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 10.99m, new(2026, 11, 29), NextAz, az: true),
        Deduction("e2", "AZ-Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 10.99m, new(2026, 12, 2), NextAz, az: true),
        Deduction("e3", "AZ-Uluslararası Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 24.52m, new(2026, 12, 2), NextAz, az: true),
        Transfer("t2", 0m, 98.34m, new(2026, 11, 30), NextAz, az: true),
        Transfer("t3", 0m, 98.34m, Dec3, NextAz, az: true)
    ];

    // The payouts listed before the day (Monday 30 Nov's, read).
    private static readonly PayoutOrderRow[] Listed = [new(Store, "PO-TR-PREV", 28534.87m, PayoutBuilder.DayStart(new(2026, 11, 30)).AddHours(4), "TR", "Türkiye, Körfez")];

    private static HashSet<(Guid, string)> Ids(IEnumerable<PayoutOrderRow> payouts) => payouts.Select(x => (x.ConnectionId, x.ExternalId)).ToHashSet();

    private static PayoutForecast Forecast() =>
        new(new Dictionary<Guid, decimal> { [Store] = 98.34m },
            Rows().Where(x => x.Source == TrendyolFinanceRequestContract.Settlements).Select(x => (Store, x.OrderNumber!)).ToHashSet(),
            new HashSet<(Guid, string)>(), new Dictionary<(Guid, string, string), decimal>());

    [Fact]
    public void Records_stamped_with_a_payout_not_listed_yet_stand_in_that_payout_and_it_comes_out_as_trendyol_paid_it()
    {
        var view = PayoutBuilder.Build(Rows(), Listed, Stores, Today, 90, [], forecast: Forecast(), listed: Ids(Listed));

        var tr = Assert.Single(view.Upcoming, x => x.Day == Dec3 && x.Region == PayoutBuilder.TrGulf && x.Kind == "PAYOUT_DAY");
        var az = Assert.Single(view.Upcoming, x => x.Day == Dec3 && x.Region == PayoutBuilder.Azerbaijan && x.Kind == "PAYOUT_DAY");
        Assert.Equal(19008.39m, tr.Amount);
        Assert.Equal(80.07m, az.Amount);
        // Trendyol billed every kind already: nothing is estimated on top.
        Assert.Null(tr.Estimates);
        Assert.Null(az.Estimates);
        Assert.Equal(Dec3, view.Next!.Day);
        Assert.Equal(19088.46m, view.Next.Amount);
        // The cargo invoice no payout took waits apart, past its day.
        Assert.Equal(-1286.84m, view.Unknown);
    }

    [Fact]
    public void Once_trendyol_lists_the_payout_its_records_are_paid_and_the_day_leaves_the_days_to_come()
    {
        var listed = Listed.Append(new(Store, NextTr, 19008.39m, PayoutBuilder.DayStart(Dec3).AddHours(4), "TR", "Türkiye, Körfez", LinesRead: false))
            .Append(new(Store, NextAz, 80.07m, PayoutBuilder.DayStart(Dec3).AddHours(5), "AZ", "Azerbaycan", LinesRead: false)).ToArray();
        var view = PayoutBuilder.Build(Rows(), listed, Stores, Today, 90, [], forecast: Forecast(), listed: Ids(listed));

        Assert.DoesNotContain(view.Upcoming, x => x.Kind == "PAYOUT_DAY" && x.Day == Dec3);
        var paid = view.Past.Where(x => x.Day == Dec3).ToList();
        Assert.Equal([19008.39m, 80.07m], paid.Select(x => x.Amount));
        Assert.All(paid, x => Assert.Equal(PayoutBuilder.Paid, x.Status));
    }

    [Fact]
    public void A_region_transfer_moves_both_payouts_and_the_payouts_themselves_still_do_not_count()
    {
        Assert.True(PayoutBuilder.Counts(Transfer("t", 0m, 98.34m, Dec3, NextAz, az: true)));
        Assert.False(PayoutBuilder.Counts(Transfer("t", 0m, 98.34m, Dec3, NextAz, az: true) with { RequestedType = "PaymentOrder" }));
        Assert.False(PayoutBuilder.Counts(Transfer("t", 0m, 98.34m, Dec3, NextAz, az: true) with { RequestedType = "CashAdvance" }));
    }
}
