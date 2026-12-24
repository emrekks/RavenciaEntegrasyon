using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L22-4: Genel Bakış summed the raw estimates and rounded the sum; Sipariş Kârlılığı rounds each order, as Hepsiburada bills each
// (live, Nov 2026: 13.19 TL a record, not 13.188).
public sealed class ReportEstimateRoundingTests
{
    private static readonly Guid Hepsiburada = Guid.NewGuid(), Trendyol = Guid.NewGuid();

    [Fact]
    public void Fifty_hepsiburada_orders_cost_fifty_times_the_billed_service_fee()
    {
        var costs = Costs(Input(Enumerable.Repeat((Hepsiburada, 600m), 50)));
        Assert.Equal(659.50m, costs.Lines.Single(line => line.Category == MarketplaceFinanceCategories.ServiceFee).Estimated);
        Assert.Equal(659.50m, costs.Channels.Single().Amounts.Single(amount => amount.Category == MarketplaceFinanceCategories.ServiceFee).Amount);
    }

    [Fact]
    public void Every_estimated_charge_adds_up_to_the_order_profits()
    {
        var input = Input([.. Enumerable.Repeat((Hepsiburada, 333.33m), 7), .. Enumerable.Repeat((Trendyol, 456.78m), 7), .. Enumerable.Repeat((Trendyol, 465.92m), 3)]);
        var costs = Costs(input);
        var orders = ReportOrderProfit.Build(input, ReportBuilder.Facts(input).Orders);
        decimal Orders(string key) => orders.SelectMany(order => order.Costs).Where(cost => cost.Key == key).Sum(cost => cost.Amount!.Value);

        Assert.Equal(Orders("serviceFee"), costs.Lines.Single(line => line.Category == MarketplaceFinanceCategories.ServiceFee).Estimated);
        Assert.Equal(Orders("stoppage"), costs.Lines.Single(line => line.Category == MarketplaceFinanceCategories.Stoppage).Estimated);
        Assert.Equal(Orders("cargo"), costs.Channels.Sum(channel => channel.EstimatedCargo));
        Assert.Equal(Orders("cargo"), costs.Cargo!.Combined);
    }

    private static ReportCostsView Costs(ReportInput input) => ReportCosts.Build(input, ReportBuilder.Facts(input).Orders);

    private static ReportInput Input(IEnumerable<(Guid Store, decimal Amount)> sales)
    {
        var day = new DateOnly(2026, 11, 10);
        var start = new DateTimeOffset(2026, 11, 9, 21, 0, 0, TimeSpan.Zero);
        var at = start.AddHours(12);
        var rows = sales.Select((sale, index) => (Id: Guid.NewGuid(), Number: $"S-{index}", sale.Store, sale.Amount)).ToList();
        return new ReportInput(new ReportPeriod(day, day, start, start.AddDays(1)), ReportBuckets.Day, TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul"),
            new Dictionary<Guid, ReportChannelView> { [Hepsiburada] = new(Hepsiburada, "HEPSIBURADA", "Hepsiburada", false), [Trendyol] = new(Trendyol, "TRENDYOL", "Trendyol", false) },
            [.. rows.Select(row => new ReportOrderRow { Id = row.Id, ConnectionId = row.Store, OrderNumber = row.Number, DerivedStatus = "DELIVERED", Amount = row.Amount, LineValue = row.Amount, RealAt = at, OrderedAt = at, /* a micro-export sale: 6 % more */ StoreFrontCode = row.Amount == 465.92m ? "GR" : "TR" })],
            new Dictionary<Guid, ReportOrderExtra>(),
            [.. rows.Select(row => new ReportLineRow { Id = Guid.NewGuid(), OrderId = row.Id, Title = "Bluz", Sku = "B", UnitPrice = row.Amount, OrderedQuantity = 1m, VatRate = 10m })],
            new Dictionary<Guid, ReportLineExtra>(), [], [.. rows.Where(row => row.Store == Hepsiburada).Select(row => new ReportPackageRow { Id = Guid.NewGuid(), OrderId = row.Id, CargoProvider = "hepsiJET" })],
            new ReportCatalogNames(new Dictionary<Guid, string>(), new Dictionary<Guid, string>()), false,
            Finance: new ReportFinance([], [], new HashSet<(Guid, string)>(),
                new Dictionary<Guid, MarketplaceFinanceSyncState?> { [Trendyol] = new() { ConnectionId = Trendyol, CoveredThrough = start.AddDays(1) } },
                // A tariff that is no whole kuruş per order.
                new Dictionary<Guid, ReportCargoSample> { [Trendyol] = new(295.01m, 3) }));
    }
}
