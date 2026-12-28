using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Which costs a Shopify shop's orders take, from the database (plan 4.2): its own entered ones, the installation's own shop's until it
// enters some, none for any other shop; and the payment a Shopify order names decides its card costs.
[Collection("postgres-integration")]
public sealed class StoreOrderCostsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task Each_shop_takes_its_own_costs_and_the_payment_the_order_names()
    {
        var now = DateTimeOffset.UtcNow;
        var at = now.AddDays(-3);
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"sc-{Guid.NewGuid():N}"[..24], DisplayName = "sc", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var shop = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "SHOPIFY",
            Environment = "PRODUCTION",
            DisplayName = "Shopify",
            ExternalStoreId = $"s-{Guid.NewGuid():N}"[..20],
            Status = "ACTIVE",
            SettingsJson = "{}",
            ApiVersion = "v1",
            Version = 1
        };
        Order Sale(string customer) => new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = shop.Id,
            ExternalOrderId = $"sc-{Guid.NewGuid():N}"[..20],
            OrderNumber = $"sc-{Guid.NewGuid():N}"[..20],
            Currency = "TRY",
            GrossAmount = 1000m,
            NetAmount = 1000m,
            OrderedAt = at,
            LastRemoteModifiedAt = at,
            CustomerSnapshotJson = customer,
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        }.Derived();
        OrderLine Line(Order order) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            OrderId = order.Id,
            ExternalLineId = $"{order.OrderNumber}-1",
            Sku = "SC",
            TitleSnapshot = "Bluz",
            SourceSnapshotJson = "{}",
            OrderedQuantity = 1m,
            UnitPrice = 1000m,
            VatRate = 10m,
            RawStatus = "DELIVERED"
        };
        var card = Sale("""{"paymentGatewayNames":["iyzico"]}""");
        var door = Sale("""{"paymentGatewayNames":["Cash on Delivery (COD)"]}""");
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(shop);
            db.Orders.AddRange(card, door);
            db.OrderLines.AddRange(Line(card), Line(door));
            await db.SaveChangesAsync();
        }

        async Task<Dictionary<string, (decimal? Cargo, decimal? Payment)>> CostsAsync()
        {
            await using var db = fixture.CreateContext();
            var day = DateOnly.FromDateTime(at.UtcDateTime);
            var page = await new ReportsService(db, TimeProvider.System).OrderProfitabilityAsync(tenant.Id, new ReportOrderProfitQuery(day.AddDays(-1), day.AddDays(1), null, null, null, false, 1, 50), CancellationToken.None);
            return page.Value!.Items.ToDictionary(order => order.OrderNumber, order => (order.Costs.Single(cost => cost.Key == "cargo").Amount,
                order.Costs.SingleOrDefault(cost => cost.Key == "paymentFee") is { } fee ? fee.Amount : 0m));
        }

        var unentered = await CostsAsync();
        Assert.Equal((null, null), unentered[card.OrderNumber]);
        Assert.Equal((null, null), unentered[door.OrderNumber]);

        await using (var db = fixture.CreateContext()) await HostMarker.SetAsync(db, tenant.Id);
        try
        {
            var host = await CostsAsync();
            Assert.Equal((120m, 63.15m), host[card.OrderNumber]);
            Assert.Equal((120m, 0m), host[door.OrderNumber]);

            await using (var db = fixture.CreateContext())
            {
                var stored = await db.PlatformConnections.FindAsync(shop.Id);
                stored!.SettingsJson = """{"ExternalWritesEnabled":false,"OrderCosts":{"Cargo":80,"CardPercent":3,"CardFixed":1,"PlatformPercent":0,"PaysReturnCargo":false}}""";
                await db.SaveChangesAsync();
            }
            var own = await CostsAsync();
            Assert.Equal((80m, 31m), own[card.OrderNumber]);
            Assert.Equal((80m, 0m), own[door.OrderNumber]);
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await HostMarker.ForgetAsync(db, tenant.Id);
        }
    }
}
