using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The Hakediş summary (GET /reports/payouts) took 242 ms median warm on live (Caddy log, 24 h to 18 Dec 2026), ~80 ms of
// it parsing the customer snapshot of every open Trendyol order to find the same-day ("Bugün Kargoda") packages. Only a
// snapshot that holds the word is parsed now (OrderSnapshotReader.SameDayShipping); RowMarks still decides which package is
// marked, and of those only one handed to the carrier on its order day pays the lower fee (TrendyolPlatformFee).
[Collection("postgres-integration")]
public sealed class PayoutSameDayFeePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Monday 7 Dec 2026 12:00 Istanbul; the sales are due Thursday 17 Dec, a Türkiye-Körfez payout day to come.
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Due = new(2026, 12, 17);

    [PostgreSqlFact]
    public async Task TheSameDayPlatformFeeCountsTheOrdersRowMarksMarks()
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"pay-sameday-{Guid.NewGuid():N}"[..20], DisplayName = "pay-sameday", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "pay-sameday", ExternalStoreId = $"s-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
        // A and B are same-day (B in other letter case, as RowMarks takes it); C names the word outside its type and D not at all;
        // E was handed over the next day. The orders are of 3 Dec 2026 12:00 Istanbul.
        static string Shipped(int daysLater) => $$"""[{"createdDate":{{Now.AddDays(-4 + daysLater).AddHours(3).ToUnixTimeMilliseconds()}},"status":"Shipped"}]""";
        (string Order, string Snapshot)[] orders =
        [
            ("SD-A", $$"""{"fastDeliveryType":"SameDayShipping","fastDelivery":true,"packageHistories":{{Shipped(0)}}}"""),
            ("SD-B", $$"""{"fastDeliveryType":" sameDayShipping ","packageHistories":{{Shipped(0)}}}"""),
            ("SD-C", """{"fastDeliveryType":"FastDelivery","note":"SameDayShipping"}"""),
            ("SD-D", """{"customer":"Ay\u015Fe","fastDelivery":false}"""),
            ("SD-E", $$"""{"fastDeliveryType":"SameDayShipping","fastDelivery":true,"packageHistories":{{Shipped(1)}}}""")
        ];
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            foreach (var (order, snapshot) in orders)
            {
                seed.Orders.Add(NewOrder(tenant.Id, connection.Id, order, snapshot));
                seed.MarketplaceFinanceTransactions.Add(Sale(tenant.Id, connection.Id, order));
            }
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var view = (await new PayoutsService(db, new FixedClock(Now)).SummaryAsync(tenant.Id, new PayoutQuery([], null, false), CancellationToken.None)).Value!;

            var day = Assert.Single(view.Upcoming, group => group.Region == PayoutBuilder.TrGulf && group.Kind == "PAYOUT_DAY");
            Assert.Equal((Due, 5), (day.Day, day.Records));
            var fees = day.Estimates!.Where(x => x.Kind == "PLATFORM_FEE").Select(x => (x.Count, x.Rate)).ToList();
            Assert.Equal([(3, (decimal?)ReportCosts.PlatformServiceFeePerOrder), (2, (decimal?)ReportCosts.SameDayPlatformServiceFeePerOrder)], fees);
        }
        finally
        {
            await using var clean = fixture.CreateContext();
            await clean.MarketplaceFinanceTransactions.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.IntegrationOutboxEvents.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.Orders.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.PlatformConnections.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.Tenants.Where(row => row.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    private static MarketplaceFinanceTransaction Sale(Guid tenantId, Guid connectionId, string order) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        PlatformCode = "TRENDYOL",
        Source = TrendyolFinanceRequestContract.Settlements,
        ExternalId = $"t-{order}",
        RequestedType = "Sale",
        TransactionType = "Satış",
        Category = MarketplaceFinanceCategories.Sale,
        TransactionDate = Now.AddDays(-3),
        OrderNumber = order,
        Barcode = "B-1",
        Credit = 100m,
        SellerRevenue = 80m,
        PaymentDate = PayoutBuilder.DayStart(Due),
        Country = "Türkiye",
        Affiliate = "TRENDYOLTR",
        RawJson = "{}",
        FirstSeenAt = Now,
        UpdatedAt = Now
    };

    private static Order NewOrder(Guid tenantId, Guid connectionId, string number, string snapshot) => new Order
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        ExternalOrderId = number,
        OrderNumber = number,
        Currency = "TRY",
        OrderedAt = Now.AddDays(-4),
        LastRemoteModifiedAt = Now.AddDays(-4),
        CustomerSnapshotJson = snapshot,
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = "DELIVERED",
        CreatedAt = Now.AddDays(-4),
        UpdatedAt = Now.AddDays(-4),
        Version = 1
    }.Derived();

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
