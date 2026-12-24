using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// A Hepsiburada order cancelled before it was packed has no package to hold its status: a late read that still says Open
// does not make it a new order again. An order with a unit left that was not cancelled follows a newer read.
[Collection("postgres-integration")]
public sealed class HepsiburadaCancelledOrderStaleReadPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    private static RemoteOrder Remote(string status, TimeSpan modifiedBefore, decimal cancelled) =>
        new("4000000003", "4000000003", Start.AddDays(-2), Start - modifiedBefore, "TRY", 100m, 0m, 100m, "{\"customerFirstName\":\"Golden\"}", "{}", "{}",
            [new RemoteOrderLine("H1", "SKU-H1", null, "Ürün", 2m, 50m, 20m, status, CancelledQuantity: cancelled)], [], "{}")
        { LifecycleStatus = status };

    private async Task<string> StoreAsync(GoldenRun run, RemoteOrder order)
    {
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            await run.Processor(db, new GoldenMarketplace()).UpsertOrders(run.Tenant.Id, run.Connection.Id, [order], CancellationToken.None);
        await using var check = fixture.CreateContext();
        return (await check.Orders.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id)).DerivedStatus;
    }

    // The late read is older than the order, or carries the same time (a detail without its own change time).
    [PostgreSqlTheory]
    [InlineData(5)]
    [InlineData(2)]
    public async Task ALateOpenReadDoesNotReopenAnOrderCancelledWhole(int lateReadHoursAgo)
    {
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        await run.SeedAsync();
        Assert.Equal("NEW", await StoreAsync(run, Remote("Open", TimeSpan.FromHours(6), 0m)));
        Assert.Equal("CANCELLED", await StoreAsync(run, Remote("Cancelled", TimeSpan.FromHours(2), 2m)));

        Assert.Equal("CANCELLED", await StoreAsync(run, Remote("Open", TimeSpan.FromHours(lateReadHoursAgo), 0m)));
    }

    [PostgreSqlFact]
    public async Task ANewerOpenReadOfAnOrderWithAUnitLeftIsFollowed()
    {
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        await run.SeedAsync();
        Assert.Equal("CANCELLED", await StoreAsync(run, Remote("Cancelled", TimeSpan.FromHours(2), 1m)));

        Assert.Equal("NEW", await StoreAsync(run, Remote("Open", TimeSpan.FromHours(1), 1m)));
    }
}
