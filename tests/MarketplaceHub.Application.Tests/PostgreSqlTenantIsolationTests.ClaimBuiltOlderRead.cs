using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// An order read from Trendyol first through a return claim (a store connected with a history of returns) holds the claimed
// line only, in a package dated with the claim's last change. The order's own read is older than that: it is not applied,
// yet it brings the kept lines, which have to enter the package they were delivered in.
public sealed partial class PostgreSqlTenantIsolationTests
{
    // keptLineStored: the kept line is already there without a package, as an earlier read left it on live; otherwise this
    // read brings it. An older read of another status (Shipped) places nothing.
    [PostgreSqlTheory]
    [InlineData("Delivered", false, true)]
    [InlineData("Delivered", true, true)]
    [InlineData("Shipped", true, false)]
    public async Task TrendyolOrderRead_OlderThanTheClaimBuiltPackage_PlacesTheKeptLineOnly(string readStatus, bool keptLineStored, bool placed)
    {
        var tenant = NewTenant("ty-claim-older-read");
        var connection = NewQuestionConnection(tenant);
        var (orderId, packageId, returnedLineId, keptLineId) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        const string externalOrderId = "11400000077";
        const string packageNumber = "4198765477";
        var claimChangedAt = DateTimeOffset.FromUnixTimeSeconds(fixture.Now.AddDays(-4).ToUnixTimeSeconds());
        var deliveredAt = claimChangedAt.AddDays(-10);
        var claimEventId = PackageIngestionSafety.EventId(packageNumber, claimChangedAt);
        var order = NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, externalOrderId, isReturnClaim: true, fixture.Now);
        order.LastRemoteModifiedAt = DateTimeOffset.UnixEpoch;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Bluz", Description = "Test", Status = ProductStatus.Active, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = "SKU-2", SkuNormalized = "SKU-2", ModelCode = "SKU-2", OptionSignature = "SKU-2", CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        var stock = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 4m, Available = 4m };
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            seedDb.PlatformConnections.Add(connection);
            seedDb.Orders.Add(order);
            seedDb.OrderLines.Add(new OrderLine { Id = returnedLineId, TenantId = tenant.Id, OrderId = orderId, ExternalLineId = "line-1", Sku = "SKU-1", TitleSnapshot = "Bluz", OrderedQuantity = 1m, ShippedQuantity = 1m, DeliveredQuantity = 1m, UnitPrice = 875m, VatRate = 10m, RawStatus = "Delivered", Version = 1 });
            if (keptLineStored)
            {
                // The kept unit already left the stock when its line was stored.
                seedDb.Products.Add(product);
                seedDb.ProductVariants.Add(variant);
                seedDb.InventoryItems.Add(stock);
                seedDb.OrderLines.Add(new OrderLine { Id = keptLineId, TenantId = tenant.Id, OrderId = orderId, VariantId = variant.Id, ExternalLineId = "line-2", Sku = "SKU-2", TitleSnapshot = "Bluz", OrderedQuantity = 1m, UnitPrice = 855m, VatRate = 10m, RawStatus = "Delivered", Version = 1 });
                seedDb.StockLedgerEntries.Add(new StockLedgerEntry { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InventoryItemId = stock.Id, MovementType = "ORDER_RECEIVED", QuantityDelta = -1m, SourceType = "ORDER_LINE", SourceId = keptLineId.ToString("D"), SourceEventId = "received", IdempotencyKey = $"received:{keptLineId:N}", OccurredAt = fixture.Now, RecordedAt = fixture.Now, CorrelationId = "seed" });
            }
            seedDb.ShipmentPackages.Add(new ShipmentPackage { Id = packageId, TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = orderId, ExternalPackageId = packageNumber, GrossAmount = 875m, NetAmount = 875m, Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = claimChangedAt, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
            seedDb.PackageLineAllocations.Add(new PackageLineAllocation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PackageId = packageId, OrderLineId = returnedLineId, AllocatedQuantity = 1m, ShippedQuantity = 1m, DeliveredQuantity = 1m, SourceEventId = claimEventId });
            seedDb.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = orderId, PackageId = packageId, CanonicalStatus = "DELIVERED", RawStatus = "Delivered", SourceEventId = claimEventId, OccurredAt = claimChangedAt, RecordedAt = fixture.Now });
            await seedDb.SaveChangesAsync();
        }

        async Task SyncAsync()
        {
            var delivered = readStatus == "Delivered" ? 1m : 0m;
            var remotePackage = new RemotePackage(packageNumber, null, readStatus, deliveredAt, null, null,
                [new RemotePackageAllocation("line-1", 1m, 0m, 1m, delivered, 0m), new RemotePackageAllocation("line-2", 1m, 0m, 1m, delivered, 0m)], 1750m, 40m, 1710m);
            var remoteOrder = new RemoteOrder(externalOrderId, externalOrderId, deliveredAt.AddDays(-2), deliveredAt, "TRY", 1750m, 40m, 1710m, """{"customerFirstName":"Test"}""", "{}", "{}",
                [new RemoteOrderLine("line-1", "SKU-1", null, "Bluz", 1m, 855m, 10m, readStatus), new RemoteOrderLine("line-2", "SKU-2", null, "Bluz", 1m, 855m, 10m, readStatus)], [remotePackage], "{}");
            await using var processorDb = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(
                processorDb,
                null!, null!, null!, null!, new ReadOnlyOrderTestPort(remotePackage, externalOrderId: externalOrderId, directOrderResult: remoteOrder), null!, null!, null!, null!, null!,
                new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync,
                $$"""{"externalOrderId":"{{externalOrderId}}","full":false,"packageNumber":"{{packageNumber}}"}""", "claim-older-read", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }

        try
        {
            // Read twice: the second read finds the line placed and adds nothing.
            await SyncAsync();
            await SyncAsync();
            await using var check = fixture.CreateContext();
            var lines = await check.OrderLines.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.ExternalLineId);
            var allocations = await check.PackageLineAllocations.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
            Assert.Equal(2, lines.Count);
            Assert.Equal(placed ? 2 : 1, allocations.Count);
            // Every quantity stands on the event the package stands on: the line quantities are read from that one alone.
            Assert.All(allocations, allocation => Assert.Equal((packageId, claimEventId, 1m, 1m, 1m), (allocation.PackageId, allocation.SourceEventId, allocation.AllocatedQuantity, allocation.ShippedQuantity, allocation.DeliveredQuantity)));
            Assert.Equal((1m, 1m), (lines["line-1"].ShippedQuantity, lines["line-1"].DeliveredQuantity));
            var kept = placed ? 1m : 0m;
            Assert.Equal((kept, kept, 0m), (lines["line-2"].ShippedQuantity, lines["line-2"].DeliveredQuantity, lines["line-2"].CancelledQuantity));
            // The package keeps its newer status time and no status change is recorded.
            var package = await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Assert.Equal((ShipmentPackageStatus.Delivered, claimChangedAt), (package.Status, package.StatusOccurredAt));
            Assert.Equal(1, await check.OrderStatusHistory.CountAsync(x => x.TenantId == tenant.Id));
            if (keptLineStored)
            {
                // The unit left the stock once, when the line was stored (ORDER_SHIPMENT_PROGRESS only tracks the shipment).
                Assert.Equal(4m, (await check.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == stock.Id)).OnHand);
                Assert.Equal(-1m, await check.StockLedgerEntries.Where(x => x.TenantId == tenant.Id && x.MovementType == "ORDER_RECEIVED").SumAsync(x => x.QuantityDelta));
            }
        }
        finally
        {
            await using (var db = fixture.CreateContext())
            {
                await db.StockReservations.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
                await db.StockLedgerEntries.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
                await db.InventoryItems.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
                await db.OrderLines.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(line => line.VariantId, (Guid?)null));
                await db.ProductVariants.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
                await db.Products.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            }
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }
}
