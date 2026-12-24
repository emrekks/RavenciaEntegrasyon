using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L26-4: the check of an unclear action reads the order again; a read the ingestion refuses (a line without a package, an
// invalid quantity) stores nothing, so the panel's old state says neither "applied" nor "not applied". Here the marketplace
// already shows the action applied and only the read is broken.
[Collection("postgres-integration")]
public sealed class ExternalEffectRefusedReadPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    [PostgreSqlTheory]
    [InlineData("PICKING", "line-without-package")]
    [InlineData("PICKING", "invalid-quantity")]
    [InlineData("CHANGE_CARGO_PROVIDER", "line-without-package")]
    [InlineData("CHANGE_CARGO_PROVIDER", "invalid-quantity")]
    [InlineData("CREATE_PACKAGE", "line-without-package")]
    [InlineData("CREATE_PACKAGE", "invalid-quantity")]
    public async Task ARefusedRead_LeavesTheActionOpen(string action, string defect)
    {
        var run = new GoldenRun(fixture, "TRENDYOL");
        await run.SeedAsync();
        await using (var db = fixture.CreateContext(new FrozenClock(Start.AddMinutes(-30))))
            await run.Processor(db, new GoldenMarketplace()).UpsertOrders(run.Tenant.Id, run.Connection.Id, [Order("Created", "ARAS", ["P1"])], CancellationToken.None);
        Guid effectId;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var package = await db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id);
            var effect = new ExternalEffectRecord
            {
                Id = Guid.CreateVersion7(),
                TenantId = run.Tenant.Id,
                EffectType = MarketplaceJobTypes.ShipmentAction,
                IdempotencyKey = $"refused-read:{action}",
                CreatedAt = Start.AddMinutes(-20),
                SentAt = Start.AddMinutes(-19),
                ConnectionId = run.Connection.Id,
                TargetId = action == "CREATE_PACKAGE" ? package.OrderId : package.Id,
                Action = action,
                ExpectedValue = action switch { "CHANGE_CARGO_PROVIDER" => "YURTICI", "CREATE_PACKAGE" => "1", _ => null }
            };
            effectId = effect.Id;
            db.ExternalEffectRecords.Add(effect);
            await db.SaveChangesAsync();
        }
        var applied = action switch
        {
            "PICKING" => Order("Picking", "ARAS", ["P1"]),
            "CHANGE_CARGO_PROVIDER" => Order("Created", "YURTICI", ["P1"]),
            _ => Order("Created", "ARAS", ["P1", "P2"])
        };
        var broken = applied with
        {
            Lines = defect == "invalid-quantity" ? [applied.Lines[0] with { Quantity = -1m }] : [.. applied.Lines, applied.Lines[0] with { ExternalLineId = "L2" }]
        };
        var port = new GoldenMarketplace();
        port.Answers["orders.GetHinted"] = _ => AdapterResult<RemoteOrder>.Success(broken);

        var result = await run.RunAsync("check", MarketplaceJobTypes.ExternalEffectReconcile, port, $$"""{"effectId":"{{effectId}}"}""", Guid.CreateVersion7());

        Assert.True(result.Continues, $"{result.Kind} {result.ErrorCode}");
        await using var check = fixture.CreateContext();
        var open = await check.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id);
        Assert.Equal((1, null, null), (open.UnclearChecks, open.CompletedAt, open.Outcome));
        // The read was refused (its own problem record), and nothing says the action was not applied.
        var problem = Assert.Single(await check.OperationalIssues.AsNoTracking().Where(x => x.TenantId == run.Tenant.Id).ToListAsync());
        Assert.Equal(defect == "invalid-quantity" ? "ORDER_LINE_QUANTITY_INVARIANT_REJECTED" : "ORDER_LINE_COVERAGE_INVALID", problem.Code);
        Assert.False(await check.PanelNotifications.AnyAsync(x => x.TenantId == run.Tenant.Id));
    }

    private static RemoteOrder Order(string status, string cargoProvider, string[] packages) =>
        new("5001", "5001", Start.AddDays(-1), Start.AddHours(-3), "TRY", 100m, 0m, 100m, "{\"customerFirstName\":\"Golden\"}", "{}", "{}",
            [new RemoteOrderLine("L1", "SKU-1", "8690000000001", "Ürün", 2m, 50m, 20m, status)],
            [.. packages.Select(id => new RemotePackage(id, null, status, Start.AddHours(-3), cargoProvider, "TRK1", [new RemotePackageAllocation("L1", 2m / packages.Length, 0, 0, 0, 0)], 100m, 0m, 100m))], "{}");
}
