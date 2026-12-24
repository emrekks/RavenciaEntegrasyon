using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Shopify's sale state from the product status and the Online Store publication (ShopifyCatalogSaleState, 19 Dec 2026): DRAFT and
// ARCHIVED closed, ACTIVE on sale only when the Online Store lists it; ACTIVE not listed there, or not asked, stays unknown.
public sealed class ShopifyCatalogSaleStateTests
{
    private static RemoteCatalogVariant Read(string status, string? published)
    {
        var flag = published is null ? "" : $"\"publishedOnPublication\":{published},";
        using var json = JsonDocument.Parse($$"""
            {"node":{"id":"gid://shopify/Product/1","title":"T","descriptionHtml":"","vendor":"V","productType":"P","status":"{{status}}",{{flag}}
              "variants":{"nodes":[{"id":"gid://shopify/ProductVariant/2","sku":"S2","price":"10.00","selectedOptions":[{"name":"Beden","value":"M"}]}]} } }
            """);
        return Assert.Single(ShopifyHttpClient.MapProduct(json.RootElement).Variants);
    }

    [Theory]
    [InlineData("ACTIVE", "true", ListingSaleState.OnSale, null)]
    [InlineData("ACTIVE", "false", null, null)]
    [InlineData("ACTIVE", null, null, null)]
    [InlineData("ACTIVE", "\"yes\"", null, null)]
    [InlineData("DRAFT", "true", ListingSaleState.OffSale, ListingSaleState.Draft)]
    [InlineData("ARCHIVED", "false", ListingSaleState.OffSale, ListingSaleState.Archived)]
    [InlineData("UNLISTED", "true", null, null)]
    public void The_status_and_the_Online_Store_publication_name_the_state(string status, string? published, string? state, string? reason)
    {
        var variant = Read(status, published);
        Assert.Equal((state, reason, (bool?)(status == "ACTIVE")), (variant.SaleState, variant.SaleStateReason, variant.ListedActive));
    }

    // An active product the Online Store does not list keeps ACTIVE as the reason beside no state (the sale-status switch reads it).
    [Fact]
    public void An_unpublished_active_product_stays_unknown_with_its_active_status_kept()
    {
        var variant = Read("ACTIVE", "false");
        Assert.Equal(new ListingSaleStateRead(null, ListingSaleState.ListedActive), ListingSaleStateReads.For("2", null, "S2", [variant]));
        Assert.Equal(new ListingSaleStateRead(ListingSaleState.OnSale, null), ListingSaleStateReads.For("2", null, "S2", [Read("ACTIVE", "true")]));
    }

    [Fact]
    public void The_query_asks_the_publication_only_when_it_is_known()
    {
        const string Before = "query($first:Int!, $after:String, $query:String) { products(first:$first, after:$after, query:$query, sortKey:UPDATED_AT) { edges { cursor node { id title descriptionHtml vendor productType status updatedAt category { id name fullName } media(first:10) { nodes { ... on MediaImage { image { url } } } } priceRangeV2 { minVariantPrice { currencyCode } } variants(first:250) { nodes { F } pageInfo { hasNextPage endCursor } } } } pageInfo { hasNextPage endCursor } } }";
        Assert.Equal(Before, ShopifyCatalogSaleState.Query("F", withPublication: false));
        var asked = ShopifyCatalogSaleState.Query("F", withPublication: true);
        Assert.Contains("$query:String, $publicationId:ID!)", asked, StringComparison.Ordinal);
        Assert.Contains("status publishedOnPublication(publicationId:$publicationId) updatedAt", asked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_store_whose_publications_cannot_be_read_is_not_asked_again_for_an_hour_but_a_passing_fault_is()
    {
        var clock = new Clock();
        var calls = 0;
        AdapterResult<string> Refused(AdapterErrorClass kind) => AdapterResult<string>.Failure(new AdapterError(kind, "X", "x", 403, null, null));
        var shop = $"shop-{Guid.NewGuid():N}";
        Assert.Null(await ShopifyCatalogSaleState.OnlineStorePublicationAsync(shop, () => { calls++; return Task.FromResult(Refused(AdapterErrorClass.Validation)); }, clock));
        Assert.Null(await ShopifyCatalogSaleState.OnlineStorePublicationAsync(shop, () => { calls++; return Task.FromResult(AdapterResult<string>.Success("gid://shopify/Publication/1")); }, clock));
        Assert.Equal(1, calls);
        clock.Now += ShopifyCatalogSaleState.MissRetry;
        Assert.Equal("gid://shopify/Publication/1", await ShopifyCatalogSaleState.OnlineStorePublicationAsync(shop, () => { calls++; return Task.FromResult(AdapterResult<string>.Success("gid://shopify/Publication/1")); }, clock));

        foreach (var passing in new[] { AdapterErrorClass.RateLimit, AdapterErrorClass.TransientNetwork, AdapterErrorClass.Remote5xx })
        {
            var faulty = $"shop-{Guid.NewGuid():N}";
            Assert.Null(await ShopifyCatalogSaleState.OnlineStorePublicationAsync(faulty, () => Task.FromResult(Refused(passing)), clock));
            Assert.Equal("p", await ShopifyCatalogSaleState.OnlineStorePublicationAsync(faulty, () => Task.FromResult(AdapterResult<string>.Success("p")), clock));
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
