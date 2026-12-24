using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// A package event the panel refused because it did not know the marketplace's status: the refusal is remembered under the
// event, and the same event moves the package on once the panel reads it as a status the package can take. A refusal that
// sent the package to review keeps waiting for the owner.
[Collection("postgres-integration")]
public sealed class RefusedPackageStatusReweighPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    private static RemoteOrder Remote(string rawStatus, TimeSpan before) =>
        new("7001", "7001", Start.AddDays(-2), Start - before, "TRY", 100m, 0m, 100m, "{\"customerFirstName\":\"Golden\"}", "{}", "{}",
            [new RemoteOrderLine("L1", "SKU-1", null, "Ürün", 1m, 100m, 20m, rawStatus)],
            [new RemotePackage("P1", null, rawStatus, Start - before, "ARAS", "TRK1", [new RemotePackageAllocation("L1", 1m, 0m, 0m, 0m, 0m)], 100m, 0m, 100m)], "{}");

    private async Task<(ShipmentPackageStatus Status, string Order)> StoreAsync(GoldenRun run, RemoteOrder order)
    {
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            await run.Processor(db, new GoldenMarketplace()).UpsertOrders(run.Tenant.Id, run.Connection.Id, [order], CancellationToken.None);
        await using var check = fixture.CreateContext();
        return ((await check.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id)).Status,
            (await check.Orders.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id)).DerivedStatus);
    }

    [PostgreSqlFact]
    public async Task AnEventRefusedForItsUnknownStatusIsAppliedOnceTheStatusIsKnown()
    {
        var run = new GoldenRun(fixture, "TRENDYOL");
        await run.SeedAsync();
        await StoreAsync(run, Remote("Picking", TimeSpan.FromHours(5)));

        // A status the panel does not know: refused, and refused again while it stays unknown.
        for (var read = 0; read < 2; read++)
            Assert.Equal((ShipmentPackageStatus.Processing, "PROCESSING"), await StoreAsync(run, Remote("HandedOver", TimeSpan.FromHours(2))));

        // The same event, its status now known to the panel.
        Assert.Equal((ShipmentPackageStatus.Shipped, "SHIPPED"), await StoreAsync(run, Remote("Shipped", TimeSpan.FromHours(2))));
        await using var check = fixture.CreateContext();
        Assert.Equal(1, await check.OrderStatusHistory.CountAsync(x => x.TenantId == run.Tenant.Id && x.CanonicalStatus == PackageIngestionSafety.TransitionRejectedCanonicalStatus));
    }

    [PostgreSqlFact]
    public async Task ARefusedEndStateKeepsWaitingForReview()
    {
        var run = new GoldenRun(fixture, "TRENDYOL");
        await run.SeedAsync();
        await StoreAsync(run, Remote("Shipped", TimeSpan.FromHours(5)));

        for (var read = 0; read < 2; read++)
            Assert.Equal(ShipmentPackageStatus.ManualReview, (await StoreAsync(run, Remote("Cancelled", TimeSpan.FromHours(2)))).Status);
    }
}
