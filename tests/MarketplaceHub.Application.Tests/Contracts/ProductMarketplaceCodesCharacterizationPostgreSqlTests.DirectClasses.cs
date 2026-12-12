using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// ProductMarketplaceCodesService built on its own (K5), not through CatalogService.
public sealed partial class ProductMarketplaceCodesCharacterizationPostgreSqlTests
{
    // Two variants swap their Hepsiburada codes in one save: each code's holder gives it up in the same save, so neither is
    // "in use", and both links are written again as unverified first codes. A Shopify gid and an admin link are stored as
    // the bare variant number.
    [PostgreSqlFact]
    public async Task ProductMarketplaceCodesService_TwoVariantsSwapTheirCodesInOneSave_AndShopifyLinksAreStoredAsNumbers()
    {
        var seeded = await SeedAsync("31");
        var tenantId = seeded.Tenant.Id;
        var (v1, v2, v3) = (seeded.Variants[0], seeded.Variants[1], seeded.Variants[2]);
        var hb = seeded.Hepsiburada.Id;
        var linksBefore = await LinksAsync(tenantId);

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var codes = new ProductMarketplaceCodesService(db, new FrozenClock(Start));
            var saved = await codes.UpdateProductMarketplaceCodesAsync(tenantId, seeded.Product.Id, new([
                new(v1.Id, hb, "HB-OLD-2-31"),
                new(v2.Id, hb, "HB-OLD-1-31"),
                new(v3.Id, seeded.Shopify.Id, "gid://shopify/ProductVariant/44791000009999"),
                new(v1.Id, seeded.Shopify.Id, "https://admin.shopify.com/store/x/products/1/variants/123456?tab=1")]), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
        }

        var after = (await LinksAsync(tenantId)).Values.ToList();
        LinkRow Link(Guid variantId, Guid connectionId) => Assert.Single(after, x => x.VariantId == variantId && x.ConnectionId == connectionId);
        Assert.Equal(("HB-OLD-2-31", MarketplaceVariantLinkHealth.Unverified, 1L), (Link(v1.Id, hb).ExternalId, Link(v1.Id, hb).HealthStatus, Link(v1.Id, hb).Version));
        Assert.Equal(("HB-OLD-1-31", MarketplaceVariantLinkHealth.Unverified, 1L), (Link(v2.Id, hb).ExternalId, Link(v2.Id, hb).HealthStatus, Link(v2.Id, hb).Version));
        Assert.Equal("44791000009999", Link(v3.Id, seeded.Shopify.Id).ExternalId);
        Assert.Equal("123456", Link(v1.Id, seeded.Shopify.Id).ExternalId);
        // Both swapped links are new rows; the old ones went.
        Assert.DoesNotContain(after, x => x.Id == seeded.Links["hb-v1"] || x.Id == seeded.Links["hb-v2"] || x.Id == seeded.Links["shopify-v3"] || x.Id == seeded.Links["shopify-v1"]);
        Assert.Equal(linksBefore.Count, after.Count);
    }
}
