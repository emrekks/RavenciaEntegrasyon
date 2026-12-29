using System.Net;
using System.Text;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Tenant plan 5.2: a job that goes on asking a gateway that has turned it away stops after three pages in a row.
public sealed class GatewayStopHandlerTests
{
    private const string Page = "\uFEFF\n<html><title>Attention Required!</title></html>";

    private readonly Marketplace marketplace = new();

    [Fact]
    public async Task AJobAsksNoFurtherAfterThreePagesInARow()
    {
        using var client = Client(enforced: true);
        using var run = JobQuotaScope.Enter(Guid.NewGuid());
        marketplace.Answer = () => Refused();
        for (var order = 0; order < 23; order++)
        {
            using var response = await client.GetAsync(new Uri($"https://oms.example.com/orders/{order}"));
            // Every adapter reads the local answer as it reads the gateway's.
            Assert.Equal("X_GATEWAY_BLOCKED", MarketplaceErrorRules.GatewayBlocked(response.StatusCode, await response.Content.ReadAsStringAsync(), "X", "X")?.Code);
        }
        Assert.Equal(GatewayStopHandler.RefusalsBeforeStop, marketplace.Asked);
        // Another service of the marketplace is asked on its own.
        using var other = await client.GetAsync(new Uri("https://finance.example.com/payments"));
        Assert.Equal(GatewayStopHandler.RefusalsBeforeStop + 1, marketplace.Asked);
    }

    [Fact]
    public async Task AnotherAnswerInBetweenStartsTheCountAgain()
    {
        using var client = Client(enforced: true);
        using var run = JobQuotaScope.Enter(Guid.NewGuid());
        for (var order = 0; order < 12; order++)
        {
            var passes = order % 3 == 2;
            marketplace.Answer = () => passes ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") } : Refused();
            using var response = await client.GetAsync(new Uri("https://oms.example.com/orders"));
        }
        Assert.Equal(12, marketplace.Asked);
    }

    // A refusal the marketplace's own service gives (JSON) is no gateway's, the panel's own requests are no job, and counting stops nothing.
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task NothingElseIsStopped(bool enforced, bool inJob, bool page)
    {
        using var client = Client(enforced);
        using var run = inJob ? JobQuotaScope.Enter(Guid.NewGuid()) : null;
        marketplace.Answer = () => page ? Refused() : new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"error\":\"forbidden\"}") };
        for (var order = 0; order < 8; order++)
        {
            using var response = await client.GetAsync(new Uri("https://oms.example.com/orders"));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        Assert.Equal(8, marketplace.Asked);
    }

    // The next run asks again: the count is the run's own.
    [Fact]
    public async Task TheNextRunAsksAgain()
    {
        using var client = Client(enforced: true);
        marketplace.Answer = () => Refused();
        for (var turn = 1; turn <= 2; turn++)
        {
            using var run = JobQuotaScope.Enter(Guid.NewGuid());
            for (var order = 0; order < 5; order++) using (await client.GetAsync(new Uri("https://oms.example.com/orders"))) { }
            Assert.Equal(turn * GatewayStopHandler.RefusalsBeforeStop, marketplace.Asked);
        }
    }

    // Outermost, so a request that is not sent takes no quota token and teaches the circuit nothing.
    [Theory]
    [InlineData("Trendyol")]
    [InlineData("Shopify")]
    [InlineData("Hepsiburada")]
    [InlineData("N11")]
    [InlineData("Pazarama")]
    [InlineData("PttAvm")]
    public void EveryMarketplaceClientStartsWithIt(string client)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AppDb"] = "Host=localhost;Database=unused;Username=unused;Password=unused",
            ["Security:CredentialKey"] = Convert.ToBase64String(new byte[32]),
            ["MARKETPLACEHUB_ENVIRONMENT"] = "PILOT_LOCAL",
            ["DataProtection:KeysRoot"] = Path.Combine(Path.GetTempPath(), "marketplacehub-gateway-stop-keys")
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddMarketplaceInfrastructure(configuration);
        using var provider = services.BuildServiceProvider();
        var chain = new List<Type>();
        for (HttpMessageHandler? handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(client); handler is DelegatingHandler outer; handler = outer.InnerHandler)
            if (outer.GetType().Namespace!.StartsWith("MarketplaceHub.", StringComparison.Ordinal)) chain.Add(outer.GetType());
        Assert.Equal(typeof(GatewayStopHandler), chain[0]);
    }

    private static HttpResponseMessage Refused() => new(HttpStatusCode.Forbidden) { Content = new StringContent(Page, Encoding.UTF8, "text/html") };

    private HttpClient Client(bool enforced) => new(new GatewayStopHandler(new TenantQuotas(enforced, TimeProvider.System)) { InnerHandler = marketplace });

    private sealed class Marketplace : HttpMessageHandler
    {
        public int Asked { get; private set; }
        public Func<HttpResponseMessage> Answer { get; set; } = () => new(HttpStatusCode.OK);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(Answer());
        }
    }
}
