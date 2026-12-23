using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The package fallback of Trendyol's single-order read, with the package read answered (SingleOrderReadGoldenPostgreSqlTests
// pins only that it is asked): Trendyol no longer shows the order by its number, so the requested package and the packages
// the panel knows of it are read, and the order snapshots they carry are stored; a package Trendyol does not know leaves the
// order read's own error, one it could not answer for keeps the package's.
[Collection("postgres-integration")]
public sealed class TrendyolPackageFallbackReadGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData("found", JobCompletionKind.Succeeded, null)]
    [InlineData("known-package-found", JobCompletionKind.Succeeded, null)]
    [InlineData("not-found", JobCompletionKind.Blocked, "REMOTE_ORDER_NOT_FOUND")]
    [InlineData("refused", JobCompletionKind.Retry, "REMOTE_5XX")]
    public async Task ThePackageFallbackAsksAndStoresTheSameThings(string scenario, JobCompletionKind kind, string? code)
    {
        using var culture = JobGolden.InvariantCulture();
        var remote = TrendyolJsonMapper.Orders(ContractFixture.Read("Trendyol/shipmentPackages-docs-sample.json")).Items[0];
        var package = Assert.Single(remote.Packages);
        var run = new GoldenRun(fixture, "TRENDYOL");
        var known = scenario == "known-package-found";
        await run.SeedAsync(db =>
        {
            if (!known) return;
            // The order the panel read before, with its package: nothing but the order's number is asked for.
            var order = GoldenSeeds.NewOrder(run, remote.ExternalOrderId, remote.OrderedAt.ToUniversalTime());
            order.DerivedStatus = "NEW";
            var stored = GoldenSeeds.NewPackage(run, order, package.ExternalPackageId, remote.OrderedAt.ToUniversalTime());
            stored.Status = ShipmentPackageStatus.New;
            stored.RawStatus = "Created";
            db.Orders.Add(order);
            db.ShipmentPackages.Add(stored);
        });

        var port = new GoldenMarketplace();
        port.Answers["orders.GetHinted"] = _ => AdapterResult<RemoteOrder>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotFound, "REMOTE_ORDER_NOT_FOUND", 404));
        port.Answers["orders.GetPackageLookup"] = _ => scenario switch
        {
            "not-found" => AdapterResult<RemoteOrderPackage>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotFound, "REMOTE_PACKAGE_NOT_FOUND", 404)),
            "refused" => AdapterResult<RemoteOrderPackage>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Remote5xx, "REMOTE_5XX", 503)),
            _ => AdapterResult<RemoteOrderPackage>.Success(new(remote.ExternalOrderId, package, remote))
        };
        var payload = JsonSerializer.Serialize(new { connectionId = run.Connection.Id, externalOrderId = remote.ExternalOrderId, packageNumber = known ? null : package.ExternalPackageId });

        var result = await run.RunAsync("single", MarketplaceJobTypes.OrderSync, port, payload, run.NewId());

        Assert.Equal((kind, code), (result.Kind, result.ErrorCode));
        await using (var db = fixture.CreateContext())
        {
            var lines = await db.OrderLines.AsNoTracking().CountAsync(x => x.TenantId == run.Tenant.Id);
            Assert.Equal(kind == JobCompletionKind.Succeeded ? remote.Lines.Count : 0, lines);
        }
        await run.MatchesAsync($"SingleOrderReads/trendyol-package-fallback-{scenario}.golden.json");
    }
}
