using System.Collections.Concurrent;
using System.Text.Json;
using MarketplaceHub.Application;
using ListingSaleState = MarketplaceHub.Domain.ListingSaleState;

namespace MarketplaceHub.Infrastructure.Adapters.Shopify;

// The sale state a Shopify catalog read gives a product (marketplace-docs/shopify.md "Sale state"). The product status "controls
// visibility across all sales channels": DRAFT and ARCHIVED are closed everywhere. ACTIVE only lets a channel show it ("For products
// to be visible in a channel, they must have an active ProductStatus", publishablePublish, offline shopify-admin-graphql-referans-son.md
// ~58285): an active product is on sale when the Online Store publication lists it (publishedOnPublication), the channel the panel
// publishes to (ShopifyHttpClient.OnlineStorePublicationIdAsync). Active but not published there, or not asked (the store's
// publications could not be read): unknown, since another channel (POS, a marketplace app) may still sell it. Never guessed.
internal static class ShopifyCatalogSaleState
{
    // The catalog page's query; with the Online Store publication it asks whether that channel lists each product.
    internal static string Query(string variantFields, bool withPublication) =>
        "query($first:Int!, $after:String, $query:String" + (withPublication ? ", $publicationId:ID!" : "") + ") { "
        + "products(first:$first, after:$after, query:$query, sortKey:UPDATED_AT) { edges { cursor node { id title descriptionHtml vendor productType status"
        + (withPublication ? " publishedOnPublication(publicationId:$publicationId)" : "")
        + " updatedAt category { id name fullName } media(first:10) { nodes { ... on MediaImage { image { url } } } } "
        + "priceRangeV2 { minVariantPrice { currencyCode } } variants(first:250) { nodes { "
        + variantFields + " } pageInfo { hasNextPage endCursor } } } } pageInfo { hasNextPage endCursor } } }";

    // The product's state and closing reason: DRAFT and ARCHIVED closed, ACTIVE published on the Online Store on sale, anything else
    // (ACTIVE not published there or not asked, UNLISTED, a status Shopify adds later, a field that is no boolean) unknown.
    internal static (string? State, string? Reason) Of(JsonElement product, string? status)
    {
        if (string.Equals(status, "DRAFT", StringComparison.OrdinalIgnoreCase)) return (ListingSaleState.OffSale, ListingSaleState.Draft);
        if (string.Equals(status, "ARCHIVED", StringComparison.OrdinalIgnoreCase)) return (ListingSaleState.OffSale, ListingSaleState.Archived);
        var published = string.Equals(status, "ACTIVE", StringComparison.OrdinalIgnoreCase)
            && product.TryGetProperty("publishedOnPublication", out var flag) && flag.ValueKind == JsonValueKind.True;
        return published ? (ListingSaleState.OnSale, null) : (null, null);
    }

    // A store whose publications could not be read (no read_publications, not exactly one Online Store) is not asked again for an
    // hour; its active products stay unknown meanwhile. A passing fault (throttled, network, 5xx) is not remembered: the next
    // page asks again.
    internal static readonly TimeSpan MissRetry = TimeSpan.FromHours(1);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> Misses = new(StringComparer.Ordinal);

    internal static async Task<string?> OnlineStorePublicationAsync(string shop, Func<Task<AdapterResult<string>>> read, TimeProvider clock)
    {
        if (Misses.TryGetValue(shop, out var missed) && clock.GetUtcNow() - missed < MissRetry) return null;
        var result = await read();
        if (result.IsSuccess) return result.Value;
        if (result.Error?.Class is not (AdapterErrorClass.RateLimit or AdapterErrorClass.TransientNetwork or AdapterErrorClass.Remote5xx)) Misses[shop] = clock.GetUtcNow();
        return null;
    }
}
