using System.Xml.Linq;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class N11SettlementTests
{
    // Shaped as https://api.n11.com/ws/SettlementService.wsdl types the answers.
    private const string List = """
        <GetSettlementListResponse xmlns="http://www.n11.com/ws/schemas"><result><status>success</status></result>
          <settlementListData><settlementList><paymentAmount>1200.50</paymentAmount><deductionAmount>200.10</deductionAmount><settlementAmount>1000.40</settlementAmount>
            <settlementDate>05/11/2026</settlementDate><remittanceDate>06/11/2026</remittanceDate><status>ODEME_BEKLENIYOR</status></settlementList>
            <settlementList><paymentAmount>10</paymentAmount><deductionAmount>0</deductionAmount><settlementAmount>10</settlementAmount><settlementDate>2026-10-29</settlementDate></settlementList>
            <metadata><currentPage>0</currentPage><pageSize>100</pageSize><totalCount>2</totalCount><pageCount>1</pageCount></metadata></settlementListData>
        </GetSettlementListResponse>
        """;

    private const string Detail = """
        <GetSettlementDetailResponse xmlns="http://www.n11.com/ws/schemas"><result><status>success</status></result>
          <settlementDetail><settlement><salesAmount>1200.50</salesAmount><status>ODEME_BEKLENIYOR</status></settlement>
            <orderItemSettlementDataList><orderItemSettlements><orderItemSettlement>
              <adFee>5</adFee><adFeeVat>1</adFeeVat><buyerEmail>alici@example.com</buyerEmail><buyerName>Ad Soyad</buyerName><commission>150.25</commission>
              <completedDate>01/11/2026 14:20</completedDate><deductionAmount>200.10</deductionAmount><orderItemId>998877</orderItemId><orderNumber>205512345678</orderNumber>
              <paymentAmount>1200.50</paymentAmount><paymentDate>06/11/2026</paymentDate><remittanceDate>06/11/2026</remittanceDate><sellerCouponDiscount>0</sellerCouponDiscount>
              <sellerDiscount>10</sellerDiscount><settlementAmount>1000.40</settlementAmount><settlementDate>05/11/2026</settlementDate><serviceFee>20</serviceFee><serviceFeeVat>4</serviceFeeVat>
              <cargoPrice>9.85</cargoPrice></orderItemSettlement></orderItemSettlements>
              <metadata><currentPage>0</currentPage><pageSize>100</pageSize><totalCount>1</totalCount><pageCount>1</pageCount></metadata></orderItemSettlementDataList>
          </settlementDetail>
        </GetSettlementDetailResponse>
        """;

    [Fact]
    public void A_settlement_list_gives_each_days_totals_and_dates()
    {
        var page = N11SettlementMapper.Days(XElement.Parse(List), 0);
        Assert.Equal(1, page.PageCount);
        Assert.Equal(2, page.Items.Count);
        var day = page.Items[0];
        Assert.Equal(new DateOnly(2026, 11, 5), day.SettlementDate);
        Assert.Equal(new DateOnly(2026, 11, 6), day.RemittanceDate);
        Assert.Equal(1000.40m, day.SettlementAmount);
        Assert.Equal("ODEME_BEKLENIYOR", day.Status);
        Assert.Equal(new DateOnly(2026, 10, 29), page.Items[1].SettlementDate);
        Assert.Null(page.Items[1].RemittanceDate);
    }

    [Fact]
    public void A_days_lines_keep_the_money_and_dates_and_never_the_buyer()
    {
        var page = N11SettlementMapper.Items(XElement.Parse(Detail), 0);
        Assert.Equal("ODEME_BEKLENIYOR", page.Status);
        var line = Assert.Single(page.Items);
        Assert.Equal("998877", line.OrderItemId);
        Assert.Equal("205512345678", line.OrderNumber);
        Assert.Equal(150.25m, line.Commission);
        Assert.Equal(24m, line.ServiceFee);
        Assert.Equal(6m, line.AdFee);
        Assert.Equal(10m, line.Discount);
        Assert.Equal(1000.40m, line.SettlementAmount);
        Assert.Equal(new DateOnly(2026, 11, 6), line.RemittanceDate);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 11, 20, 0, TimeSpan.Zero), line.CompletedAt);
        Assert.DoesNotContain("alici@example.com", line.RawJson);
        Assert.DoesNotContain("Ad Soyad", line.RawJson);
        Assert.Contains("\"orderItemId\":\"998877\"", line.RawJson);
        Assert.Equal("2026-11-05", N11HttpClient.SettlementDate(new DateOnly(2026, 11, 5)));
        Assert.Equal("998877:20261105", N11SettlementSyncJobHandler.ExternalId("998877", new DateOnly(2026, 11, 5)));
    }

    [Theory]
    // Only a word that says paid or sent makes it paid; past its day any other is unknown (L19-2; today 4 Nov 2026).
    [InlineData("ODENDI", "2026-11-06", PayoutBuilder.Paid)]
    [InlineData("ODEME_BEKLENIYOR", "2026-11-01", PayoutBuilder.Unknown)]
    [InlineData("ODEME_BEKLENIYOR", "2026-11-06", PayoutBuilder.Expected)]
    [InlineData("Ödeme Yapıldı", "2026-11-06", PayoutBuilder.Paid)]
    [InlineData("Paid", "2026-11-06", PayoutBuilder.Paid)]
    [InlineData("Başarılı", "2026-11-01", PayoutBuilder.Paid)]
    // A whole word only: these say the opposite.
    [InlineData("Başarısız", "2026-11-01", PayoutBuilder.Unknown)]
    [InlineData("unpaid", "2026-11-01", PayoutBuilder.Unknown)]
    [InlineData("unpaid", "2026-11-06", PayoutBuilder.Expected)]
    [InlineData("Unsuccessful", "2026-11-01", PayoutBuilder.Unknown)]
    [InlineData("Success", "2026-11-01", PayoutBuilder.Paid)]
    [InlineData("Success", "2026-11-06", PayoutBuilder.Expected)]
    [InlineData("Wait_Remittance", "2026-10-28", PayoutBuilder.Unknown)]
    [InlineData("TAMAM", "2026-11-01", PayoutBuilder.Unknown)]
    [InlineData("TAMAM", "2026-11-06", PayoutBuilder.Expected)]
    public void An_n11_line_is_paid_only_once_n11_says_so(string status, string remitted, string expected)
    {
        var row = new PayoutRow
        {
            ConnectionId = Guid.CreateVersion7(),
            PlatformCode = "N11",
            Source = N11SettlementSyncJobHandler.Source,
            ExternalId = "1:20261105",
            RequestedType = N11SettlementSyncJobHandler.RequestedType,
            TransactionType = status,
            Category = MarketplaceFinanceCategories.Sale,
            Credit = 1200.50m,
            Debt = 200.10m,
            SellerRevenue = 1000.40m,
            PaymentDate = PayoutBuilder.DayStart(DateOnly.Parse(remitted, System.Globalization.CultureInfo.InvariantCulture))
        };
        Assert.Equal(expected, PayoutBuilder.Status(row, new DateOnly(2026, 11, 4)));
        Assert.Equal(1000.40m, PayoutBuilder.Net(row));
    }

    [Theory]
    // n11 pays on Thursdays: a sent record keeps its transfer day (Friday 30 Oct 2026, after the 29 Oct holiday); a
    // waiting one is due the Thursday on or after its remittance day (Wednesday 11 Nov 2026: paid Thursday 12 Nov).
    [InlineData("Success", "2026-10-30", "2026-10-30")]
    [InlineData("Wait_Remittance", "2026-11-11", "2026-11-12")]
    [InlineData("Wait_Remittance", "2026-11-12", "2026-11-12")]
    public void An_n11_record_is_due_on_its_transfer_day_or_the_next_thursday(string status, string remitted, string due)
    {
        var row = new PayoutRow
        {
            ConnectionId = Guid.CreateVersion7(),
            PlatformCode = "N11",
            Source = N11SettlementSyncJobHandler.Source,
            ExternalId = "1:20261108",
            TransactionType = status,
            PaymentDate = PayoutBuilder.DayStart(DateOnly.Parse(remitted, System.Globalization.CultureInfo.InvariantCulture))
        };
        Assert.Equal(DateOnly.Parse(due, System.Globalization.CultureInfo.InvariantCulture), PayoutBuilder.DueDay(row));
        // On the Thursday itself a waiting record is still expected.
        if (status != "Success") Assert.Equal(PayoutBuilder.Expected, PayoutBuilder.Status(row, new DateOnly(2026, 11, 12)));
    }

    // n11 lists a sale (+799) and its return (-799) of the same order item on one day: both are stored, the day nets to 0;
    // the same line listed twice is stored once.
    [Fact]
    public void A_sale_and_its_return_on_one_day_are_two_records()
    {
        var day = new DateOnly(2026, 11, 5);
        RemoteSettlementItem Line(decimal amount) => new("998877", "205512345678", 20m, 0m, 0m, 0m, 0m, 0m, amount, amount, null, day, day, day, $"{{\"a\":{amount}}}");

        var records = N11SettlementSyncJobHandler.Records([Line(799m), Line(-799m), Line(799m)], day);

        Assert.Equal(["998877:20261105", "998877:RETURN:20261105"], records.Select(x => x.Id));
        Assert.Equal(0m, records.Sum(x => x.Line.SettlementAmount));
    }

    // Live 15 Nov 2026: after a reset only the 45-day list (from 30 Sep) came back; the store's orders reach to 11 Aug.
    [Fact]
    public void Older_settlement_days_are_read_in_slices_back_to_the_oldest_order()
    {
        var lookback = new DateOnly(2026, 9, 30);
        var oldest = new DateOnly(2026, 8, 11);

        var first = N11SettlementSyncJobHandler.NextBackfillWindow(null, lookback, oldest, 45);
        Assert.Equal(new(new DateOnly(2026, 8, 16), new DateOnly(2026, 9, 29), false), first);
        var second = N11SettlementSyncJobHandler.NextBackfillWindow(first!.Start, lookback, oldest, 45);
        Assert.Equal(new(oldest, new DateOnly(2026, 8, 15), true), second);
        // Done: nothing older than the oldest order is asked for.
        Assert.Null(N11SettlementSyncJobHandler.NextBackfillWindow(second!.Start, lookback, oldest, 45));
        // An order found older later carries the read on from where it stopped.
        Assert.Equal(new(new DateOnly(2026, 8, 1), new DateOnly(2026, 8, 10), true), N11SettlementSyncJobHandler.NextBackfillWindow(oldest, lookback, new DateOnly(2026, 8, 1), 45));
        // No orders, or every order inside the regular list: nothing to read.
        Assert.Null(N11SettlementSyncJobHandler.NextBackfillWindow(null, lookback, null, 45));
        Assert.Null(N11SettlementSyncJobHandler.NextBackfillWindow(null, lookback, new DateOnly(2026, 10, 2), 45));
    }
}
