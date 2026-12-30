using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class TrendyolFinanceTests
{
    private const string Settlements = TrendyolFinanceRequestContract.Settlements;
    private const string Others = TrendyolFinanceRequestContract.OtherFinancials;

    [Theory]
    [InlineData(Settlements, "Sale", null, "Satış", null, MarketplaceFinanceCategories.Sale)]
    [InlineData(Settlements, "Return", null, "İade", null, MarketplaceFinanceCategories.Return)]
    [InlineData(Settlements, "ManuelRefund", null, null, null, MarketplaceFinanceCategories.Return)]
    [InlineData(Settlements, "TYDiscountCancel", null, null, null, MarketplaceFinanceCategories.Discount)]
    [InlineData(Settlements, "CouponCancel", null, null, null, MarketplaceFinanceCategories.Coupon)]
    [InlineData(Settlements, "CommissionNegativeCancel", null, null, null, MarketplaceFinanceCategories.Commission)]
    [InlineData(Settlements, "ProvisionPositive", null, null, null, MarketplaceFinanceCategories.Other)]
    [InlineData(Settlements, "SellerRevenuePositive", null, null, null, MarketplaceFinanceCategories.Other)]
    [InlineData(Others, "Stoppage", null, "E-Ticaret Stopajı", null, MarketplaceFinanceCategories.Stoppage)]
    [InlineData(Others, "CommissionAgreementInvoice", null, null, null, MarketplaceFinanceCategories.Commission)]
    [InlineData(Others, "DeductionInvoices", null, "Kargo Faturası", null, MarketplaceFinanceCategories.Cargo)]
    [InlineData(Others, "DeductionInvoices", null, "KARGO FATURA", null, MarketplaceFinanceCategories.Cargo)]
    [InlineData(Others, "DeductionInvoices", "PlatformServiceFee", "Platform Hizmet Bedeli", null, MarketplaceFinanceCategories.ServiceFee)]
    // The service-fee filter also returns cargo and advertising invoices: their own name wins over the mark.
    [InlineData(Others, "DeductionInvoices", "PlatformServiceFee", "Kargo Fatura", null, MarketplaceFinanceCategories.Cargo)]
    [InlineData(Others, "DeductionInvoices", "PlatformServiceFee", "Reklam Bedeli", null, MarketplaceFinanceCategories.Advertising)]
    [InlineData(Others, "DeductionInvoices", "PlatformServiceFee", "Yurtdışı Operasyon Iade Bedeli", null, MarketplaceFinanceCategories.ServiceFee)]
    [InlineData(Others, "DeductionInvoices", null, "Platform Hizmet Bedeli", null, MarketplaceFinanceCategories.ServiceFee)]
    [InlineData(Others, "DeductionInvoices", null, "Erken Ödeme Hizmet Bedeli", null, MarketplaceFinanceCategories.EarlyPayment)]
    [InlineData(Others, "DeductionInvoices", null, "Reklam Hizmet Bedeli", null, MarketplaceFinanceCategories.Advertising)]
    [InlineData(Others, "DeductionInvoices", null, "Fatura", "Geç teslimat CEZASI", MarketplaceFinanceCategories.Penalty)]
    // A deduction invoice no keyword names is still a charge to the seller (live: "Yurtdışı Operasyon Iade Bedeli").
    [InlineData(Others, "DeductionInvoices", null, "Yurtdışı Operasyon Iade Bedeli", null, MarketplaceFinanceCategories.OtherDeduction)]
    [InlineData(Others, "FinancialItem", null, "Düzeltme", null, MarketplaceFinanceCategories.Other)]
    [InlineData(Others, "SomethingNew", null, null, null, MarketplaceFinanceCategories.Other)]
    // Trendyol's own spelling of the types (refused with 400 when spelled ManuelRefund / TYDiscount until 4 Nov 2026).
    [InlineData(Settlements, "ManualRefund", null, null, null, MarketplaceFinanceCategories.Return)]
    [InlineData(Settlements, "TyDiscount", null, null, null, MarketplaceFinanceCategories.Discount)]
    [InlineData(Settlements, "TyCouponCancel", null, null, null, MarketplaceFinanceCategories.Coupon)]
    [InlineData(Settlements, "PayByLink", null, null, null, MarketplaceFinanceCategories.Sale)]
    [InlineData(Settlements, "DeliveryFee", null, null, null, MarketplaceFinanceCategories.Other)]
    // A payout or an early payment taken moves money; it is neither a sale nor a cost.
    [InlineData(MarketplaceFinanceSources.MoneyMovements, "PaymentOrder", null, "Ödeme", null, MarketplaceFinanceCategories.Transfer)]
    [InlineData(MarketplaceFinanceSources.MoneyMovements, "CashAdvance", null, "Erken Ödeme", null, MarketplaceFinanceCategories.Transfer)]
    public void A_record_is_sorted_by_its_type_or_its_words_and_an_unknown_one_is_other(string source, string type, string? subType, string? raw, string? description, string expected) =>
        Assert.Equal(expected, TrendyolFinanceCategorizer.Categorize(source, type, subType, raw, description));

    [Theory]
    [InlineData(Others, "DeductionInvoices", "OTHER", 379.32, 0, "OTHER_DEDUCTION")]
    [InlineData(Others, "FinancialItem", "OTHER", 10, 0, "OTHER_DEDUCTION")]
    [InlineData(Others, "FinancialItem", "OTHER", 0, 3, "OTHER")]
    [InlineData(Others, "FinancialItem", "OTHER", 5, 5, "OTHER")]
    [InlineData(Others, "ReturnInvoice", "OTHER", 0, 664.07, "OTHER")]
    [InlineData(Settlements, "ProvisionPositive", "OTHER", 7, 0, "OTHER")]
    [InlineData(Others, "DeductionInvoices", "CARGO", 34.24, 0, "CARGO")]
    public void An_unrecognised_charge_counts_as_another_deduction_and_other_stays_for_the_rest(string source, string type, string stored, double debt, double credit, string expected) =>
        Assert.Equal(expected, TrendyolFinanceCategorizer.Charged(source, type, stored, (decimal)debt, (decimal)credit));

    [Fact]
    public void The_cargo_estimate_is_the_tariff_most_recent_parcels_were_billed_at_not_their_mean()
    {
        // 23 Oct 2026: most parcels at 98.34, a few heavier ones at 106.76 and one order with two parcels.
        var sample = Assert.IsType<ReportCargoSample>(ReportCargoSample.Tariff(
            [(98.34m, "A"), (98.34m, "B"), (98.34m, "C"), (106.76m, "D"), (106.76m, "E"), (98.34m, "E")]));

        Assert.Equal(98.34m, sample.PerOrder);
        Assert.Equal(5, sample.Orders);
        Assert.Equal(106.76m, ReportCargoSample.Tariff([(98.34m, "A"), (106.76m, "B")])!.PerOrder);
        Assert.Null(ReportCargoSample.Tariff([]));
    }

    [Fact]
    public void Another_deduction_is_a_cost_and_a_row_stored_as_other_moves_to_it_when_read_again()
    {
        Assert.Contains(MarketplaceFinanceCategories.OtherDeduction, MarketplaceFinanceCategories.Costs);
        Assert.Contains(MarketplaceFinanceCategories.OtherDeduction, MarketplaceFinanceCategories.All);
        Assert.DoesNotContain(MarketplaceFinanceCategories.Other, MarketplaceFinanceCategories.Costs);

        var invoice = Record("910", Others, "DeductionInvoices", type: "Yurtdışı Operasyon Iade Bedeli", debt: 379.32m);
        var tenant = Guid.NewGuid();
        var (added, _) = TrendyolFinanceSyncPlan.Merge(new Dictionary<(string, string), MarketplaceFinanceTransaction>(), [invoice], tenant, Guid.NewGuid(), DateTimeOffset.UtcNow);
        Assert.Equal(MarketplaceFinanceCategories.OtherDeduction, Assert.Single(added).Category);

        // A row stored as OTHER before the rule is put right by the next overlapping read.
        var stored = added.ToDictionary(row => (row.Source, row.ExternalId));
        stored[(Others, "910")].Category = MarketplaceFinanceCategories.Other;
        var (_, updated) = TrendyolFinanceSyncPlan.Merge(stored, [invoice], tenant, Guid.NewGuid(), DateTimeOffset.UtcNow);
        Assert.Equal(1, updated);
        Assert.Equal(MarketplaceFinanceCategories.OtherDeduction, stored[(Others, "910")].Category);
    }

    [Fact]
    public void The_report_counts_a_stored_other_deduction_invoice_as_a_cost_and_leaves_other_out()
    {
        var (input, _, _, store) = ReportFixture();
        var finance = new ReportFinance(
            [
                Row(store, Others, "1", TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.ServiceFee, null, null, debt: 9.99m),
                // Stored as OTHER before the rule: an unrecognised deduction invoice and a financial item that takes money.
                Row(store, Others, "2", TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.Other, null, null, debt: 379.32m),
                Row(store, Others, "3", TrendyolFinanceCategorizer.FinancialItem, MarketplaceFinanceCategories.Other, null, null, debt: 10m),
                // Stored as it is now.
                Row(store, Others, "4", TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.OtherDeduction, null, null, debt: 0.68m),
                // A financial item that gives money back and a provision stay OTHER, out of the total.
                Row(store, Others, "5", TrendyolFinanceCategorizer.FinancialItem, MarketplaceFinanceCategories.Other, null, null, credit: 3m),
                Row(store, Settlements, "6", "ProvisionPositive", MarketplaceFinanceCategories.Other, null, null, debt: 7m)
            ],
            [],
            new HashSet<(Guid, string)>(),
            new Dictionary<Guid, MarketplaceFinanceSyncState?> { [store] = new() { TenantId = Guid.NewGuid(), ConnectionId = store, LastSyncedAt = input.Period.End } });
        var costs = ReportBuilder.Build(input with { Finance = finance }, Empty(input), new Dictionary<Guid, decimal>()).Costs;

        // None of these records is tied to an order of the period: they are listed apart, by their category.
        var deduction = costs.Unlinked!.Single(line => line.Category == MarketplaceFinanceCategories.OtherDeduction);
        Assert.Equal("Diğer kesinti", deduction.Label);
        Assert.True(deduction.IsCost);
        Assert.Equal(390m, deduction.Amount);
        Assert.Equal(3, deduction.Records);
        var other = costs.Unlinked!.Single(line => line.Category == MarketplaceFinanceCategories.Other);
        Assert.False(other.IsCost);
        Assert.Equal(4m, other.Amount);
        // The service fee invoice naming no payout is covered by the orders' estimates below, not taken off again.
        Assert.Equal(390m, costs.UnlinkedTotal);
        Assert.Equal((9.99m, 1), costs.CoveredByEstimate!.Single(line => line.Category == MarketplaceFinanceCategories.ServiceFee) is var covered ? (covered.Amount, covered.Records) : default);
        // The orders' own costs: each adds the estimated platform fee and 1 % withholding tax on its sale.
        Assert.Equal(2 * 13.19m + 1.5m, costs.RealCostTotal);
        Assert.DoesNotContain(costs.Lines, line => line.Category is MarketplaceFinanceCategories.OtherDeduction or MarketplaceFinanceCategories.Other);
        var channel = Assert.Single(costs.Channels);
        Assert.DoesNotContain(channel.Amounts, amount => amount.Category == MarketplaceFinanceCategories.OtherDeduction);
    }

    [Theory]
    [InlineData("Sale", 12.5, 0, 0, 12.5)]
    [InlineData("Sale", -12.5, 0, 0, 12.5)]
    [InlineData("Return", 12.5, 0, 0, -12.5)]
    [InlineData("Discount", 3, 0, 0, -3)]
    [InlineData("CouponCancel", 2, 0, 0, 2)]
    [InlineData("DeliveryFee", 4.5, 0, 0, 4.5)]
    [InlineData("DeliveryFeeCancel", 4.5, 0, 0, -4.5)]
    [InlineData("CommissionPositive", 99, 10, 0, 10)]
    [InlineData("CommissionNegative", 99, 0, 4, -4)]
    [InlineData("SellerRevenuePositive", 99, 0, 0, 0)]
    public void The_commission_of_a_record_follows_the_documented_sign(string type, double amount, double debt, double credit, double expected) =>
        Assert.Equal((decimal)expected, TrendyolFinanceCategorizer.CommissionCost(type, (decimal)amount, (decimal)debt, (decimal)credit));

    [Fact]
    public void Turkish_words_fold_to_plain_lower_case()
    {
        Assert.Equal("kargo faturasi", TrendyolFinanceCategorizer.Fold(" Kargo  Faturası "));
        Assert.Equal("erken odeme", TrendyolFinanceCategorizer.Fold("ERKEN ÖDEME"));
        Assert.Equal("", TrendyolFinanceCategorizer.Fold(null));
    }

    [Fact]
    public void A_range_is_cut_into_windows_of_at_most_fifteen_days()
    {
        var start = new DateTimeOffset(2026, 7, 25, 10, 0, 0, TimeSpan.Zero);
        var windows = TrendyolFinanceSyncPlan.Windows(start, start.AddDays(90), TimeSpan.FromDays(15));
        Assert.Equal(6, windows.Count);
        Assert.All(windows, window => Assert.True(window.End - window.Start <= TimeSpan.FromDays(15)));
        Assert.Equal(start, windows[0].Start);
        Assert.Equal(start.AddDays(90), windows[^1].End);
        for (var index = 1; index < windows.Count; index++) Assert.Equal(windows[index - 1].End, windows[index].Start);

        var uneven = TrendyolFinanceSyncPlan.Windows(start, start.AddDays(16).AddHours(3), TimeSpan.FromDays(15));
        Assert.Equal(2, uneven.Count);
        Assert.Equal(TimeSpan.FromDays(1).Add(TimeSpan.FromHours(3)), uneven[1].End - uneven[1].Start);
        Assert.Empty(TrendyolFinanceSyncPlan.Windows(start, start, TimeSpan.FromDays(15)));
    }

    [Fact]
    public void A_first_run_goes_back_ninety_days_a_new_run_overlaps_and_a_run_in_progress_carries_on()
    {
        var now = new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal((now.AddDays(-90), now), TrendyolFinanceSyncPlan.Range(null, null, null, now, 90, 3));

        // The last run finished at what it covered: the next one reads three days of it again.
        var finished = now.AddDays(-1);
        Assert.Equal((finished.AddDays(-3), now), TrendyolFinanceSyncPlan.Range(now.AddDays(-90), finished, finished, now, 90, 3));
        // A run in progress (coverage past its last finished run) goes on from its last window.
        var through = now.AddDays(-60);
        Assert.Equal((through, now), TrendyolFinanceSyncPlan.Range(now.AddDays(-90), through, null, now, 90, 3));
        // The overlap never reaches before what was ever covered.
        var from = now.AddDays(-2);
        Assert.Equal((from, now), TrendyolFinanceSyncPlan.Range(from, now.AddDays(-1), now.AddDays(-1), now, 90, 3));
        Assert.Null(TrendyolFinanceSyncPlan.Range(now.AddDays(-90), now, null, now, 90, 3));
    }

    [Fact]
    public void A_record_read_again_updates_the_stored_one_and_an_unchanged_one_changes_nothing()
    {
        var tenant = Guid.NewGuid();
        var connection = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 10, 23, 9, 0, 0, TimeSpan.Zero);
        var sale = Record("725041340", Settlements, "Sale", orderNumber: "501915861", credit: 59.99m, commission: 7.5m);
        var fee = Record("900", Others, "DeductionInvoices", type: "Platform Hizmet Bedeli", debt: 12m);

        var (added, updated) = TrendyolFinanceSyncPlan.Merge(new Dictionary<(string, string), MarketplaceFinanceTransaction>(), [sale, fee], tenant, connection, now);
        Assert.Equal(2, added.Count);
        Assert.Equal(0, updated);
        var stored = added.ToDictionary(row => (row.Source, row.ExternalId));
        Assert.Equal(MarketplaceFinanceCategories.Sale, stored[(Settlements, "725041340")].Category);
        Assert.Equal(MarketplaceFinanceCategories.ServiceFee, stored[(Others, "900")].Category);

        // The same answer again: nothing added, nothing changed.
        var again = TrendyolFinanceSyncPlan.Merge(stored, [sale, fee], tenant, connection, now.AddDays(1));
        Assert.Empty(again.Added);
        Assert.Equal(0, again.Updated);
        Assert.Equal(now, stored[(Settlements, "725041340")].UpdatedAt);

        // The payment order filled in later updates the stored record in place.
        var paid = sale with { PaymentOrderId = "112360", RawJson = """{"id":"725041340","paymentOrderId":112360}""" };
        var later = TrendyolFinanceSyncPlan.Merge(stored, [paid], tenant, connection, now.AddDays(2));
        Assert.Empty(later.Added);
        Assert.Equal(1, later.Updated);
        Assert.Equal("112360", stored[(Settlements, "725041340")].PaymentOrderId);
    }

    [Fact]
    public void The_service_fee_mark_of_a_deduction_invoice_is_kept_when_it_is_read_again_without_the_filter()
    {
        var plain = Record("901", Others, "DeductionInvoices", type: "Hizmet Faturası", debt: 5m);
        var marked = plain with { TransactionSubType = TrendyolFinanceCategorizer.PlatformServiceFee };
        var collected = TrendyolFinanceSyncPlan.Collect([plain, marked, plain]);
        Assert.Single(collected);
        Assert.Equal(TrendyolFinanceCategorizer.PlatformServiceFee, collected[(Others, "901")].TransactionSubType);

        var tenant = Guid.NewGuid();
        var (added, _) = TrendyolFinanceSyncPlan.Merge(new Dictionary<(string, string), MarketplaceFinanceTransaction>(), [marked], tenant, Guid.NewGuid(), DateTimeOffset.UtcNow);
        var stored = added.ToDictionary(row => (row.Source, row.ExternalId));
        var (_, updated) = TrendyolFinanceSyncPlan.Merge(stored, [plain], tenant, Guid.NewGuid(), DateTimeOffset.UtcNow);
        Assert.Equal(0, updated);
        Assert.Equal(MarketplaceFinanceCategories.ServiceFee, stored[(Others, "901")].Category);
    }

    [Fact]
    public void A_statement_page_is_read_with_string_or_number_ids_and_a_record_without_an_id_is_skipped()
    {
        const string json = """
            {"page":0,"size":500,"totalPages":2,"totalElements":501,"content":[
              {"id":"725041340","transactionDate":1613397671561,"barcode":"8681385952874","transactionType":"Satış","description":"Satış","debt":0.0,"credit":59.99,
               "commissionRate":12.5,"commissionAmount":7.4988,"sellerRevenue":52.4912,"orderNumber":"501915861","paymentOrderId":112360,"paymentDate":1615989671561,"shipmentPackageId":1111111111},
              {"id":1639160,"transactionDate":1613062815995,"transactionType":"Kargo Faturası","debt":34.24,"credit":0.0,"orderNumber":null}
            ]}
            """;
        var page = TrendyolFinanceMapper.Page(json, Settlements, "Sale", null);
        Assert.Equal(2, page.TotalPages);
        Assert.Equal(2, page.Items.Count);
        var sale = page.Items[0];
        Assert.Equal("725041340", sale.ExternalId);
        Assert.Equal("501915861", sale.OrderNumber);
        Assert.Equal("1111111111", sale.ShipmentPackageId);
        Assert.Equal("112360", sale.PaymentOrderId);
        Assert.Equal(59.99m, sale.Credit);
        Assert.Equal(7.4988m, sale.CommissionAmount);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1613397671561), sale.TransactionDate);
        Assert.Equal("1639160", page.Items[1].ExternalId);
        Assert.Null(page.Items[1].OrderNumber);
        Assert.Contains("\"barcode\"", sale.RawJson);

        // A record without an id or a date is not stored but named; the page is read on (FinanceRecordSkipTests).
        Assert.Single(TrendyolFinanceMapper.Page("""{"content":[{"transactionDate":1613397671561,"credit":1}]}""", Settlements, "Sale", null).Skipped);
        Assert.Single(TrendyolFinanceMapper.Page("""{"content":[{"id":"1","credit":1}]}""", Settlements, "Sale", null).Skipped);
        Assert.Empty(TrendyolFinanceMapper.Page("""{"page":0,"totalPages":0,"content":[]}""", Settlements, "Sale", null).Items);
    }

    [Fact]
    public void Cargo_invoice_lines_and_the_request_paths_follow_the_documentation()
    {
        var page = TrendyolFinanceMapper.CargoPage("""
            {"page":0,"size":500,"totalPages":1,"totalElements":2,"content":[
              {"shipmentPackageType":"Gönderi Kargo Bedeli","parcelUniqueId":7260001151141191,"orderNumber":"2111681160","amount":34.24,"desi":1},
              {"shipmentPackageType":"İade Kargo Bedeli","parcelUniqueId":7265609146531138,"orderNumber":"2111161312","amount":34.24,"desi":1}]}
            """);
        Assert.Equal(2, page.Items.Count);
        Assert.Equal("7260001151141191", page.Items[0].ParcelUniqueId);
        Assert.Equal(34.24m, page.Items[1].Amount);
        Assert.Equal(1, page.Items[1].Desi);

        var start = DateTimeOffset.FromUnixTimeMilliseconds(1_760_000_000_000);
        var path = TrendyolFinanceRequestContract.Path(Others, "123456", "DeductionInvoices", "PlatformServiceFee", start, start.AddDays(15), 2);
        Assert.Equal("finance/che/sellers/123456/otherfinancials?transactionType=DeductionInvoices&transactionSubType=PlatformServiceFee&startDate=1760000000000&endDate=1761296000000&page=2&size=500&supplierId=123456", path);
        Assert.StartsWith("finance/che/sellers/123456/settlements?transactionType=Sale&startDate=", TrendyolFinanceRequestContract.Path(Settlements, "123456", "Sale", null, start, start.AddDays(1), 0));
        Assert.Equal("finance/che/sellers/123456/cargo-invoice/DDF2026000001/items?page=0&size=500", TrendyolFinanceRequestContract.CargoInvoiceItemsPath("123456", "DDF2026000001", 0));
        Assert.Equal("finance/che/sellers/123456/payment-order?page=1&size=10", TrendyolFinanceRequestContract.PayoutOrdersPath("123456", 1));
        Assert.Equal("finance/che/sellers/123456/otherfinancials?transactionType=PaymentOrder&paymentOrderId=112360&page=0&size=500&supplierId=123456",
            TrendyolFinanceRequestContract.PayoutPath(MarketplaceFinanceSources.MoneyMovements, "123456", "PaymentOrder", null, "112360", 0));
    }

    [Fact]
    public void A_payout_page_and_the_region_fields_of_a_record_are_read_as_sent()
    {
        var page = TrendyolFinanceMapper.PayoutPage("""
            {"page":0,"size":10,"totalPages":3,"totalElements":21,"content":[
              {"id":112360,"status":"PAID","amount":8754732.06,"payoutDate":1736460000000,"paymentType":"PAYMENT","sellerId":123456,"regionId":1,"regionName":"Türkiye","regionCode":"TR"}]}
            """);
        Assert.Equal(3, page.TotalPages);
        var payout = Assert.Single(page.Items);
        Assert.Equal("112360", payout.ExternalId);
        Assert.Equal(8754732.06m, payout.Amount);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1736460000000), payout.PayoutDate);
        Assert.Equal("TR", payout.RegionCode);
        Assert.ThrowsAny<JsonException>(() => TrendyolFinanceMapper.PayoutPage("""{"content":[{"amount":1}]}"""));

        var record = Assert.Single(TrendyolFinanceMapper.Page("""
            {"content":[{"id":1,"transactionDate":1613397671561,"debt":0,"credit":10,"country":"Azerbaycan","affiliate":"TRENDYOLAZJV","currency":"TRY","commissionInvoiceSerialNumber":"DCF2026000123"}]}
            """, Settlements, "Sale", null).Items);
        Assert.Equal("Azerbaycan", record.Country);
        Assert.Equal("TRENDYOLAZJV", record.Affiliate);
        Assert.Equal("TRY", record.Currency);
        Assert.Equal("DCF2026000123", record.InvoiceNumber);
    }

    [Fact]
    public void The_finance_sync_runs_alone_in_its_own_lane_and_coalesces_scheduled_duplicates()
    {
        Assert.Contains(MarketplaceJobTypes.TrendyolFinanceSync, MarketplaceJobTypes.ProcessorJobTypes);
        Assert.Equal("finance", MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.TrendyolFinanceSync));
        Assert.True(MarketplaceSyncExecutionLock.IsCoalescableRead(MarketplaceJobTypes.TrendyolFinanceSync));
        Assert.Equal(JobPriorityPolicy.Reconciliation, JobPriorityPolicy.For(MarketplaceJobTypes.TrendyolFinanceSync, userInitiated: false));
        var defaults = ScheduledJobProducer.DefaultPolicies(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        var finance = Assert.Single(defaults, policy => policy.ResourceType == "FINANCE");
        Assert.Equal(21_600, finance.IntervalSeconds);
        Assert.True(ScheduledJobProducer.SupportsHepsiburadaScheduledPolicy("FINANCE"));
        Assert.True(ScheduledJobProducer.SupportsN11ScheduledPolicy("FINANCE"));
        Assert.False(ScheduledJobProducer.SupportsShopifyPolicy("FINANCE"));
    }

    [Fact]
    public void The_report_takes_real_costs_by_order_or_by_date_and_prefers_the_settled_commission()
    {
        var (input, orderA, orderB, store) = ReportFixture();
        var finance = new ReportFinance(
            [
                // Order A was settled: its sale line carries the real commission (estimate 21.5% of 100 = 21.50).
                Row(store, Settlements, "1", "Sale", MarketplaceFinanceCategories.Sale, "A-1", "BAR-1", credit: 100m, commission: 18m),
                Row(store, Settlements, "2", "Discount", MarketplaceFinanceCategories.Discount, "A-1", "BAR-1", debt: 5m, commission: 1m),
                // A service fee and withholding tax invoice naming neither an order nor a payout.
                Row(store, Others, "3", TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.ServiceFee, null, null, debt: 9.99m),
                Row(store, Others, "4", "Stoppage", MarketplaceFinanceCategories.Stoppage, null, null, debt: 1m),
                // A cargo invoice whose lines were read counts through its lines; one without lines counts whole.
                Row(store, Others, "INV-1", TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.Cargo, null, null, debt: 500m),
                Row(store, Others, "INV-2", TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.Cargo, null, null, debt: 40m),
                Row(store, Others, "5", "FinancialItem", MarketplaceFinanceCategories.Other, null, null, credit: 3m),
                // Trendyol's commission invoice bills the settled commission above; it is not added again.
                Row(store, Others, "6", TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.Commission, null, null, debt: 17m)
            ],
            [
                new ReportCargoItemRow { ConnectionId = store, InvoiceSerialNumber = "INV-1", OrderNumber = "A-1", ShipmentPackageType = "Gönderi Kargo Bedeli", Amount = 34.24m },
                // A return's cargo is real cost but does not mean order B's shipment was billed.
                new ReportCargoItemRow { ConnectionId = store, InvoiceSerialNumber = "INV-1", OrderNumber = "B-1", ShipmentPackageType = "İade Kargo Bedeli", Amount = 10m }
            ],
            new HashSet<(Guid, string)> { (store, "INV-1") },
            new Dictionary<Guid, MarketplaceFinanceSyncState?>
            {
                [store] = new() { TenantId = Guid.NewGuid(), ConnectionId = store, CoveredFrom = input.Period.Start.AddDays(-90), CoveredThrough = input.Period.End.AddDays(1), LastSyncedAt = input.Period.End.AddDays(1) }
            },
            new Dictionary<Guid, ReportCargoSample> { [store] = new(196.68m, 2) });
        var report = ReportBuilder.Build(input with { Finance = finance }, Empty(input), new Dictionary<Guid, decimal>());
        var costs = report.Costs;

        Assert.Equal(ReportCosts.FinanceSource, costs.Source);
        Assert.Equal(2, costs.FinanceOrders);
        Assert.Equal(1, costs.SettledOrders);
        Assert.Equal(0.5m, costs.Coverage);
        // The settled order's records and the other's estimate, apart on the line; the profit's own views hold the same sums.
        Assert.Equal((27.75m, 17m, 10.75m), costs.Lines.Single(line => line.Category == MarketplaceFinanceCategories.Commission) is var fees ? (fees.Amount, fees.OrderLinked, fees.Estimated) : default);
        Assert.Equal((27.75m, 17m, 10.75m), (costs.Commission!.Combined, costs.Commission.Real, costs.Commission.EstimatedForUnsettled));
        // Only the cargo lines of the period's orders; the invoice read as a whole belongs to no order. One way not billed
        // yet is estimated at the store's 98.34.
        Assert.Equal((142.58m, 98.34m), costs.Lines.Single(line => line.Category == MarketplaceFinanceCategories.Cargo) is var carried ? (carried.Amount, carried.Estimated) : default);
        Assert.Equal((142.58m, 44.24m, 98.34m), (costs.Cargo!.Combined, costs.Cargo.Real, costs.Cargo.Estimated!.Value));
        // Trendyol ties no service fee or withholding tax to an order: both orders, settled or not, are estimated; the
        // invoices that cannot be split are covered by those estimates and never added on top.
        Amount(costs, MarketplaceFinanceCategories.ServiceFee, 2 * 13.19m);
        Amount(costs, MarketplaceFinanceCategories.Stoppage, 1.5m);
        Amount(costs, MarketplaceFinanceCategories.Sale, -100m);
        Amount(costs, MarketplaceFinanceCategories.Discount, 5m);
        Assert.DoesNotContain(costs.Lines, line => line.Category == MarketplaceFinanceCategories.Other);
        // Commission, cargo, service fee and withholding tax of the period's orders only.
        Assert.Equal(17m + 44.24m + 26.38m + 1.5m, costs.RealCostTotal);
        var cargo = costs.Lines.Single(line => line.Category == MarketplaceFinanceCategories.Cargo);
        Assert.Equal(44.24m, cargo.OrderLinked);
        Assert.Equal(2, cargo.Records);

        // The records tied to no order of the period, apart: the whole cargo invoice (a deduction, in the total) and the
        // unclassified record (not a deduction). The service fee and withholding tax invoices are covered by the orders'
        // estimates (each cost once).
        Assert.Equal(
            [
                (MarketplaceFinanceCategories.Cargo, true, 40m, 1),
                (MarketplaceFinanceCategories.Other, false, -3m, 1)
            ],
            costs.Unlinked!.Select(line => (line.Category, line.IsCost, line.Amount, line.Records)).ToList());
        Assert.Equal(40m, costs.UnlinkedTotal);
        Assert.Equal(
            [(MarketplaceFinanceCategories.ServiceFee, 9.99m, 1), (MarketplaceFinanceCategories.Stoppage, 1m, 1)],
            costs.CoveredByEstimate!.Select(line => (line.Category, line.Amount, line.Records)).ToList());

        // Order A's shipment was billed; order B's not yet: it is estimated at the store's recent cargo per order.
        var cargoCost = Assert.IsType<ReportCargoCostView>(costs.Cargo);
        Assert.Equal(44.24m, cargoCost.Real);
        Assert.Equal(1, cargoCost.BilledOrders);
        Assert.Equal(1, cargoCost.UnbilledOrders);
        Assert.Equal(98.34m, cargoCost.AveragePerOrder);
        Assert.Equal(2, cargoCost.SampleOrders);
        Assert.Equal(98.34m, cargoCost.Estimated);
        Assert.Equal(44.24m + 98.34m, cargoCost.Combined);

        var commission = Assert.IsType<ReportRealCommissionView>(costs.Commission);
        Assert.Equal(17m, commission.Real);
        Assert.Equal(1, commission.RealOrders);
        Assert.Equal(21.5m, commission.EstimatedForSettled);
        Assert.Equal(10.75m, commission.EstimatedForUnsettled);
        Assert.Equal(27.75m, commission.Combined);
        // The estimate keeps its meaning.
        Assert.Equal(32.25m, report.Commission.EstimatedCommission);

        var channel = Assert.Single(costs.Channels);
        Assert.Equal(ReportCosts.FinanceSource, channel.Source);
        Assert.Equal(17m, channel.RealCommission);
        Assert.Equal(10.75m, channel.EstimatedCommission);
        Assert.Equal(98.34m, channel.EstimatedCargo);
        Assert.Equal(17m + 10.75m + 44.24m + 26.38m + 1.5m + 98.34m, channel.Total);

        var product = Assert.Single(costs.Products);
        Assert.Equal("BAR-1", product.Barcode);
        Assert.Equal(17m, product.Commission);
        Assert.Equal(5m, product.Discount);
        Assert.Equal(2, product.Records);

        Assert.Contains(report.DataNotes, note => note.Contains("cari hesap ekstresinden", StringComparison.Ordinal));
        Assert.Contains(report.DataNotes, note => note.Contains("tahmin yerine gerçek tutarla", StringComparison.Ordinal));
        Assert.Contains(report.DataNotes, note => note.Contains("Sınıflandırılamayan 1", StringComparison.Ordinal));
        Assert.Contains(report.DataNotes, note => note.Contains("ikinci kez eklenmez", StringComparison.Ordinal));
        Assert.Contains(report.DataNotes, note => note.Contains("faturası henüz gelmeyen 1 siparişin kargosu", StringComparison.Ordinal));
    }

    // Live, 5 Nov 2026 ("Bugün"): the previous payment day's service fee (1,079.54) and withholding tax (448.01) invoices
    // and a 5,000 TL advertising budget, all dated today and tied to no order, turned the 20 orders' +4,922 TL into a
    // 633 TL loss. Owner: such deductions are taken out of the profit and shown apart.
    [Fact]
    public void Records_tied_to_no_order_of_the_period_stay_out_of_every_profit_figure_and_are_listed_apart()
    {
        var (input, _, _, store) = ReportFixture();
        var sample = new Dictionary<Guid, ReportCargoSample> { [store] = new(196.68m, 2) };
        var states = new Dictionary<Guid, MarketplaceFinanceSyncState?>
        {
            [store] = new() { TenantId = Guid.NewGuid(), ConnectionId = store, CoveredFrom = input.Period.Start.AddDays(-90), CoveredThrough = input.Period.End.AddDays(1), LastSyncedAt = input.Period.End.AddDays(1) }
        };
        List<ReportFinanceRow> own = [Row(store, Settlements, "1", "Sale", MarketplaceFinanceCategories.Sale, "A-1", "BAR-1", credit: 100m, commission: 18m)];
        List<ReportCargoItemRow> ownCargo = [new() { ConnectionId = store, InvoiceSerialNumber = "INV-1", OrderNumber = "A-1", ShipmentPackageType = "Gönderi Kargo Bedeli", Amount = 34.24m }];
        List<ReportFinanceRow> dated =
        [
            Row(store, Others, "AD-1", "PaymentOrder", MarketplaceFinanceCategories.Advertising, null, null, debt: 5_000m),
            Row(store, Others, "SF-1", TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.ServiceFee, null, null, debt: 1_079.54m),
            Row(store, Others, "ST-1", "Stoppage", MarketplaceFinanceCategories.Stoppage, null, null, debt: 448.01m),
            // A settlement of an order the panel never imported: its commission is no cost of the period's orders either.
            Row(store, Settlements, "Z-1", "Sale", MarketplaceFinanceCategories.Sale, "Z-9", "BAR-9", credit: 80m, commission: 12m)
        ];
        // A cargo line of an order never imported.
        ReportCargoItemRow foreignCargo = new() { ConnectionId = store, InvoiceSerialNumber = "INV-1", OrderNumber = "Z-9", ShipmentPackageType = "Gönderi Kargo Bedeli", Amount = 98.34m };
        ReportBuildResult Build(IReadOnlyList<ReportFinanceRow> rows, IReadOnlyList<ReportCargoItemRow> items)
        {
            var withFinance = input with { Finance = new ReportFinance(rows, items, new HashSet<(Guid, string)> { (store, "INV-1") }, states, sample) };
            var facts = ReportBuilder.Facts(withFinance).Orders;
            return new(ReportBuilder.Build(withFinance, Empty(input), new Dictionary<Guid, decimal>()).Costs, ReportOrderProfit.Build(withFinance, facts));
        }

        var alone = Build(own, ownCargo);
        var both = Build([.. own, .. dated], [.. ownCargo, foreignCargo]);

        // Every figure of the period's orders is what it is without the dated records.
        Assert.Equal(alone.Costs.Lines, both.Costs.Lines);
        Assert.Equal(alone.Costs.Commission, both.Costs.Commission);
        Assert.Equal(alone.Costs.Cargo, both.Costs.Cargo);
        // But the net VAT: the 5,000 TL of advertising is entered with its VAT, which is deducted (owner, 23 Dec 2026).
        Assert.Equal(alone.Costs.NetVat! with { ExpenseVat = alone.Costs.NetVat.ExpenseVat + 833.33m, Net = alone.Costs.NetVat.Net - 833.33m }, both.Costs.NetVat);
        Assert.Equal(alone.Costs.RealCostTotal, both.Costs.RealCostTotal);
        Assert.Equal(alone.Costs.Channels.Select(channel => (channel.RealCommission, channel.EstimatedCommission, channel.EstimatedCargo, channel.Total)),
            both.Costs.Channels.Select(channel => (channel.RealCommission, channel.EstimatedCommission, channel.EstimatedCargo, channel.Total)));
        Assert.Equal(alone.Costs.Products, both.Costs.Products);
        Assert.Equal(alone.Orders.Select(order => order.Profit), both.Orders.Select(order => order.Profit));
        Assert.DoesNotContain(both.Costs.Lines, line => line.Category == MarketplaceFinanceCategories.Advertising);

        // The service fee and withholding tax of both orders are estimated once each (A is settled, B not), never on top
        // of the dated invoices: 2 × 13.19 and 1 % of 150.
        Assert.Equal((26.38m, 26.38m, 0m), Fee(both.Costs, MarketplaceFinanceCategories.ServiceFee));
        Assert.Equal((1.5m, 1.5m, 0m), Fee(both.Costs, MarketplaceFinanceCategories.Stoppage));
        // VAT inside 21.50 + 10.75 commission (A's real 18 + B's estimate), 34.24 + 98.34 cargo, 2 × 13.19 fee and the 5,000 of advertising.
        Assert.Equal(Math.Round((18m + 10.75m + 34.24m + 98.34m + 26.38m + 5_000m) * 20m / 120m, 2, MidpointRounding.AwayFromZero), both.Costs.NetVat!.ExpenseVat);

        // Apart: every deduction tied to no order, with its total; the foreign sale is listed but is no deduction. The
        // service fee and withholding tax invoices, which name no payout to split them by, are covered by the orders'
        // estimates above and taken off nowhere (each cost once).
        Assert.Equal(
            [
                (MarketplaceFinanceCategories.Sale, false, -80m, 1),
                (MarketplaceFinanceCategories.Commission, true, 12m, 1),
                (MarketplaceFinanceCategories.Cargo, true, 98.34m, 1),
                (MarketplaceFinanceCategories.Advertising, true, 5_000m, 1)
            ],
            both.Costs.Unlinked!.Select(line => (line.Category, line.IsCost, line.Amount, line.Records)).ToList());
        Assert.Equal(12m + 98.34m + 5_000m, both.Costs.UnlinkedTotal);
        Assert.Equal(
            [(MarketplaceFinanceCategories.ServiceFee, 1_079.54m, 1), (MarketplaceFinanceCategories.Stoppage, 448.01m, 1)],
            both.Costs.CoveredByEstimate!.Select(line => (line.Category, line.Amount, line.Records)).ToList());
        Assert.Empty(alone.Costs.Unlinked!);
        Assert.Equal(0m, alone.Costs.UnlinkedTotal);
    }

    // Live payout 78500001 (2 Nov 2026): one 488.03 TL platform fee invoice for 37 packages, i.e. 13.19 each.
    [Fact]
    public void A_platform_fee_invoice_is_split_equally_over_the_packages_of_its_payout()
    {
        var store = Guid.NewGuid();
        var invoice = Invoice(store, "SF-1", MarketplaceFinanceCategories.ServiceFee, "Platform Hizmet Bedeli", "PO-1", 39.57m);
        List<ReportPayoutLine> lines =
        [
            // A has two packages, B one; two lines of one package count once; another payout's line is not read.
            new(store, "PO-1", "A", "P-1", "Sale", "Türkiye", 0m, 100m),
            new(store, "PO-1", "A", "P-1", "Sale", "Türkiye", 0m, 20m),
            new(store, "PO-1", "A", "P-2", "Sale", "Türkiye", 0m, 80m),
            new(store, "PO-1", "B", "P-3", "Sale", "Türkiye", 0m, 50m),
            new(store, "PO-1", "C", "P-4", "Return", "Türkiye", 70m, 0m),
            new(store, "PO-2", "D", "P-5", "Sale", "Türkiye", 0m, 90m)
        ];

        var shares = ReportFeeAllocation.Split(invoice, lines)!;

        Assert.Equal([("A", 26.38m), ("B", 13.19m)], shares.Select(share => (share.OrderNumber!, share.Debt)).ToList());
        Assert.All(shares, share => Assert.Equal((MarketplaceFinanceCategories.ServiceFee, "PO-1", "SF-1", "Platform Hizmet Bedeli"), (share.Category, share.PaymentOrderId, share.AllocatedFrom, share.TransactionType)));
    }

    [Fact]
    public void An_international_fee_follows_the_sales_abroad_and_the_withholding_tax_the_sales_less_returns()
    {
        var store = Guid.NewGuid();
        List<ReportPayoutLine> lines =
        [
            new(store, "PO-1", "TR-1", "P-1", "Sale", "Türkiye", 0m, 300m),
            new(store, "PO-1", "SA-1", "P-2", "Sale", "Suudi Arabistan", 0m, 200m),
            new(store, "PO-1", "RO-1", "P-3", "Sale", "Romanya", 0m, 100m),
            // A return taken back in this payout gets its tax back.
            new(store, "PO-1", "TR-0", "P-0", "Return", "Türkiye", 100m, 0m)
        ];

        var international = ReportFeeAllocation.Split(Invoice(store, "UF-1", MarketplaceFinanceCategories.ServiceFee, "Uluslararası Hizmet Bedeli", "PO-1", 15.81m), lines)!;
        // 2 : 1 over the two orders abroad; the rounding left over goes to the largest share.
        Assert.Equal([("SA-1", 10.54m), ("RO-1", 5.27m)], international.Select(share => (share.OrderNumber!, share.Debt)).ToList());

        var tax = ReportFeeAllocation.Split(Invoice(store, "ST-1", MarketplaceFinanceCategories.Stoppage, "E-ticaret Stopajı", "PO-1", 5m), lines)!;
        // 300 : 200 : 100 : -100 over a net 500.
        Assert.Equal([("TR-1", 3m, 0m), ("SA-1", 2m, 0m), ("RO-1", 1m, 0m), ("TR-0", 0m, 1m)], tax.Select(share => (share.OrderNumber!, share.Debt, share.Credit)).ToList());
        Assert.Equal(5m, tax.Sum(share => share.Debt - share.Credit));

        // Thirds that do not round evenly still add up to the invoice.
        List<ReportPayoutLine> thirds = [new(store, "PO-3", "X", "1", "Sale", "Türkiye", 0m, 10m), new(store, "PO-3", "Y", "2", "Sale", "Türkiye", 0m, 10m), new(store, "PO-3", "Z", "3", "Sale", "Türkiye", 0m, 10m)];
        Assert.Equal(1m, ReportFeeAllocation.Split(Invoice(store, "ST-3", MarketplaceFinanceCategories.Stoppage, "E-ticaret Stopajı", "PO-3", 1m), thirds)!.Sum(share => share.Debt));
    }

    [Fact]
    public void An_invoice_whose_payout_lines_are_not_read_or_that_names_no_payout_is_not_split()
    {
        var store = Guid.NewGuid();
        List<ReportPayoutLine> lines = [new(store, "PO-1", "A", "P-1", "Sale", "Türkiye", 0m, 100m)];

        Assert.Null(ReportFeeAllocation.Split(Invoice(store, "SF-9", MarketplaceFinanceCategories.ServiceFee, "Platform Hizmet Bedeli", "PO-9", 13.19m), lines));
        Assert.Null(ReportFeeAllocation.Split(Invoice(store, "SF-N", MarketplaceFinanceCategories.ServiceFee, "Platform Hizmet Bedeli", null, 13.19m), lines));
        // Another store's payout of the same id, and a charge that is not per sale (advertising).
        Assert.Null(ReportFeeAllocation.Split(Invoice(Guid.NewGuid(), "SF-1", MarketplaceFinanceCategories.ServiceFee, "Platform Hizmet Bedeli", "PO-1", 13.19m), lines));
        Assert.Null(ReportFeeAllocation.Split(Invoice(store, "AD-1", MarketplaceFinanceCategories.Advertising, "Reklam Bedeli", "PO-1", 5_000m), lines));
    }

    [Fact]
    public void The_shares_of_a_payout_invoice_replace_the_estimates_of_their_orders()
    {
        var (input, orderA, orderB, store) = ReportFixture();
        var states = new Dictionary<Guid, MarketplaceFinanceSyncState?>
        {
            [store] = new() { TenantId = Guid.NewGuid(), ConnectionId = store, CoveredFrom = input.Period.Start.AddDays(-90), CoveredThrough = input.Period.End.AddDays(1), LastSyncedAt = input.Period.End.AddDays(1) }
        };
        List<ReportPayoutLine> payout = [new(store, "PO-1", "A-1", "P-A", "Sale", "Türkiye", 0m, 100m), new(store, "PO-1", "B-1", "P-B", "Sale", "Türkiye", 0m, 50m)];
        List<ReportFinanceRow> rows =
        [
            Row(store, Settlements, "1", "Sale", MarketplaceFinanceCategories.Sale, "A-1", "BAR-1", credit: 100m, commission: 18m),
            .. ReportFeeAllocation.Split(Invoice(store, "SF-1", MarketplaceFinanceCategories.ServiceFee, "Platform Hizmet Bedeli", "PO-1", 26.38m), payout)!,
            .. ReportFeeAllocation.Split(Invoice(store, "ST-1", MarketplaceFinanceCategories.Stoppage, "E-ticaret Stopajı", "PO-1", 1.20m), payout)!
        ];
        var withFinance = input with { Finance = new ReportFinance(rows, [], new HashSet<(Guid, string)>(), states, new Dictionary<Guid, ReportCargoSample> { [store] = new(196.68m, 2) }) };

        var costs = ReportBuilder.Build(withFinance, Empty(input), new Dictionary<Guid, decimal>()).Costs;
        var orders = ReportOrderProfit.Build(withFinance, ReportBuilder.Facts(withFinance).Orders);

        Assert.Equal((26.38m, 0m, 2), Fee(costs, MarketplaceFinanceCategories.ServiceFee));
        Assert.Equal((1.20m, 0m, 2), Fee(costs, MarketplaceFinanceCategories.Stoppage));
        Assert.Empty(costs.Unlinked!);
        var a = orders.Single(order => order.OrderId == orderA).Costs;
        var b = orders.Single(order => order.OrderId == orderB).Costs;
        Assert.Equal((13.19m, false, 0.80m, false), (a.Single(cost => cost.Key == "serviceFee").Amount, a.Single(cost => cost.Key == "serviceFee").Estimated, a.Single(cost => cost.Key == "stoppage").Amount, a.Single(cost => cost.Key == "stoppage").Estimated));
        Assert.Equal((13.19m, false, 0.40m, false), (b.Single(cost => cost.Key == "serviceFee").Amount, b.Single(cost => cost.Key == "serviceFee").Estimated, b.Single(cost => cost.Key == "stoppage").Amount, b.Single(cost => cost.Key == "stoppage").Estimated));
    }

    // Live, 5 Nov 2026: payout 78600001's service fee (986.86) and withholding tax (448.01) invoices were read at 04:56,
    // its settlement lines only on 6 Nov 05:43. For that day the invoices were taken off Net Kâr on top of the estimates
    // their orders carry. Each cost counts once: the unsplit invoice is covered by the estimate, and once its payout's
    // lines are read its shares replace the estimate.
    [Fact]
    public void A_payout_fee_invoice_whose_lines_are_not_read_yet_is_covered_by_the_estimate_not_charged_twice()
    {
        var (input, _, _, store) = ReportFixture();
        var states = new Dictionary<Guid, MarketplaceFinanceSyncState?>
        {
            [store] = new() { TenantId = Guid.NewGuid(), ConnectionId = store, CoveredFrom = input.Period.Start.AddDays(-90), CoveredThrough = input.Period.End.AddDays(1), LastSyncedAt = input.Period.End.AddDays(1) }
        };
        var serviceFee = Invoice(store, "SF-5", MarketplaceFinanceCategories.ServiceFee, "Platform Hizmet Bedeli", "78600001", 986.86m);
        var stoppage = Invoice(store, "ST-5", MarketplaceFinanceCategories.Stoppage, "E-ticaret Stopajı", "78600001", 448.01m);
        var sale = Row(store, Settlements, "1", "Sale", MarketplaceFinanceCategories.Sale, "A-1", "BAR-1", credit: 100m, commission: 18m);
        ReportSalesView Build(List<ReportFinanceRow> rows) => ReportBuilder.Build(input with { Finance = new ReportFinance(rows, [], new HashSet<(Guid, string)>(), states, new Dictionary<Guid, ReportCargoSample> { [store] = new(196.68m, 2) }) },
            Empty(input), new Dictionary<Guid, decimal>());

        // 5 Nov: the lines are not read, so the invoices cannot be split.
        var before = Build([sale, serviceFee, stoppage]);
        // The two orders' estimates (2 × 13.19 and 1 % of 150) are what is taken off, once.
        Assert.Equal((26.38m, 26.38m, 0), Fee(before.Costs, MarketplaceFinanceCategories.ServiceFee));
        Assert.Equal((1.5m, 1.5m, 0), Fee(before.Costs, MarketplaceFinanceCategories.Stoppage));
        // Not again as a deduction tied to no order: only listed as covered by the estimate.
        Assert.DoesNotContain(before.Costs.Unlinked!, line => line.Category is MarketplaceFinanceCategories.ServiceFee or MarketplaceFinanceCategories.Stoppage);
        Assert.Equal(0m, before.Costs.UnlinkedTotal);
        Assert.Equal([(MarketplaceFinanceCategories.ServiceFee, 986.86m, 1), (MarketplaceFinanceCategories.Stoppage, 448.01m, 1)],
            before.Costs.CoveredByEstimate!.Select(line => (line.Category, line.Amount, line.Records)).ToList());
        Assert.Contains(before.DataNotes, note => note.Contains("1.434,87 ₺", StringComparison.Ordinal) && note.Contains("tahminle karşılandı", StringComparison.Ordinal));

        // 6 Nov: the payout's lines are read; the shares replace the estimates, still once.
        List<ReportPayoutLine> payout = [new(store, "78600001", "A-1", "P-A", "Sale", "Türkiye", 0m, 100m), new(store, "78600001", "B-1", "P-B", "Sale", "Türkiye", 0m, 50m)];
        var after = Build([sale, .. ReportFeeAllocation.Split(serviceFee, payout)!, .. ReportFeeAllocation.Split(stoppage, payout)!]);
        Assert.Equal((986.86m, 0m, 2), Fee(after.Costs, MarketplaceFinanceCategories.ServiceFee));
        Assert.Equal((448.01m, 0m, 2), Fee(after.Costs, MarketplaceFinanceCategories.Stoppage));
        Assert.Empty(after.Costs.Unlinked!);
        Assert.Empty(after.Costs.CoveredByEstimate!);
    }

    private static ReportFinanceRow Invoice(Guid store, string id, string category, string type, string? payout, decimal debt) => new()
    {
        ConnectionId = store,
        Source = Others,
        ExternalId = id,
        RequestedType = category == MarketplaceFinanceCategories.Stoppage ? "Stoppage" : TrendyolFinanceCategorizer.DeductionInvoices,
        TransactionType = type,
        Category = category,
        TransactionDate = new DateTimeOffset(2026, 10, 18, 21, 35, 0, TimeSpan.Zero),
        PaymentOrderId = payout,
        Debt = debt
    };

    private sealed record ReportBuildResult(ReportCostsView Costs, List<ReportOrderProfitView> Orders);

    private static (decimal Amount, decimal Estimated, int Records) Fee(ReportCostsView costs, string category) =>
        costs.Lines.Single(line => line.Category == category) is var line ? (line.Amount, line.Estimated, line.Records) : default;

    [Fact]
    public void Without_a_recent_cargo_sample_the_unbilled_cargo_starts_with_the_starting_amount()
    {
        var (input, _, _, store) = ReportFixture();
        var finance = new ReportFinance(
            [Row(store, Settlements, "1", "Sale", MarketplaceFinanceCategories.Sale, "A-1", "BAR-1", credit: 100m, commission: 18m)], [],
            new HashSet<(Guid, string)>(),
            new Dictionary<Guid, MarketplaceFinanceSyncState?> { [store] = new() { TenantId = Guid.NewGuid(), ConnectionId = store, LastSyncedAt = input.Period.End } });
        var report = ReportBuilder.Build(input with { Finance = finance }, Empty(input), new Dictionary<Guid, decimal>());

        var cargo = Assert.IsType<ReportCargoCostView>(report.Costs.Cargo);
        Assert.Equal(0m, cargo.Real);
        Assert.Equal(2, cargo.UnbilledOrders);
        Assert.Null(cargo.AveragePerOrder);
        Assert.Equal(200m, cargo.Estimated);
        Assert.Contains(report.DataNotes, note => note.Contains("100,00 ₺ başlangıç tutarıyla", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_real_records_the_costs_are_marked_as_estimates_and_hold_no_zeros()
    {
        var (input, _, _, store) = ReportFixture();
        var never = ReportBuilder.Build(input with { Finance = new ReportFinance([], [], new HashSet<(Guid, string)>(), new Dictionary<Guid, MarketplaceFinanceSyncState?> { [store] = null }) },
            Empty(input), new Dictionary<Guid, decimal>());
        Assert.Equal(ReportCosts.EstimateSource, never.Costs.Source);
        Assert.Null(never.Costs.RealCostTotal);
        Assert.Null(never.Costs.Commission);
        Assert.Null(never.Costs.Cargo);
        Assert.Null(never.Costs.Coverage);
        Assert.Null(never.Costs.LastSyncedAt);
        Assert.Empty(never.Costs.Lines);
        Assert.Empty(never.Costs.Channels);
        Assert.Empty(never.Costs.Products);
        Assert.Contains(never.DataNotes, note => note.Contains("henüz okunmadı", StringComparison.Ordinal));

        var noStore = ReportBuilder.Build(input, Empty(input), new Dictionary<Guid, decimal>());
        Assert.Equal(ReportCosts.EstimateSource, noStore.Costs.Source);
        Assert.Contains(noStore.DataNotes, note => note.Contains("canlı Trendyol mağazası yok", StringComparison.Ordinal));
    }

    // Yesterday's orders, before Trendyol wrote any record of them (24 Oct 2026: the owner's reference for 23 Oct had
    // 15 orders, 3,040.19 commission, 1,475.10 cargo at 98.34 an order, 197.85 service fee at 13.19 an order, 34.22
    // international fee on a 570.34 Greek order, 123.85 withholding tax and -53.17 net VAT): everything is estimated
    // from the store's own history instead of being left out.
    [Fact]
    public void A_read_store_without_records_of_the_period_yet_has_its_trendyol_costs_estimated()
    {
        var store = Guid.NewGuid();
        var day = new DateOnly(2026, 10, 23);
        var start = new DateTimeOffset(2026, 10, 22, 21, 0, 0, TimeSpan.Zero);
        var at = start.AddHours(12);
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (lineA, lineB, lineC) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var input = new ReportInput(new ReportPeriod(day, day, start, start.AddDays(1)), ReportBuckets.Day, TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul"),
            new Dictionary<Guid, ReportChannelView> { [store] = new(store, "TRENDYOL", "Trendyol Ravencia", false) },
            [
                new() { Id = a, ConnectionId = store, OrderNumber = "A", DerivedStatus = "SHIPPED", Amount = 1000m, LineValue = 1000m, RealAt = at, OrderedAt = at },
                new() { Id = b, ConnectionId = store, OrderNumber = "B", DerivedStatus = "SHIPPED", Amount = 500m, LineValue = 500m, RealAt = at, OrderedAt = at },
                new() { Id = c, ConnectionId = store, OrderNumber = "C", DerivedStatus = "SHIPPED", Amount = 570.34m, LineValue = 570.34m, RealAt = at, OrderedAt = at, StoreFrontCode = "GR" }
            ],
            new Dictionary<Guid, ReportOrderExtra>(),
            [
                new() { Id = lineA, OrderId = a, Title = "Ceket", Sku = "A", UnitPrice = 1000m, OrderedQuantity = 1m, VatRate = 10m, CostPrice = 400m },
                new() { Id = lineB, OrderId = b, Title = "Bluz", Sku = "B", UnitPrice = 500m, OrderedQuantity = 1m, VatRate = 10m },
                new() { Id = lineC, OrderId = c, Title = "Kaban", Sku = "C", UnitPrice = 570.34m, OrderedQuantity = 1m, VatRate = 10m }
            ],
            new Dictionary<Guid, ReportLineExtra>
            {
                [lineA] = new() { Id = lineA, CommissionType = "number", Commission = "21.5" },
                [lineC] = new() { Id = lineC, CommissionType = "number", Commission = "21.5" }
            }, [], [], new ReportCatalogNames(new Dictionary<Guid, string>(), new Dictionary<Guid, string>()), false);
        var finance = new ReportFinance([], [], new HashSet<(Guid, string)>(),
            new Dictionary<Guid, MarketplaceFinanceSyncState?> { [store] = new() { TenantId = Guid.NewGuid(), ConnectionId = store, LastSyncedAt = start, CoveredFrom = start.AddDays(-90), CoveredThrough = start } },
            new Dictionary<Guid, ReportCargoSample> { [store] = new(983.4m, 10) });

        var costs = ReportBuilder.Build(input with { Finance = finance }, Empty(input), new Dictionary<Guid, decimal>()).Costs;

        Assert.Equal(ReportCosts.FinanceSource, costs.Source);
        // B has no commission: it is taken at the store's rate over A and C (21.5 %).
        Assert.Equal(215m + 122.62m + 107.5m, costs.Commission!.Combined);
        Assert.Equal(295.02m, costs.Cargo!.Combined);
        // 3 × 13.19 + 6 % of the Greek sale; 1 % of the VAT-free sales, the Greek one too (13.64 + 5.18): Trendyol withholds
        // the tax on its European storefronts as well.
        Amount(costs, MarketplaceFinanceCategories.ServiceFee, 73.79m);
        Amount(costs, MarketplaceFinanceCategories.Stoppage, 18.82m);
        Assert.Equal(73.79m, costs.Lines.Single(line => line.Category == MarketplaceFinanceCategories.ServiceFee).Estimated);
        // VAT in the domestic sales (1,500 at 10 %), less the VAT in A's cost (400) and in commission, cargo and the
        // platform fee (20 %; the international fee carries none).
        var vat = Assert.IsType<ReportNetVatView>(costs.NetVat);
        Assert.Equal((136.36m, 36.36m, 129.95m, -29.95m), (vat.SalesVat, vat.ProductCostVat, vat.ExpenseVat, vat.Net));
    }

    private static void Amount(ReportCostsView costs, string category, decimal expected) =>
        Assert.Equal(expected, costs.Lines.Single(line => line.Category == category).Amount);

    // Two delivered Trendyol orders of 15 Oct: A (one line of 100, barcode BAR-1) and B (one line of 50), both with a
    // 21.5% commission on the line.
    // Characterisation of ReportCosts.Build as a whole (before it was split into stages): a read Trendyol store with real,
    // unlinked, covered and itemized cargo records, an unread Trendyol store and a Hepsiburada store costed from its tariff,
    // the same period without any statement, and a period that takes the early return. Every figure of the view is pinned
    // in ReportCosts.golden.json (set MARKETPLACEHUB_UPDATE_REPORT_COSTS_GOLDEN=1 and run this test once to record it; refused on CI).
    [Fact]
    public void The_costs_view_of_a_mixed_period_matches_the_recorded_golden()
    {
        var (input, orderA, orderB, store) = ReportFixture();
        var unread = Guid.Parse("7b2f0c1e-0000-4000-8000-0000000000c1");
        var hepsiburada = Guid.Parse("7b2f0c1e-0000-4000-8000-0000000000c2");
        var (orderC, orderD) = (Guid.Parse("7b2f0c1e-0000-4000-8000-0000000000d1"), Guid.Parse("7b2f0c1e-0000-4000-8000-0000000000d2"));
        var (lineC, lineD) = (Guid.Parse("7b2f0c1e-0000-4000-8000-0000000000e1"), Guid.Parse("7b2f0c1e-0000-4000-8000-0000000000e2"));
        var at = input.Period.Start.AddHours(12);
        var mixed = input with
        {
            Channels = new Dictionary<Guid, ReportChannelView>(input.Channels)
            {
                [unread] = new(unread, "TRENDYOL", "Trendyol Ikinci", false),
                [hepsiburada] = new(hepsiburada, "HEPSIBURADA", "Hepsiburada Ravencia", false)
            },
            Orders =
            [
                .. input.Orders,
                new() { Id = orderC, ConnectionId = unread, OrderNumber = "C-1", DerivedStatus = "DELIVERED", Amount = 80m, LineValue = 80m, RealAt = at, OrderedAt = at },
                new() { Id = orderD, ConnectionId = hepsiburada, OrderNumber = "D-1", DerivedStatus = "DELIVERED", Amount = 240m, LineValue = 240m, RealAt = at, OrderedAt = at }
            ],
            Lines =
            [
                .. input.Lines,
                new() { Id = lineC, OrderId = orderC, Title = "Perde", Sku = "PRD-1", Barcode = "BAR-3", UnitPrice = 80m, OrderedQuantity = 1m, CostPrice = 30m, VatRate = 20m },
                new() { Id = lineD, OrderId = orderD, Title = "Halı", Sku = "HLI-1", Barcode = "BAR-4", UnitPrice = 240m, OrderedQuantity = 1m, CostPrice = 90m, VatRate = 10m, Desi = 4m }
            ],
            LineExtras = new Dictionary<Guid, ReportLineExtra>(input.LineExtras)
            {
                [lineC] = new() { Id = lineC, CommissionType = "number", Commission = "18" },
                [lineD] = new() { Id = lineD, CommissionType = "number", Commission = "15" }
            }
        };
        var finance = new ReportFinance(
            [
                Row(store, Settlements, "1", "Sale", MarketplaceFinanceCategories.Sale, "A-1", "BAR-1", credit: 100m, commission: 18m),
                Row(store, Settlements, "2", "Discount", MarketplaceFinanceCategories.Discount, "A-1", "BAR-1", debt: 5m, commission: 1m),
                Row(store, Settlements, "2b", "Coupon", MarketplaceFinanceCategories.Coupon, "A-1", "BAR-1", debt: 2.5m),
                Row(store, Others, "3", TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.ServiceFee, null, null, debt: 9.99m),
                Row(store, Others, "4", "Stoppage", MarketplaceFinanceCategories.Stoppage, null, null, debt: 1m),
                Row(store, Others, "4b", TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.ServiceFee, "B-1", null, debt: 6.5m),
                Row(store, Others, "INV-1", TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.Cargo, null, null, debt: 500m),
                Row(store, Others, "INV-2", TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.Cargo, null, null, debt: 40m),
                Row(store, Others, "5", "FinancialItem", MarketplaceFinanceCategories.Other, null, null, credit: 3m),
                Row(store, Others, "6", TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.Commission, null, null, debt: 17m),
                Row(store, Others, "AD-1", "PaymentOrder", MarketplaceFinanceCategories.Advertising, null, null, debt: 250m),
                Row(store, Settlements, "Z-1", "Sale", MarketplaceFinanceCategories.Sale, "Z-9", "BAR-9", credit: 80m, commission: 12m)
            ],
            [
                new ReportCargoItemRow { ConnectionId = store, InvoiceSerialNumber = "INV-1", OrderNumber = "A-1", ShipmentPackageType = "Gönderi Kargo Bedeli", Amount = 34.24m },
                new ReportCargoItemRow { ConnectionId = store, InvoiceSerialNumber = "INV-1", OrderNumber = "B-1", ShipmentPackageType = "İade Kargo Bedeli", Amount = 10m },
                new ReportCargoItemRow { ConnectionId = store, InvoiceSerialNumber = "INV-1", OrderNumber = "Z-9", ShipmentPackageType = "Gönderi Kargo Bedeli", Amount = 98.34m }
            ],
            new HashSet<(Guid, string)> { (store, "INV-1") },
            new Dictionary<Guid, MarketplaceFinanceSyncState?>
            {
                [store] = new() { TenantId = Guid.NewGuid(), ConnectionId = store, CoveredFrom = input.Period.Start.AddDays(-90), CoveredThrough = input.Period.End.AddDays(1), LastSyncedAt = input.Period.End.AddDays(1) }
            },
            new Dictionary<Guid, ReportCargoSample> { [store] = new(196.68m, 2) });
        var labels = new Dictionary<Guid, string> { [store] = "store", [orderA] = "orderA", [orderB] = "orderB" };
        string Costs(ReportInput period)
        {
            var json = JsonSerializer.Serialize(ReportCosts.Build(period, ReportBuilder.Facts(period).Orders), new JsonSerializerOptions { WriteIndented = true });
            foreach (var (id, label) in labels) json = json.Replace(id.ToString(), label, StringComparison.OrdinalIgnoreCase);
            return json.ReplaceLineEndings("\n");
        }

        var actual = string.Join("\n", "# mixed, read", Costs(mixed with { Finance = finance }), "# mixed, no statement", Costs(mixed), "# no statement, no tariff orders", Costs(input));
        var path = Path.Combine(TestRepository.TestProject(), "ReportCosts.golden.json");
        if (Environment.GetEnvironmentVariable("MARKETPLACEHUB_UPDATE_REPORT_COSTS_GOLDEN") == "1")
        {
            // As for the goldens (GoldenUpdatePolicy): nobody reads a file rewritten on CI, and writing compares nothing.
            Assert.False(string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase),
                "ReportCosts.golden.json is not rewritten on CI (CI=true): write it locally, read the diff, commit it.");
            File.WriteAllText(path, actual + "\n");
            return;
        }
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n").TrimEnd('\n'), actual);
    }

    private static (ReportInput Input, Guid OrderA, Guid OrderB, Guid Store) ReportFixture()
    {
        var store = Guid.NewGuid();
        var day = new DateOnly(2026, 10, 15);
        var start = new DateTimeOffset(2026, 10, 14, 21, 0, 0, TimeSpan.Zero);
        var period = new ReportPeriod(day, day, start, start.AddDays(1));
        var orderA = Guid.NewGuid();
        var orderB = Guid.NewGuid();
        var lineA = Guid.NewGuid();
        var lineB = Guid.NewGuid();
        var at = start.AddHours(12);
        var channels = new Dictionary<Guid, ReportChannelView> { [store] = new(store, "TRENDYOL", "Trendyol Ravencia", false) };
        var orders = new List<ReportOrderRow>
        {
            new() { Id = orderA, ConnectionId = store, OrderNumber = "A-1", DerivedStatus = "DELIVERED", Amount = 100m, LineValue = 100m, RealAt = at, OrderedAt = at },
            new() { Id = orderB, ConnectionId = store, OrderNumber = "B-1", DerivedStatus = "DELIVERED", Amount = 50m, LineValue = 50m, RealAt = at, OrderedAt = at }
        };
        var lines = new List<ReportLineRow>
        {
            new() { Id = lineA, OrderId = orderA, Title = "Kılıf", Sku = "KLF-1", Barcode = "BAR-1", UnitPrice = 100m, OrderedQuantity = 1m },
            new() { Id = lineB, OrderId = orderB, Title = "Örtü", Sku = "ORT-1", Barcode = "BAR-2", UnitPrice = 50m, OrderedQuantity = 1m }
        };
        var extras = new Dictionary<Guid, ReportLineExtra>
        {
            [lineA] = new() { Id = lineA, CommissionType = "number", Commission = "21.5" },
            [lineB] = new() { Id = lineB, CommissionType = "number", Commission = "21.5" }
        };
        var timezone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");
        var input = new ReportInput(period, ReportBuckets.Day, timezone, channels, orders, new Dictionary<Guid, ReportOrderExtra>(), lines, extras, [], [],
            new ReportCatalogNames(new Dictionary<Guid, string>(), new Dictionary<Guid, string>()), false);
        return (input, orderA, orderB, store);
    }

    private static ReportInput Empty(ReportInput input) =>
        input with { Period = new ReportPeriod(input.Period.From.AddDays(-1), input.Period.To.AddDays(-1), input.Period.Start.AddDays(-1), input.Period.Start), Orders = [], Lines = [], LineExtras = new Dictionary<Guid, ReportLineExtra>(), Finance = null };

    private static ReportFinanceRow Row(Guid store, string source, string id, string type, string category, string? orderNumber, string? barcode,
        decimal debt = 0m, decimal credit = 0m, decimal? commission = null) => new()
        {
            ConnectionId = store,
            Source = source,
            ExternalId = id,
            RequestedType = type,
            Category = category,
            TransactionDate = new DateTimeOffset(2026, 10, 15, 9, 0, 0, TimeSpan.Zero),
            OrderNumber = orderNumber,
            Barcode = barcode,
            Debt = debt,
            Credit = credit,
            CommissionAmount = commission
        };

    private static RemoteStatementRecord Record(string id, string source, string requestedType, string? type = null, string? orderNumber = null,
        decimal debt = 0m, decimal credit = 0m, decimal? commission = null) =>
        new(id, source, requestedType, null, type, new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero), null, orderNumber, null, null, debt, credit, null, commission, null, null, null,
            JsonSerializer.Serialize(new { id, requestedType, debt, credit }));
}
