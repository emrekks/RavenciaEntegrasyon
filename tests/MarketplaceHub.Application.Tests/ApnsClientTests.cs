using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Push;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The request APNs gets, its signed token, and what each of its answers means. No network: FakeApns stands in for Apple.
public sealed class ApnsClientTests : IDisposable
{
    private const string DeviceToken = "00fc13adff785122b4ad28809a3420982341241421348097878e577c991de8f0";
    private static readonly DateTimeOffset Start = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);
    private readonly ApnsTestKey key = new();
    private readonly FakeApns apns = new();
    private readonly PushClock clock = new(Start);

    public void Dispose()
    {
        key.Dispose();
        apns.Dispose();
    }

    [Fact]
    public async Task TheRequestIsWhatAppleAsksFor()
    {
        using var client = Client();
        var message = Message();

        Assert.Equal(new ApnsResult(ApnsOutcome.Sent, null, null), await client.SendAsync(message, CancellationToken.None));

        var call = Assert.Single(apns.Calls);
        Assert.Equal((HttpMethod.Post, $"https://api.push.apple.com/3/device/{DeviceToken}"), (call.Method, call.Address.AbsoluteUri));
        Assert.Equal((HttpVersion.Version20, HttpVersionPolicy.RequestVersionExact), (call.Version, call.VersionPolicy));
        Assert.Equal(("alert", "10", "com.ravencia.panel"), (call.Headers["apns-push-type"], call.Headers["apns-priority"], call.Headers["apns-topic"]));
        var id = message.DeliveryId.ToString("D");
        Assert.Equal((id, id), (call.Headers["apns-id"], call.Headers["apns-collapse-id"]));
        Assert.Equal(Start.AddHours(24).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), call.Headers["apns-expiration"]);
        Assert.StartsWith("bearer ", call.Headers["authorization"], StringComparison.Ordinal);
        Assert.Equal($$$"""{"aps":{"alert":{"body":"Trendyol Ravencia: 3 Yeni Sipariş"},"badge":7,"sound":"default","thread-id":"NEW_ORDERS"},"href":"/orders?status=NEW","notificationId":"{{{message.NotificationId:D}}}"}""", call.Body);
    }

    [Fact]
    public async Task ASandboxDeviceGoesToTheSandboxHost()
    {
        using var client = Client();
        await client.SendAsync(Message() with { Environment = "SANDBOX" }, CancellationToken.None);
        Assert.Equal("api.sandbox.push.apple.com", Assert.Single(apns.Calls).Address.Host);
    }

    [Fact]
    public async Task TheLongestTextStaysUnderApplesLimit()
    {
        using var client = Client();
        var body = PushText.Body("CANCELLED_ORDERS", "HEPSIBURADA", new string('Ş', 160), "x", new(50, true));
        await client.SendAsync(Message() with { Body = body, Href = "/" + new string('ş', 499) }, CancellationToken.None);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(Assert.Single(apns.Calls).Body), 1, 4096);
    }

    [Fact]
    public async Task TheTokenIsSignedWithTheKey()
    {
        using var client = Client();
        await client.SendAsync(Message(), CancellationToken.None);

        var token = Assert.Single(apns.Calls).Bearer;
        var parts = token.Split('.');
        Assert.True(key.Verifies(token));
        Assert.Equal(64, System.Buffers.Text.Base64Url.DecodeFromChars(parts[2]).Length);
        Assert.Equal("""{"alg":"ES256","kid":"ABC123DEFG"}""", Decode(parts[0]));
        Assert.Equal($$"""{"iss":"DEF123GHIJ","iat":{{Start.ToUnixTimeSeconds()}}}""", Decode(parts[1]));
    }

    [Fact]
    public async Task OneTokenServesFortyFiveMinutes()
    {
        using var client = Client();
        for (var index = 0; index < 100; index++)
        {
            await client.SendAsync(Message(), CancellationToken.None);
            clock.Now += TimeSpan.FromSeconds(26);
        }
        Assert.Single(apns.Calls.Select(call => call.Bearer).Distinct());

        clock.Now = Start.AddMinutes(45);
        await client.SendAsync(Message(), CancellationToken.None);
        Assert.Equal(2, apns.Calls.Select(call => call.Bearer).Distinct().Count());
    }

    [Theory]
    [InlineData(400, "BadDeviceToken", ApnsOutcome.DeviceGone)]
    [InlineData(400, "DeviceTokenNotForTopic", ApnsOutcome.DeviceGone)]
    [InlineData(400, "BadTopic", ApnsOutcome.Rejected)]
    [InlineData(404, "BadPath", ApnsOutcome.Rejected)]
    [InlineData(405, "MethodNotAllowed", ApnsOutcome.Rejected)]
    [InlineData(413, "PayloadTooLarge", ApnsOutcome.Rejected)]
    [InlineData(403, "InvalidProviderToken", ApnsOutcome.ProviderProblem)]
    [InlineData(403, "Forbidden", ApnsOutcome.ProviderProblem)]
    [InlineData(403, "BadEnvironmentKeyIdInToken", ApnsOutcome.ProviderProblem)]
    [InlineData(429, "TooManyProviderTokenUpdates", ApnsOutcome.ProviderProblem)]
    [InlineData(429, "TooManyRequests", ApnsOutcome.Retry)]
    [InlineData(500, "InternalServerError", ApnsOutcome.Retry)]
    [InlineData(503, "ServiceUnavailable", ApnsOutcome.Retry)]
    [InlineData(503, "Shutdown", ApnsOutcome.Retry)]
    public async Task EachAnswerHasItsOutcome(int status, string reason, ApnsOutcome outcome)
    {
        using var client = Client();
        apns.Always(status, reason);
        Assert.Equal(new ApnsResult(outcome, reason, null), await client.SendAsync(Message(), CancellationToken.None));
        Assert.Single(apns.Calls);
    }

    [Theory]
    [InlineData("Unregistered")]
    [InlineData("ExpiredToken")]
    public async Task AGoneDeviceSaysSinceWhen(string reason)
    {
        using var client = Client();
        apns.Always(410, reason, Start.AddDays(-1));
        Assert.Equal(new ApnsResult(ApnsOutcome.DeviceGone, reason, Start.AddDays(-1)), await client.SendAsync(Message(), CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>")]
    [InlineData("[]")]
    [InlineData("""{"reason":"two words, not a code"}""")]
    public async Task AnAnswerWithoutAReasonIsNamedByItsStatus(string body)
    {
        using var client = Client();
        apns.Answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent(body) });
        Assert.Equal(new ApnsResult(ApnsOutcome.Retry, "HTTP_502", null), await client.SendAsync(Message(), CancellationToken.None));
    }

    [Fact]
    public async Task AnExpiredTokenIsRenewedOnceWhenItIsOldEnough()
    {
        using var client = Client();
        await client.SendAsync(Message(), CancellationToken.None);
        var first = apns.Calls[0].Bearer;
        apns.Answer = (call, _) => Task.FromResult(call.Bearer == first ? FakeApns.Reply(403, "ExpiredProviderToken") : FakeApns.Reply(200));

        clock.Now = Start.AddMinutes(20);
        Assert.Equal(ApnsOutcome.ProviderProblem, (await client.SendAsync(Message(), CancellationToken.None)).Outcome);
        Assert.Equal(2, apns.Calls.Count);

        clock.Now = Start.AddMinutes(21);
        Assert.Equal(ApnsOutcome.Sent, (await client.SendAsync(Message(), CancellationToken.None)).Outcome);
        Assert.Equal(4, apns.Calls.Count);
        Assert.True(key.Verifies(apns.Calls[3].Bearer));

        apns.Always(403, "ExpiredProviderToken");
        clock.Now = Start.AddMinutes(43);
        Assert.Equal(ApnsOutcome.ProviderProblem, (await client.SendAsync(Message(), CancellationToken.None)).Outcome);
        Assert.Equal(6, apns.Calls.Count);
    }

    [Fact]
    public async Task ANetworkFailureAndATimeoutAreRetriedAndNameNoToken()
    {
        using var client = new ApnsClient(Tokens(), "com.ravencia.panel", clock, apns) { RequestTimeout = TimeSpan.FromMilliseconds(50) };
        apns.Answer = (call, _) => throw new HttpRequestException($"failed: {call.Address} {call.Bearer}");
        Assert.Equal(new ApnsResult(ApnsOutcome.Retry, ApnsClient.NetworkReason, null), await client.SendAsync(Message(), CancellationToken.None));
        apns.Answer = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return FakeApns.Reply(200); };
        Assert.Equal(new ApnsResult(ApnsOutcome.Retry, ApnsClient.TimeoutReason, null), await client.SendAsync(Message(), CancellationToken.None));
    }

    [Fact]
    public async Task AStoppingWorkerIsNotATimeout()
    {
        using var client = Client();
        using var stopping = new CancellationTokenSource();
        apns.Answer = async (_, ct) => { await stopping.CancelAsync(); ct.ThrowIfCancellationRequested(); return FakeApns.Reply(200); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(Message(), stopping.Token));
    }

    [Fact]
    public void AnUnusableKeyIsNotConfiguredAndDoesNotThrow()
    {
        using var p384 = new ApnsTestKey(ECCurve.NamedCurves.nistP384);
        Assert.True(Tokens().IsConfigured);
        foreach (var pem in new[] { "", "not-configured", "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----", key.PublicPem, p384.Pem })
            Assert.False(new ApnsTokenSource("ABC123DEFG", "DEF123GHIJ", pem, clock).IsConfigured);
        Assert.False(new ApnsTokenSource("SHORT", "DEF123GHIJ", key.Pem, clock).IsConfigured);
        Assert.False(new ApnsTokenSource("ABC123DEFG", "", key.Pem, clock).IsConfigured);
    }

    [Theory]
    [InlineData(null, "com.ravencia.panel")]
    [InlineData("com.example.app", "com.example.app")]
    public void TheTopicIsPlainConfiguration(string? configured, string expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Push:Apns:Topic"] = configured }.Where(x => x.Value is not null)).Build();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddPushSender(configuration).BuildServiceProvider();
        Assert.NotNull(services.GetRequiredService<ApnsClients>());
        Assert.Equal(expected, services.GetRequiredService<IOptions<ApnsOptions>>().Value.Topic);
    }

    // The worker's Program registers the push loop's services with these calls.
    [Fact]
    public void TheWorkersRegistrationBuildsTheSender()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Testing" });
        var root = Path.Combine(Path.GetTempPath(), "marketplacehub-push-di", Guid.NewGuid().ToString("N"));
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AppDb"] = "Host=127.0.0.1;Port=1;Database=unreachable;Username=none;Password=none;Timeout=1",
            ["Security:CredentialKey"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
            ["MARKETPLACEHUB_ENVIRONMENT"] = "PILOT_LOCAL",
            ["Storage:Root"] = Path.Combine(root, "files"),
            ["DataProtection:KeysRoot"] = Path.Combine(root, "keys")
        });
        builder.Services.AddMarketplaceInfrastructure(builder.Configuration);
        builder.Services.AddLeaseControlDatabase(builder.Configuration);
        builder.Services.AddPushSender(builder.Configuration);
        builder.Services.RemoveAll<TenantFilterShadow>();
        builder.Services.AddSingleton(TenantFilterShadowTestSupport.Shared);
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }));
        using var host = builder.Build();
        using var first = host.Services.CreateScope();
        using var second = host.Services.CreateScope();
        Assert.NotSame(first.ServiceProvider.GetRequiredService<PushSender>(), second.ServiceProvider.GetRequiredService<PushSender>());
        Assert.Same(first.ServiceProvider.GetRequiredService<ApnsClients>(), second.ServiceProvider.GetRequiredService<ApnsClients>());
    }

    // The request's path is the device token, so the real handler must take part in no trace.
    [Fact]
    public void TheRealHandlerStartsNoActivity()
    {
        using var handler = Assert.IsType<SocketsHttpHandler>(ApnsClient.NewHandler());
        Assert.Null(handler.ActivityHeadersPropagator);
        Assert.False(handler.AllowAutoRedirect);
    }

    private ApnsTokenSource Tokens() => new("ABC123DEFG", "DEF123GHIJ", key.Pem, clock);

    private ApnsClient Client() => new(Tokens(), "com.ravencia.panel", clock, apns);

    private static ApnsMessage Message() =>
        new(DeviceToken, "PRODUCTION", Guid.NewGuid(), "Trendyol Ravencia: 3 Yeni Sipariş", "/orders?status=NEW", "NEW_ORDERS", 7, Guid.NewGuid());

    private static string Decode(string part) => JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(part)).RootElement.GetRawText();
}
