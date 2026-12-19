using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Toplu Düzenleme's Maliyet (owner, 19 Dec 2026): the panel's own unit cost of a variant is written alone (no marketplace
// offer or job moves), 0 is "not entered" and stored as empty, a negative cost and a stale version are refused, the
// change is logged, and the profit report reads the new cost for a sale that kept none.
[Collection("postgres-integration")]
public sealed class QuickEditCostPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset ReportNow = new(2026, 10, 20, 7, 30, 0, TimeSpan.Zero);
    private static readonly DateOnly Day = new(2026, 10, 15);
    private static readonly DateTimeOffset Noon = new(2026, 10, 15, 9, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [PostgreSqlFact]
    public async Task A_cost_written_alone_is_logged_leaves_marketplaces_alone_and_moves_the_profit_report()
    {
        var (tenant, connection, product, variant, order, line) = Seed("qe-cost");
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant); db.PlatformConnections.Add(connection); db.Products.Add(product); db.ProductVariants.Add(variant); db.Orders.Add(order); db.OrderLines.Add(line);
            await db.SaveChangesAsync();
        }
        try
        {
            Assert.Equal(80m, (await ReportAsync(tenant.Id)).Cost.CostTotal);
            var outboxBefore = await CountAsync(db => db.IntegrationOutboxEvents.CountAsync(row => row.TenantId == tenant.Id && row.ResourceType != "products"));

            await using (var db = fixture.CreateContext())
            {
                var saved = await Service(db).UpdateVariantCostAsync(tenant.Id, Guid.CreateVersion7(), variant.Id, 1, new UpdateVariantCostCommand(70m), "qe-cost-1", CancellationToken.None);
                Assert.True(saved.Succeeded, saved.Error?.Message);
                Assert.Equal((70m, 2L), (saved.Value!.CostPrice, saved.Value.Version));
            }
            // The report reads the new cost for the sale that kept none: 2 units at 70.
            Assert.Equal(140m, (await ReportAsync(tenant.Id)).Cost.CostTotal);
            // Ürün Hareketleri holds the change; nothing is queued for a marketplace.
            Assert.Equal(1, await CountAsync(db => db.ProductChangeEntries.CountAsync(row => row.TenantId == tenant.Id && row.VariantId == variant.Id && row.Field == ProductChangeFields.Cost)));
            // The screens' own "products changed" event is the only one; no other resource (offers, stock, jobs) is announced.
            Assert.Equal(outboxBefore, await CountAsync(db => db.IntegrationOutboxEvents.CountAsync(row => row.TenantId == tenant.Id && row.ResourceType != "products")));
            Assert.Equal(0, await CountAsync(db => db.ChannelOffers.CountAsync(row => row.TenantId == tenant.Id)));

            await using (var db = fixture.CreateContext())
            {
                var service = Service(db);
                var negative = await service.UpdateVariantCostAsync(tenant.Id, Guid.CreateVersion7(), variant.Id, 2, new UpdateVariantCostCommand(-1m), "qe-cost-2", CancellationToken.None);
                Assert.False(negative.Succeeded);
                var stale = await service.UpdateVariantCostAsync(tenant.Id, Guid.CreateVersion7(), variant.Id, 1, new UpdateVariantCostCommand(50m), "qe-cost-3", CancellationToken.None);
                Assert.False(stale.Succeeded);
                Assert.Equal(412, stale.Error!.Status);
                // 0 is "not entered": stored as empty.
                var zero = await service.UpdateVariantCostAsync(tenant.Id, Guid.CreateVersion7(), variant.Id, 2, new UpdateVariantCostCommand(0m), "qe-cost-4", CancellationToken.None);
                Assert.True(zero.Succeeded, zero.Error?.Message);
            }
            await using (var db = fixture.CreateContext())
                Assert.Null((await db.ProductVariants.AsNoTracking().SingleAsync(row => row.Id == variant.Id)).CostPrice);
        }
        finally
        {
            await using var db = fixture.CreateContext();
            var tenantId = tenant.Id;
            await db.ProductChangeEntries.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
            await db.AuditLogs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
            await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
            await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
            await db.ProductVariants.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
            await db.Products.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
            await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
            await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
            await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
        }
    }

    private VariantCostService Service(AppDbContext db) => new(db, fixture.TimeProvider);

    private async Task<int> CountAsync(Func<AppDbContext, Task<int>> count)
    {
        await using var db = fixture.CreateContext();
        return await count(db);
    }

    private async Task<ReportSalesView> ReportAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        var result = await new ReportsService(db, new FixedClock(ReportNow)).SalesAsync(tenantId, new ReportSalesQuery(Day, Day, null, null, null, false), CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Message);
        return result.Value!;
    }

    private static (Tenant, PlatformConnection, Product, ProductVariant, Order, OrderLine) Seed(string code)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..24], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = ReportNow, UpdatedAt = ReportNow, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"s-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Kılıf", Description = "", Status = ProductStatus.Active, CreatedAt = ReportNow, UpdatedAt = ReportNow };
        var sku = $"QC-{Guid.NewGuid():N}"[..16].ToUpperInvariant();
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, OptionSignature = "Renk: Siyah", CostPrice = 40m, Desi = 2m, CreatedAt = ReportNow, UpdatedAt = ReportNow };
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ExternalOrderId = $"{code}-order",
            OrderNumber = $"{code}-order",
            Currency = "TRY",
            GrossAmount = 200m,
            NetAmount = 200m,
            OrderedAt = Noon,
            LastRemoteModifiedAt = Noon,
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = ReportNow,
            UpdatedAt = ReportNow,
            Version = 1
        }.Derived();
        // The line kept no cost, so the report follows the variant's.
        var line = new OrderLine
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            OrderId = order.Id,
            VariantId = variant.Id,
            ExternalLineId = $"{code}-1",
            Sku = sku,
            TitleSnapshot = "Kılıf",
            SourceSnapshotJson = """{"commission":20}""",
            OrderedQuantity = 2m,
            UnitPrice = 100m,
            VatRate = 20m,
            RawStatus = "Delivered"
        };
        return (tenant, connection, product, variant, order, line);
    }
}
