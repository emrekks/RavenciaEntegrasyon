using System.Text.Json.Nodes;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L05-3: a queued Shopify publication goes out with the prices and the stock of the moment it is sent.
public sealed class ShopifyFreshOfferTests
{
    private const string Queued = """
        {"title":"Eski","handle":"ravencia-model-a","updateOnly":true,"metafields":[{"key":"ravencia_product_id","value":"P"},{"key":"payload_hash","value":"QUEUED"}],
         "variants":[{"sku":"A-1","price":"900.00","inventoryQuantity":5},{"sku":"A-2","price":"900.00","compareAtPrice":"1000.00","inventoryQuantity":3}]}
        """;

    [Fact]
    public void PricesAndStockComeFromThePanel_TheRestStaysAsQueued()
    {
        var sent = JsonNode.Parse(ShopifyFreshOffer.Apply(Queued, """
            {"title":"Yeni","handle":"ravencia-model-a","metafields":[{"key":"payload_hash","value":"NOW"}],
             "variants":[{"sku":"a-2","price":"950.00","inventoryQuantity":0},{"sku":"A-1","price":"900.00","compareAtPrice":"990.00","inventoryQuantity":4}]}
            """))!;

        Assert.Equal(("Eski", true), (sent["title"]!.GetValue<string>(), sent["updateOnly"]!.GetValue<bool>()));
        Assert.Equal("""{"sku":"A-1","price":"900.00","inventoryQuantity":4,"compareAtPrice":"990.00"}""", sent["variants"]![0]!.ToJsonString());
        Assert.Equal("""{"sku":"A-2","price":"950.00","inventoryQuantity":0}""", sent["variants"]![1]!.ToJsonString());
        // Another hash than the queued one: the adapter does not take the product for "already written".
        Assert.Equal("P", sent["metafields"]![0]!["value"]!.GetValue<string>());
        Assert.NotEqual("QUEUED", sent["metafields"]![1]!["value"]!.GetValue<string>());
    }

    [Fact]
    public void NothingMoved_ThePayloadGoesAsItWasQueued() =>
        Assert.Same(Queued, ShopifyFreshOffer.Apply(Queued, Queued.Replace("QUEUED", "NOW", StringComparison.Ordinal).Replace("Eski", "Yeni", StringComparison.Ordinal)));
}
