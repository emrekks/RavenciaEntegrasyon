using System.Net;
using System.Text.Json;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-012: the invoice link line of the write diagnosis against the real path. An accepted invoice's document fetch decides
// whether the link is queued (InvoiceMarketplaceAutoDeliveryPolicy), the delivery job runs through the invoicing processor to
// a recording marketplace, and the platform's real adapter is then called with the context the job gave it. The row is
// "sent" when that adapter sent a request; WritePermission.Evaluate must say so exactly then. Only the HTTP answer is a fake.
public sealed partial class PostgreSqlInvoicingAuditTests
{
    private static IEnumerable<GateState> InvoiceStates(string platform)
    {
        var on = new GateState(platform);
        yield return on;
        yield return on with { Global = false };
        yield return on with { InvoiceWrites = false };
        yield return on with { Switch = false };
        yield return on with { Status = "VERIFIED" };
        yield return on with { Status = "DISABLED" };
        if (platform == "SHOPIFY") yield return on with { Capabilities = false };
        if (platform == "HEPSIBURADA") yield return on with { HepsiburadaBasic = false };
        yield return on with { Credential = false };
    }

    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    public async Task InvoiceLinkDelivery_TheRealPathAndWritePermissionAgree(string platform)
    {
        var rows = new List<string>();
        foreach (var state in InvoiceStates(platform))
        {
            var seed = NewSeed($"wp-invoice-{platform.ToLowerInvariant()}");
            seed.Marketplace.PlatformCode = platform;
            seed.Marketplace.Status = state.Status;
            seed.Marketplace.Environment = state.Environment;
            seed.Marketplace.ExternalStoreId = GateState.StoreId;
            seed.Marketplace.ApiVersion = AdapterApiVersion(state);
            seed.Marketplace.SettingsJson = state.SettingsJson;
            var protection = new EphemeralDataProtectionProvider();
            var invoice = NewInvoice(seed, seed.Order.Id, InvoiceStatus.Accepted);
            invoice.PackageId = null;
            var (asset, document) = NewStoredPdf(seed, invoice);
            var settings = new Dictionary<string, string?>
            {
                ["FeatureFlags:ExternalWrites"] = state.Global ? "true" : "false",
                ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = state.InvoiceWrites ? "true" : "false",
                ["Hepsiburada:AuthenticationMode"] = state.HepsiburadaBasic ? "BASIC" : null,
                ["Marketplace:PublicBaseUrl"] = "https://panel.example.test"
            };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            await SeedAsync(seed, db =>
            {
                db.Invoices.Add(invoice); db.FileAssets.Add(asset); db.InvoiceDocuments.Add(document);
                db.PlatformCapabilities.AddRange(state.CapabilityRows(seed.Tenant.Id, seed.Marketplace.Id));
                if (state.Credential) db.PlatformCredentials.Add(AdapterCredential(seed, protection));
            });
            try
            {
                WritePermissionResult evaluated;
                await using (var db = fixture.CreateContext())
                    evaluated = WritePermission.Evaluate((await WriteGateSnapshot.LoadAsync(db, configuration, seed.Tenant.Id, seed.Marketplace.Id, CancellationToken.None))!, WriteResource.InvoiceLink, WriteTrigger.InvoiceLinkDelivery);

                // ARC-012 F4: the queue decides by its own policy AND WritePermission's InvoiceQueue stage (bound by default); the two agree.
                var decisions = new WriteGateLog(logger: null);
                using var services = new ServiceCollection().AddSingleton(decisions).BuildServiceProvider();
                using var flow = PostgreSqlTenantIsolationFixture.UseServices(services);
                await using (var db = fixture.CreateContext())
                    Assert.True((await NewProcessor(db, new DocumentProvider(), settings).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceDocumentFetch,
                        $$"""{"invoiceId":"{{invoice.Id}}"}""", "wp-invoice", CancellationToken.None)).Succeeded);
                IntegrationJob? job;
                await using (var db = fixture.CreateContext())
                    job = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == seed.Tenant.Id && x.JobType == InvoicingJobTypes.MarketplaceDelivery);
                (bool Sent, string Trace) path;
                if (job is null) path = (false, "not queued");
                else
                {
                    var marketplace = new RecordingInvoiceMarketplace();
                    JobExecutionResult result;
                    await using (var db = fixture.CreateContext())
                        result = await NewProcessor(db, null, settings, marketplace).ProcessAsync(seed.Tenant.Id, job.ConnectionId, job.JobType, job.PayloadJson, "wp-invoice-job", CancellationToken.None);
                    path = marketplace.Context is not { } context ? (false, $"job {result.Kind} {result.ErrorCode}")
                        : ((await SendThroughAdapterAsync(platform, context, configuration, protection)).Requests > 0, $"adapter {context.Operation}");
                }
                var line = $"{state} invoice: path {(path.Sent ? "sent" : "held")} ({path.Trace}), evaluate {evaluated.State} [{string.Join(",", evaluated.Reasons.Select(x => x.Code))}]";
                rows.Add(line);
                Assert.True(path.Sent == evaluated.Allowed, line);
                Assert.True(decisions.Paths.GetValueOrDefault("InvoicingJobProcessor.QueueMarketplaceDeliveryAfterDocument [bound]").Compared == 1 && decisions.Mismatched == 0 && decisions.Failures == 0,
                    $"{line}: decided {decisions.Compared}, different {decisions.Mismatched} {string.Join(";", decisions.Recent.Select(x => x.Reasons))}, failed {decisions.Failures}");
            }
            finally
            {
                await DeleteTenantAsync(seed.Tenant.Id);
            }
        }
        Assert.Contains(rows, row => row.Contains(": path sent", StringComparison.Ordinal));
        Assert.Contains(rows, row => row.Contains(": path held", StringComparison.Ordinal));
    }

    // An owner-uploaded document (ManualOrderInvoiceDelivery) reaches the marketplace with no queue gate before it: the
    // adapter is the only place that reads the write switches, so with either one off it must send nothing at all.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    public async Task ManualDocumentDelivery_TheAdapterSendsNothingWithAWriteSwitchOff(string platform)
    {
        var on = new GateState(platform);
        foreach (var state in new[] { on, on with { Global = false }, on with { Switch = false }, on with { Global = false, Switch = false } })
        {
            var seed = NewSeed($"wp-manual-{platform.ToLowerInvariant()}");
            seed.Marketplace.PlatformCode = platform;
            seed.Marketplace.Status = state.Status;
            seed.Marketplace.Environment = state.Environment;
            seed.Marketplace.ExternalStoreId = GateState.StoreId;
            seed.Marketplace.ApiVersion = AdapterApiVersion(state);
            seed.Marketplace.SettingsJson = state.SettingsJson;
            var protection = new EphemeralDataProtectionProvider();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FeatureFlags:ExternalWrites"] = state.Global ? "true" : "false",
                ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true",
                ["Hepsiburada:AuthenticationMode"] = "BASIC"
            }).Build();
            await SeedAsync(seed, db =>
            {
                db.PlatformCapabilities.AddRange(state.CapabilityRows(seed.Tenant.Id, seed.Marketplace.Id));
                db.PlatformCredentials.Add(AdapterCredential(seed, protection));
            });
            try
            {
                var context = new AdapterContext(seed.Tenant.Id, seed.Marketplace.Id, "wp-manual", "wp-manual", DateTimeOffset.UtcNow.AddMinutes(2),
                    Operation: IntegrationOperation.Manual, IsExplicitManualInvoiceDelivery: true);
                var (requests, result) = await SendThroughAdapterAsync(platform, context, configuration, protection);
                if (state.Global && state.Switch) Assert.True(requests > 0, $"{state}: both switches on, but nothing was sent ({result.Error?.Code})");
                else
                {
                    Assert.True(requests == 0, $"{state}: {requests} request(s) left with a write switch off");
                    Assert.False(result.IsSuccess);
                }
            }
            finally
            {
                await DeleteTenantAsync(seed.Tenant.Id);
            }
        }
    }

    // The API version the platform's adapter loads its connection by.
    private static string AdapterApiVersion(GateState state) => state.Platform == "HEPSIBURADA" ? "V1.0" : state.ApiVersion;

    // A made-up credential in the shape each platform's adapter reads.
    private PlatformCredential AdapterCredential(Seed seed, IDataProtectionProvider protection) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        ConnectionId = seed.Marketplace.Id,
        CredentialType = "API_KEY",
        ProtectedPayload = BoundSecret.ProtectForConnection(protection.CreateProtector(BoundSecret.CredentialPurpose), seed.Tenant.Id, seed.Marketplace.Id,
            JsonSerializer.Serialize(new { ApiKey = "test-key", ApiSecret = "test-secret", AccessToken = "test-token", Username = "test-user", Password = "test-password" })),
        MaskedHint = "****",
        CreatedAt = fixture.Now
    };

    // The platform's real adapter with a delivery it accepts as valid, so only its credential and write gates can hold it
    // back. The marketplace refuses every request (401); what counts is whether one left.
    private async Task<(int Requests, AdapterResult<InvoiceDeliveryResult> Result)> SendThroughAdapterAsync(string platform, AdapterContext context, IConfiguration configuration, IDataProtectionProvider protection)
    {
        await using var db = fixture.CreateContext();
        var handler = new RefusingMarketplaceHandler();
        var clients = new SingleHandlerFactory(handler);
        var clock = fixture.TimeProvider;
        var trendyol = Options.Create(new TrendyolOptions());
        var hepsiburada = Options.Create(new HepsiburadaOptions { AuthenticationMode = configuration["Hepsiburada:AuthenticationMode"] ?? "" });
        IInvoiceMarketplacePort adapter = platform switch
        {
            "TRENDYOL" => new TrendyolHttpClient(clients, new TrendyolAuthenticationHandler(db, protection, trendyol, NullLogger<TrendyolAuthenticationHandler>.Instance), configuration, trendyol, clock, NullLogger<TrendyolHttpClient>.Instance),
            "HEPSIBURADA" => new HepsiburadaHttpClient(clients, new HepsiburadaAuthenticationHandler(db, protection, hepsiburada, NullLogger<HepsiburadaAuthenticationHandler>.Instance), hepsiburada, clock, configuration, NullLogger<HepsiburadaHttpClient>.Instance),
            "SHOPIFY" => new ShopifyHttpClient(clients, new ShopifyAuthenticationHandler(db, protection, clients, NullLogger<ShopifyAuthenticationHandler>.Instance, new ShopifyTokenCache(clock)), Options.Create(new ShopifyOptions()), clock, NullLogger<ShopifyHttpClient>.Instance, db, configuration),
            "N11" => new N11HttpClient(clients, new N11AuthenticationHandler(db, protection, NullLogger<N11AuthenticationHandler>.Instance), Options.Create(new N11Options()), clock, NullLogger<N11HttpClient>.Instance, configuration),
            "PAZARAMA" => new PazaramaHttpClient(clients, new PazaramaAuthenticationHandler(db, protection, NullLogger<PazaramaAuthenticationHandler>.Instance), new PazaramaTokenCache(clock), Options.Create(new PazaramaOptions()), clock, NullLogger<PazaramaHttpClient>.Instance, configuration),
            "PTTAVM" => new PttAvmHttpClient(clients, new PttAvmAuthenticationHandler(db, protection, NullLogger<PttAvmAuthenticationHandler>.Instance), Options.Create(new PttAvmOptions()), clock, NullLogger<PttAvmHttpClient>.Instance, configuration),
            _ => throw new ArgumentOutOfRangeException(nameof(platform), platform, null)
        };
        var payload = JsonSerializer.Serialize(new
        {
            shipmentPackageId = "123456",
            orderNumber = "205412345678",
            invoiceNumber = "RVN2026000000001",
            invoiceLink = "https://panel.example.test/invoices/1/invoice.pdf",
            invoiceDateTime = fixture.Now.ToUnixTimeMilliseconds(),
            arrangementDate = "2026-12-01T12:00:00+03:00",
            contentType = "application/pdf",
            shopifyOrderId = "gid://shopify/Order/1",
            pazaramaOrderId = "0d145804-5d05-4e4a-a4a0-921e45c8a5e3",
            lineItemIds = new[] { 101L }
        });
        var result = await adapter.DeliverAsync(context, new InvoiceDeliveryCommand("123456", "LINK", payload, "hash"), CancellationToken.None);
        return (handler.Requests, result);
    }

    private sealed class RefusingMarketplaceHandler : HttpMessageHandler
    {
        private int requests;

        public int Requests => requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") });
        }
    }

    private sealed class SingleHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("https://marketplace.example.test/") };
    }

    // Records the context of the delivery and accepts it; a read says nothing is there yet.
    private sealed class RecordingInvoiceMarketplace : IInvoiceMarketplacePort
    {
        public AdapterContext? Context { get; private set; }

        public Task<AdapterResult<InvoiceDeliveryResult>> DeliverAsync(AdapterContext context, InvoiceDeliveryCommand command, CancellationToken cancellationToken)
        {
            Context = context;
            return Task.FromResult(AdapterResult<InvoiceDeliveryResult>.Success(new(command.ExternalPackageId, "Accepted"), null));
        }

        public Task<AdapterResult<InvoiceDeliveryStatus>> QueryDeliveryAsync(AdapterContext context, ExternalInvoiceDeliveryReference reference, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<InvoiceDeliveryStatus>.Success(new(reference.ExternalReference, "NotInvoiced", true)));
    }
}
