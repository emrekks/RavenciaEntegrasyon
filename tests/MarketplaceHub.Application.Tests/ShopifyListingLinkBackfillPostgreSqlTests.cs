using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L23-5: rows the pass cannot link (two variants under one code) fill a whole batch and stay; the row behind them is linked too.
[Collection("postgres-integration")]
public sealed class ShopifyListingLinkBackfillPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task RowsNoLinkCanBeMadeFor_DoNotHoldBackTheOthers()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"link-{Guid.NewGuid():N}", DisplayName = "link", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = ShopifyOrderCsvSeed.Connection(tenant.Id);
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Bluz", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE", Version = 1 };
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        // What other classes left without a link is linked first (undone with the transaction).
        while (await ShopifyListingLinkBackfill.EnsureAsync(db, fixture.TimeProvider, CancellationToken.None) > 0) { }
        db.AddRange(tenant, connection, product, profile);
        var variants = new List<Guid>();
        foreach (var (sku, listed) in new[] { ("L-1", "TWICE"), ("L-2", "TWICE"), ("L-3", "ONCE") })
        {
            now = now.AddSeconds(1);
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, OptionSignature = sku, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
            variants.Add(variant.Id);
            db.ProductVariants.Add(variant);
            db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(now), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = variant.Id, ExternalSku = listed, DesiredStatus = "LIVE", ActualStatus = "LIVE" });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(1, await ShopifyListingLinkBackfill.EnsureAsync(db, fixture.TimeProvider, CancellationToken.None, batchSize: 1));

        Assert.Equal(variants[2], (await db.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).VariantId);
        // Nothing left to link.
        Assert.Equal(0, await ShopifyListingLinkBackfill.EnsureAsync(db, fixture.TimeProvider, CancellationToken.None, batchSize: 1));
        await transaction.RollbackAsync();
    }
}
