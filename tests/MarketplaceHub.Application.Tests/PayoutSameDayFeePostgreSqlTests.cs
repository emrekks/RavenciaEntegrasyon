using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The Hakediş summary (GET /reports/payouts) took 242 ms median warm on live (Caddy log, 24 h to 18 Dec 2026), ~80 ms of
// it parsing the customer snapshot of every open Trendyol order to find the same-day ("Bugün Kargoda") packages. The
// database gives only the marked orders' few fields now (TrendyolPlatformFee.MarksAsync).
[Collection("postgres-integration")]
public sealed class PayoutSameDayFeePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Monday 7 Dec 2026 12:00 Istanbul; the sales are due Thursday 17 Dec, a Türkiye-Körfez payout day to come.
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Due = new(2026, 12, 17);

    [PostgreSqlFact]
    public async Task Only_an_explicitly_marked_turkiye_package_handed_over_on_its_order_day_pays_the_lower_fee()
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"pay-sameday-{Guid.NewGuid():N}"[..20], DisplayName = "pay-sameday", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "pay-sameday", ExternalStoreId = $"s-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
        // Only A is same-day: B does not say fastDelivery, C names the word outside its type, D not at all, E was handed over
        // the next day, F is a cross-border storefront's, G names no storefront and H is not JSON. The orders are of 3 Dec 2026 12:00 Istanbul.
        static string Shipped(int daysLater) => $$"""[{"createdDate":{{Now.AddDays(-4 + daysLater).AddHours(3).ToUnixTimeMilliseconds()}},"status":"Shipped"}]""";
        (string Order, string Snapshot)[] orders =
        [
            ("SD-A", $$"""{"fastDeliveryType":"SameDayShipping","fastDelivery":true,"shipmentPackageId":"PK-SD-A","packageHistories":{{Shipped(0)}}}"""),
            ("SD-B", $$"""{"fastDeliveryType":"SameDayShipping","shipmentPackageId":"PK-SD-B","packageHistories":{{Shipped(0)}}}"""),
            ("SD-C", """{"fastDeliveryType":"FastDelivery","note":"SameDayShipping"}"""),
            ("SD-D", """{"customer":"Ay\u015Fe","fastDelivery":false}"""),
            ("SD-E", $$"""{"fastDeliveryType":"SameDayShipping","fastDelivery":true,"shipmentPackageId":"PK-SD-E","packageHistories":{{Shipped(1)}}}"""),
            ("SD-F", $$"""{"fastDeliveryType":"SameDayShipping","fastDelivery":true,"shipmentPackageId":"PK-SD-F","packageHistories":{{Shipped(0)}}}"""),
            ("SD-G", $$"""{"fastDeliveryType":"SameDayShipping","fastDelivery":true,"shipmentPackageId":"PK-SD-G","packageHistories":{{Shipped(0)}}}"""),
            ("SD-H", "SameDayShipping {")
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
            // Both SD-C and SD-D came back; SD-C was never delivered, so only SD-D's way back is estimated.
            foreach (var (order, status) in new[] { ("SD-C", "UnDeliveredAndReturned"), ("SD-D", "Returned") })
            {
                var sold = seed.Orders.Local.Single(row => row.OrderNumber == order);
                sold.DerivedStatus = "RETURNED";
                seed.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = sold.Id, ExternalLineId = order, Sku = "B-1", Barcode = "B-1", TitleSnapshot = "Bluz", SourceSnapshotJson = "{}", OrderedQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = status });
                var back = Sale(tenant.Id, connection.Id, order);
                (back.ExternalId, back.RequestedType, back.Category, back.Credit, back.Debt) = ($"r-{order}", "Return", MarketplaceFinanceCategories.Return, 0m, 100m);
                seed.MarketplaceFinanceTransactions.Add(back);
            }
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var view = (await new PayoutsService(db, new FixedClock(Now)).SummaryAsync(tenant.Id, new PayoutQuery([], null, false), CancellationToken.None)).Value!;

            var day = Assert.Single(view.Upcoming, group => group.Region == PayoutBuilder.TrGulf && group.Kind == "PAYOUT_DAY");
            Assert.Equal((Due, 10), (day.Day, day.Records));
            Assert.Equal((8, 1), (day.Estimates!.Single(x => x.Kind == "CARGO").Count, day.Estimates!.Single(x => x.Kind == "RETURN_CARGO").Count));
            var fees = day.Estimates!.Where(x => x.Kind == "PLATFORM_FEE").Select(x => (x.Count, x.Rate)).ToList();
            Assert.Equal([(7, (decimal?)ReportCosts.PlatformServiceFeePerOrder), (1, (decimal?)ReportCosts.SameDayPlatformServiceFeePerOrder)], fees);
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
        ShipmentPackageId = $"PK-{order}",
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
        StoreFrontCode = number switch { "SD-F" => "SA", "SD-G" => null, _ => "TR" },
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
