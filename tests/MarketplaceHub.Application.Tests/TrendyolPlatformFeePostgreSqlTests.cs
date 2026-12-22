using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The platform service fee of the same orders on both screens (Hakediş's estimate and Sipariş Kârlılığı), read through
// the services: before Trendyol's invoice they agree, after it each order carries its own tariff.
[Collection("postgres-integration")]
public sealed class TrendyolPlatformFeePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Monday 7 Dec 2026 12:00 Istanbul; the orders are of Thursday 3 Dec 00:30 Istanbul (2 Dec in UTC).
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Ordered = new(2026, 12, 2, 21, 30, 0, TimeSpan.Zero);
    private static readonly DateOnly Day = new(2026, 12, 3);
    private const string Share = "Trendyol faturasının bu siparişe hesaplanan payı";

    private static readonly (string Number, string Snapshot, decimal Fee, string Source)[] Orders =
    [
        ("SAME", TrendyolPlatformFeeTests.Snapshot(Ordered.AddHours(14), package: "PK-SAME"), 5.99m, "Bugün Kargoda, aynı gün kargolandı: 4,99 ₺ + KDV"),
        ("LATE", TrendyolPlatformFeeTests.Snapshot(Ordered.AddHours(38), package: "PK-LATE"), 13.19m, "Bugün Kargoda ama aynı gün kargolanmadı: 10,99 ₺ + KDV"),
        ("UNKNOWN", TrendyolPlatformFeeTests.Snapshot(null, package: "PK-UNKNOWN"), 13.19m, "Kargo günü belli değil, 10,99 ₺ + KDV sayıldı; yalnız sipariş günü kargolanan paket 4,99 ₺ + KDV öder"),
        ("PLAIN", "{}", 13.19m, "Sipariş başına 10,99 ₺ + KDV"),
        ("SPLIT", TrendyolPlatformFeeTests.Snapshot(Ordered.AddHours(14), package: "PK-SPLIT"), 19.18m, "1 paket 4,99 ₺ + KDV, 1 paket 10,99 ₺ + KDV; kargo günü belli olmayan paket 10,99 ₺ + KDV sayıldı")
    ];

    [PostgreSqlFact]
    public async Task Both_screens_estimate_the_same_fee_and_the_invoice_is_shared_by_it()
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ty-fee-{Guid.NewGuid():N}"[..20], DisplayName = "ty-fee", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var trendyol = Connection(tenant.Id, "TRENDYOL");
        var hepsiburada = Connection(tenant.Id, "HEPSIBURADA");
        await using (var seed = fixture.CreateContext())
        {
            seed.AddRange(tenant, trendyol, hepsiburada);
            seed.Add(new MarketplaceFinanceSyncState { TenantId = tenant.Id, ConnectionId = trendyol.Id, CoveredFrom = Now.AddDays(-90), CoveredThrough = Now, LastSyncedAt = Now });
            foreach (var (number, snapshot, _, _) in Orders)
            {
                seed.AddRange(NewOrder(tenant.Id, trendyol.Id, number, snapshot));
                seed.Add(Record(tenant.Id, trendyol.Id, $"s-{number}", TrendyolFinanceRequestContract.Settlements, "Sale", MarketplaceFinanceCategories.Sale, number, credit: 100m));
            }
            // SPLIT went out in a second package too.
            seed.Add(Record(tenant.Id, trendyol.Id, "s-SPLIT-2", TrendyolFinanceRequestContract.Settlements, "Sale", MarketplaceFinanceCategories.Sale, "SPLIT", credit: 100m, package: "PK-SPLIT-2"));
            // The mark on another marketplace's order changes nothing there.
            seed.AddRange(NewOrder(tenant.Id, hepsiburada.Id, "HB-1", Orders[0].Snapshot));
            seed.AddRange(NewOrder(tenant.Id, hepsiburada.Id, "HB-2", "{}"));
            await seed.SaveChangesAsync();
        }
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var view = (await new PayoutsService(db, new FixedClock(Now)).SummaryAsync(tenant.Id, new PayoutQuery([], null, false), CancellationToken.None)).Value!;
                var fees = view.Upcoming.SelectMany(group => group.Estimates ?? []).Where(x => x.Kind == "PLATFORM_FEE").Select(x => (x.Count, x.Rate, x.Amount)).ToList();
                Assert.Equal([(4, (decimal?)13.19m, 52.76m), (2, (decimal?)5.99m, 11.98m)], fees);
            }
            var before = await FeesAsync(tenant.Id);
            Assert.All(Orders, order => Assert.Equal((order.Fee, true, order.Source), before[order.Number]));
            Assert.Equal(before["HB-2"], before["HB-1"]);
            // Both screens add up to the same fee, and so does the sales report, for its period and as the period before.
            Assert.Equal(64.74m, Orders.Sum(order => before[order.Number].Amount));
            Assert.Equal((64.74m, 64.74m), await ReportTotalsAsync(tenant.Id, trendyol.Id));

            // Trendyol pays the orders and bills 4 x 13.19 + 2 x 5.99 on two invoices.
            await using (var db = fixture.CreateContext())
            {
                await db.MarketplaceFinanceTransactions.Where(row => row.TenantId == tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.PaymentOrderId, "PO-1"));
                db.AddRange(Fee(tenant.Id, trendyol.Id, "SF-1", 13.19m), Fee(tenant.Id, trendyol.Id, "SF-2", 51.55m));
                await db.SaveChangesAsync();
            }
            var after = await FeesAsync(tenant.Id);
            // The share of an order whose hand-over is not known says so.
            Assert.All(Orders, order => Assert.Equal((order.Fee, false, order.Number is "UNKNOWN" or "SPLIT" ? $"{Share}; kargo günü bilinmediği için 10,99 ₺ + KDV üzerinden paylaştırıldı" : Share), after[order.Number]));
            Assert.Equal((64.74m, 64.74m), await ReportTotalsAsync(tenant.Id, trendyol.Id));
            Assert.Equal(before["HB-1"], after["HB-1"]);
        }
        finally
        {
            await using var clean = fixture.CreateContext();
            await clean.MarketplaceFinanceTransactions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.MarketplaceFinanceSyncStates.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.IntegrationOutboxEvents.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.OrderLines.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.Orders.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.PlatformConnections.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.Tenants.Where(row => row.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    private async Task<Dictionary<string, (decimal? Amount, bool Estimated, string? Source)>> FeesAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        var page = await new ReportsService(db, new FixedClock(Now)).OrderProfitabilityAsync(tenantId, new ReportOrderProfitQuery(Day, Day, null, null, null, false, 0, 50), CancellationToken.None);
        return page.Value!.Items.ToDictionary(order => order.OrderNumber, order => order.Costs.Where(cost => cost.Key == "serviceFee").Select(cost => (cost.Amount, cost.Estimated, cost.Source)).Single());
    }

    // The sales report's Trendyol service fee of the orders' day, and the same day read as the period before the next one.
    private async Task<(decimal Period, decimal Previous)> ReportTotalsAsync(Guid tenantId, Guid connectionId)
    {
        async Task<ReportSalesView> ReadAsync(DateOnly day)
        {
            await using var db = fixture.CreateContext();
            return (await new ReportsService(db, new FixedClock(Now)).SalesAsync(tenantId, new ReportSalesQuery(day, day, null, [connectionId], null, false), CancellationToken.None)).Value!;
        }
        static decimal Fee(ReportCostsView costs) => costs.Lines.Single(line => line.Category == MarketplaceFinanceCategories.ServiceFee).Amount;
        return (Fee((await ReadAsync(Day)).Costs), Fee((await ReadAsync(Day.AddDays(1))).PreviousAccount!.Costs));
    }

    private static PlatformConnection Connection(Guid tenantId, string platform) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platform,
        Environment = "PRODUCTION",
        DisplayName = platform,
        ExternalStoreId = $"s-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1"
    };

    private static MarketplaceFinanceTransaction Fee(Guid tenantId, Guid connectionId, string id, decimal amount) =>
        Record(tenantId, connectionId, id, TrendyolFinanceRequestContract.OtherFinancials, TrendyolFinanceCategorizer.DeductionInvoices, MarketplaceFinanceCategories.ServiceFee, null, debt: amount);

    private static MarketplaceFinanceTransaction Record(Guid tenantId, Guid connectionId, string id, string source, string type, string category, string? order, decimal debt = 0m, decimal credit = 0m, string? package = null) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        PlatformCode = "TRENDYOL",
        Source = source,
        ExternalId = id,
        RequestedType = type,
        TransactionType = order is null ? "Platform Hizmet Bedeli" : "Satış",
        Category = category,
        TransactionDate = Now.AddDays(-1),
        OrderNumber = order,
        ShipmentPackageId = package ?? (order is null ? null : $"PK-{order}"),
        PaymentOrderId = order is null ? "PO-1" : null,
        Debt = debt,
        Credit = credit,
        CommissionAmount = order is null ? null : 20m,
        PaymentDate = PayoutBuilder.DayStart(new DateOnly(2026, 12, 17)),
        Country = "Türkiye",
        Affiliate = "TRENDYOLTR",
        RawJson = "{}",
        FirstSeenAt = Now,
        UpdatedAt = Now
    };

    private static object[] NewOrder(Guid tenantId, Guid connectionId, string number, string snapshot)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            ExternalOrderId = number,
            OrderNumber = number,
            Currency = "TRY",
            GrossAmount = 100m,
            NetAmount = 100m,
            StoreFrontCode = "TR",
            OrderedAt = Ordered,
            LastRemoteModifiedAt = Ordered,
            CustomerSnapshotJson = snapshot,
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = Ordered,
            UpdatedAt = Ordered,
            Version = 1
        }.Derived();
        return [order, new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenantId, OrderId = order.Id, ExternalLineId = number, TitleSnapshot = number, Sku = number, Barcode = number, UnitPrice = 100m, OrderedQuantity = 1m, VatRate = 10m, RawStatus = "Delivered", SourceSnapshotJson = "{}" }];
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
