using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Shopify names an order's unfulfilled items as the panel's "order:{id}:remainder" package and stops once everything is fulfilled. The
// stored remainder stayed New beside the shipped package: the order never left Yeni, its items counted twice and no invoice could be
// made for it (scan 1 Jan 2027).
[Collection("postgres-integration")]
public sealed class ShopifyRemainderPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Remainder = "order:1:remainder";
    private static readonly DateTimeOffset Ordered = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public async Task AFullyFulfilledOrder_LeavesItsRemainderBehind_AndComesBackWhenTheFulfillmentIsCancelled()
    {
        var order = await SeedAsync();
        await ReadAsync(order, 1, Unfulfilled(1, ("1", 1m), ("2", 1m)));
        Assert.Equal(("NEW", 1, true), await StateAsync(order));

        await ReadAsync(order, 2, Fulfilled("f1", "SHIPPED", 2, ("1", 1m), ("2", 1m)));
        Assert.Equal(("SHIPPED", 1, true), await StateAsync(order));
        Assert.Equal((ShipmentPackageStatus.New, ShipmentPackageSupersession.FulfilledRemainderRawStatus), await RemainderAsync(order));
        Assert.False(await HasOpenRemainderAsync(order));

        // The same read again and a later one without news leave it alone.
        var version = await RemainderVersionAsync(order);
        await ReadAsync(order, 2, Fulfilled("f1", "SHIPPED", 2, ("1", 1m), ("2", 1m)));
        await ReadAsync(order, 3, Fulfilled("f1", "SHIPPED", 2, ("1", 1m), ("2", 1m)));
        Assert.Equal(version, await RemainderVersionAsync(order));

        // The fulfillment cancelled at Shopify: its items are to be sent again, and the package that read as shipped goes to review as before.
        await ReadAsync(order, 4, Fulfilled("f1", "CANCELLED", 4, ("1", 1m), ("2", 1m)), Unfulfilled(4, ("1", 1m), ("2", 1m)));
        Assert.Equal((ShipmentPackageStatus.New, "UNFULFILLED"), await RemainderAsync(order));
        Assert.Equal("MANUAL_REVIEW", (await StateAsync(order)).Status);
        Assert.True(await HasOpenRemainderAsync(order));
    }

    [PostgreSqlFact]
    public async Task TwoProductsFulfilledOnDifferentDays_AreCountedOnceAllAlong()
    {
        var order = await SeedAsync();
        await ReadAsync(order, 1, Unfulfilled(1, ("1", 1m), ("2", 1m)));

        await ReadAsync(order, 2, Fulfilled("f1", "SHIPPED", 2, ("1", 1m)), Unfulfilled(2, ("2", 1m)));
        Assert.Equal(("NEW", 2, true), await StateAsync(order));

        await ReadAsync(order, 3, Fulfilled("f1", "DELIVERED", 3, ("1", 1m)), Fulfilled("f2", "SHIPPED", 3, ("2", 1m)));
        var (status, packages, invoiceable) = await StateAsync(order);
        Assert.NotEqual("NEW", status);
        Assert.Equal((2, true), (packages, invoiceable));
    }

    // An older read arriving late does not open the order again.
    [PostgreSqlFact]
    public async Task AnOlderReadDoesNotBringTheRemainderBack()
    {
        var order = await SeedAsync();
        await ReadAsync(order, 1, Unfulfilled(1, ("1", 1m), ("2", 1m)));
        await ReadAsync(order, 5, Fulfilled("f1", "SHIPPED", 5, ("1", 1m), ("2", 1m)));

        await ReadAsync(order, 3, Unfulfilled(3, ("1", 1m), ("2", 1m)));

        Assert.Equal((ShipmentPackageStatus.New, ShipmentPackageSupersession.FulfilledRemainderRawStatus), await RemainderAsync(order));
        Assert.Equal("SHIPPED", (await StateAsync(order)).Status);
    }

    // The same event read again: an order partly sent before the panel cleared sent lines from the remainder is put right by its next read.
    [PostgreSqlFact]
    public async Task ALineSentEarlier_LeavesTheRemainderWithItsNextRead_ButNotWhenTheReadCouldNotNameEveryLine()
    {
        var order = await SeedAsync();
        await ReadAsync(order, 1, Unfulfilled(1, ("1", 1m), ("2", 1m)));
        await ReadAsync(order, 2, Fulfilled("f1", "SHIPPED", 2, ("1", 1m)), Unfulfilled(2, ("2", 1m)));
        await using (var db = fixture.CreateContext())
        {
            var packageId = await db.ShipmentPackages.Where(x => x.TenantId == order.TenantId && x.ExternalPackageId == Remainder).Select(x => x.Id).SingleAsync();
            Assert.Equal(1, await db.PackageLineAllocations.Where(x => x.PackageId == packageId && x.AllocatedQuantity == 0m).ExecuteUpdateAsync(set => set.SetProperty(x => x.AllocatedQuantity, 1m)));
        }
        Assert.False((await StateAsync(order)).Invoiceable);

        await ReadAsync(order, 2, Fulfilled("f1", "SHIPPED", 2, ("1", 1m)), Unfulfilled(2, ("2", 1m)) with { UnreadableLineCount = 1 });
        Assert.False((await StateAsync(order)).Invoiceable);

        await ReadAsync(order, 2, Fulfilled("f1", "SHIPPED", 2, ("1", 1m)), Unfulfilled(2, ("2", 1m)));
        Assert.Equal(("NEW", 2, true), await StateAsync(order));
    }

    // Shopify names only a cancelled fulfillment: the remainder is the order's one package left and stays.
    [PostgreSqlFact]
    public async Task ARemainderIsNotSetAsideBesideCancelledPackagesOnly()
    {
        var order = await SeedAsync();
        await ReadAsync(order, 1, Unfulfilled(1, ("1", 1m), ("2", 1m)));
        await ReadAsync(order, 2, Fulfilled("f1", "CANCELLED", 2, ("1", 1m), ("2", 1m)));
        Assert.Equal((ShipmentPackageStatus.New, "UNFULFILLED"), await RemainderAsync(order));
    }

    private static RemotePackage Unfulfilled(int hour, params (string Line, decimal Quantity)[] lines) =>
        new(Remainder, null, "UNFULFILLED", Ordered.AddHours(hour), null, null, [.. lines.Select(line => new RemotePackageAllocation(line.Line, line.Quantity, 0m, 0m, 0m, 0m))]);

    private static RemotePackage Fulfilled(string id, string status, int hour, params (string Line, decimal Quantity)[] lines) =>
        new(id, null, status, Ordered.AddHours(hour), "Yurtiçi Kargo", $"TRK-{id}", [.. lines.Select(line => status == "CANCELLED"
            ? new RemotePackageAllocation(line.Line, 0m, line.Quantity, 0m, 0m, 0m)
            : new RemotePackageAllocation(line.Line, line.Quantity, 0m, line.Quantity, status == "DELIVERED" ? line.Quantity : 0m, 0m))]);

    private async Task<Order> SeedAsync()
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"rem-{Guid.NewGuid():N}", DisplayName = "rem", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Ordered, UpdatedAt = Ordered, Version = 1 };
        var connection = ShopifyOrderCsvSeed.Connection(tenant.Id);
        await using var db = fixture.CreateContext();
        db.AddRange(tenant, connection);
        await db.SaveChangesAsync();
        return ShopifyOrderCsvSeed.Order(tenant.Id, connection.Id, "#R1", 200m, 0m, 200m, Ordered);
    }

    // One order read through the order ingestion, as the sync does it.
    private async Task ReadAsync(Order order, int hour, params RemotePackage[] packages)
    {
        var remote = new RemoteOrder(order.ExternalOrderId, order.OrderNumber, Ordered, Ordered.AddHours(hour), "TRY", 200m, 0m, 200m, "{}", "{}", "{}",
            [new RemoteOrderLine("1", "SKU-1", null, "Elbise", 1m, 100m, 20m, "PAID"), new RemoteOrderLine("2", "SKU-2", null, "Bluz", 1m, 100m, 20m, "PAID")], packages, "{}", PaymentStatus: "PAID");
        await using var db = fixture.CreateContext();
        var service = new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), fixture.TimeProvider, null, new JobRunContext());
        Assert.True(await service.UpsertOrder(order.TenantId, order.ConnectionId, remote, CancellationToken.None), "the read was refused");
        await db.SaveChangesAsync();
    }

    // The order's status, how many live packages it shows that are not cancelled, and whether a whole-order invoice can be made.
    private async Task<(string Status, int Packages, bool Invoiceable)> StateAsync(Order order)
    {
        await using var db = fixture.CreateContext();
        var stored = await db.Orders.AsNoTracking().SingleAsync(x => x.TenantId == order.TenantId);
        var live = await MarketplaceSalesService.CurrentShipmentPackages(db).Where(x => x.TenantId == order.TenantId && x.Status != ShipmentPackageStatus.Cancelled).Select(x => x.Id).ToListAsync();
        var lines = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == order.TenantId).ToListAsync();
        var allocations = await db.PackageLineAllocations.AsNoTracking().Where(x => x.TenantId == order.TenantId).ToListAsync();
        return (stored.DerivedStatus, live.Count, InvoiceLineResolver.TryResolveWholeOrderInvoiceLines(lines, allocations, live, out var invoiced, out _) && invoiced.Count == 2);
    }

    private async Task<(ShipmentPackageStatus Status, string RawStatus)> RemainderAsync(Order order)
    {
        await using var db = fixture.CreateContext();
        var package = await db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == order.TenantId && x.ExternalPackageId == Remainder);
        return (package.Status, package.RawStatus);
    }

    private async Task<long> RemainderVersionAsync(Order order)
    {
        await using var db = fixture.CreateContext();
        return await db.ShipmentPackages.Where(x => x.TenantId == order.TenantId && x.ExternalPackageId == Remainder).Select(x => x.Version).SingleAsync();
    }

    private async Task<bool> HasOpenRemainderAsync(Order order)
    {
        await using var db = fixture.CreateContext();
        return await OrderReadService.OpenPackages(db.ShipmentPackages, order.TenantId).AnyAsync(x => x.ExternalPackageId == Remainder);
    }
}
