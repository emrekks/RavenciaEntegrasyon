using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Jobs.Handlers;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 1 Jan 2027: a returned sale's commission counts as given back for 30 days after the return, until the marketplace's own record
// says so; then the records count as they are. 600 TL of two pieces, 120 TL of recorded commission.
public sealed class ReportCommissionRefundTests
{
    private static readonly Guid Store = Guid.NewGuid();
    private static readonly Guid Id = Guid.NewGuid();
    private static readonly DateTimeOffset Accepted = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private static ReportInput Input(string platform, decimal returned, int daysLater, bool refundRecorded = false, ReturnClaimStatus status = ReturnClaimStatus.Approved)
    {
        var line = Guid.NewGuid();
        var start = new DateTimeOffset(2026, 11, 3, 21, 0, 0, TimeSpan.Zero);
        var at = start.AddHours(12);
        var trendyol = platform == "TRENDYOL";
        ReportFinanceRow Row(string id, string type, string category, decimal debt, decimal credit, decimal commission) => new()
        {
            ConnectionId = Store,
            Source = TrendyolFinanceRequestContract.Settlements,
            ExternalId = id,
            RequestedType = type,
            Category = category,
            TransactionDate = at,
            OrderNumber = "R",
            Debt = debt,
            Credit = credit,
            CommissionAmount = commission
        };
        List<ReportFinanceRow> rows = [Row("s", "Sale", MarketplaceFinanceCategories.Sale, 0m, 600m, 120m)];
        if (refundRecorded) rows.Add(Row("r", "Return", MarketplaceFinanceCategories.Return, 300m * returned, 0m, 60m * returned));
        return new(new ReportPeriod(new DateOnly(2026, 11, 4), new DateOnly(2026, 11, 4), start, start.AddDays(1)), ReportBuckets.Day, TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul"),
            new Dictionary<Guid, ReportChannelView> { [Store] = new(Store, platform, platform, false) },
            [new() { Id = Id, ConnectionId = Store, OrderNumber = "R", DerivedStatus = "DELIVERED", Amount = 600m, LineValue = 600m, LineBack = 300m * returned, RealAt = at, OrderedAt = at, StoreFrontCode = "TR" }],
            new Dictionary<Guid, ReportOrderExtra>(),
            [new() { Id = line, OrderId = Id, Title = "Ceket", Sku = "A", UnitPrice = 300m, OrderedQuantity = 2m, AcceptedReturnQuantity = returned, VatRate = 20m, CostPrice = 100m }],
            new Dictionary<Guid, ReportLineExtra> { [line] = new() { Id = line, CommissionType = "number", Commission = "18", CommissionRate = "18" } },
            returned > 0 ? [new() { OrderId = Id, ConnectionId = Store, Status = status, AcceptedAt = Accepted }] : [], [],
            new ReportCatalogNames(new Dictionary<Guid, string>(), new Dictionary<Guid, string>()), false,
            Finance: trendyol ? new ReportFinance(rows, [], new HashSet<(Guid, string)>(), new Dictionary<Guid, MarketplaceFinanceSyncState?> { [Store] = null }, new Dictionary<Guid, ReportCargoSample>()) : null,
            OrderCommissions: trendyol ? null : new Dictionary<Guid, decimal> { [Id] = refundRecorded ? 120m - 60m * returned : 120m },
            RefundedCommissions: refundRecorded ? new HashSet<Guid> { Id } : null,
            Now: Accepted.AddDays(daysLater));
    }

    private static (decimal? Order, bool Estimated, string? Source, decimal Real, decimal Combined) Read(ReportInput input)
    {
        var cost = Assert.Single(ReportOrderProfit.Build(input, ReportBuilder.Facts(input).Orders)).Costs.Single(item => item.Key == "commission");
        var previous = input with { Orders = [], Lines = [], LineExtras = new Dictionary<Guid, ReportLineExtra>(), OrderCommissions = null, Finance = null, Claims = [] };
        var costs = ReportBuilder.Build(input, previous, new Dictionary<Guid, decimal>()).Costs;
        var commission = costs.Commission!;
        // The sales report and the order profit say the same number, and a Trendyol cost line too.
        Assert.Equal(cost.Amount, commission.Combined);
        if (costs.Lines.SingleOrDefault(item => item.Category == MarketplaceFinanceCategories.Commission) is { } row) Assert.Equal(cost.Amount, row.Amount);
        return (cost.Amount, cost.Estimated, cost.Source, commission.Real, commission.Combined);
    }

    [Theory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("PAZARAMA")]
    [InlineData("N11")]
    public void AReturnsCommission_CountsAsGivenBackForThirtyDays_ThenAsRecorded(string platform)
    {
        // Both pieces back: nothing of the commission is left; one of two: half.
        Assert.Equal((0m, true, ReportCommissionRefunds.Detail, 0m, 0m), Read(Input(platform, returned: 2m, daysLater: 3)));
        Assert.Equal((60m, true, ReportCommissionRefunds.Detail, 0m, 60m), Read(Input(platform, returned: 1m, daysLater: 29)));
        // No record came within 30 days: what the marketplace charged is what it cost.
        var over = Read(Input(platform, returned: 1m, daysLater: 30));
        Assert.Equal((120m, false, 120m), (over.Order, over.Estimated, over.Real));
        // The record came: it counts as it is, at once.
        var recorded = Read(Input(platform, returned: 1m, daysLater: 3, refundRecorded: true));
        Assert.Equal((60m, false, 60m), (recorded.Order, recorded.Estimated, recorded.Real));
        // No return, or one refused: the record as before.
        Assert.Equal((120m, false), (Read(Input(platform, returned: 0m, daysLater: 3)).Order, Read(Input(platform, returned: 0m, daysLater: 3)).Estimated));
        Assert.Equal(120m, Read(Input(platform, returned: 1m, daysLater: 3, status: ReturnClaimStatus.Rejected)).Order);
    }

    [Fact]
    public void AVatCorrectionIsNoProofOfARefund()
    {
        var order = new ReportMarketplaceCommissions.Order(Id, Store, "HEPSIBURADA", "R", 1, ["P"]);
        ReportMarketplaceCommissions.Record Of(string type, string category) => new(Store, HepsiburadaFinanceSyncJobHandler.Source, type, type, category, "R", "P", 0m, 5m, null);
        Assert.Empty(ReportCommissionRefunds.Refunded([order], [Of("Commission", "COMMISSION"), Of("CommissionCorrection", "COMMISSION")]));
        foreach (var type in new[] { "CommissionRefund", "CommissionInvoiceRefund", "OverseasCommissionRefund" })
            Assert.Equal([Id], ReportCommissionRefunds.Refunded([order], [Of("Commission", "COMMISSION"), Of(type, "COMMISSION")]));
    }
}
