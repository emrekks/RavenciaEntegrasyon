using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The Hakediş findings of the read-only review of 7 Dec 2026 (B14A-01, -02, -10, -11, -13), as pure rules. Amounts as
// they were live, ids made up.
public sealed class PayoutAuditFixesTests
{
    private static readonly Guid Store = Guid.CreateVersion7();
    private static readonly Dictionary<Guid, PayoutStore> Stores = new() { [Store] = new(Store, "TRENDYOL", "Mağaza", false) };
    // Monday 7 Dec 2026.
    private static readonly DateOnly Today = new(2026, 12, 7);

    // Pazarama's answer for a returned order (live 674544454): the sale and its refund under one trxCode.
    internal const string ReturnedOrderAnswer = """
        {"data":{"transactionList":[
          {"orderId":674544454,"trxCode":"26304OYNJ07139258","amount":725,"commissionAmount":-104.39,"allowanceAmount":493.41,"status":"Satış",
           "transactionDate":"2026-10-31T00:00:00","transferredDate":"2026-12-14T00:00:00","integrationAmount":-8.28,"merchantCargoDebt":112.33,"stoppageAmount":-6.59},
          {"orderId":674544454,"trxCode":"26304OYNJ07139258","amount":-725,"commissionAmount":104.40,"allowanceAmount":-614.01,"status":"İade",
           "transactionDate":"2026-11-06T00:00:00","transferredDate":"2026-12-14T00:00:00","integrationAmount":0,"merchantCargoDebt":224.66,"stoppageAmount":6.59}]},
         "success":true}
        """;

    // B14A-01: the sale keeps the bare code and the refund gets its own key; before, both were stored under the bare
    // code and the refund, read last, replaced the sale.
    [Fact]
    public void A_pazarama_sale_and_its_refund_under_one_code_are_two_records()
    {
        using var document = JsonDocument.Parse(ReturnedOrderAnswer);
        var movements = PazaramaFinanceMapper.Finance(document.RootElement, 674544454).Transactions;
        Assert.Equal(["26304OYNJ07139258", "26304OYNJ07139258:RETURN"], movements.Select(PazaramaFinanceSyncJobHandler.Key));

        var now = new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
        var rows = movements.Select(movement =>
        {
            var row = new MarketplaceFinanceTransaction { PlatformCode = "PAZARAMA", Source = PazaramaFinanceSyncJobHandler.Source, ExternalId = PazaramaFinanceSyncJobHandler.Key(movement), RequestedType = "x", Category = "", RawJson = "{}" };
            PazaramaFinanceSyncJobHandler.Fill(row, movement, "674544454", now);
            return row;
        }).ToList();
        // What Pazarama pays for the order: the sale's allowance less the refund's (the cargo debt apart, below).
        Assert.Equal(-120.60m, rows.Sum(row => row.SellerRevenue));
        // The commission nets to a kuruş, not to the refund's −104.40 alone.
        Assert.Equal(-0.01m, rows.Sum(row => row.CommissionAmount));

        // The return's cargo debt is still worked out from the refund's own record.
        var payoutRows = rows.Select(row => new PayoutRow
        {
            ConnectionId = Store,
            PlatformCode = "PAZARAMA",
            Source = row.Source,
            ExternalId = row.ExternalId,
            TransactionType = row.TransactionType,
            Category = row.Category,
            TransactionDate = row.TransactionDate,
            OrderNumber = row.OrderNumber,
            Credit = row.Credit,
            Debt = row.Debt,
            SellerRevenue = row.SellerRevenue,
            PaymentDate = row.PaymentDate,
            PazaramaRawJson = row.RawJson
        }).ToList();
        var debt = Assert.Single(PayoutBuilder.WithPazaramaCargoDebts(payoutRows, Today), row => row.PazaramaCargoDebt);
        Assert.Equal(("26304OYNJ07139258:RETURN:KARGO", 224.66m), (debt.ExternalId, debt.Debt));
    }

    private static RemoteSettlementDay ListedDay(DateOnly day, DateOnly? remitted, string? status) => new(day, remitted, status, 10, 1, 9);

    private static string Key(DateOnly day) => day.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

    // B14A-02: live, the settlement day 26 Nov 2026 was remitted on 3 Dec and stayed Wait_Remittance: measured from the
    // settlement day it had left the recent days (7) before it was paid. Today 7 Dec 2026.
    [Fact]
    public void An_n11_day_is_read_again_while_its_remittance_is_recent_or_its_listed_status_differs()
    {
        var recent = Today.AddDays(-7);
        var late = new DateOnly(2026, 11, 26);
        var october = new DateOnly(2026, 10, 22);
        var settled = new DateOnly(2026, 11, 8);
        var unread = new DateOnly(2026, 11, 1);
        RemoteSettlementDay[] days =
        [
            ListedDay(late, new DateOnly(2026, 12, 3), "Wait_Remittance"),
            // Listed paid now, stored while it waited.
            ListedDay(october, new DateOnly(2026, 10, 30), "Success"),
            ListedDay(settled, new DateOnly(2026, 11, 12), "Success"),
            ListedDay(unread, new DateOnly(2026, 11, 5), "Success")
        ];
        var statuses = new Dictionary<string, string?> { [Key(late)] = "Wait_Remittance", [Key(october)] = "Wait_Remittance", [Key(settled)] = "SUCCESS" };
        var read = statuses.Keys.ToHashSet(StringComparer.Ordinal);

        var plan = N11SettlementSyncJobHandler.PlanDays(days, read, recent, 10, statuses);

        Assert.Equal([late, october], plan.Recent);
        // A read day whose status is the same (case aside) and whose remittance is old is not read again; the unread one is.
        Assert.Equal([unread], plan.Older);
        Assert.False(plan.MoreOlder);

        // A status n11 does not list, or none stored, decides nothing.
        var quiet = N11SettlementSyncJobHandler.PlanDays([ListedDay(october, new DateOnly(2026, 10, 30), null)], read, recent, 10, statuses);
        Assert.Empty(quiet.Recent);
        Assert.Empty(N11SettlementSyncJobHandler.PlanDays([ListedDay(october, new DateOnly(2026, 10, 30), "Success")], read, recent, 10, new Dictionary<string, string?> { [Key(october)] = null }).Recent);
    }

    private static PayoutRow EuropeSale(string id, decimal credit, decimal revenue, DateTimeOffset due, string? payout = null) => new()
    {
        ConnectionId = Store,
        PlatformCode = "TRENDYOL",
        Source = TrendyolFinanceRequestContract.Settlements,
        ExternalId = id,
        RequestedType = "Sale",
        Category = MarketplaceFinanceCategories.Sale,
        TransactionDate = due.AddDays(-30),
        Credit = credit,
        SellerRevenue = revenue,
        PaymentOrderId = payout,
        PaymentDate = due,
        Country = "Bulgaristan",
        Affiliate = "TRENDYOLTR"
    };

    // B14A-10: Avrupa paid on Monday 23 Nov 2026 at 06:05 Istanbul (79153977); 18 records due later that day were not in
    // it and read overdue on 7 Dec. A record due on the payout day that payout (read since) left out waits for the next
    // Avrupa payout, 28 Dec; one due before it and left out stays overdue.
    [Fact]
    public void An_avrupa_record_due_on_the_payout_day_that_payout_left_out_waits_for_the_next_one()
    {
        var europePayoutDay = new DateOnly(2026, 11, 23);
        var payoutAt = PayoutBuilder.DayStart(europePayoutDay).AddHours(6);
        PayoutRow[] rows =
        [
            EuropeSale("late", 457m, 392.56m, PayoutBuilder.DayStart(europePayoutDay).AddHours(14)),
            EuropeSale("paid", 300m, 250m, PayoutBuilder.DayStart(europePayoutDay).AddHours(22), "CEE-1"),
            EuropeSale("left", 100m, 80m, PayoutBuilder.DayStart(new DateOnly(2026, 11, 20)).AddHours(12))
        ];
        PayoutOrderRow[] payouts = [new(Store, "CEE-1", 250m, payoutAt, "CEE", "Avrupa")];

        var view = PayoutBuilder.Build(rows, payouts, Stores, Today, 90, []);

        var next = Assert.Single(view.Upcoming, group => group.Kind == "PAYOUT_DAY");
        Assert.Equal((new DateOnly(2026, 12, 28), PayoutBuilder.Europe, 392.56m), (next.Day, next.Region, next.Amount));
        var overdue = Assert.Single(view.Upcoming, group => group.Kind == "OVERDUE");
        Assert.Equal(80m, overdue.Amount);
        Assert.Equal(80m, view.Unknown);
        var lastPaid = PayoutBuilder.LastPaid(payouts);
        Assert.Equal(PayoutBuilder.Expected, PayoutBuilder.Line(rows[0], Today, lastPaid).Status);
        Assert.Equal(PayoutBuilder.Unknown, PayoutBuilder.Line(rows[2], Today, lastPaid).Status);

        // With no Avrupa payout read, the record due that day is overdue once the day has passed, as before.
        var unseen = PayoutBuilder.Build(rows, [], Stores, Today, 90, []);
        Assert.DoesNotContain(unseen.Upcoming, group => group.Kind == "PAYOUT_DAY");
        Assert.Equal(472.56m, unseen.Unknown);
    }

    private static PayoutRow Invoice(string id, string type, string category, decimal debt, DateTimeOffset billed, string? region = null) => new()
    {
        ConnectionId = Store,
        PlatformCode = "TRENDYOL",
        Source = TrendyolFinanceRequestContract.OtherFinancials,
        ExternalId = id,
        InvoiceNumber = id,
        RequestedType = TrendyolFinanceCategorizer.DeductionInvoices,
        TransactionType = type,
        Category = category,
        TransactionDate = billed,
        Debt = debt,
        PaymentDate = billed.AddDays(-1),
        Country = "Türkiye",
        Affiliate = "TRENDYOLTR",
        RegionOverride = region
    };

    // B14A-11: live 6 Dec 2026, billed 7 Dec 00:31-00:39 Istanbul: cargo invoices of 2 (Bulgarian), 11 and 3 (Greek)
    // Avrupa parcels and fee invoices 26.38, 145.09 and 39.57. The fee names no parcel; it stands in the region of the
    // cargo invoice whose parcels times the fee make its amount.
    [Fact]
    public void An_avrupa_parcels_platform_fee_stands_in_the_region_of_its_cargo_invoice()
    {
        var evening = PayoutBuilder.DayStart(Today).AddMinutes(31);
        var rows = new List<PayoutRow>
        {
            Invoice("K-BG", "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 196.68m, evening, PayoutBuilder.Europe),
            // Its parcels' regions are not all known: no region of its own, so its fee keeps Türkiye's.
            Invoice("K-MIX", "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 1081.74m, evening),
            Invoice("K-GR", "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 295.02m, evening, PayoutBuilder.Europe),
            Invoice("F-2", "Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 26.38m, evening.AddMinutes(6)),
            Invoice("F-11", "Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 145.09m, evening.AddMinutes(4)),
            Invoice("F-3", "Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 39.57m, evening.AddMinutes(8)),
            // The international fee is never paired.
            Invoice("U-2", "Uluslararası Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 26.38m, evening.AddMinutes(9)),
            // Billed another day: not this evening's.
            Invoice("F-OTHER-DAY", "Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 26.38m, evening.AddDays(-4))
        };
        var parcels = new Dictionary<(Guid, string), int> { [(Store, "K-BG")] = 2, [(Store, "K-MIX")] = 11, [(Store, "K-GR")] = 3 };

        var placed = PayoutBuilder.WithServiceFeeRegions(rows, parcels).ToDictionary(row => row.ExternalId);

        Assert.Equal(PayoutBuilder.Europe, placed["F-2"].RegionOverride);
        Assert.Equal(PayoutBuilder.Europe, placed["F-3"].RegionOverride);
        Assert.Null(placed["F-11"].RegionOverride);
        Assert.Null(placed["U-2"].RegionOverride);
        Assert.Null(placed["F-OTHER-DAY"].RegionOverride);

        // Cargo invoices of two regions with the same parcel count: the fee cannot tell which, it keeps its own region.
        var both = rows.Append(Invoice("K-TR", "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 196.68m, evening, PayoutBuilder.TrGulf)).ToList();
        parcels[(Store, "K-TR")] = 2;
        Assert.Null(PayoutBuilder.WithServiceFeeRegions(both, parcels).Single(row => row.ExternalId == "F-2").RegionOverride);

        // In the view the paired fees leave Türkiye-Körfez (due Sunday 6 Dec, they read overdue there on 7 Dec) and wait for
        // Avrupa's 28 Dec payout with their cargo.
        PayoutOrderRow[] payouts =
        [
            new(Store, "TR-1", 19008.39m, PayoutBuilder.DayStart(new DateOnly(2026, 12, 3)).AddHours(4), "TR", "Türkiye, Körfez"),
            new(Store, "CEE-1", 32535.37m, PayoutBuilder.DayStart(new DateOnly(2026, 11, 23)).AddHours(6), "CEE", "Avrupa")
        ];
        var view = PayoutBuilder.Build(PayoutBuilder.WithServiceFeeRegions(rows.Take(6).ToList(), parcels), payouts, Stores, Today, 90, []);
        Assert.Equal(-(1081.74m + 145.09m), view.Upcoming.Where(group => group.Region == PayoutBuilder.TrGulf).Sum(group => group.Amount));
        var europe = Assert.Single(view.Upcoming, group => group.Region == PayoutBuilder.Europe);
        Assert.Equal((new DateOnly(2026, 12, 28), -(196.68m + 295.02m + 26.38m + 39.57m)), (europe.Day, europe.Amount));
    }

    // B14A-13: a record carrying the id of a payout Trendyol has not listed, in a region no record tells, read paid. It is
    // open and expected on its due day (never one already past), like any record of an unknown region.
    [Fact]
    public void A_record_of_an_unlisted_payout_in_an_unknown_region_is_not_paid()
    {
        var row = new PayoutRow
        {
            ConnectionId = Store,
            PlatformCode = "TRENDYOL",
            Source = TrendyolFinanceRequestContract.OtherFinancials,
            ExternalId = "X-1",
            RequestedType = TrendyolFinanceCategorizer.DeductionInvoices,
            Category = MarketplaceFinanceCategories.OtherDeduction,
            TransactionDate = PayoutBuilder.DayStart(Today.AddDays(-2)),
            Debt = 50m,
            PaymentOrderId = "PO-NOT-LISTED",
            PaymentDate = PayoutBuilder.DayStart(Today.AddDays(2))
        };

        var staged = Assert.Single(PayoutBuilder.Stage([row], new HashSet<(Guid, string)>(), Today));
        Assert.Null(staged.PaymentOrderId);
        Assert.Equal("PO-NOT-LISTED", staged.PendingPayoutId);
        Assert.Equal(Today.AddDays(2), staged.PendingPayoutDay);
        Assert.Equal(PayoutBuilder.Expected, PayoutBuilder.Status(staged, Today));

        var view = PayoutBuilder.Build([row], [], Stores, Today, 90, [], listed: new HashSet<(Guid, string)>());
        Assert.Equal(-50m, view.Expected);
        Assert.Equal(PayoutBuilder.UnknownRegion, Assert.Single(view.Upcoming).Region);
        // Listed, it is paid as before.
        Assert.Equal(PayoutBuilder.Paid, PayoutBuilder.Status(Assert.Single(PayoutBuilder.Stage([row], new HashSet<(Guid, string)> { (Store, "PO-NOT-LISTED") }, Today)), Today));
    }

    private static RemoteFinanceTransaction Movement(string code, decimal amount, DateTimeOffset date, int installment = 0, string? trxId = null) =>
        new(code, amount < 0 ? "İade" : "Satış", amount, 0m, amount * 0.8m, 0m, 0m, 0m, 0m, installment, date, null, trxId);

    // Review follow-up of B14A-01: two movements of one kind under one code (two partial refunds, instalments) each get a
    // key of their own; a code with one sale and one refund keeps the keys every stored row has.
    [Fact]
    public void Pazarama_movements_sharing_a_code_and_a_kind_get_keys_of_their_own()
    {
        var day = new DateTimeOffset(2026, 11, 5, 21, 0, 0, TimeSpan.Zero);
        // The live shape: one sale and one refund.
        Assert.Equal([("C", "C"), ("C:RETURN", "C:RETURN")], PazaramaFinanceSyncJobHandler.Keys([Movement("C", 725m, day), Movement("C", -725m, day.AddDays(6))]));

        // Two partial refunds on different days, the sale apart.
        var refunds = PazaramaFinanceSyncJobHandler.Keys([Movement("C", 725m, day), Movement("C", -300m, day.AddDays(9)), Movement("C", -200m, day.AddDays(3))]);
        Assert.Equal([("C", "C"), ("C:RETURN:20261115-0", "C:RETURN"), ("C:RETURN:20261109-0", "C:RETURN")], refunds);

        // Instalments of one sale on one day.
        Assert.Equal(["C:20261106-1", "C:20261106-2"], PazaramaFinanceSyncJobHandler.Keys([Movement("C", 100m, day, 2), Movement("C", 100m, day, 1)]).Select(x => x.Key).Reverse());

        // Two refunds alike in every field: numbered; with their own trxId: by it, whatever their order.
        Assert.Equal(["C:RETURN:20261106-0", "C:RETURN:20261106-0#2"], PazaramaFinanceSyncJobHandler.Keys([Movement("C", -50m, day), Movement("C", -50m, day)]).Select(x => x.Key));
        Assert.Equal(["C:RETURN:t-2", "C:RETURN:t-1"], PazaramaFinanceSyncJobHandler.Keys([Movement("C", -50m, day, trxId: "t-2"), Movement("C", -50m, day, trxId: "t-1")]).Select(x => x.Key));
        // A trxId that is the code itself (Pazarama sent no trxCode) tells nothing.
        Assert.Equal(["C:RETURN:20261106-0", "C:RETURN:20261109-0"], PazaramaFinanceSyncJobHandler.Keys([Movement("C", -50m, day, trxId: "C"), Movement("C", -50m, day.AddDays(3), trxId: "C")]).Select(x => x.Key));
    }

    // Review follow-up of B14A-11: a night whose fee invoices stand beside Avrupa cargo invoices and none of them matches
    // parcels × the fee per parcel (a changed tariff) is named; a night with one match, or with no Avrupa cargo, is not.
    [Fact]
    public void A_night_whose_avrupa_fee_invoices_match_no_cargo_invoice_is_named()
    {
        var evening = PayoutBuilder.DayStart(Today).AddMinutes(31);
        var parcels = new Dictionary<(Guid, string), int> { [(Store, "K-BG")] = 2, [(Store, "K-GR")] = 3, [(Store, "K-OLD")] = 2 };
        var rows = new List<PayoutRow>
        {
            // Tonight: the fee went up to 14.00 a parcel, nothing matches.
            Invoice("K-BG", "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 196.68m, evening, PayoutBuilder.Europe),
            Invoice("K-GR", "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 295.02m, evening, PayoutBuilder.Europe),
            Invoice("F-2", "Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 28.00m, evening.AddMinutes(6)),
            Invoice("F-3", "Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 42.00m, evening.AddMinutes(8)),
            // Four nights ago: matched.
            Invoice("K-OLD", "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 196.68m, evening.AddDays(-4), PayoutBuilder.Europe),
            Invoice("F-OLD", "Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 26.38m, evening.AddDays(-4)),
            // Two nights ago: a fee with no Avrupa cargo beside it (a Türkiye night) says nothing.
            Invoice("F-TR", "Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 705.06m, evening.AddDays(-2))
        };

        Assert.Equal([Today], PayoutBuilder.UnmatchedFeeNights(PayoutBuilder.WithServiceFeeRegions(rows, parcels), parcels));
        // At the fee the code knows, nothing is named.
        rows[2] = rows[2] with { Debt = 26.38m };
        Assert.Empty(PayoutBuilder.UnmatchedFeeNights(PayoutBuilder.WithServiceFeeRegions(rows, parcels), parcels));

        // Live 7 Dec 2026 shape (re-review): the night's only open fee (145.09) belongs to an 11-parcel cargo invoice whose
        // region is not known, beside an Avrupa cargo invoice whose fee is not open: explained, nothing is named.
        var unknownNight = new List<PayoutRow>
        {
            Invoice("K-BG", "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 196.68m, evening, PayoutBuilder.Europe),
            Invoice("K-MIX", "Kargo Fatura", MarketplaceFinanceCategories.Cargo, 1081.74m, evening),
            Invoice("F-11", "Platform Hizmet Bedeli", MarketplaceFinanceCategories.ServiceFee, 145.09m, evening.AddMinutes(4))
        };
        parcels[(Store, "K-MIX")] = 11;
        Assert.Empty(PayoutBuilder.UnmatchedFeeNights(PayoutBuilder.WithServiceFeeRegions(unknownNight, parcels), parcels));
        // A fee that makes neither (a changed tariff) is still named.
        unknownNight[2] = unknownNight[2] with { Debt = 154.00m };
        Assert.Equal([Today], PayoutBuilder.UnmatchedFeeNights(PayoutBuilder.WithServiceFeeRegions(unknownNight, parcels), parcels));
    }

    // Review question on B14A-02: what the Hakediş shows today (7 Dec 2026) for n11's 3 Dec payout. The live rows: day
    // 26 Nov still Wait_Remittance (remitted 3 Dec, 379.20), days 1 and 2 Dec Success (694.72 and 479.69, remitted 3 Dec).
    // A waiting line is due the Thursday on or after its remittance day (3 Dec) and, its day passed, reads paid by the date
    // rule (Status: "Wait_Remittance" carries neither "waiting" nor "bekl"): the paid day already shows 1,553.61, the
    // re-read only turns the stored word into Success.
    [Fact]
    public void The_n11_payout_of_3_december_already_counts_the_line_still_stored_waiting()
    {
        var store = Guid.CreateVersion7();
        var stores = new Dictionary<Guid, PayoutStore> { [store] = new(store, "N11", "n11", false) };
        PayoutRow Line(string id, string status, decimal net) => new()
        {
            ConnectionId = store,
            PlatformCode = "N11",
            Source = N11SettlementSyncJobHandler.Source,
            ExternalId = id,
            RequestedType = N11SettlementSyncJobHandler.RequestedType,
            TransactionType = status,
            Category = MarketplaceFinanceCategories.Sale,
            TransactionDate = PayoutBuilder.DayStart(new DateOnly(2026, 10, 25)),
            Credit = net,
            SellerRevenue = net,
            PaymentDate = PayoutBuilder.DayStart(new DateOnly(2026, 12, 3))
        };
        PayoutRow[] rows = [Line("1:20261126", "Wait_Remittance", 379.20m), Line("2:20261201", "Success", 694.72m), Line("3:20261201", "Success", 0m), Line("4:20261202", "Success", 479.69m)];

        var view = PayoutBuilder.Build(rows, [], stores, Today, 90, []);

        var paid = Assert.Single(view.Past, group => group.Kind == "PAID_DAY");
        Assert.Equal((new DateOnly(2026, 12, 3), 1553.61m), (paid.Day, paid.Amount));
        Assert.Equal(0m, view.Unknown);
        Assert.Equal(PayoutBuilder.Paid, PayoutBuilder.Status(rows[0], Today));
    }
}
