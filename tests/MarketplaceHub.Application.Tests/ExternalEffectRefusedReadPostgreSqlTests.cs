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
    // The order is taken and one package of it refused: that package keeps its old state (or is not stored).
    [InlineData("PICKING", "package-quantity")]
    [InlineData("CHANGE_CARGO_PROVIDER", "package-quantity")]
    [InlineData("CREATE_PACKAGE", "package-quantity")]
    public async Task ARefusedRead_LeavesTheActionOpen(string action, string defect)
    {
        var (run, effectId) = await SeedAsync(action);
        var applied = action switch
        {
            "PICKING" => Order("Picking", "ARAS", ["P1"]),
            "CHANGE_CARGO_PROVIDER" => Order("Created", "YURTICI", ["P1"]),
            _ => Order("Created", "ARAS", ["P1", "P2"])
        };
        var broken = defect switch
        {
            "invalid-quantity" => applied with { Lines = [applied.Lines[0] with { Quantity = -1m }] },
            "line-without-package" => applied with { Lines = [.. applied.Lines, applied.Lines[0] with { ExternalLineId = "L2" }] },
            _ => applied with { Packages = [.. applied.Packages.SkipLast(1), Overfull(applied.Packages[^1])] }
        };
        var result = await CheckAsync(run, effectId, broken);

        Assert.True(result.Continues, $"{result.Kind} {result.ErrorCode}");
        await using var check = fixture.CreateContext();
        var open = await check.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id);
        Assert.Equal((1, null, null), (open.UnclearChecks, open.CompletedAt, open.Outcome));
        // The read was refused (its own problem record), and nothing says the action was not applied.
        var problem = Assert.Single(await check.OperationalIssues.AsNoTracking().Where(x => x.TenantId == run.Tenant.Id).ToListAsync());
        Assert.Equal(defect switch
        {
            "invalid-quantity" => "ORDER_LINE_QUANTITY_INVARIANT_REJECTED",
            "line-without-package" => "ORDER_LINE_COVERAGE_INVALID",
            _ => "PACKAGE_QUANTITY_INVARIANT_REJECTED"
        }, problem.Code);
        Assert.False(await check.PanelNotifications.AnyAsync(x => x.TenantId == run.Tenant.Id));
    }

    // A refused package that is not the action's own takes nothing from the answer.
    [PostgreSqlTheory]
    [InlineData("Picking", null)]
    [InlineData("Created", "EXTERNAL_EFFECT_NOT_APPLIED")]
    public async Task AnotherPackagesRefusal_LeavesTheAnswerAsItIs(string status, string? code)
    {
        var (run, effectId) = await SeedAsync("PICKING");
        var read = Order(status, "ARAS", ["P1", "P2"]);
        var result = await CheckAsync(run, effectId, read with { Packages = [read.Packages[0], Overfull(read.Packages[1])] });
        Assert.Equal((JobCompletionKind.Succeeded, code), (result.Kind, result.ErrorCode));
    }

    private static RemotePackage Overfull(RemotePackage package) => package with { Allocations = [new RemotePackageAllocation("L1", 3m, 0, 0, 0, 0)] };

    private static Task<JobExecutionResult> CheckAsync(GoldenRun run, Guid effectId, RemoteOrder read)
    {
        var port = new GoldenMarketplace();
        port.Answers["orders.GetHinted"] = _ => AdapterResult<RemoteOrder>.Success(read);
        return run.RunAsync("check", MarketplaceJobTypes.ExternalEffectReconcile, port, $$"""{"effectId":"{{effectId}}"}""", Guid.CreateVersion7());
    }

    private async Task<(GoldenRun Run, Guid EffectId)> SeedAsync(string action)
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
        return (run, effectId);
    }

    private static RemoteOrder Order(string status, string cargoProvider, string[] packages) =>
        new("5001", "5001", Start.AddDays(-1), Start.AddHours(-3), "TRY", 100m, 0m, 100m, "{\"customerFirstName\":\"Golden\"}", "{}", "{}",
            [new RemoteOrderLine("L1", "SKU-1", "8690000000001", "Ürün", 2m, 50m, 20m, status)],
            [.. packages.Select(id => new RemotePackage(id, null, status, Start.AddHours(-3), cargoProvider, "TRK1", [new RemotePackageAllocation("L1", 2m / packages.Length, 0, 0, 0, 0)], 100m, 0m, 100m))], "{}");
}
