using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A resend is one request per marketplace and every marketplace takes at most 1,000 lines in one: a selection of more
// variants is refused before anything is built or queued, one of exactly 1,000 is taken.
[Collection("postgres-integration")]
public sealed class StockResendVariantCapPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public async Task Resend_TakesAThousandVariants_AndRefusesOneMore(int variants, bool taken)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"vcap-{Guid.NewGuid():N}"[..30], DisplayName = "vcap", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Kazak", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.Products.Add(product);
            for (var index = 0; index < variants; index++)
            {
                var sku = $"VCAP-{index:0000}";
                seed.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = sku, BarcodeNormalized = sku, ModelCode = "VCAP", OptionSignature = sku, CreatedAt = now, UpdatedAt = now });
            }
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var service = new InventoryService(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), fixture.TimeProvider,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build());
        var preview = await service.PreviewStockResendAsync(tenant.Id, new([product.Id]), CancellationToken.None);

        Assert.Equal(taken, preview.Succeeded);
        if (taken) return;
        var resend = await service.EnqueueStockResendAsync(tenant.Id, null, new([product.Id]), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);
        foreach (var error in new[] { preview.Error!, resend.Error! })
        {
            Assert.Equal((StockResendPolicy.TooManyModelsCode, 422), (error.Code, error.Status));
            Assert.Contains("1001 varyant", error.Message, StringComparison.Ordinal);
        }
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == tenant.Id));
    }
}
