using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Pazaryerinde Satışa Aç / Kapat" on Hepsiburada, n11 and Shopify (owner, 18 Dec 2026): each adapter's request against its
// documented shape and what each answer means. No request leaves the process: every answer is made here.
public sealed class SaleStatusAdapterTests
{
    private static readonly AdapterContext Context = new(Guid.NewGuid(), Guid.NewGuid(), "corr", "key", DateTimeOffset.UtcNow.AddMinutes(2));

    // ---- Hepsiburada: POST listings/merchantid/{m}/sku/{sku}/deactivate | activate, 200 without a body ----

    [Theory]
    [InlineData(true, "deactivate")]
    [InlineData(false, "activate")]
    public async Task HepsiburadaCallsTheListingServiceOncePerSku(bool close, string verb)
    {
        var handler = new Answers(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await Hepsiburada(handler).SendAsync(HepsiburadaAccount(), Context, [("HBCV0000AB12", close), ("HBCV 7/8", close)], CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        Assert.Equal([
            ("POST", $"https://listing.example.test/listings/merchantid/{MerchantId}/sku/HBCV0000AB12/{verb}"),
            ("POST", $"https://listing.example.test/listings/merchantid/{MerchantId}/sku/HBCV%207%2F8/{verb}")], handler.Requests.Select(request => (request.Method, request.Uri)));
        Assert.All(handler.Requests, request => Assert.Equal("", request.Body));
        var answer = SaleStatusAnswers.Read(result.Value!.ExternalOperationId)!;
        Assert.Equal([("HBCV0000AB12", true), ("HBCV 7/8", true)], answer.Lines.Select(line => (line.ExternalKey, line.Succeeded)));
    }

    // The first listing's error is the call's answer (a 5xx is unclear, never sent again by itself); a later refusal is that listing's own.
    [Fact]
    public async Task HepsiburadaTellsARefusedListingFromAnUnclearCall()
    {
        var unclear = await Hepsiburada(new Answers(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)))
            .SendAsync(HepsiburadaAccount(), Context, [("HBCV1", false)], CancellationToken.None);
        var calls = 0;
        var mixed = await Hepsiburada(new Answers(_ => new HttpResponseMessage(++calls == 1 ? HttpStatusCode.OK : HttpStatusCode.BadRequest)))
            .SendAsync(HepsiburadaAccount(), Context, [("HBCV1", false), ("HBCV2", false)], CancellationToken.None);

        Assert.True(WriteOutcomePolicy.IsUncertain(unclear.Error!), unclear.Error!.Code);
        var lines = SaleStatusAnswers.Read(mixed.Value!.ExternalOperationId)!.Lines;
        Assert.True(lines[0].Succeeded);
        Assert.Equal((false, false), (lines[1].Succeeded, lines[1].Retryable));
        Assert.Contains("stoğu ya da fiyatı 0 olan listing açılamaz", lines[1].Status);
    }

    [Fact]
    public async Task HepsiburadaSendsNothingWhileTheStoresWritesAreOff()
    {
        var handler = new Answers(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await Hepsiburada(handler).SendAsync(HepsiburadaAccount(writes: false), Context, [("HBCV1", true)], CancellationToken.None);
        var globalOff = await Hepsiburada(handler, globalWrites: false).SendAsync(HepsiburadaAccount(), Context, [("HBCV1", true)], CancellationToken.None);

        Assert.Equal(HepsiburadaSaleStatus.WritesDisabledCode, result.Error!.Code);
        Assert.Equal(HepsiburadaSaleStatus.WritesDisabledCode, globalOff.Error!.Code);
        Assert.False(WriteOutcomePolicy.IsUncertain(result.Error));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("""{"items":[{"barcode":"HBCV1","archived":true}]}""")]
    [InlineData("""{"items":[]}""")]
    [InlineData("nope")]
    public async Task HepsiburadaRefusesAnUnreadableRequestBeforeAnything(string payload)
    {
        var handler = new Answers(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new HepsiburadaHttpClient(new Factory(handler), null!, Options.Create(new HepsiburadaOptions { AuthenticationMode = "BASIC" }), TimeProvider.System, Settings(true), NullLogger<HepsiburadaHttpClient>.Instance);

        var result = await client.ArchiveAsync(Context, payload, CancellationToken.None);

        Assert.Equal(HepsiburadaSaleStatus.PayloadInvalidCode, result.Error!.Code);
        Assert.Empty(handler.Requests);
    }

    // ---- n11: the product update task with nothing but each SKU's status ----

    [Fact]
    public void N11SendsTheStatusAloneInAProductUpdateTask()
    {
        var n11 = SaleStatusPlatforms.Of(PlatformCodes.N11)!;

        var closing = N11SaleStatus.Update(SaleStatusPlatforms.Request(n11, ["MZ036-SM", "MZ036-SL"], close: true))!;
        var opening = N11SaleStatus.Update(SaleStatusPlatforms.Request(n11, ["MZ036-SM"], close: false))!;
        var sent = N11HttpClient.CreatePayload(closing.ApprovedContentPayloadJson, "Ravencia")!;

        // developer.n11.com "Ürün Bilgisi Güncelleme": {"payload":{"integrator":…,"skus":[{"stockCode":…,"status":"Active"|"Suspended"}]}}.
        Assert.Equal("""{"payload":{"skus":[{"stockCode":"MZ036-SM","status":"Suspended"},{"stockCode":"MZ036-SL","status":"Suspended"}],"integrator":"Ravencia"}}""", sent);
        Assert.Contains("\"status\":\"Active\"", opening.ApprovedContentPayloadJson, StringComparison.Ordinal);
        Assert.Null(N11SaleStatus.Update("""{"items":[{"barcode":"x","archived":true}]}"""));
    }

    // n11's task answer (the document's sample) and its details: queued is still running, each SKU's FAIL is its own refusal.
    [Fact]
    public void N11ReadsTheTaskLikeAnyProductUpdate()
    {
        using var queued = JsonDocument.Parse("""{"id":2017,"type":"PRODUCT_UPDATE","status":"IN_QUEUE","reasons":["1 sku işlenmeye alındı."]}""");
        using var details = JsonDocument.Parse("""{"status":"PROCESSED","skus":{"content":[{"itemCode":"MZ036-SM","status":"SUCCESS"},{"itemCode":"MZ036-SL","status":"FAIL","reasons":["Ürün bulunamadı"]}]}}""");

        var submitted = N11TaskMapper.Submitted(queued.RootElement, DateTimeOffset.UtcNow, "ürün güncelleme", "PRODUCT_UPDATE")!;
        var status = N11TaskMapper.Status(details.RootElement, "2017");

        Assert.Equal(("2017", "PRODUCT_UPDATE"), (submitted.Reference!.ExternalOperationId, submitted.Reference.Kind));
        Assert.Equal("COMPLETED", status.Status);
        Assert.Equal([("MZ036-SM", true, false), ("MZ036-SL", false, false)], status.Lines.Select(line => (line.ExternalKey, line.Succeeded, line.Retryable)));
        Assert.Contains("Ürün bulunamadı", status.Lines[1].Status);
    }

    // ---- Shopify: productUpdate(product:{id,status}) ----

    [Theory]
    [InlineData(true, "DRAFT")]
    [InlineData(false, "ACTIVE")]
    public async Task ShopifyTakesTheWholeProductToADraftAndBack(bool close, string status)
    {
        var handler = new Answers(_ => Json("""{"data":{"productUpdate":{"product":{"id":"gid://shopify/Product/8123456789012","status":"STATUS"},"userErrors":[]}}}""".Replace("STATUS", status, StringComparison.Ordinal)));

        var result = await Shopify(handler).SendAsync(ShopifyAccount(), [("8123456789012", close)], CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://store.myshopify.com/admin/api/2026-10/graphql.json", request.Uri);
        var body = JsonNode.Parse(request.Body)!;
        Assert.Equal(ShopifySaleStatus.Mutation, body["query"]!.GetValue<string>());
        Assert.Equal("""{"product":{"id":"gid://shopify/Product/8123456789012","status":"STATUS"}}""".Replace("STATUS", status, StringComparison.Ordinal), body["variables"]!.ToJsonString());
        var line = Assert.Single(SaleStatusAnswers.Read(result.Value!.ExternalOperationId)!.Lines);
        Assert.Equal(("8123456789012", true), (line.ExternalKey, line.Succeeded));
    }

    // userErrors are Shopify's refusal in its own words; an answer that shows another status, or none, leaves it unclear.
    [Theory]
    [InlineData("""{"productUpdate":{"product":null,"userErrors":[{"field":["id"],"message":"Product does not exist"}]}}""", false, "Product does not exist")]
    [InlineData("""{"productUpdate":{"product":{"id":"gid://shopify/Product/1","status":"ACTIVE"},"userErrors":[]}}""", true, "ACTIVE durumunda")]
    [InlineData("""{"productUpdate":null}""", true, "sonuç belirsiz")]
    public void ShopifyTellsARefusalFromAnUnclearAnswer(string data, bool unclear, string said)
    {
        using var answer = JsonDocument.Parse(data);

        var line = ShopifySaleStatus.Line("1", close: true, answer.RootElement);

        Assert.False(line.Succeeded);
        Assert.Equal(unclear, line.Retryable);
        Assert.Contains(said, line.Status);
    }

    [Theory]
    [InlineData("""{"items":[{"productId":"MZ036YNC","archived":true}]}""")]
    [InlineData("""{"items":[{"productId":"gid://shopify/Product/1","archived":true}]}""")]
    [InlineData("""{"items":[{"barcode":"1","archived":true}]}""")]
    public void ShopifyRefusesARequestThatNamesNoProductNumber(string payload) => Assert.Null(ShopifySaleStatus.Changes(payload));

    // R3: a product the owner closed from the panel is published without "status", which productSet then leaves as it is; the
    // answer's draft is then the product written as asked.
    [Fact]
    public void ShopifyPublishesAClosedProductWithoutItsStatus()
    {
        var kept = JsonNode.Parse(ShopifySaleStatus.KeepSaleState("""{"title":"MZ036","status":"ACTIVE","variants":[{"sku":"A"}]}"""))!.AsObject();
        var asked = JsonNode.Parse("""{"status":"ACTIVE"}""")!.AsObject();

        Assert.False(kept.ContainsKey("status"));
        Assert.Equal("MZ036", kept["title"]!.GetValue<string>());
        Assert.True(ShopifySaleStatus.WrittenAsAsked(kept, "DRAFT"));
        Assert.True(ShopifySaleStatus.WrittenAsAsked(kept, "ACTIVE"));
        Assert.False(ShopifySaleStatus.WrittenAsAsked(kept, "ARCHIVED"));
        Assert.True(ShopifySaleStatus.WrittenAsAsked(asked, "ACTIVE"));
        Assert.False(ShopifySaleStatus.WrittenAsAsked(asked, "DRAFT"));
        Assert.Equal("not json", ShopifySaleStatus.KeepSaleState("not json"));
    }

    // ---- helpers ----

    private const string MerchantId = "00000000-0000-4000-8000-0000000000e1";

    private static IConfiguration Settings(bool globalWrites) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = globalWrites ? "true" : "false" }).Build();

    private static HepsiburadaSaleStatus Hepsiburada(Answers handler, bool globalWrites = true)
    {
        var configuration = Settings(globalWrites);
        var client = new HepsiburadaHttpClient(new Factory(handler), null!, Options.Create(new HepsiburadaOptions { AuthenticationMode = "BASIC" }), TimeProvider.System, configuration,
            NullLogger<HepsiburadaHttpClient>.Instance);
        return new(client, null!, configuration, TimeProvider.System);
    }

    private static HepsiburadaRequestContext HepsiburadaAccount(bool writes = true) => new(Connection(PlatformCodes.Hepsiburada, MerchantId, writes),
        new Uri("https://oms.example.test/"), new Uri("https://listing.example.test/"), "fakeintegrator", "fake-secret");

    private static ShopifySaleStatus Shopify(Answers handler) =>
        new(new ShopifyHttpClient(new Factory(handler), null!, Options.Create(new ShopifyOptions()), TimeProvider.System, NullLogger<ShopifyHttpClient>.Instance, null!, Settings(true)),
            null!, "2026-10", TimeProvider.System);

    private static ShopifyRequestContext ShopifyAccount() => new(Connection(PlatformCodes.Shopify, "store", writes: true), "store", "2026-10", "fake-access-token", DateTimeOffset.MaxValue);

    private static PlatformConnection Connection(string platform, string store, bool writes) => new()
    {
        Id = Context.ConnectionId,
        PlatformCode = platform,
        Environment = "PRODUCTION",
        Status = "ACTIVE",
        DisplayName = platform,
        ExternalStoreId = store,
        ApiVersion = "v1",
        SettingsJson = writes ? """{"ExternalWritesEnabled":true}""" : """{"ExternalWritesEnabled":false}"""
    };

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Answers(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(string Method, string Uri, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            var response = respond(request);
            response.RequestMessage = request;
            return response;
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
