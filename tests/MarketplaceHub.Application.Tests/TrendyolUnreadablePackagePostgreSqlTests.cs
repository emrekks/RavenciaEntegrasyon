using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 02-6: a Trendyol package that comes but cannot be read, in the two reads that ask package by package.
[Collection("postgres-integration")]
public sealed class TrendyolUnreadablePackagePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly AdapterError Unreadable = new(AdapterErrorClass.ContractViolation, "ORDER_PACKAGE_INVALID", "Sipariş paketi içeri alınmadı.", null, null, null);

    // The cargo check's issue closes when the package leaves what can be read: Trendyol no longer shows it, or it was delivered
    // before the look-back. While it is only unreadable it stays open.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheCargoCheckIssueClosesWhenThePackageLeavesTheReadWindow(bool notFound)
    {
        using var culture = JobGolden.InvariantCulture();
        var run = new GoldenRun(fixture, "TRENDYOL");
        await run.SeedAsync(db =>
        {
            var order = GoldenSeeds.NewOrder(run, "69001", JobGolden.Start.AddDays(-4));
            var package = GoldenSeeds.NewPackage(run, order, "9001", JobGolden.Start.AddDays(-1));
            package.Status = ShipmentPackageStatus.Delivered;
            package.CargoProviderExternalId = null;
            package.CargoTrackingNumber = null;
            db.Orders.Add(order);
            db.ShipmentPackages.Add(package);
        });
        var error = Unreadable;
        var port = new GoldenMarketplace();
        port.Answers["orders.GetPackageLookup"] = _ => AdapterResult<RemoteOrderPackage>.Failure(error);
        async Task<IssueStatus> CheckAsync(string step)
        {
            var result = await run.RunAsync(step, MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation, port);
            Assert.True(result.Succeeded, $"{step}: {result.ErrorCode} {result.ErrorSummary}");
            run.Clock.Advance(TimeSpan.FromMinutes(10));
            await using var db = fixture.CreateContext();
            return await db.OperationalIssues.Where(x => x.TenantId == run.Tenant.Id && x.DedupeKey == $"trendyol-cargo-info:{run.Connection.Id}:9001").Select(x => x.Status).SingleAsync();
        }

        Assert.Equal(IssueStatus.Open, await CheckAsync("first"));
        Assert.Equal(IssueStatus.Open, await CheckAsync("again"));
        if (notFound) error = GoldenMarketplace.Error(AdapterErrorClass.NotFound, "TRENDYOL_PACKAGE_OUT_OF_READ_WINDOW", 404);
        else run.Clock.Advance(TimeSpan.FromDays(91));
        Assert.Equal(IssueStatus.Resolved, await CheckAsync("left"));
    }

    // The package fallback of a read by order number stores the packages it can read and opens an issue for the one it cannot;
    // nothing readable ends the job with that package's own error.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePackageFallbackStoresTheReadablePackagesOfTheOrder(bool otherReadable)
    {
        using var culture = JobGolden.InvariantCulture();
        var remote = TrendyolJsonMapper.Orders(ContractFixture.Read("Trendyol/shipmentPackages-docs-sample.json")).Items[0];
        var readable = Assert.Single(remote.Packages).ExternalPackageId;
        var run = new GoldenRun(fixture, "TRENDYOL");
        await run.SeedAsync(db =>
        {
            var order = GoldenSeeds.NewOrder(run, remote.ExternalOrderId, remote.OrderedAt.ToUniversalTime());
            db.Orders.Add(order);
            foreach (var id in new[] { "BROKEN-1", readable }) db.ShipmentPackages.Add(GoldenSeeds.NewPackage(run, order, id, remote.OrderedAt.ToUniversalTime()));
        });
        var port = new GoldenMarketplace();
        port.Answers["orders.GetHinted"] = _ => AdapterResult<RemoteOrder>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotFound, "REMOTE_ORDER_NOT_FOUND", 404));
        port.Answers["orders.GetPackageLookup"] = args => (string)args[0]! == readable && otherReadable
            ? AdapterResult<RemoteOrderPackage>.Success(new(remote.ExternalOrderId, remote.Packages[0], remote))
            : AdapterResult<RemoteOrderPackage>.Failure((string)args[0]! == "BROKEN-1" ? Unreadable : GoldenMarketplace.Error(AdapterErrorClass.NotFound, "REMOTE_PACKAGE_NOT_FOUND", 404));

        var result = await run.RunAsync("single", MarketplaceJobTypes.OrderSync, port, JsonSerializer.Serialize(new { connectionId = run.Connection.Id, externalOrderId = remote.ExternalOrderId }), run.NewId());

        await using var db = fixture.CreateContext();
        if (!otherReadable)
        {
            Assert.Equal((false, "ORDER_PACKAGE_INVALID"), (result.Succeeded, result.ErrorCode));
            return;
        }
        Assert.True(result.Succeeded, result.ErrorSummary);
        Assert.Equal(remote.Lines.Count, await db.OrderLines.CountAsync(x => x.TenantId == run.Tenant.Id));
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id && x.Code == "ORDER_PACKAGE_INVALID");
        Assert.Equal((IssueStatus.Open, $"order-contract:{run.Connection.Id}:BROKEN-1:ORDER_PACKAGE_INVALID"), (issue.Status, issue.DedupeKey));
    }
}
