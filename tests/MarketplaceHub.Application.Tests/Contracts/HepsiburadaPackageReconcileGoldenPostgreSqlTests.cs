using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Characterisation of Hepsiburada's package status reconcile (OrderReadService.ReconcileHepsiburadaPackageStatuses, the
// end of the Hepsiburada order status job), written before the method is broken into stages (method split plan, 14 Dec
// 2026). Every run goes through the real job (HEPSIBURADA_ORDER_STATUS_SYNC); the open-order pass before it is answered
// "not found" for every order (Hepsiburada keeps no issue for that), so the reconcile's own calls stand out. The goldens
// pin each marketplace call, the job result and every row the tenant holds afterwards, over the package states it meets:
// a package in sync, a changed one, one the order detail does not list (read through the package tracking port: a
// known status, an empty one, one of another order, not found), an unknown status, an order not found, an order of
// another number, closed and old packages left out, Shopify-style "order:" placeholders left out, keyset paging over
// several runs and the interval. Hepsiburada writes Istanbul local times; its mapper hands them on in UTC (HepsiburadaJsonMapper), as here. A package
// whose status Hepsiburada does not name keeps its panel status (owner, 26 Nov 2026: a statusless package stays Açık).
[Collection("postgres-integration")]
public sealed class HepsiburadaPackageReconcileGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;
    private const string Job = MarketplaceJobTypes.HepsiburadaOrderStatusSync;
    private const string BatchSizeKey = "MarketplaceSync:HepsiburadaPackageStatusReconciliation:BatchSize";

    public static TheoryData<string> Scenarios => new() { "states", "paging", "order-read-fails", "tracking-read-fails", "nothing-to-read" };

    // Not one order of the batch could be read: Hepsiburada itself is not answering, so the pass fails and asks for the same
    // packages again, instead of passing over every one of them.
    [PostgreSqlFact]
    public async Task ABatchOfWhichNoOrderCouldBeReadIsAskedForAgain()
    {
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        await run.SeedAsync(db =>
        {
            foreach (var number in new[] { "HB-X", "HB-Y" })
            {
                var order = GoldenSeeds.NewOrder(run, number, Start.AddDays(-3));
                db.Orders.Add(order);
                db.ShipmentPackages.Add(GoldenSeeds.NewPackage(run, order, $"{number}-P", Start.AddHours(-5)));
            }
        });
        var port = new GoldenMarketplace();
        var asked = new List<string>();
        port.Answers["orders.Get"] = args =>
        {
            asked.Add((string)args[0]!);
            return AdapterResult<RemoteOrder>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Remote5xx, "HB_UNAVAILABLE", 503));
        };

        for (var pass = 1; pass <= 2; pass++)
            Assert.Equal("HB_UNAVAILABLE", (await run.RunAsync($"pass-{pass}", Job, port, "{}", Guid.CreateVersion7())).ErrorCode);

        Assert.Equal(["HB-X", "HB-Y", "HB-X", "HB-Y"], asked);
    }

    [PostgreSqlTheory]
    [MemberData(nameof(Scenarios))]
    public async Task TheReconcileAsksAndStoresTheSameThings(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        var seeded = new List<(Order Order, ShipmentPackage Package)>();
        (Order, ShipmentPackage) Add(string number, ShipmentPackageStatus status, string raw, TimeSpan statusAge, string? packageId = null)
        {
            var order = GoldenSeeds.NewOrder(run, number, Start.AddDays(-3));
            order.DerivedStatus = status == ShipmentPackageStatus.Delivered ? "DELIVERED" : "PROCESSING";
            var package = GoldenSeeds.NewPackage(run, order, packageId ?? $"{number}-P", Start - statusAge);
            package.Status = status;
            package.RawStatus = raw;
            seeded.Add((order, package));
            return (order, package);
        }
        void SeedRows()
        {
            if (scenario != "nothing-to-read")
            {
                Add("HB-A", ShipmentPackageStatus.Processing, "Picking", TimeSpan.FromHours(5));
                Add("HB-B", ShipmentPackageStatus.ReadyToShip, "Packaged", TimeSpan.FromHours(6));
                Add("HB-C", ShipmentPackageStatus.Shipped, "Shipped", TimeSpan.FromHours(7));
                Add("HB-D", ShipmentPackageStatus.ReadyToShip, "Packaged", TimeSpan.FromHours(8));
                Add("HB-E", ShipmentPackageStatus.Shipped, "Shipped", TimeSpan.FromHours(9));
                Add("HB-F", ShipmentPackageStatus.New, "Open", TimeSpan.FromHours(10));
                Add("HB-G", ShipmentPackageStatus.Processing, "Picking", TimeSpan.FromHours(11));
                Add("HB-H", ShipmentPackageStatus.Shipped, "Shipped", TimeSpan.FromHours(12));
                // The detail answers with another order number.
                Add("HB-I", ShipmentPackageStatus.Shipped, "Shipped", TimeSpan.FromHours(13));
                // Neither the detail nor the tracking port knows the package.
                Add("HB-M", ShipmentPackageStatus.Shipped, "Shipped", TimeSpan.FromHours(14));
                // Delivered recently (inside the one-month window) is read; delivered long ago is not.
                Add("HB-J", ShipmentPackageStatus.Delivered, "Delivered", TimeSpan.FromDays(2));
                Add("HB-K", ShipmentPackageStatus.Delivered, "Delivered", TimeSpan.FromDays(60));
                // A placeholder of the order's remainder is never read.
                Add("HB-L", ShipmentPackageStatus.New, "Open", TimeSpan.FromHours(1), packageId: "order:HB-L:remainder");
            }
            else
            {
                Add("HB-K", ShipmentPackageStatus.Delivered, "Delivered", TimeSpan.FromDays(60));
            }
        }
        await run.SeedAsync(db =>
        {
            SeedRows();
            foreach (var (order, package) in seeded)
            {
                db.Orders.Add(order);
                db.OrderLines.Add(new OrderLine
                {
                    Id = run.NewId(),
                    TenantId = run.Tenant.Id,
                    OrderId = order.Id,
                    ExternalLineId = $"{order.ExternalOrderId}-1",
                    Sku = $"SKU-{order.ExternalOrderId}",
                    TitleSnapshot = "Ürün",
                    OrderedQuantity = 1,
                    UnitPrice = 100m,
                    VatRate = 20m,
                    RawStatus = package.RawStatus
                });
                db.ShipmentPackages.Add(package);
            }
        });

        var port = new GoldenMarketplace();
        // The open-order pass before the reconcile: every order "not found", which Hepsiburada leaves without an issue.
        port.Answers["orders.GetHinted"] = _ => AdapterResult<RemoteOrder>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotFound, "ORDER_NOT_FOUND", 404));
        RemoteOrder Remote(string number, params RemotePackage[] packages) => new(number, number, Start.AddDays(-3), Start.AddHours(-1), "TRY", 100m, 0m, 100m,
            "{\"customerFirstName\":\"Golden\"}", "{}", "{}", [new RemoteOrderLine($"{number}-1", $"SKU-{number}", null, "Ürün", 1, 100m, 20m, "Created")], packages, "{}");
        RemotePackage Package(string id, string raw, TimeSpan age) => new(id, null, raw, (Start - age), "HepsiJet", $"TRK-{id}", [], 100m, 0m, 100m, CargoBarcode: $"BC-{id}");
        port.Answers["orders.Get"] = args =>
        {
            var number = (string)args[0]!;
            if (scenario == "order-read-fails" && number == "HB-B")
                return AdapterResult<RemoteOrder>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Remote5xx, "HB_UNAVAILABLE", 503));
            return number switch
            {
                // In sync: the panel's status time stays.
                "HB-A" => AdapterResult<RemoteOrder>.Success(Remote(number, Package("HB-A-P", "Picking", TimeSpan.FromHours(2)))),
                // Changed, with the detail's own (newer) time.
                "HB-B" => AdapterResult<RemoteOrder>.Success(Remote(number, Package("HB-B-P", "Shipped", TimeSpan.FromHours(1)))),
                // Changed, with a time older than the panel's: observed now.
                "HB-C" => AdapterResult<RemoteOrder>.Success(Remote(number, Package("HB-C-P", "Delivered", TimeSpan.FromHours(20)))),
                // The detail does not list the package: the tracking port answers for it.
                "HB-D" or "HB-E" or "HB-F" or "HB-M" => AdapterResult<RemoteOrder>.Success(Remote(number)),
                // An unknown status: the panel keeps its own.
                "HB-G" => AdapterResult<RemoteOrder>.Success(Remote(number, Package("HB-G-P", "Mysterious", TimeSpan.FromHours(1)))),
                "HB-H" => AdapterResult<RemoteOrder>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotFound, "ORDER_NOT_FOUND", 404)),
                "HB-J" => AdapterResult<RemoteOrder>.Success(Remote(number, Package("HB-J-P", "Delivered", TimeSpan.FromDays(2)))),
                _ => AdapterResult<RemoteOrder>.Success(Remote("OTHER-" + number, Package($"{number}-P", "Delivered", TimeSpan.FromHours(1))))
            };
        };
        port.Answers["packages.Tracking"] = args =>
        {
            var packageNumber = (string)args[0]!;
            if (scenario == "tracking-read-fails" && packageNumber == "HB-E-P")
                return AdapterResult<PackageTrackingStatusSnapshot>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Remote5xx, "HB_UNAVAILABLE", 503));
            return packageNumber switch
            {
                "HB-D-P" => AdapterResult<PackageTrackingStatusSnapshot>.Success(new(packageNumber, "Delivered", "Aras", "TRK-D", "HB-D", "BC-D")),
                // No status named: the panel status stays (a statusless Hepsiburada package stays open).
                "HB-E-P" => AdapterResult<PackageTrackingStatusSnapshot>.Success(new(packageNumber, null, "Aras", "TRK-E", "HB-E", null)),
                "HB-F-P" => AdapterResult<PackageTrackingStatusSnapshot>.Success(new(packageNumber, "Shipped", "Aras", "TRK-F", "ANOTHER-ORDER", null)),
                _ => AdapterResult<PackageTrackingStatusSnapshot>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotFound, "PACKAGE_NOT_FOUND", 404))
            };
        };

        if (scenario == "paging")
        {
            run.Settings[BatchSizeKey] = "4";
            for (var pass = 1; pass <= 5; pass++)
            {
                await run.RunAsync($"pass-{pass}", Job, port, "{}", Guid.CreateVersion7());
                run.Clock.Advance(TimeSpan.FromMinutes(1));
            }
            // The pass ended a minute ago: within the hour nothing is read again; after it, the next pass starts.
            await run.RunAsync("within-the-interval", Job, port, "{}", Guid.CreateVersion7());
            run.Clock.Advance(TimeSpan.FromHours(1));
            await run.RunAsync("after-the-interval", Job, port, "{}", Guid.CreateVersion7());
        }
        else
        {
            await run.RunAsync("read", Job, port, "{}", Guid.CreateVersion7());
            run.Clock.Advance(TimeSpan.FromMinutes(1));
            await run.RunAsync("again", Job, port, "{}", Guid.CreateVersion7());
        }
        await run.MatchesAsync($"ReadJobs/hepsiburada-package_reconcile-{scenario}.golden.json");
    }
}
