using System.Net;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Adapters;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L30-2: the keys of a marketplace or of E-Faturam never follow a redirect to another address.
public sealed class MarketplaceRedirectHandlerTests
{
    [Fact]
    public async Task ARead_KeepsItsKeysOnTheSameAddress_AndLosesThemForGoodOnAnother()
    {
        var hops = new Hops(("https://api.example.invalid/v1", "/v2"), ("https://api.example.invalid/v2", "https://other.example.invalid/x"), ("https://other.example.invalid/x", "https://api.example.invalid/v3"));
        using var client = new HttpClient(new MarketplaceRedirectHandler(hops));
        using var answer = await client.SendAsync(WithKeys(HttpMethod.Get), CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal([
            "GET https://api.example.invalid/v1 Accept,Authorization,appkey",
            "GET https://api.example.invalid/v2 Accept,Authorization,appkey",
            "GET https://other.example.invalid/x Accept",
            "GET https://api.example.invalid/v3 Accept"], hops.Seen);
    }

    [Fact]
    public async Task AWrite_AnUnencryptedAddress_AndAnEndlessChain_AreNotFollowed()
    {
        var write = new Hops(("https://api.example.invalid/v1", "/v2"));
        using (var client = new HttpClient(new MarketplaceRedirectHandler(write)))
        using (var answer = await client.SendAsync(WithKeys(HttpMethod.Post), CancellationToken.None)) Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.Single(write.Seen);

        var plain = new Hops(("https://api.example.invalid/v1", "http://api.example.invalid/v1"));
        using (var client = new HttpClient(new MarketplaceRedirectHandler(plain)))
        using (var answer = await client.SendAsync(WithKeys(HttpMethod.Get), CancellationToken.None)) Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.Single(plain.Seen);

        var endless = new Hops(("https://api.example.invalid/v1", "/v1"));
        using (var client = new HttpClient(new MarketplaceRedirectHandler(endless)))
        using (var answer = await client.SendAsync(WithKeys(HttpMethod.Get), CancellationToken.None)) Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.Equal(1 + MarketplaceRedirectHandler.MaxRedirects, endless.Seen.Count);
    }

    [Theory]
    [InlineData("Trendyol")]
    [InlineData("Shopify")]
    [InlineData("Hepsiburada")]
    [InlineData("N11")]
    [InlineData("Pazarama")]
    [InlineData("PttAvm")]
    [InlineData("PttAvmRestProbe")]
    [InlineData("TrendyolEFaturam")]
    public void EveryMarketplaceClient_IsBuiltOnIt(string client)
    {
        using var provider = MarketplaceClients();
        HttpMessageHandler? handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(client);
        while (handler is DelegatingHandler outer and not MarketplaceRedirectHandler) handler = outer.InnerHandler;
        var redirects = Assert.IsType<MarketplaceRedirectHandler>(handler);
        Assert.False(Assert.IsType<SocketsHttpHandler>(redirects.InnerHandler).AllowAutoRedirect);
    }

    private static ServiceProvider MarketplaceClients()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AppDb"] = "Host=localhost;Database=unused;Username=unused;Password=unused",
            ["Security:CredentialKey"] = Convert.ToBase64String(new byte[32]),
            ["MARKETPLACEHUB_ENVIRONMENT"] = "PILOT_LOCAL",
            ["DataProtection:KeysRoot"] = Path.Combine(Path.GetTempPath(), "marketplacehub-handler-order-keys")
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddMarketplaceInfrastructure(configuration);
        return services.BuildServiceProvider();
    }

    private static HttpRequestMessage WithKeys(HttpMethod method)
    {
        var request = new HttpRequestMessage(method, "https://api.example.invalid/v1");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Authorization", "Basic dGVzdA==");
        request.Headers.TryAddWithoutValidation("appkey", "test-key");
        return request;
    }

    // Answers 302 for each listed address, 200 for any other.
    private sealed class Hops(params (string From, string To)[] redirects) : HttpMessageHandler
    {
        public List<string> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add($"{request.Method} {request.RequestUri} {string.Join(',', request.Headers.Select(header => header.Key).Order(StringComparer.Ordinal))}");
            var to = redirects.FirstOrDefault(redirect => redirect.From == request.RequestUri!.ToString()).To;
            var answer = new HttpResponseMessage(to is null ? HttpStatusCode.OK : HttpStatusCode.Redirect);
            if (to is not null) answer.Headers.Location = new Uri(to, UriKind.RelativeOrAbsolute);
            return Task.FromResult(answer);
        }
    }
}
