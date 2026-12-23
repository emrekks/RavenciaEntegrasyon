using System.Net;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The last gate of every path is the marketplace's own adapter: the REAL client runs here on the row's stored connection,
// credential, capabilities and settings, over an HTTP handler that answers every request itself (nothing leaves the test).
// "Sent" is a request the handler saw; a held write must say so with its adapter's own closed-gate or credential answer, so a
// request the client refuses for another reason (a body it does not take) fails the test instead of counting as held.
public sealed partial class WritePermissionPostgreSqlTests
{
    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();

    private static readonly string[] AdapterGateCodes =
    [
        "EXTERNAL_WRITES_DISABLED", "CONNECTION_CONFIGURATION_UNAVAILABLE",
        "HEPSIBURADA_CAPABILITY_NOT_ENABLED", "HEPSIBURADA_CREDENTIAL_INVALID",
        "SHOPIFY_EXTERNAL_WRITE_CLOSED", "SHOPIFY_CREDENTIAL_INVALID",
        "N11_EXTERNAL_WRITES_DISABLED", "N11_CREDENTIAL_INVALID",
        "PAZARAMA_EXTERNAL_WRITES_DISABLED", "PAZARAMA_CREDENTIAL_INVALID",
        "PTTAVM_EXTERNAL_WRITES_DISABLED", "PTTAVM_CREDENTIAL_INVALID"
    ];

    private sealed class SeenRequests : HttpMessageHandler
    {
        public int Count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
        }
    }

    private sealed class OneHandler(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    // The stored credential of each marketplace, protected as the panel saves it.
    private static string ProtectedCredential(string platform, Guid tenantId, Guid connectionId) =>
        BoundSecret.ProtectForConnection(Protection.CreateProtector(BoundSecret.CredentialPurpose), tenantId, connectionId, platform switch
        {
            "SHOPIFY" => """{"AccessToken":"test-token"}""",
            "PTTAVM" => """{"Username":"test-user","Password":"test-only"}""",
            _ => """{"ApiKey":"test-key","ApiSecret":"test-secret"}"""
        });

    // The marketplace's client as the host builds it, its options read from the row's configuration.
    private static object Client(string platform, AppDbContext db, IConfiguration configuration, IHttpClientFactory http)
    {
        IOptions<T> Settings<T>(string section) where T : class, new() => Options.Create(configuration.GetSection(section).Get<T>() ?? new T());
        var clock = new FrozenClock(Start);
        switch (platform)
        {
            case "TRENDYOL":
                var trendyol = Settings<TrendyolOptions>(TrendyolOptions.SectionName);
                return new TrendyolHttpClient(http, new TrendyolAuthenticationHandler(db, Protection, trendyol, NullLogger<TrendyolAuthenticationHandler>.Instance), configuration, trendyol, clock, NullLogger<TrendyolHttpClient>.Instance);
            case "HEPSIBURADA":
                var hepsiburada = Settings<HepsiburadaOptions>(HepsiburadaOptions.SectionName);
                return new HepsiburadaHttpClient(http, new HepsiburadaAuthenticationHandler(db, Protection, hepsiburada, NullLogger<HepsiburadaAuthenticationHandler>.Instance), hepsiburada, clock, configuration, NullLogger<HepsiburadaHttpClient>.Instance);
            case "SHOPIFY":
                return new ShopifyHttpClient(http, new ShopifyAuthenticationHandler(db, Protection, http, NullLogger<ShopifyAuthenticationHandler>.Instance, new ShopifyTokenCache(clock)), Settings<ShopifyOptions>(ShopifyOptions.SectionName), clock, NullLogger<ShopifyHttpClient>.Instance, db, configuration);
            case "N11":
                return new N11HttpClient(http, new N11AuthenticationHandler(db, Protection, NullLogger<N11AuthenticationHandler>.Instance), Settings<N11Options>(N11Options.SectionName), clock, NullLogger<N11HttpClient>.Instance, configuration);
            case "PAZARAMA":
                return new PazaramaHttpClient(http, new PazaramaAuthenticationHandler(db, Protection, NullLogger<PazaramaAuthenticationHandler>.Instance), new PazaramaTokenCache(clock), Settings<PazaramaOptions>(PazaramaOptions.SectionName), clock, NullLogger<PazaramaHttpClient>.Instance, configuration);
            case "PTTAVM":
                return new PttAvmHttpClient(http, new PttAvmAuthenticationHandler(db, Protection, NullLogger<PttAvmAuthenticationHandler>.Instance), Settings<PttAvmOptions>(PttAvmOptions.SectionName), clock, NullLogger<PttAvmHttpClient>.Instance, configuration);
            default: throw new ArgumentOutOfRangeException(nameof(platform), platform, null);
        }
    }

    private async Task<(bool Sent, string Trace)> AdapterAsync(Seed seed, IntegrationOperation operation, Func<object, AdapterContext, Task<(bool Success, AdapterError? Error)>> write, bool automaticInvoice = false)
    {
        await using var db = fixture.CreateContext();
        using var seen = new SeenRequests();
        var context = new AdapterContext(seed.TenantId, seed.ConnectionId, "wp", "wp", Start.AddMinutes(1), Operation: operation, IsAutomaticInvoiceMarketplaceDelivery: automaticInvoice);
        var (success, error) = await write(Client(seed.State.Platform, db, seed.Configuration, new OneHandler(seen)), context);
        if (seen.Count > 0) return (true, $"adapter {operation}");
        Assert.False(success, $"{seed.State}: the adapter answered success without a request");
        Assert.True(AdapterGateCodes.Contains(error!.Code), $"{seed.State}: the adapter sent nothing past its gate: {error.Code} {error.SafeMessage}");
        return (false, $"adapter {operation} {error.Code}");
    }

    private static (bool, AdapterError?) Answer<T>(AdapterResult<T> result) => (result.IsSuccess, result.Error);

    private Task<(bool Sent, string Trace)> PushAsync(Seed seed, IntegrationOperation operation, string payloadJson) =>
        AdapterAsync(seed, operation, async (client, context) => Answer(await ((IInventoryPricePort)client).PushPriceAndInventoryAsync(context, payloadJson, CancellationToken.None)));

    private Task<(bool Sent, string Trace)> CreateProductAsync(Seed seed) =>
        AdapterAsync(seed, IntegrationOperation.Manual, async (client, context) => Answer(await ((IProductPort)client).CreateAsync(context, new ProductPublication(seed.ProductId, "h", ProductBody(seed.State.Platform)), CancellationToken.None)));

    // PTT AVM takes no package action and no return decision: its client says so before any gate, without a request.
    private async Task<(bool Sent, string Trace)> PackageActionAsync(Seed seed, IntegrationOperation operation, PackageActionCommand command) =>
        seed.State.Platform == "PTTAVM" ? await UnsupportedAsync(seed, "PTTAVM_PACKAGE_ACTION_UNSUPPORTED", async (client, context) => Answer(await ((IOrderPort)client).ExecutePackageActionAsync(context, command, CancellationToken.None)))
        : await AdapterAsync(seed, operation, async (client, context) => Answer(await ((IOrderPort)client).ExecutePackageActionAsync(context, command, CancellationToken.None)));

    private async Task<(bool Sent, string Trace)> ReturnDecisionAsync(Seed seed, IntegrationOperation operation, ReturnActionCommand command) =>
        seed.State.Platform == "PTTAVM" ? await UnsupportedAsync(seed, "PTTAVM_RETURN_ACTION_UNSUPPORTED", async (client, context) => Answer(await ((IReturnPort)client).ExecuteAsync(context, command, CancellationToken.None)))
        : await AdapterAsync(seed, operation, async (client, context) => Answer(await ((IReturnPort)client).ExecuteAsync(context, command, CancellationToken.None)));

    private async Task<(bool Sent, string Trace)> UnsupportedAsync(Seed seed, string code, Func<object, AdapterContext, Task<(bool Success, AdapterError? Error)>> write)
    {
        await using var db = fixture.CreateContext();
        using var seen = new SeenRequests();
        var (success, error) = await write(Client(seed.State.Platform, db, seed.Configuration, new OneHandler(seen)), new AdapterContext(seed.TenantId, seed.ConnectionId, "wp", "wp", Start.AddMinutes(1)));
        Assert.Equal((false, code, 0), (success, error?.Code, seen.Count));
        return (false, $"adapter {code}");
    }

    // --- Bodies each client takes ------------------------------------------------------------------------------------

    // Pazarama names an item and a claim by a GUID and a package by "order:{number}", the others by a number.
    private const string PazaramaGuid = "3f1c2a4e-1b2d-4c5e-8f90-a1b2c3d4e5f6";
    private static string LineId(string platform) => platform == "PAZARAMA" ? PazaramaGuid : "1";
    private static string PackageId(string platform) => platform == "PAZARAMA" ? "order:7001" : "7001";
    private static string ClaimId(string platform) => platform == "PAZARAMA" ? PazaramaGuid : "9001";

    // The action each marketplace takes from the panel for an open package (Hepsiburada: unpacking, Shopify: its tracking number).
    private static ShipmentActionCommand ShipmentCommand(string platform) => platform switch
    {
        "HEPSIBURADA" => new("UNPACK", "{}"),
        "SHOPIFY" => new("TRACKING_NUMBER", ShopifyTracking),
        _ => new("PICKING", "{}")
    };

    // The service asks for the sender number and the carrier, Shopify's client for the tracking number.
    private const string ShopifyTracking = """{"cargoSenderNumber":"TRK8","providerCode":"ARAS","trackingNumber":"TRK8"}""";

    private static PackageActionCommand PackageCommand(string platform) =>
        new(PackageId(platform), ShipmentCommand(platform).Action, platform == "SHOPIFY" ? ShopifyTracking : $$"""{"lines":[{"lineId":"{{LineId(platform)}}","quantity":2}]}""");

    private static ReturnActionCommand ReturnCommand(string platform) =>
        new(ClaimId(platform), ["9001"], "APPROVE", null, null, [], FinalizedWith: platform == "HEPSIBURADA" ? "Refund" : null);

    private static string ProductBody(string platform) => platform switch
    {
        "TRENDYOL" => """{"items":[{"barcode":"869300000077"}]}""",
        "HEPSIBURADA" => $$"""[{"categoryId":60000001,"merchant":"{{GateState.StoreId}}","attributes":{"merchantSku":"WP-1","VaryantGroupID":"WP-MODEL","Barcode":"869300000077","UrunAdi":"Ravencia Yazma Ürünü","UrunAciklamasi":"test","Marka":"Ravencia","tax_vat_rate":"20","price":"120,00","stock":"5","Image1":"https://cdn.example.com/1.jpg"} }]""",
        "SHOPIFY" => """{"title":"Yazma Ürünü","handle":"yazma-urunu","variants":[{"sku":"WP-1"}]}""",
        "N11" => """{"payload":{"skus":[{"stockCode":"WP-1"}]}}""",
        "PAZARAMA" => $$"""{"products":[{"code":"869300000077","name":"Yazma Ürünü","displayName":"Yazma Ürünü","description":"test","brandId":"{{PazaramaGuid}}","categoryId":"{{PazaramaGuid}}","groupCode":"WP-MODEL","stockCode":"WP-1","desi":1,"stockCount":5,"vatRate":20,"salePrice":120,"listPrice":150,"images":[{"imageurl":"https://cdn.example.com/1.jpg"}],"attributes":[]}]}""",
        _ => """{"barcode":"869300000077","name":"Yazma Ürünü","longDescription":"test","categoryId":"1","productCode":"WP-1","priceWithVat":120,"vatRate":20,"quantity":5,"desi":1,"images":["https://cdn.example.com/1.jpg"]}"""
    };

    private static InvoiceDeliveryCommand InvoiceCommand() => new("7001", "LINK", JsonSerializer.Serialize(new
    {
        shipmentPackageId = "7001",
        orderNumber = "7001",
        pazaramaOrderId = PazaramaGuid,
        shopifyOrderId = "gid://shopify/Order/7001",
        lineItemIds = new[] { 1 },
        invoiceLink = "https://belge.example.com/fatura/7001.pdf",
        invoiceNumber = "RAV2030000000001",
        invoiceDateTime = Start.ToUnixTimeMilliseconds(),
        arrangementDate = "2030-01-01T12:00:00",
        contentType = "application/pdf"
    }), "h");

    // --- Invoice link delivery ------------------------------------------------------------------------------------------

    // The queue's own policy (InvoiceMarketplaceAutoDeliveryPolicy, its document link ready), then the automatic delivery through
    // the adapter; the adapter is asked on every row, also where the queue already holds, and never sends what Evaluate holds.
    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task InvoiceLinkDelivery_TheRealAdapterAndEvaluateAgree(string platform)
    {
        var rows = new List<string>();
        foreach (var state in States(platform).Append(new GateState(platform, InvoiceWrites: false)).Append(new GateState(platform, Price: false, Stock: false, Shipment: false, Return: false)))
        {
            var seed = await SeedAsync(state);
            var evaluated = await EvaluateAsync(seed, WriteResource.InvoiceLink, WriteTrigger.InvoiceLinkDelivery);
            var connection = seed.Run.Connection;
            var skip = InvoiceMarketplaceAutoDeliveryPolicy.SkipReason(platform, connection.Status, connection.Environment, connection.SettingsJson, state.Global, state.InvoiceWrites, documentLinkReady: true, shopifyWriteScopeVerified: state.Capabilities);
            var adapter = await AdapterAsync(seed, IntegrationOperation.Automatic, async (client, context) => Answer(await ((IInvoiceMarketplacePort)client).DeliverAsync(context, InvoiceCommand(), CancellationToken.None)), automaticInvoice: true);
            Agrees(seed, WriteTrigger.InvoiceLinkDelivery, skip is null ? adapter : (false, $"queue {skip}, {adapter.Trace}"), evaluated, rows);
            // n11, Pazarama and PTT AVM have no invoice switch of their own at the adapter: there the queue alone holds.
            if (state.InvoiceWrites || platform is "TRENDYOL" or "HEPSIBURADA" or "SHOPIFY") Assert.Equal(evaluated.Allowed, adapter.Sent);
            await RetireAsync(seed);
        }
        Covered(rows);
    }
}
