using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.Shopify;

// Opens or closes a Shopify product for sale (SaleStatusContracts; owner, 17 Dec 2026): closing takes it to DRAFT ("Taslağa al"),
// opening makes it ACTIVE, with productUpdate(product: {id, status}) (offline shopify-admin-graphql-referans-son.md "productUpdate",
// ~47685: write_products; "Common examples including updating product details like status"). Product status "controls visibility
// across all sales channels"; a draft is not deleted and keeps its variants, prices and stock. One Shopify product holds every colour
// of a model, so the whole model opens or closes. The mutation answers at once with the product's status and userErrors: that
// answer is the result (SaleStatusAnswers), and the product list read afterwards shows DRAFT for a closed product.
internal sealed class ShopifySaleStatus(ShopifyHttpClient client, ShopifyAuthenticationHandler authentication, string apiVersion, TimeProvider timeProvider)
{
    internal const string PayloadInvalidCode = "SHOPIFY_SALE_STATUS_PAYLOAD_INVALID";
    internal const string WritesDisabledCode = "SHOPIFY_EXTERNAL_WRITES_DISABLED";
    internal const string RejectedCode = "SHOPIFY_SALE_STATUS_REJECTED";
    internal const string UnconfirmedCode = "SHOPIFY_SALE_STATUS_UNCONFIRMED";
    internal const string Mutation = "mutation($product:ProductUpdateInput!){productUpdate(product:$product){product{id status}userErrors{field message}}}";
    private static readonly SaleStatusPlatform Platform = SaleStatusPlatforms.Of(PlatformCodes.Shopify)!;

    public async Task<AdapterResult<RemoteOperationRef>> SendAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken)
    {
        if (Changes(payloadJson) is not { } changes) return Invalid();
        var shop = await authentication.LoadAsync(context.TenantId, context.ConnectionId, apiVersion, cancellationToken);
        if (shop is null)
            return client.CredentialFailure(AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.Authentication, "SHOPIFY_CREDENTIAL_INVALID", "Shopify yetkilendirmesi bulunamadı.", (int)HttpStatusCode.Unauthorized, null, null)));
        return await SendAsync(shop, context, changes, cancellationToken);
    }

    // The server-wide and the store's write switch and a verified write_products permission (ShopifyHttpClient.CanWriteAsync), asked
    // right before the calls.
    internal async Task<AdapterResult<RemoteOperationRef>> SendAsync(ShopifyRequestContext shop, AdapterContext context, IReadOnlyList<(string Number, bool Close)> changes,
        CancellationToken cancellationToken) =>
        await client.CanWriteAsync(shop, context, MarketplaceCapabilities.ProductWrite, cancellationToken) ? await SendCallsAsync(shop, changes, cancellationToken) : Closed();

    // The calls, once the request was read and the write gate passed: one product a call, each product's answer a line.
    internal async Task<AdapterResult<RemoteOperationRef>> SendCallsAsync(ShopifyRequestContext shop, IReadOnlyList<(string Number, bool Close)> changes, CancellationToken cancellationToken)
    {
        var lines = new List<RemoteOperationLine>();
        RateLimitMetadata? rate = null;
        foreach (var (number, close) in changes)
        {
            var variables = new { product = new { id = $"gid://shopify/Product/{number}", status = Status(close) } };
            var result = await client.QueryAsync(shop, Mutation, variables, cancellationToken);
            rate = result.RateLimit ?? rate;
            if (!result.IsSuccess)
            {
                // Nothing was done yet: the call's own error is the answer (a refused token stops the job, a throttle waits).
                if (lines.Count == 0) return AdapterResult<RemoteOperationRef>.Failure(result.Error!, result.RateLimit);
                lines.Add(new(number, false, null, result.Error!.Code, true, result.Error.SafeMessage));
                continue;
            }
            lines.Add(Line(number, close, result.Value));
        }
        return AdapterResult<RemoteOperationRef>.Success(new(SaleStatusAnswers.Of(lines), "SALE_STATUS", timeProvider.GetUtcNow()), rate);
    }

    internal static string Status(bool close) => close ? "DRAFT" : "ACTIVE";

    // The request's products: each code a Shopify product number (a whole-family unit), or null when any is not one.
    internal static IReadOnlyList<(string Number, bool Close)>? Changes(string payloadJson) =>
        SaleStatusPlatforms.ReadRequest(Platform, payloadJson) is { } changes && changes.All(change => Platform.ProductNumber(change.Code) == change.Code) ? changes : null;

    // One product's answer: userErrors are Shopify's refusal in its own words; the asked status in the answer is the yes; an answer
    // without the product or with another status leaves the outcome unclear, and it is never sent again by itself.
    internal static RemoteOperationLine Line(string number, bool close, JsonElement data)
    {
        var verb = close ? "taslağa almayı" : "etkinleştirmeyi";
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("productUpdate", out var payload) || payload.ValueKind != JsonValueKind.Object)
            return new(number, false, null, UnconfirmedCode, true, "Shopify cevabında ürünün yeni durumu yok; sonuç belirsiz.");
        var errors = payload.TryGetProperty("userErrors", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(error => error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String ? message.GetString()?.Trim() : null)
                .Where(message => !string.IsNullOrEmpty(message)).Select(message => message!).ToList()
            : [];
        if (errors.Count > 0) return new(number, false, null, RejectedCode, false, $"Shopify ürünü {verb} kabul etmedi: {string.Join("; ", errors)}");
        var status = payload.TryGetProperty("product", out var product) && product.ValueKind == JsonValueKind.Object && product.TryGetProperty("status", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
        return string.Equals(status, Status(close), StringComparison.OrdinalIgnoreCase)
            ? new(number, true, number, null, false, status)
            : new(number, false, null, UnconfirmedCode, true, status is null ? "Shopify cevabında ürünün yeni durumu yok; sonuç belirsiz." : $"Shopify ürünü {status} durumunda gösteriyor; sonuç belirsiz.");
    }

    // R3 (SaleStatusReopeningWrite.StatusField): a productSet of a product the owner closed from the panel goes without "status",
    // which productSet then leaves as it is ("Any omitted fields will remain unchanged", offline "productSet" ~48148): a draft stays
    // a draft, and one the owner opened on Shopify's own admin stays open.
    internal static string KeepSaleState(string payloadJson)
    {
        try
        {
            if (JsonNode.Parse(payloadJson) is not JsonObject input || !input.Remove("status")) return payloadJson;
            return input.ToJsonString();
        }
        catch (JsonException) { return payloadJson; }
    }

    // Whether a productSet answer shows the status asked for: the asked one, or, when the request left it out (KeepSaleState), any
    // live or draft product.
    internal static bool WrittenAsAsked(JsonObject input, string? answered) =>
        input["status"] is JsonValue asked && asked.TryGetValue<string>(out var status)
            ? string.Equals(answered, status, StringComparison.OrdinalIgnoreCase)
            : string.Equals(answered, "ACTIVE", StringComparison.OrdinalIgnoreCase) || string.Equals(answered, "DRAFT", StringComparison.OrdinalIgnoreCase);

    private static AdapterResult<RemoteOperationRef> Invalid() => AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.Validation, PayloadInvalidCode,
        "Satışa açma/kapatma isteği hazırlanamadı: Shopify ürün numarası okunamadı; istek gönderilmedi.", (int)HttpStatusCode.UnprocessableEntity, null, null));

    private static AdapterResult<RemoteOperationRef> Closed() => AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.Validation, WritesDisabledCode,
        "Shopify bağlantısında dış yazma kapalı ya da ürün yazma izni doğrulanmadı; satışa açma/kapatma isteği gönderilmedi.", (int)HttpStatusCode.Forbidden, null, null));
}
