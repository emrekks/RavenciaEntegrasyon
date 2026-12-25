using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A Pazarama store as it stood live on 3 Dec 2026 (amounts, days and statuses as read; codes and order numbers made
// up). A return's allowance leaves its cargo debt out (−725 + 104.40 commission + 6.59 withholding = −614.01; the
// cargo debt 224.66 apart), and Pazarama took one return's cargo debt off the 3 December payout before the return's
// own day: its Hakediş Ödeme Raporu paid 331.42 that day, not the 556.08 the sale's allowance alone makes.
public sealed class PayoutPazaramaCargoDebtTests
{
    private static readonly Guid Store = Guid.CreateVersion7();
    private static readonly Dictionary<Guid, PayoutStore> Stores = new() { [Store] = new(Store, "PAZARAMA", "Pazarama", false) };

    private static PayoutRow Agreement(string code, string status, DateOnly transaction, decimal amount, decimal allowance, decimal cargoDebt, DateOnly? transfer) => new()
    {
        Id = Guid.CreateVersion7(),
        ConnectionId = Store,
        PlatformCode = "PAZARAMA",
        Source = PazaramaFinanceSyncJobHandler.Source,
        ExternalId = code,
        RequestedType = PazaramaFinanceSyncJobHandler.RequestedType,
        TransactionType = status,
        Category = amount < 0 ? MarketplaceFinanceCategories.Return : MarketplaceFinanceCategories.Sale,
        TransactionDate = PayoutBuilder.DayStart(transaction),
        OrderNumber = $"O-{code}",
        Credit = Math.Max(0m, amount),
        Debt = Math.Max(0m, -amount),
        SellerRevenue = allowance,
        PaymentDate = transfer is { } day ? PayoutBuilder.DayStart(day) : null,
        PazaramaRawJson = $"{{\"TransactionCode\":\"{code}\",\"Amount\":{amount.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"CargoDebt\":{cargoDebt.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}"
    };

    private static PayoutRow[] Rows(string dec3Status) =>
    [
        Agreement("S0", "Ödeme Yapıldı", new(2026, 9, 20), 2697m, 2228.23m, 112.33m, new(2026, 11, 2)),
        Agreement("S1", dec3Status, new(2026, 10, 19), 799m, 556.08m, 112.33m, new(2026, 12, 3)),
        Agreement("S2", "Satış", new(2026, 10, 29), 675m, 446.25m, 112.33m, new(2026, 12, 10)),
        Agreement("R1", "İade", new(2026, 11, 6), -725m, -614.01m, 224.66m, new(2026, 12, 14)),
        Agreement("S3", "Satış", new(2026, 11, 10), 725m, 493.41m, 112.33m, new(2026, 12, 24)),
        Agreement("S4", "Satış", new(2026, 11, 12), 1349m, 1021.87m, 112.33m, new(2026, 12, 24)),
        Agreement("R2", "İade", new(2026, 11, 20), -725m, -614.01m, 224.66m, new(2026, 12, 24)),
        Agreement("S5", "Satış", new(2026, 11, 14), 1598m, 1227.97m, 112.33m, new(2026, 12, 28))
    ];

    private static PayoutView Build(PayoutRow[] rows, DateOnly today) =>
        PayoutBuilder.Build(PayoutBuilder.WithPazaramaCargoDebts(rows, today), [], Stores, today, PayoutsService.DaysBack, []);

    [Fact]
    public void The_3_December_payout_to_come_is_estimated_as_Pazarama_paid_it()
    {
        var view = Build(Rows("Hakediş Ödemesi Bekliyor"), new(2026, 12, 3));

        Assert.Equal((new DateOnly(2026, 12, 3), 331.42m, PayoutBuilder.Expected), (view.Next!.Day, view.Next.Amount, view.Next.Status));
        // The later return's cargo debt goes with the first payout two weeks after it: 10 December's sale less it.
        var dec10 = Assert.Single(view.Upcoming, x => x.Day == new DateOnly(2026, 12, 10));
        Assert.Equal((221.59m, PayoutBuilder.Expected), (dec10.Amount, dec10.Status));
        // The return days keep their own allowance alone.
        Assert.Equal(-614.01m, Assert.Single(view.Upcoming, x => x.Day == new DateOnly(2026, 12, 14)).Amount);
        // The balance loses both returns' cargo debts (2 × 224.66 = 449.32).
        Assert.Equal(2068.24m, view.Expected);
        Assert.Equal(2068.24m, Assert.Single(view.Platforms).Expected);
    }

    [Fact]
    public void Once_Pazarama_says_the_day_is_paid_it_stands_in_the_past_payouts_with_the_cargo_debt_off()
    {
        var view = Build(Rows("Ödeme Yapıldı"), new(2026, 12, 4));

        var dec3 = Assert.Single(view.Past, x => x.Day == new DateOnly(2026, 12, 3));
        Assert.Equal((331.42m, PayoutBuilder.Paid, "PAID_DAY", 2), (dec3.Amount, dec3.Status, dec3.Kind, dec3.Records));
        Assert.DoesNotContain(view.Upcoming, x => x.Day == new DateOnly(2026, 12, 3));
        Assert.Equal(2068.24m - 331.42m, view.Expected);
        Assert.Equal((new DateOnly(2026, 12, 10), 221.59m), (view.Next!.Day, view.Next.Amount));
    }

    // The store as it stood live on 25 Dec 2026, both returns "İade - Tahsil edildi": Pazarama's panel had 7,458.80 of sales
    // and no refund waiting, while the two returns stood here as 1,228.02 past their due day.
    private static PayoutRow[] December25(string returned) =>
    [
        .. Rows("Ödeme Yapıldı").Select(row => row.ExternalId is "R1" or "R2" ? row with { TransactionType = returned } : row.ExternalId == "S5" ? row : row with { TransactionType = "Ödeme Yapıldı" }),
        Agreement("S6", "Ödeme Yapıldı", new(2026, 10, 31), 725m, 488.60m, 224.66m, new(2026, 12, 14)),
        Agreement("S7", "Ödeme Yapıldı", new(2026, 11, 12), 725m, 488.60m, 224.66m, new(2026, 12, 24)),
        Agreement("S8", "Satış", new(2026, 12, 9), 1099m, 810.15m, 112.33m, new(2027, 1, 21)),
        Agreement("S9", "Satış", new(2026, 12, 16), 725m, 493.40m, 112.33m, new(2027, 1, 28)),
        Agreement("S10", "Satış", new(2026, 12, 18), 5922m, 4518.57m, 112.33m, new(2027, 2, 1)),
        Agreement("S11", "Satış", new(2026, 12, 24), 625m, 408.71m, 112.33m, new(2027, 2, 4))
    ];

    [Fact]
    public void A_return_pazarama_has_collected_is_closed_and_the_balance_is_its_waiting_sales()
    {
        var view = Build(December25("İade - Tahsil edildi"), new(2026, 12, 25));

        Assert.Equal((7458.80m, 0m), (view.Expected, view.Unknown));
        Assert.DoesNotContain(view.Upcoming, x => x.Kind == "OVERDUE" || x.Amount < 0m);
        // Neither return is in a past day's amount: Pazarama does not say which payout it came off.
        Assert.Equal((488.60m, 1), Assert.Single(view.Past, x => x.Day == new DateOnly(2026, 12, 14)) is var first ? (first.Amount, first.Records) : default);
        Assert.Equal((2003.88m, 3), Assert.Single(view.Past, x => x.Day == new DateOnly(2026, 12, 24)) is var second ? (second.Amount, second.Records) : default);
        Assert.Equal((new DateOnly(2026, 12, 24), 2003.88m), (view.LastPaid!.Day, view.LastPaid.Amount));
    }

    // The word is the same in capitals, with other spacing or with a dotless ı for i.
    [Theory]
    [InlineData("İADE - TAHSİL EDİLDİ")]
    [InlineData("IADE - TAHSIL EDILDI")]
    [InlineData("  İade  -  Tahsil   edildi ")]
    public void The_collected_word_is_read_in_any_case_and_spacing(string word)
    {
        var view = Build(December25(word), new(2026, 12, 25));

        Assert.Equal((7458.80m, 0m), (view.Expected, view.Unknown));
    }

    // A return collected before its payout day leaves the balance and makes no payout of its own, on that day or a past one.
    [Theory]
    [InlineData(28)]
    [InlineData(20)]
    public void A_collected_return_alone_on_its_day_makes_no_past_payout(int day)
    {
        PayoutRow[] rows = [Agreement("R1", "İade - Tahsil edildi", new(2026, 12, 18), -725m, -614.01m, 0m, new(2026, 12, day))];

        var view = Build(rows, new(2026, 12, 25));

        Assert.Empty(view.Past);
        Assert.Empty(view.Upcoming);
        Assert.Null(view.LastPaid);
        Assert.Equal((0m, 0m), (view.Expected, view.Unknown));
    }

    [Fact]
    public void A_return_collected_before_its_day_leaves_that_day_s_sale_to_come()
    {
        PayoutRow[] rows =
        [
            Agreement("R1", "İade - Tahsil edildi", new(2026, 12, 18), -725m, -614.01m, 0m, new(2026, 12, 28)),
            Agreement("S1", "Satış", new(2026, 11, 14), 1598m, 1227.97m, 112.33m, new(2026, 12, 28))
        ];

        var view = Build(rows, new(2026, 12, 25));

        Assert.Empty(view.Past);
        Assert.Equal((new DateOnly(2026, 12, 28), 1227.97m), Assert.Single(view.Upcoming) is var next ? (next.Day, next.Amount) : default);
    }

    // Only the whole word closes it.
    [Theory]
    [InlineData("İade")]
    [InlineData("İade - Tahsil edilemedi")]
    [InlineData("İade - Tahsil edildi mi")]
    [InlineData("Tahsil edildi")]
    [InlineData("İade – Tahsil edildi")]
    [InlineData("İade-Tahsil edildi")]
    public void A_return_in_an_unknown_word_waits_past_its_day_as_before(string word)
    {
        var view = Build(December25(word), new(2026, 12, 25));

        Assert.Equal((7458.80m - 1228.02m, -1228.02m), (view.Expected, view.Unknown));
    }

    // A collected return alone does not make its day a paid payout: the cargo debt put on that day still waits.
    [Fact]
    public void A_collected_return_does_not_mark_its_day_paid()
    {
        PayoutRow[] rows =
        [
            Agreement("R1", "İade - Tahsil edildi", new(2026, 11, 6), -725m, -614.01m, 224.66m, new(2026, 12, 28)),
            Agreement("S1", "Satış", new(2026, 11, 14), 1598m, 1227.97m, 112.33m, new(2026, 12, 28))
        ];

        var debt = Assert.Single(PayoutBuilder.WithPazaramaCargoDebts(rows, new(2026, 12, 25)), row => row.PazaramaCargoDebt);
        Assert.Equal(PayoutBuilder.Expected, PayoutBuilder.Status(debt, new(2026, 12, 25)));
    }

    [Fact]
    public void A_cargo_debt_not_read_stays_unknown_and_a_sale_s_cargo_is_already_in_its_allowance()
    {
        var rows = Rows("Hakediş Ödemesi Bekliyor").Select(row => row with { PazaramaRawJson = row.ExternalId == "R1" ? "{\"Amount\":-725}" : row.PazaramaRawJson }).ToArray();

        var added = PayoutBuilder.WithPazaramaCargoDebts(rows, new(2026, 12, 3)).Except(rows).ToList();

        // R2's alone: R1 names no cargo debt, and no sale adds one.
        var debt = Assert.Single(added);
        Assert.Equal(("O-R2", -224.66m, new DateOnly(2026, 12, 10)), (debt.OrderNumber, PayoutBuilder.Net(debt), PayoutBuilder.DueDay(debt)));
    }
}
