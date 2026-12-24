using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// A Hepsiburada package that was broken up ("Paketi bozulan"), on an order the panel holds: the unpack notice closes the
// panel's package at the time the notice names and reads its order again, once however often the notice comes; and when the
// buyer then cancels, the order and its lines are cancelled while the broken package stays the history it was.
[Collection("postgres-integration")]
public sealed class HepsiburadaUnpackedPackageLifecyclePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string OrderNumber = "4000000001";
    private const string PackageNumber = "PKG-1";
    private static readonly DateTimeOffset Start = JobGolden.Start;
    // 2029-12-31 10:00 in Istanbul, as Hepsiburada writes it.
    private static readonly DateTimeOffset UnpackedAt = new(2029, 12, 31, 7, 0, 0, TimeSpan.Zero);

    private static RemoteOrder Remote(TimeSpan modifiedBefore, bool cancelled, params RemotePackage[] packages) =>
        new(OrderNumber, OrderNumber, Start.AddDays(-2), Start - modifiedBefore, "TRY", 100m, 0m, 100m, "{\"customerFirstName\":\"Golden\"}", "{}", "{}",
            [new RemoteOrderLine("H1", "SKU-H1", null, "Ürün", 2m, 50m, 20m, cancelled ? "Cancelled" : "Open", CancelledQuantity: cancelled ? 2m : 0m)], packages, "{}")
        { LifecycleStatus = cancelled ? "Cancelled" : "Open" };

    private static RemotePackage Package(string rawStatus, TimeSpan before) =>
        new(PackageNumber, null, rawStatus, Start - before, "HepsiJet", "TRK-1", [new RemotePackageAllocation("H1", 2m, 0m, 0m, 0m, 0m)], 100m, 0m, 100m);

    // The packed order, stored by the panel's own order read.
    private async Task<GoldenRun> PackedOrderAsync()
    {
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        await run.SeedAsync();
        await StoreAsync(run, Remote(TimeSpan.FromHours(30), cancelled: false, Package("Packaged", TimeSpan.FromHours(30))));
        var (order, package, _) = await StoredAsync(run);
        Assert.Equal((ShipmentPackageStatus.ReadyToShip, "READY_TO_SHIP"), (package.Status, order.DerivedStatus));
        return run;
    }

    private async Task StoreAsync(GoldenRun run, RemoteOrder order)
    {
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        await run.Processor(db, new GoldenMarketplace()).UpsertOrders(run.Tenant.Id, run.Connection.Id, [order], CancellationToken.None);
    }

    private async Task<(Order Order, ShipmentPackage Package, List<OrderStatusHistory> Unpacks)> StoredAsync(GoldenRun run)
    {
        await using var db = fixture.CreateContext();
        return (await db.Orders.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id),
            await db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id),
            await db.OrderStatusHistory.AsNoTracking().Where(x => x.TenantId == run.Tenant.Id && x.RawStatus == ShipmentPackageSupersession.LocallyUnpackedRawStatus).ToListAsync());
    }

    private static async Task<List<string>> NotifyAsync(GoldenRun run, RemoteOrder answer)
    {
        var port = new GoldenMarketplace();
        var calls = new List<string>();
        port.Answers["orders.Get"] = args => { calls.Add($"orders.Get {args[0]}"); return AdapterResult<RemoteOrder>.Success(answer); };
        port.Answers["packages.Tracking"] = args =>
        {
            calls.Add($"packages.Tracking {args[0]}");
            return AdapterResult<PackageTrackingStatusSnapshot>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotFound, "REMOTE_PACKAGE_NOT_FOUND", 404));
        };
        // The notice names its package alone: the order is the one the panel holds the package in.
        var payload = JsonSerializer.Serialize(new
        {
            rawJson = JsonSerializer.Serialize(new { packageNumber = PackageNumber, unpackedDate = "2029-12-31T10:00:00" }),
            externalMessageId = $"golden-connection:order_event:packages/{PackageNumber}/unpack:h1",
            resourceType = "ORDER_EVENT"
        });
        var result = await run.RunAsync("unpack", MarketplaceJobTypes.HepsiburadaWebhookIngest, port, payload, run.NewId());
        Assert.True(result.Succeeded, $"{result.Kind} {result.ErrorCode} {result.ErrorSummary}");
        return calls;
    }

    [PostgreSqlFact]
    public async Task AnUnpackNoticeClosesThePackageThePanelHoldsAndReadsItsOrderAgain()
    {
        var run = await PackedOrderAsync();
        var open = Remote(TimeSpan.FromHours(1), cancelled: false);

        // The package no longer exists on Hepsiburada: only the order is asked for.
        Assert.Equal([$"orders.Get {OrderNumber}"], await NotifyAsync(run, open));

        var (order, package, unpacks) = await StoredAsync(run);
        Assert.Equal((ShipmentPackageStatus.Cancelled, ShipmentPackageSupersession.LocallyUnpackedRawStatus), (package.Status, package.RawStatus));
        var unpack = Assert.Single(unpacks);
        Assert.Equal((package.Id, UnpackedAt, "CANCELLED"), (unpack.PackageId!.Value, unpack.OccurredAt, unpack.CanonicalStatus));
        // Its lines went back to the order: nothing of it is cancelled, and it waits to be packed again.
        Assert.Equal("NEW", order.DerivedStatus);
        await using (var db = fixture.CreateContext())
            Assert.Equal(0m, (await db.OrderLines.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id)).CancelledQuantity);

        // The same notice again, answered by a read that still lists the package: nothing comes back and nothing is written twice.
        await NotifyAsync(run, Remote(TimeSpan.FromMinutes(30), cancelled: false, Package("Packaged", TimeSpan.FromMinutes(30))));
        (_, package, unpacks) = await StoredAsync(run);
        Assert.Equal((ShipmentPackageStatus.Cancelled, ShipmentPackageSupersession.LocallyUnpackedRawStatus), (package.Status, package.RawStatus));
        Assert.Single(unpacks);
    }

    [PostgreSqlFact]
    public async Task AnOrderCancelledAfterItsPackageWasBrokenUpIsCancelled()
    {
        var run = await PackedOrderAsync();
        await NotifyAsync(run, Remote(TimeSpan.FromHours(2), cancelled: false));
        var (order, broken, _) = await StoredAsync(run);
        Assert.Equal(ShipmentPackageStatus.Cancelled, broken.Status);
        Assert.NotEqual("CANCELLED", order.DerivedStatus);

        await StoreAsync(run, Remote(TimeSpan.FromHours(1), cancelled: true));

        var (cancelled, package, _) = await StoredAsync(run);
        Assert.Equal("CANCELLED", cancelled.DerivedStatus);
        Assert.Equal((broken.Status, broken.RawStatus, broken.Version), (package.Status, package.RawStatus, package.Version));
        await using var db = fixture.CreateContext();
        var line = await db.OrderLines.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id);
        Assert.Equal((2m, 2m), (line.OrderedQuantity, line.CancelledQuantity));
    }

    // The package read itself says Unpacked (no notice came): the order waits for its new package in its last status, and
    // the buyer's cancellation of the whole order still cancels it.
    [PostgreSqlFact]
    public async Task AnOrderWhoseOnlyPackageIsReadUnpackedKeepsItsStatusUntilItIsCancelled()
    {
        var run = await PackedOrderAsync();
        await StoreAsync(run, Remote(TimeSpan.FromHours(3), cancelled: false, Package("Unpacked", TimeSpan.FromHours(3))));
        var (order, broken, _) = await StoredAsync(run);
        Assert.Equal((ShipmentPackageStatus.Cancelled, "Unpacked", "READY_TO_SHIP"), (broken.Status, broken.RawStatus, order.DerivedStatus));

        await StoreAsync(run, Remote(TimeSpan.FromHours(1), cancelled: true));

        var (cancelled, package, _) = await StoredAsync(run);
        Assert.Equal("CANCELLED", cancelled.DerivedStatus);
        Assert.Equal((ShipmentPackageStatus.Cancelled, "Unpacked"), (package.Status, package.RawStatus));
        await using var db = fixture.CreateContext();
        Assert.Equal(2m, (await db.OrderLines.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id)).CancelledQuantity);
    }
}
