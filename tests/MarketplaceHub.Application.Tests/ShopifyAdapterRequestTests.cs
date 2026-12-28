using System.Net;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class ShopifyAdapterRequestTests
{
    private static readonly Guid TenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid ConnectionId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    // ADAPTOR-DIGER-2: a throttled or failing token service is a passing failure; only a refusal reads as bad credentials.
    [Theory]
    // L91-3: only its 429 has a code a bulk return decision is sent again for.
    [InlineData(HttpStatusCode.ServiceUnavailable, AdapterErrorClass.Remote5xx, ShopifyAuthenticationHandler.TokenServiceUnavailableCode, false)]
    [InlineData(HttpStatusCode.InternalServerError, AdapterErrorClass.Remote5xx, ShopifyAuthenticationHandler.TokenServiceUnavailableCode, false)]
    [InlineData(HttpStatusCode.TooManyRequests, AdapterErrorClass.RateLimit, ShopifyAuthenticationHandler.TokenRateLimitedCode, true)]
    public void ATokenServiceOutageIsNotInvalidCredentials(HttpStatusCode status, AdapterErrorClass expected, string code, bool sentAgainInBulk)
    {
        using var response = new HttpResponseMessage(status);

        var error = ShopifyAuthenticationHandler.TokenServiceFailure(response);

        Assert.Equal(expected, error!.Class);
        Assert.Equal(code, error.Code);
        Assert.Equal(sentAgainInBulk, ReturnBulkActionPolicy.IsProvablyNotSent(error.Code));
        Assert.Equal(TimeSpan.FromSeconds(30), error.RetryAfter);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public void ATokenRefusalStaysACredentialFailure(HttpStatusCode status)
    {
        using var response = new HttpResponseMessage(status);

        Assert.Null(ShopifyAuthenticationHandler.TokenServiceFailure(response));
    }

    // L30-4: the token service's outage page in an older Turkish page set is still an outage.
    [Fact]
    public async Task AnOldTurkishPageFromTheTokenServiceIsAnOutage()
    {
        var http = new Contracts.CannedHttp(HttpStatusCode.ServiceUnavailable, "", configure: response => response.Content = Contracts.CannedHttp.OldTurkishPage("<html>Hizmet geçici olarak kapalı</html>"));
        var handler = new ShopifyAuthenticationHandler(null!, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), http, NullLogger<ShopifyAuthenticationHandler>.Instance, new ShopifyTokenCache(TimeProvider.System));

        Assert.Null(await handler.RequestTokenAsync(ConnectionId, "fake-shop", new(null, "fake-id", "fake-secret"), CancellationToken.None));
        Assert.Equal((AdapterErrorClass.Remote5xx, ShopifyAuthenticationHandler.TokenServiceUnavailableCode), (handler.TokenRequestFailure!.Class, handler.TokenRequestFailure.Code));
    }

    // The two refusals the seller has to act on in Shopify, not by copying the keys again; any other stays "invalid credentials".
    [Theory]
    [InlineData("""{"error":"shop_not_permitted","error_description":"Client credentials cannot be performed on this shop."}""", "SHOPIFY_SHOP_NOT_PERMITTED")]
    [InlineData("""{"error":"application_cannot_be_found"}""", "SHOPIFY_APP_NOT_FOUND")]
    [InlineData("""{"error":"invalid_client"}""", null)]
    [InlineData("<html>Oauth error</html>", null)]
    public async Task ARefusedTokenRequestSaysWhatShopifyWants(string body, string? code)
    {
        var http = new Contracts.CannedHttp(HttpStatusCode.BadRequest, body);
        var handler = new ShopifyAuthenticationHandler(null!, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), http, NullLogger<ShopifyAuthenticationHandler>.Instance, new ShopifyTokenCache(TimeProvider.System));

        Assert.Null(await handler.RequestTokenAsync(ConnectionId, "fake-shop", new(null, "fake-id", "fake-secret"), CancellationToken.None));
        Assert.Equal(code, handler.TokenRequestFailure?.Code);
        if (code is not null) Assert.Equal((AdapterErrorClass.Authentication, 400), (handler.TokenRequestFailure!.Class, handler.TokenRequestFailure.HttpStatus));
    }

    [Fact]
    public async Task InventoryWriteSendsTheIdempotentInventorySetQuantitiesMutation()
    {
        var handler = new Capturing("""{"data":{"inventorySetQuantities":{"userErrors":[]}}}""");
        var client = Client(handler);

        var result = await client.SetAvailableQuantityAsync(Shop(), Context(), "8690000000001", "gid://shopify/InventoryItem/7", "gid://shopify/Location/3", 12, 9, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Code);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal(
            "mutation($input:InventorySetQuantitiesInput!,$idempotencyKey:String!){inventorySetQuantities(input:$input) @idempotent(key:$idempotencyKey){userErrors{field message}}}",
            body.RootElement.GetProperty("query").GetString());
        var variables = body.RootElement.GetProperty("variables");
        Assert.Equal(["input", "idempotencyKey"], variables.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal(ShopifyHttpClient.IdempotencyKey("effect-1:8690000000001:inventory:gid://shopify/InventoryItem/7:gid://shopify/Location/3:9>12"), variables.GetProperty("idempotencyKey").GetString());
        var input = variables.GetProperty("input");
        Assert.Equal(["name", "reason", "referenceDocumentUri", "quantities"], input.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal("available", input.GetProperty("name").GetString());
        Assert.Equal("correction", input.GetProperty("reason").GetString());
        Assert.Equal($"marketplacehub://{TenantId:D}/{ConnectionId:D}/8690000000001", input.GetProperty("referenceDocumentUri").GetString());
        var quantity = Assert.Single(input.GetProperty("quantities").EnumerateArray());
        Assert.Equal(["inventoryItemId", "locationId", "quantity", "changeFromQuantity"], quantity.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal("gid://shopify/InventoryItem/7", quantity.GetProperty("inventoryItemId").GetString());
        Assert.Equal("gid://shopify/Location/3", quantity.GetProperty("locationId").GetString());
        Assert.Equal(12, quantity.GetProperty("quantity").GetInt32());
        Assert.Equal(9, quantity.GetProperty("changeFromQuantity").GetInt32());
    }

    [Fact]
    public async Task OnlyTheSameStockWriteSendsTheSameIdempotencyKey()
    {
        var handler = new Capturing("""{"data":{"inventorySetQuantities":{"userErrors":[]}}}""");
        var client = Client(handler);

        await client.SetAvailableQuantityAsync(Shop(), Context(), "B-1", "item", "location", 3, 2, CancellationToken.None);
        await client.SetAvailableQuantityAsync(Shop(), Context(), "B-1", "item", "location", 3, 2, CancellationToken.None);
        await client.SetAvailableQuantityAsync(Shop(), Context(), "B-2", "item", "location", 3, 2, CancellationToken.None);
        // Shopify refuses a key it has seen with any other input value (IDEMPOTENCY_KEY_PARAMETER_MISMATCH): a retry that reads
        // another changeFromQuantity (its first attempt landed) or sends another quantity is a new write with its own key.
        await client.SetAvailableQuantityAsync(Shop(), Context(), "B-1", "item", "location", 3, 3, CancellationToken.None);
        await client.SetAvailableQuantityAsync(Shop(), Context(), "B-1", "item", "location", 4, 2, CancellationToken.None);

        var keys = handler.Bodies.Select(body => JsonDocument.Parse(body).RootElement.GetProperty("variables").GetProperty("idempotencyKey").GetString()).ToArray();
        Assert.Equal(keys[0], keys[1]);
        Assert.NotEqual(keys[0], keys[2]);
        Assert.NotEqual(keys[0], keys[3]);
        Assert.NotEqual(keys[0], keys[4]);
        Assert.NotEqual(keys[3], keys[4]);
        Assert.Matches("^[0-9a-f]{64}$", keys[0]);
    }

    // L93-T: what the send does when Shopify refuses a stock write's idempotency key (IDEMPOTENCY_KEY_PARAMETER_MISMATCH, a user error;
    // never seen on live). The line is refused with Shopify's sentence and not tried again by itself, the write is not repeated under
    // another key, and the lines after it go on. A price written just before is named by the line's code.
    [Fact]
    public async Task ARefusedIdempotencyKeyRefusesTheLineAloneAndIsNotRepeated()
    {
        const string refused = "The same idempotency key cannot be used with different parameters.";
        static string Variant(string id) => """{"data":{"productVariant":{"id":"gid://shopify/ProductVariant/VARIANT","product":{"id":"gid://shopify/Product/1"},"inventoryItem":{"id":"gid://shopify/InventoryItem/VARIANT","tracked":true,"inventoryLevels":{"nodes":[{"location":{"id":"gid://shopify/Location/3","isActive":true},"quantities":[{"name":"available","quantity":9}]}],"pageInfo":{"hasNextPage":false}}}}}}""".Replace("VARIANT", id);
        var handler = new Capturing(
            Variant("1"),
            """{"data":{"productVariantsBulkUpdate":{"userErrors":[]}}}""",
            """{"data":{"inventorySetQuantities":{"userErrors":[{"code":"IDEMPOTENCY_KEY_PARAMETER_MISMATCH","field":null,"message":"REFUSED"}]}}}""".Replace("REFUSED", refused),
            Variant("2"),
            """{"data":{"inventorySetQuantities":{"userErrors":[]}}}""");
        var client = Client(handler);

        var sent = await client.PushPriceAndInventoryAsync(Shop(), Context(),
            """{"items":[{"barcode":"B-1","variantId":"1","quantity":4,"salePrice":100,"listPrice":120},{"barcode":"B-2","variantId":"2","quantity":5}]}""", CancellationToken.None);

        Assert.True(sent.IsSuccess, sent.Error?.Code);
        Assert.Equal(5, handler.Bodies.Count);
        var lines = (await client.GetOperationAsync(Context(), sent.Value!.ExternalOperationId, CancellationToken.None)).Value!.Lines;
        Assert.Equal(("B-1", false, ShopifyHttpClient.StockRefusedPriceWrittenCode, false, refused), (lines[0].ExternalKey, lines[0].Succeeded, lines[0].ErrorCode, lines[0].Retryable, lines[0].Status));
        Assert.Equal(("B-2", true, "COMPLETED"), (lines[1].ExternalKey, lines[1].Succeeded, lines[1].Status));
    }

    // Nothing of the line was written: no price in it, or the price refused as well.
    [Theory]
    [InlineData("""{"barcode":"B-1","variantId":"1","quantity":4}""", false)]
    [InlineData("""{"barcode":"B-1","variantId":"1","quantity":4,"salePrice":100,"listPrice":120}""", true)]
    public async Task ARefusedStockWithoutAWrittenPriceIsRefusedWhole(string item, bool priced)
    {
        const string variant = """{"data":{"productVariant":{"id":"gid://shopify/ProductVariant/1","product":{"id":"gid://shopify/Product/1"},"inventoryItem":{"id":"gid://shopify/InventoryItem/1","tracked":true,"inventoryLevels":{"nodes":[{"location":{"id":"gid://shopify/Location/1","isActive":true},"quantities":[{"name":"available","quantity":9}]}],"pageInfo":{"hasNextPage":false}}}}}}""";
        const string stock = """{"data":{"inventorySetQuantities":{"userErrors":[{"field":null,"message":"Stock refused"}]}}}""";
        var client = Client(priced
            ? new Capturing(variant, """{"data":{"productVariantsBulkUpdate":{"userErrors":[{"field":null,"message":"Price refused"}]}}}""", stock)
            : new Capturing(variant, stock));

        var sent = await client.PushPriceAndInventoryAsync(Shop(), Context(), $$"""{"items":[{{item}}]}""", CancellationToken.None);

        var line = Assert.Single((await client.GetOperationAsync(Context(), sent.Value!.ExternalOperationId, CancellationToken.None)).Value!.Lines);
        Assert.Equal(("SHOPIFY_INVENTORY_REJECTED", false, "Stock refused"), (line.ErrorCode, line.Retryable, line.Status));
    }

    [Fact]
    public async Task AReturnPageOverTheCostCeilingIsAskedAgainWithAQuarterOfTheOrders()
    {
        var handler = new Capturing(
            """{"errors":[{"message":"Query cost is 1520, which exceeds the single query max cost limit (1000).","extensions":{"code":"MAX_COST_EXCEEDED","cost":1520,"maxCost":1000}}]}""",
            """{"data":{"orders":{"edges":[{"node":{"id":"gid://shopify/Order/1","name":"#1001","createdAt":"2026-10-01T10:00:00Z","returns":{"nodes":[]}}}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}""");
        var client = Client(handler);

        var result = await client.PollReturnsAsync(Shop(), new ReturnPollWindow(null, null), new(null, 100), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Code);
        Assert.Equal([100, 25], handler.Bodies.Select(body => JsonDocument.Parse(body).RootElement.GetProperty("variables").GetProperty("first").GetInt32()).ToArray());
        var query = JsonDocument.Parse(handler.Bodies[0]).RootElement.GetProperty("query").GetString()!;
        Assert.Contains("returns(first:20)", query, StringComparison.Ordinal);
        Assert.Contains("returnLineItems(first:50)", query, StringComparison.Ordinal);
    }

    [Fact]
    public void ReturnQueriesAskFulfillmentLinesThroughTheReturnLineItemFragment()
    {
        foreach (var query in new[] { ShopifyHttpClient.ReturnPageQuery, ShopifyHttpClient.SingleReturnQuery, ShopifyHttpClient.OrderReturnsContinuationQuery, ShopifyHttpClient.ReturnLinesContinuationQuery })
        {
            Assert.Contains("... on ReturnLineItem{fulfillmentLineItem{id lineItem{id}}}", query, StringComparison.Ordinal);
            Assert.Contains("returnReasonDefinition{handle name}", query, StringComparison.Ordinal);
            Assert.DoesNotContain("returnReason ", query, StringComparison.Ordinal);
            Assert.DoesNotContain("{id quantity returnReasonNote returnReasonDefinition{handle name} fulfillmentLineItem", query, StringComparison.Ordinal);
        }
        Assert.Contains("returns(first:20){nodes{", ShopifyHttpClient.ReturnPageQuery, StringComparison.Ordinal);
        Assert.Contains("} pageInfo{hasNextPage endCursor}}}} pageInfo{hasNextPage endCursor}}}", ShopifyHttpClient.ReturnPageQuery, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AReturnWithMoreLinesOrAnOrderWithMoreReturnsIsReadOnToTheEnd()
    {
        var handler = new Capturing(
            """{"data":{"orders":{"edges":[{"node":{"id":"gid://shopify/Order/1","name":"#1001","createdAt":"2026-10-01T10:00:00Z","returns":{"nodes":[{"id":"gid://shopify/Return/7","status":"OPEN","createdAt":"2026-10-02T10:00:00Z","returnLineItems":{"nodes":[{"id":"gid://shopify/ReturnLineItem/71","quantity":1,"returnReasonNote":"Kırık","returnReasonDefinition":{"handle":"damaged","name":"Hasarlı"},"fulfillmentLineItem":{"id":"gid://shopify/FulfillmentLineItem/1","lineItem":{"id":"gid://shopify/LineItem/11"}}}],"pageInfo":{"hasNextPage":true,"endCursor":"L1"}}}],"pageInfo":{"hasNextPage":true,"endCursor":"R1"}}}}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}""",
            """{"data":{"order":{"id":"gid://shopify/Order/1","name":"#1001","createdAt":"2026-10-01T10:00:00Z","returns":{"nodes":[{"id":"gid://shopify/Return/8","status":"CLOSED","createdAt":"2026-10-03T10:00:00Z","returnLineItems":{"nodes":[{"id":"gid://shopify/ReturnLineItem/81","quantity":2,"returnReasonNote":"","fulfillmentLineItem":{"id":"gid://shopify/FulfillmentLineItem/2","lineItem":{"id":"gid://shopify/LineItem/12"}}}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}""",
            """{"data":{"return":{"id":"gid://shopify/Return/7","returnLineItems":{"nodes":[{"id":"gid://shopify/ReturnLineItem/72","quantity":3,"returnReasonNote":"","fulfillmentLineItem":{"id":"gid://shopify/FulfillmentLineItem/3","lineItem":{"id":"gid://shopify/LineItem/13"}}}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}""");
        var client = Client(handler);

        var result = await client.PollReturnsAsync(Shop(), new ReturnPollWindow(new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), null), new(null, 10), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Code);
        var requests = handler.Bodies.Select(body => JsonDocument.Parse(body).RootElement).ToArray();
        Assert.Equal(3, requests.Length);
        Assert.Equal("updated_at:>='2026-10-01T00:00:00Z'", requests[0].GetProperty("variables").GetProperty("query").GetString());
        Assert.Equal(ShopifyHttpClient.OrderReturnsContinuationQuery, requests[1].GetProperty("query").GetString());
        Assert.Equal("gid://shopify/Order/1", requests[1].GetProperty("variables").GetProperty("id").GetString());
        Assert.Equal("R1", requests[1].GetProperty("variables").GetProperty("after").GetString());
        Assert.Equal(ShopifyHttpClient.ReturnLinesContinuationQuery, requests[2].GetProperty("query").GetString());
        Assert.Equal("gid://shopify/Return/7", requests[2].GetProperty("variables").GetProperty("id").GetString());
        Assert.Equal("L1", requests[2].GetProperty("variables").GetProperty("after").GetString());
        var claims = result.Value!.Items;
        Assert.Equal(["7", "8"], claims.Select(claim => claim.ExternalClaimId).ToArray());
        Assert.Equal(["11", "13"], claims[0].Lines.Select(line => line.ExternalOrderLineId).ToArray());
        Assert.Equal("damaged", claims[0].ReasonCode);
        Assert.Equal("Kırık", claims[0].ReasonText);
        Assert.Equal(["12"], claims[1].Lines.Select(line => line.ExternalOrderLineId).ToArray());
    }

    [Fact]
    public async Task AReturnPageReportsTheLatestOrderChangeItWalkedEvenWithoutReturns()
    {
        var handler = new Capturing(
            """{"data":{"orders":{"edges":[{"node":{"id":"gid://shopify/Order/1","name":"#1001","createdAt":"2026-10-01T10:00:00Z","updatedAt":"2026-10-05T08:00:00Z","returns":{"nodes":[{"id":"gid://shopify/Return/7","status":"REQUESTED","createdAt":"2026-10-04T10:00:00Z","returnLineItems":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}},{"node":{"id":"gid://shopify/Order/2","name":"#1002","createdAt":"2026-10-02T10:00:00Z","updatedAt":"2026-10-06T09:30:00Z","returns":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}],"pageInfo":{"hasNextPage":true,"endCursor":"O2"}}}}""");
        var client = Client(handler);

        var result = await client.PollReturnsAsync(Shop(), new ReturnPollWindow(new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), null), new(null, 100), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Code);
        Assert.Contains("edges{node{id name createdAt updatedAt returns(first:20)", ShopifyHttpClient.ReturnPageQuery, StringComparison.Ordinal);
        Assert.Equal(new DateTimeOffset(2026, 10, 6, 9, 30, 0, TimeSpan.Zero), result.Value!.LastModifiedSeen);
        Assert.Equal("O2", result.Value.NextCursor);
        Assert.Equal("7", Assert.Single(result.Value.Items).ExternalClaimId);
    }

    [Fact]
    public async Task AReturnContinuationThatNeverEndsFailsInsteadOfCuttingTheReturn()
    {
        var handler = new Capturing(
            """{"data":{"orders":{"edges":[{"node":{"id":"gid://shopify/Order/1","name":"#1001","createdAt":"2026-10-01T10:00:00Z","returns":{"nodes":[{"id":"gid://shopify/Return/7","status":"OPEN","createdAt":"2026-10-02T10:00:00Z","returnLineItems":{"nodes":[],"pageInfo":{"hasNextPage":true,"endCursor":null}}}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}""");
        var client = Client(handler);

        var result = await client.PollReturnsAsync(Shop(), new ReturnPollWindow(null, null), new(null, 10), CancellationToken.None);

        Assert.Equal("SHOPIFY_RETURN_CONTINUATION_INCOMPLETE", result.Error?.Code);
        Assert.Single(handler.Bodies);
    }

    // B-10: an order's lines and a fulfillment's lines past the first 250 are read on by the parent's id and cursor.
    [Fact]
    public async Task AnOrderWithMoreLinesOrFulfilledLinesIsReadOnToTheEnd()
    {
        var handler = new Capturing(
            """{"data":{"order":{"lineItems":{"nodes":[{"id":"gid://shopify/LineItem/12"}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}""",
            """{"data":{"fulfillment":{"fulfillmentLineItems":{"nodes":[{"id":"gid://shopify/FulfillmentLineItem/2","quantity":2,"lineItem":{"id":"gid://shopify/LineItem/12"}}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}""");
        var client = Client(handler);
        using var order = JsonDocument.Parse("""{"id":"gid://shopify/Order/1","lineItems":{"nodes":[{"id":"gid://shopify/LineItem/11"}],"pageInfo":{"hasNextPage":true,"endCursor":"L1"}},"fulfillments":[{"id":"gid://shopify/Fulfillment/5","fulfillmentLineItems":{"nodes":[{"id":"gid://shopify/FulfillmentLineItem/1","quantity":1,"lineItem":{"id":"gid://shopify/LineItem/11"}}],"pageInfo":{"hasNextPage":true,"endCursor":"F1"}}}]}""");

        var result = await client.ReadWholeOrderAsync(Shop(), order.RootElement, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Code);
        var requests = handler.Bodies.Select(body => JsonDocument.Parse(body).RootElement).ToArray();
        Assert.Equal(2, requests.Length);
        Assert.Equal(ShopifyHttpClient.OrderLineItemsContinuationQuery, requests[0].GetProperty("query").GetString());
        Assert.Equal("gid://shopify/Order/1", requests[0].GetProperty("variables").GetProperty("id").GetString());
        Assert.Equal("L1", requests[0].GetProperty("variables").GetProperty("after").GetString());
        Assert.Equal(ShopifyHttpClient.FulfillmentLineItemsContinuationQuery, requests[1].GetProperty("query").GetString());
        Assert.Equal("gid://shopify/Fulfillment/5", requests[1].GetProperty("variables").GetProperty("id").GetString());
        Assert.Equal("F1", requests[1].GetProperty("variables").GetProperty("after").GetString());
        var lineItems = result.Value.GetProperty("lineItems");
        Assert.Equal(["gid://shopify/LineItem/11", "gid://shopify/LineItem/12"], lineItems.GetProperty("nodes").EnumerateArray().Select(node => node.GetProperty("id").GetString()!).ToArray());
        Assert.False(ShopifyHttpClient.HasNextPage(lineItems));
        var fulfilled = ShopifyHttpClient.FulfilledQuantities(result.Value.GetProperty("fulfillments").EnumerateArray().ToList());
        Assert.Equal(1m, fulfilled["11"]);
        Assert.Equal(2m, fulfilled["12"]);
    }

    [Fact]
    public async Task AnOrderWithoutFurtherPagesIsTakenAsItCame()
    {
        var handler = new Capturing("""{"data":{}}""");
        var client = Client(handler);
        const string json = """{"id":"gid://shopify/Order/1","lineItems":{"nodes":[{"id":"gid://shopify/LineItem/11"}],"pageInfo":{"hasNextPage":false,"endCursor":null}},"fulfillments":[]}""";
        using var order = JsonDocument.Parse(json);

        var result = await client.ReadWholeOrderAsync(Shop(), order.RootElement, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Code);
        Assert.Empty(handler.Bodies);
        Assert.Equal(json, result.Value.GetRawText());
    }

    [Fact]
    public async Task AnOrderLineContinuationWithoutACursorFailsInsteadOfCuttingTheOrder()
    {
        var handler = new Capturing("""{"data":{}}""");
        var client = Client(handler);
        using var order = JsonDocument.Parse("""{"id":"gid://shopify/Order/1","lineItems":{"nodes":[{"id":"gid://shopify/LineItem/11"}],"pageInfo":{"hasNextPage":true,"endCursor":null}},"fulfillments":[]}""");

        var result = await client.ReadWholeOrderAsync(Shop(), order.RootElement, CancellationToken.None);

        Assert.Equal(ShopifyHttpClient.OrderContinuationIncompleteCode, result.Error?.Code);
        Assert.Empty(handler.Bodies);
    }

    // B-10: a product's variants past the first 250 are read on by the product's id and cursor.
    [Fact]
    public async Task AProductWithMoreVariantsIsReadOnToTheEnd()
    {
        var handler = new Capturing("""{"data":{"product":{"variants":{"nodes":[{"id":"gid://shopify/ProductVariant/2","sku":"B"}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}}""");
        var client = Client(handler);
        using var edge = JsonDocument.Parse("""{"cursor":"P1","node":{"id":"gid://shopify/Product/9","variants":{"nodes":[{"id":"gid://shopify/ProductVariant/1","sku":"A"}],"pageInfo":{"hasNextPage":true,"endCursor":"V1"}}}}""");

        var result = await client.ReadWholeProductEdgeAsync(Shop(), edge.RootElement, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Code);
        using var request = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal(ShopifyHttpClient.ProductVariantsContinuationQuery, request.RootElement.GetProperty("query").GetString());
        Assert.Equal("gid://shopify/Product/9", request.RootElement.GetProperty("variables").GetProperty("id").GetString());
        Assert.Equal("V1", request.RootElement.GetProperty("variables").GetProperty("after").GetString());
        Assert.Equal(["A", "B"], result.Value.GetProperty("node").GetProperty("variants").GetProperty("nodes").EnumerateArray().Select(node => node.GetProperty("sku").GetString()!).ToArray());
    }

    [Fact]
    public async Task AProductVariantContinuationThatCannotBeReadFailsInsteadOfCuttingTheProduct()
    {
        var handler = new Capturing("""{"data":{"product":null}}""");
        var client = Client(handler);
        using var edge = JsonDocument.Parse("""{"cursor":"P1","node":{"id":"gid://shopify/Product/9","variants":{"nodes":[{"id":"gid://shopify/ProductVariant/1","sku":"A"}],"pageInfo":{"hasNextPage":true,"endCursor":"V1"}}}}""");

        var result = await client.ReadWholeProductEdgeAsync(Shop(), edge.RootElement, CancellationToken.None);

        Assert.Equal(ShopifyHttpClient.ProductVariantsIncompleteCode, result.Error?.Code);
    }

    // B-10: a product write never takes a variant list with a further page as the product's whole list.
    [Fact]
    public void BothProductVariantReadsAskWhetherMoreVariantsFollow()
    {
        Assert.Contains("variants(first:250){nodes{id sku}pageInfo{hasNextPage}}", ShopifyHttpClient.ExistingProductQuery, StringComparison.Ordinal);
        Assert.Contains("variants(first:250){nodes{id sku}pageInfo{hasNextPage}}", ShopifyHttpClient.ProductSetMutation, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"nodes":[],"pageInfo":{"hasNextPage":true,"endCursor":"V1"}}""", true)]
    [InlineData("""{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}""", false)]
    [InlineData("""{"nodes":[]}""", false)]
    public void AConnectionWithAFurtherPageIsNotWhole(string connection, bool expected)
    {
        using var json = JsonDocument.Parse(connection);
        Assert.Equal(expected, ShopifyHttpClient.HasNextPage(json.RootElement));
    }

    [Theory]
    [InlineData("OPEN", ReturnClaimStatus.Approved)]
    [InlineData("CLOSED", ReturnClaimStatus.Completed)]
    [InlineData("DECLINED", ReturnClaimStatus.Rejected)]
    [InlineData("REQUESTED", ReturnClaimStatus.ActionRequired)]
    [InlineData("CANCELED", ReturnClaimStatus.Cancelled)]
    public void ShopifyReturnStatusesAreCanonicalised(string raw, ReturnClaimStatus expected) =>
        Assert.Equal(expected, MarketplaceReturnStatus.Canonicalize(raw));

    [Fact]
    public void AReturnDeclineNotifiesTheCustomer()
    {
        var json = JsonSerializer.SerializeToElement(ShopifyHttpClient.ReturnActionVariables("REJECT", "gid://shopify/Return/7", "  Ürün kullanılmış  "));
        var input = json.GetProperty("input");
        Assert.Equal(["id", "declineReason", "notifyCustomer", "declineNote"], input.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.True(input.GetProperty("notifyCustomer").GetBoolean());
        Assert.Equal("Ürün kullanılmış", input.GetProperty("declineNote").GetString());
        var approve = JsonSerializer.SerializeToElement(ShopifyHttpClient.ReturnActionVariables("APPROVE", "gid://shopify/Return/7", null));
        Assert.Equal(["id"], approve.GetProperty("input").EnumerateObject().Select(property => property.Name).ToArray());
    }

    [Theory]
    [InlineData("""{"barcodes":{"nodes":[{"value":"869001"}]},"barcode":"OLD"}""", "869001")]
    [InlineData("""{"barcodes":{"nodes":[]}}""", null)]
    [InlineData("""{"barcode":"869002"}""", "869002")]
    [InlineData("""{"barcode":null}""", null)]
    public void TheVariantBarcodeComesFromTheBarcodesConnection(string variant, string? expected)
    {
        using var json = JsonDocument.Parse(variant);
        Assert.Equal(expected, ShopifyHttpClient.VariantBarcode(json.RootElement));
    }

    [Fact]
    public async Task AThrottledQueryWaitsOnlyForTheCostItAskedFor()
    {
        var handler = new Capturing("""{"errors":[{"message":"Throttled","extensions":{"code":"THROTTLED"}}],"extensions":{"cost":{"requestedQueryCost":500,"actualQueryCost":null,"throttleStatus":{"maximumAvailable":2000,"currentlyAvailable":100,"restoreRate":50}}}}""");
        var client = Client(handler);

        var result = await client.PollReturnsAsync(Shop(), new ReturnPollWindow(null, null), new(null, 10), CancellationToken.None);

        Assert.Equal(AdapterErrorClass.RateLimit, result.Error!.Class);
        Assert.Equal(TimeSpan.FromSeconds(8), result.Error.RetryAfter);
    }

    [Theory]
    [InlineData("""{"status":"SUCCESS"}""", "SHIPPED")]
    [InlineData("""{"status":"OPEN"}""", "PROCESSING")]
    [InlineData("""{"status":"CANCELLED"}""", "CANCELLED")]
    [InlineData("""{"status":"FAILURE"}""", "FULFILLMENT_FAILED")]
    [InlineData("""{"status":"ERROR"}""", "FULFILLMENT_FAILED")]
    [InlineData("""{"status":"SOMETHING_NEW"}""", "UNKNOWN")]
    [InlineData("""{}""", "UNKNOWN")]
    public void FulfillmentStatusIsMappedExplicitly(string fulfillment, string expected)
    {
        using var json = JsonDocument.Parse(fulfillment);

        Assert.Equal(expected, ShopifyHttpClient.FulfillmentStatus(json.RootElement));
    }

    [Theory]
    [InlineData("""{"status":"FAILURE"}""")]
    [InlineData("""{"status":"SOMETHING_NEW"}""")]
    public void AFailedOrUnknownFulfillmentIsNeverTakenAsShipped(string fulfillment)
    {
        using var json = JsonDocument.Parse(fulfillment);

        Assert.Equal(ShipmentPackageStatus.ManualReview, ShipmentPackageStatusPolicy.FromRemote(ShopifyHttpClient.FulfillmentStatus(json.RootElement)));
    }

    private static ShopifyHttpClient Client(HttpMessageHandler handler) => new(
        new Factory(handler), null!, Options.Create(new ShopifyOptions()), TimeProvider.System, NullLogger<ShopifyHttpClient>.Instance, null!, new ConfigurationBuilder().Build());

    private static ShopifyRequestContext Shop() => new(
        new PlatformConnection { Id = ConnectionId, TenantId = TenantId, PlatformCode = "SHOPIFY", Environment = "PRODUCTION", Status = "ACTIVE", DisplayName = "Shopify", ExternalStoreId = "test-shop", ApiVersion = "2026-10" },
        "test-shop", "2026-10", "fixture-token", DateTimeOffset.MaxValue);

    private static AdapterContext Context() => new(TenantId, ConnectionId, "correlation-1", "effect-1", DateTimeOffset.UtcNow.AddMinutes(1));

    private sealed class Capturing(params string[] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var body = responses[Math.Min(Bodies.Count - 1, responses.Length - 1)];
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
