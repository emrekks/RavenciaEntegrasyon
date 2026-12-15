using MarketplaceHub.Domain;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The products list's price cell shows the lowest and the highest sale price of the model's variants: StartingPrice is the
// lowest (the value the price sort keeps using), HighestPrice the other end. Both come from the variants the list read
// anyway, so the query count of a page does not change.
[Collection("postgres-integration")]
public sealed class ProductListPriceRangePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private async Task<(decimal? Lowest, decimal? Highest)> ListedRangeAsync(decimal productDefault, params decimal[] variantPrices)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"price-range-{Guid.NewGuid():N}", DisplayName = "price-range", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Fiyat Araligi", Description = "x", Status = ProductStatus.Active, DefaultSalePrice = productDefault, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var variants = variantPrices.Select((price, order) =>
        {
            var sku = $"RNG-{Guid.NewGuid():N}"[..20].ToUpperInvariant();
            return new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, ModelCode = "RNG001", OptionSignature = $"Beden: {order}", SortOrder = order, DefaultSalePrice = price, CreatedAt = now, UpdatedAt = now, Version = 1 };
        }).ToList();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.Products.Add(product);
        db.ProductVariants.AddRange(variants);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        var card = Assert.Single((await service.ListProductsAsync(tenant.Id, 20, null, null, null, null, null, null, CancellationToken.None)).Items);
        return (card.StartingPrice, card.HighestPrice);
    }

    [PostgreSqlFact]
    public async Task MixedPricesGiveTheLowestAndTheHighest() => Assert.Equal<(decimal?, decimal?)>((699m, 750m), await ListedRangeAsync(0m, 750m, 699m, 720m));

    [PostgreSqlFact]
    public async Task EqualPricesGiveOneValue() => Assert.Equal<(decimal?, decimal?)>((699m, 699m), await ListedRangeAsync(0m, 699m, 699m));

    [PostgreSqlFact]
    public async Task AVariantWithoutAPriceIsIgnoredUnlessTheModelHasADefault()
    {
        // No variant price: the card's default price stands in (EffectiveSalePrice), as it does for the lowest price.
        Assert.Equal<(decimal?, decimal?)>((699m, 750m), await ListedRangeAsync(0m, 0m, 699m, 750m));
        Assert.Equal<(decimal?, decimal?)>((400m, 400m), await ListedRangeAsync(400m, 0m, 0m));
    }

    [PostgreSqlFact]
    public async Task NoPricedVariantGivesNoPriceAtAll() => Assert.Equal<(decimal?, decimal?)>((null, null), await ListedRangeAsync(0m, 0m, 0m));
}
