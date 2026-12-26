using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L19-4: an order goes under İptal when it was cancelled whole and under Kısmi İptal when the rest of it goes on, never
// under both; the tab lists, their counters and the Kısmi İptali Olanlar filter read one rule (OrderCancellationTabs).
[Collection("postgres-integration")]
public sealed class OrderCancellationTabsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private sealed record Pack(ShipmentPackageStatus Status, string Raw, int Unreadable = 0);
    private static readonly Pack Shipped = new(ShipmentPackageStatus.Shipped, "Shipped");
    private static readonly Pack CancelledUnread = new(ShipmentPackageStatus.Cancelled, "Cancelled", 1);

    [PostgreSqlFact]
    public Task ACancelledPackageWhoseProductsCouldNotBeReadIsAPartialCancellationWhileTheRestGoesOn() =>
        AssertTabsAsync("TRENDYOL", "SHIPPED", cancelledUnits: 0, [Shipped, CancelledUnread], whole: false, partial: true);

    [PostgreSqlFact]
    public Task AnOrderCancelledWholeIsInIptalOnly() =>
        AssertTabsAsync("TRENDYOL", "CANCELLED", cancelledUnits: 2, [new(ShipmentPackageStatus.Cancelled, "Cancelled"), CancelledUnread], whole: true, partial: false);

    [PostgreSqlFact]
    public Task AnOrderWithAKnownCancelledQuantityIsInKismiIptalOnly() =>
        AssertTabsAsync("TRENDYOL", "SHIPPED", cancelledUnits: 1, [Shipped], whole: false, partial: true);

    // A package split into others or broken up holds no cancelled product: the order is in neither tab.
    [PostgreSqlTheory]
    [InlineData("HEPSIBURADA", "Unpacked")]
    [InlineData("HEPSIBURADA", "UNPACKED")]
    [InlineData("HEPSIBURADA", ShipmentPackageSupersession.LocallyUnpackedRawStatus)]
    [InlineData("TRENDYOL", "UnPacked")]
    [InlineData("N11", "UN_PACKED")]
    public Task ASplitOrBrokenUpPackageIsNoCancellation(string platform, string raw) =>
        AssertTabsAsync(platform, "SHIPPED", cancelledUnits: 0, [Shipped, new(ShipmentPackageStatus.Cancelled, raw)], whole: false, partial: false);

    // A cancelled Shopify fulfillment puts its products back to the order; it cancels none of them.
    [PostgreSqlFact]
    public Task ACancelledShopifyFulfillmentIsNoCancellation() =>
        AssertTabsAsync("SHOPIFY", "SHIPPED", cancelledUnits: 0, [Shipped, new(ShipmentPackageStatus.Cancelled, "Cancelled")], whole: false, partial: false);

    private async Task AssertTabsAsync(string platform, string derived, decimal cancelledUnits, Pack[] packages, bool whole, bool partial)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ct-{Guid.NewGuid():N}"[..16], DisplayName = "ct", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var store = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "STAGE", DisplayName = "ct", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, ExternalOrderId = "ct-1", OrderNumber = "ct-1", Currency = "TRY", GrossAmount = 20m, NetAmount = 20m, OrderedAt = now.AddHours(-2), LastRemoteModifiedAt = now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = derived, CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        try
        {
            await using (var seed = fixture.CreateContext())
            {
                seed.Tenants.Add(tenant);
                seed.PlatformConnections.Add(store);
                seed.Orders.Add(order);
                seed.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "1", Sku = "CT-1", TitleSnapshot = "Ürün", OrderedQuantity = 2, CancelledQuantity = cancelledUnits, UnitPrice = 10m, VatRate = 20m, RawStatus = derived });
                foreach (var (package, index) in packages.Select((package, index) => (package, index)))
                    seed.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, OrderId = order.Id, ExternalPackageId = $"ct-{index}", Status = package.Status, RawStatus = package.Raw, UnreadableLineCount = package.Unreadable, StatusOccurredAt = now, MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
                await seed.SaveChangesAsync();
            }

            await using var db = fixture.CreateContext();
            var service = new MarketplaceSalesService(db, new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider), new ConfigurationBuilder().Build(), null!, null!, null!, null!, fixture.TimeProvider);
            async Task<int> Listed(OrderListQuery query) => (await service.OrdersAsync(tenant.Id, 50, 1, null, query, CancellationToken.None)).Items.Count;
            var summary = await service.OrderSummaryAsync(tenant.Id, new OrderListQuery(), CancellationToken.None);
            var (wholeCount, partialCount) = (whole ? 1 : 0, partial ? 1 : 0);
            Assert.Equal(
                $"İptal {wholeCount}/{wholeCount}, Kısmi İptal {partialCount}/{partialCount}, Kısmi İptali Olanlar {partialCount}",
                $"İptal {await Listed(new OrderListQuery(Status: "CANCELLED"))}/{summary.Cancelled}, Kısmi İptal {await Listed(new OrderListQuery(Status: "PARTIALLY_CANCELLED"))}/{summary.PartiallyCancelled}, "
                    + $"Kısmi İptali Olanlar {await Listed(new OrderListQuery(PartialCancel: true))}");
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.ShipmentPackages.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.OrderLines.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.Orders.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.PlatformConnections.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.Tenants.Where(row => row.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }
}
