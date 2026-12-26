using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L14-N: Hepsiburada names the seller's own discount on every line (merchantDiscount, totalMerchantDiscount), but its unitPrice is
// already the price after it: live (26 Dec 2026) all 81 orders with one were paid the sum of their unit prices. The order's amounts
// are therefore the sum of its lines, whichever of its packages was read last, and that discount is never taken off a second time.
[Collection("postgres-integration")]
public sealed class HepsiburadaSellerDiscountPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task PackagesReadApart_GiveTheOrderTheSumOfItsPaidPrices_InAnyOrderAndAgain()
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"hb-md-{Guid.NewGuid():N}"[..30], DisplayName = "hb-md", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.Hepsiburada, Environment = "PRODUCTION", DisplayName = "hb-md", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            await seed.SaveChangesAsync();
        }

        // The paid order list names each line on its own, before a package exists; the packages come later, one a read.
        await ReadAsync(HepsiburadaJsonMapper.PaidOrderLine(Json(PaidLine("L1", "MD-1", 574.14m, 104.86m, 20m))));
        await ReadAsync(HepsiburadaJsonMapper.PaidOrderLine(Json(PaidLine("L2", "MD-2", 648.28m, 116.26m, 34.46m))));
        await AssertAmountsAsync();
        var first = Package("P1", "L1", "MD-1", 574.14m, 104.86m, 20m);
        var second = Package("P2", "L2", "MD-2", 648.28m, 116.26m, 34.46m);
        foreach (var package in new[] { first, second, first, first, second })
        {
            await ReadAsync(HepsiburadaJsonMapper.OrderPackage(Json(package)).OrderSnapshot!);
            await AssertAmountsAsync();
        }

        await using var db = fixture.CreateContext();
        Assert.Equal([574.14m, 648.28m], await db.ShipmentPackages.Where(x => x.TenantId == tenant.Id).OrderBy(x => x.ExternalPackageId).Select(x => x.NetAmount).ToListAsync());
        Assert.All(await db.ShipmentPackages.Where(x => x.TenantId == tenant.Id).Select(x => x.DiscountAmount).ToListAsync(), discount => Assert.Equal(0m, discount));

        async Task ReadAsync(RemoteOrder order)
        {
            await using var read = fixture.CreateContext();
            Assert.True(await new OrderIngestionService(read, new IssueRecorder(read), new SyncCursorStore(read), fixture.TimeProvider, null, new JobRunContext())
                .UpsertOrder(tenant.Id, connection.Id, order, CancellationToken.None));
        }

        async Task AssertAmountsAsync()
        {
            await using var read = fixture.CreateContext();
            var order = await read.Orders.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Assert.Equal((1222.42m, 0m, 1222.42m), (order.GrossAmount, order.DiscountAmount, order.NetAmount));
        }
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private static object Try(decimal amount) => new { currency = "TRY", amount };

    private static object PaidLine(string id, string sku, decimal paid, decimal platformDiscount, decimal sellerDiscount) => new
    {
        id,
        orderNumber = "HB-MD-1",
        orderDate = "2026-12-20T10:00:00",
        lastStatusUpdateDate = "2026-12-20T10:05:00",
        status = "Open",
        sku,
        merchantSku = sku,
        name = sku,
        quantity = 1,
        unitPrice = Try(paid),
        totalPrice = Try(paid),
        vatRate = 10,
        hbDiscount = new { unitPrice = Try(platformDiscount), totalPrice = Try(platformDiscount) },
        merchantDiscount = new { unitPrice = Try(sellerDiscount), totalPrice = Try(sellerDiscount) }
    };

    private static object Package(string number, string lineId, string sku, decimal paid, decimal platformDiscount, decimal sellerDiscount) => new
    {
        packageNumber = number,
        orderDate = "2026-12-20T10:00:00",
        packageDate = "2026-12-20T11:00:00",
        status = "Open",
        totalPrice = Try(paid),
        items = new[]
        {
            new
            {
                orderNumber = "HB-MD-1",
                lineItemId = lineId,
                hbSku = sku,
                merchantSku = sku,
                productName = sku,
                quantity = 1,
                price = Try(paid),
                unitPrice = Try(paid),
                totalPrice = Try(paid),
                merchantUnitPrice = Try(paid + platformDiscount),
                vatRate = 10,
                unitHBDiscount = Try(platformDiscount),
                totalHBDiscount = Try(platformDiscount),
                unitMerchantDiscount = Try(sellerDiscount),
                totalMerchantDiscount = Try(sellerDiscount)
            }
        }
    };
}
