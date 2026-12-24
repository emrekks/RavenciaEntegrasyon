using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 28-6: a Shopify return read before its order is stored with that order, read by its id; it used to be dropped with an
// issue and came back only with a full read.
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task ShopifyReturn_ReadBeforeItsOrder_BringsTheOrderAndIsStored()
    {
        var (tenant, connection, _) = await SeedReadGuardConnectionAsync("shopify-return-order", "SHOPIFY", "RETURNS");
        try
        {
            var reads = new List<string>();
            var ports = ShopifyReturnPorts(fixture.Now.AddDays(-1), id => { reads.Add(id); return AdapterResult<RemoteOrder>.Success(ShopifyReturnOrder(id)); });

            var result = await RunReadGuardJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, orders: ports, returns: ports);

            Assert.True(result.Succeeded, result.ErrorSummary);
            Assert.Equal(["SH-1"], reads);
            await using var check = fixture.CreateContext();
            var claim = await check.ReturnClaims.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Assert.Equal("SH-1", (await check.Orders.AsNoTracking().SingleAsync(x => x.Id == claim.OrderId)).ExternalOrderId);
            Assert.False(await check.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.Code == "RETURN_ORDER_NOT_FOUND" && x.Status != IssueStatus.Resolved));

            // The order is stored now: the next read asks for nothing more.
            Assert.True((await RunReadGuardJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, orders: ports, returns: ports)).Succeeded);
            Assert.Equal(["SH-1"], reads);
        }
        finally { await DeleteReturnReadTenantAsync(tenant.Id); }
    }

    // Not reachable just now: the read stops before its watermark, so the return is read again. Not given at all: the read goes
    // on and the issue names the order, as before.
    [PostgreSqlTheory]
    [InlineData(AdapterErrorClass.RateLimit, false)]
    [InlineData(AdapterErrorClass.NotFound, true)]
    public async Task ShopifyReturn_WhoseOrderCannotBeRead_IsNeverPassedOverSilently(AdapterErrorClass error, bool readGoesOn)
    {
        var (tenant, connection, watermark) = await SeedReadGuardConnectionAsync("shopify-return-order-fails", "SHOPIFY", "RETURNS");
        try
        {
            var ports = ShopifyReturnPorts(fixture.Now.AddDays(-1), _ => AdapterResult<RemoteOrder>.Failure(GoldenMarketplace.Error(error, "ORDER_READ_FAILED")));

            var result = await RunReadGuardJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, orders: ports, returns: ports);

            Assert.Equal(readGoesOn, result.Succeeded);
            await using var check = fixture.CreateContext();
            Assert.False(await check.ReturnClaims.AnyAsync(x => x.TenantId == tenant.Id));
            Assert.Equal(readGoesOn, await check.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.Code == "RETURN_ORDER_NOT_FOUND"));
            if (!readGoesOn) await AssertWatermarkUnchangedAsync(tenant.Id, "RETURNS", watermark);
        }
        finally { await DeleteReturnReadTenantAsync(tenant.Id); }
    }

    // A return older than the order read's history (three months) brings no order in with it.
    [PostgreSqlFact]
    public async Task ShopifyReturn_OlderThanTheOrderHistory_BringsNoOrder()
    {
        var (tenant, connection, _) = await SeedReadGuardConnectionAsync("shopify-return-order-old", "SHOPIFY", "RETURNS");
        try
        {
            var ports = ShopifyReturnPorts(fixture.Now.AddMonths(-4), _ => throw new InvalidOperationException("the order must not be read"));
            Assert.True((await RunReadGuardJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, """{"forceFull":true}""", orders: ports, returns: ports)).Succeeded);
            await using var check = fixture.CreateContext();
            Assert.False(await check.Orders.AnyAsync(x => x.TenantId == tenant.Id));
        }
        finally { await DeleteReturnReadTenantAsync(tenant.Id); }
    }

    private static GoldenMarketplace ShopifyReturnPorts(DateTimeOffset requestedAt, Func<string, AdapterResult<RemoteOrder>> order)
    {
        var claim = new RemoteReturnClaim("SR-1", "SH-1", "REQUESTED", null, null, null, requestedAt, [new RemoteReturnLine("SRL-1", "SH-1-L", 1m)], "{}", RequestedAt: requestedAt);
        var ports = new GoldenMarketplace();
        ports.Answers["returns.Poll"] = _ => AdapterResult<AdapterPageResult<RemoteReturnClaim>>.Success(new([claim], null, false));
        ports.Answers["orders.Get"] = args => order((string)args[0]!);
        return ports;
    }

    private RemoteOrder ShopifyReturnOrder(string id) =>
        new(id, $"#{id}", fixture.Now.AddDays(-3), fixture.Now.AddDays(-1), "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
            [new RemoteOrderLine($"{id}-L", "SH-SKU", null, "Ürün", 1m, 100m, 20m, "FULFILLED")],
            [new RemotePackage($"{id}-P", null, "SUCCESS", fixture.Now.AddDays(-2), null, null, [new RemotePackageAllocation($"{id}-L", 1m, 0m, 1m, 0m, 0m)])], "{}");
}
