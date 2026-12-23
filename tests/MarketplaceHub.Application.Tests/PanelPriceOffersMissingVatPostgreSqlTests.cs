using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Opening panel price offers tells the owner how many variants stayed closed and why: no panel price, or no VAT rate.
[Collection("postgres-integration")]
public sealed class PanelPriceOffersMissingVatPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task OpeningOffers_ReportsTheVariantsWithoutAVatRateApartFromThoseWithoutAPrice()
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"missing-vat-{Guid.NewGuid():N}"[..40], DisplayName = "missing-vat", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "missing-vat", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V2", SettingsJson = "{}", Version = 1 };
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(connection);
            // One that opens, two without a VAT rate, three without a price; the last has neither and counts as unpriced.
            Add(db, "OPENS", 200m, 20m);
            Add(db, "NOVAT-1", 200m, null);
            Add(db, "NOVAT-2", 300m, null);
            Add(db, "NOPRICE-1", null, 20m);
            Add(db, "NOPRICE-2", 0m, 20m);
            Add(db, "NEITHER", null, null);
            await db.SaveChangesAsync();
        }
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var service = new InventoryService(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), fixture.TimeProvider, new ConfigurationBuilder().Build());
                var opened = (await service.OpenPanelPriceOffersAsync(tenant.Id, Guid.CreateVersion7(), connection.Id, CancellationToken.None)).Value!;
                Assert.Equal((1, 3, 2), (opened.Opened, opened.MissingPanelPrice, opened.MissingVat));
            }
            await using var read = fixture.CreateContext();
            var audit = Assert.Single(await read.AuditLogs.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync());
            Assert.Contains("panel fiyatı olmayan 3, KDV'si olmayan 2 beden açılmadı", audit.Reason);
        }
        finally
        {
            // The dispatcher and the schedulers of other tests look at live connections only.
            await using var db = fixture.CreateContext();
            await db.PlatformConnections.Where(x => x.Id == connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "DELETED"));
        }

        void Add(AppDbContext db, string code, decimal? sale, decimal? vat)
        {
            var barcode = $"869{Guid.NewGuid().ToString("N")[..10]}";
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Ürün {code}", Description = "KDV testi", Status = ProductStatus.Active, VatRate = vat, CreatedAt = now, UpdatedAt = now };
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = code, SkuNormalized = code, Barcode = barcode, BarcodeNormalized = barcode.ToUpperInvariant(), OptionSignature = code, Status = ProductStatus.Active, DefaultSalePrice = sale, CreatedAt = now, UpdatedAt = now };
            db.Products.Add(product);
            db.ProductVariants.Add(variant);
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = barcode, ExternalBarcode = barcode, ExternalSku = code, Version = 1 });
        }
    }
}
