using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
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
            var page = await new ReportsService(db, TimeProvider.System).OrderProfitabilityAsync(tenant.Id, new ReportOrderProfitQuery(day.AddDays(-1), day.AddDays(1), null, null, null, false, 0, 50), CancellationToken.None);
            return page.Value!.Items.ToDictionary(order => order.OrderNumber, order => (order.Costs.Single(cost => cost.Key == "cargo").Amount,
                order.Costs.SingleOrDefault(cost => cost.Key == "paymentFee") is { } fee ? fee.Amount : 0m));
        }

        // A sales report of an open period, kept by the panel's memory for a minute without a check.
        var cache = new ReportCache();
        var today = ReportCache.Key(tenant.Id, "Europe/Istanbul", default, default, "day", false, null, null);
        var other = Guid.CreateVersion7();
        var others = ReportCache.Key(other, "Europe/Istanbul", default, default, "day", false, null, null);
        foreach (var (owner, key) in new[] { (tenant.Id, today), (other, others) }) cache.Set(owner, key, new ReportCache.Entry(Uninitialized<ReportSalesView>(), now, now, now, Closed: false));

        async Task<T> WithCostsAsync<T>(Func<StoreOrderCostsService, Task<T>> use)
        {
            await using var db = fixture.CreateContext();
            return await use(new StoreOrderCostsService(db, new ConnectionAuditTrail(db, TimeProvider.System), cache));
        }

        var unentered = await CostsAsync();
        var none = (await WithCostsAsync(service => service.GetAsync(tenant.Id, shop.Id, CancellationToken.None))).Value!;
        Assert.Equal((null, null, false), (none.Cargo, none.CardPercent, none.Saved));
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
                stored!.SettingsJson = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":false}""";
                await db.SaveChangesAsync();
            }

            // Saved in Masraflar: against the version the screen read, by this workspace only, and nothing else of the settings changes.
            var command = new StoreOrderCostsCommand(80m, 3m, 1m, 0m, false);
            Task<ServiceResult<StoreOrderCostsView>> SaveAsync(Guid tenantId, StoreOrderCostsCommand costs, long version = 1) => WithCostsAsync(service => service.SaveAsync(tenantId, Guid.CreateVersion7(), shop.Id, version, costs, "sc", CancellationToken.None));
            var shown = (await WithCostsAsync(service => service.GetAsync(tenant.Id, shop.Id, CancellationToken.None))).Value!;
            Assert.Equal((120m, 4.29m, 0.25m, 2m, false, false, 1L), (shown.Cargo, shown.CardPercent, shown.CardFixed, shown.PlatformPercent, shown.PaysReturnCargo, shown.Saved, shown.Version));
            Assert.Equal(404, (await SaveAsync(Guid.CreateVersion7(), command)).Error!.Status);
            Assert.False((await SaveAsync(tenant.Id, command, version: 7)).Succeeded);
            Assert.False((await SaveAsync(tenant.Id, command with { CardFixed = null })).Succeeded);
            Assert.False((await SaveAsync(tenant.Id, command with { CardPercent = 60m, PlatformPercent = 40m })).Succeeded);
            var saved = (await SaveAsync(tenant.Id, command)).Value!;
            Assert.Equal((80m, true, 2L), (saved.Cargo, saved.Saved, saved.Version));
            await using (var db = fixture.CreateContext())
            {
                var stored = (await db.PlatformConnections.FindAsync(shop.Id))!;
                Assert.Equal(new MarketplaceConnectionService.ShopifyConnectionSettings(true, false), MarketplaceConnectionService.ReadShopifySettings(stored) with { OrderCosts = null });
                var trail = Assert.Single(await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.Action == StoreOrderCostsService.Changed).ToListAsync());
                Assert.Contains("kargo 80 ₺, kart %3 + 1 ₺, Shopify %0, iade kargosu müşteride", trail.Reason, StringComparison.Ordinal);
            }
            await using (var db = fixture.CreateContext())
            {
                Assert.Null(await cache.GetAsync(db, tenant.Id, today, CancellationToken.None));
                Assert.NotNull(await cache.GetAsync(db, other, others, CancellationToken.None));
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

    private static T Uninitialized<T>() where T : class => (T)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(T));
}
