using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Api.Marketplace;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Api.Realtime;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Api.Settings;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class ClientNetworkAndRateLimitTests
{
    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:ffff:ffff:ffff:ffff", "2001:db8:1:2::/64")]
    public void Ipv6SendersAreCountedPerSlash64(string address, string expected)
    {
        Assert.Equal(expected, ClientNetwork.PartitionKey(IPAddress.Parse(address)));
        Assert.Equal("unknown", ClientNetwork.PartitionKey((IPAddress?)null));
    }

    [Fact]
    public void PerNetworkLimit_CountsAWhole64AsOneSender_AndLeavesWebhooksAndStaticFilesAlone()
    {
        using var limiter = RateLimitPolicies.PerNetwork(3);
        for (var index = 0; index < 3; index++)
            Assert.True(limiter.AttemptAcquire(Request("/api/v1/orders", $"2001:db8:aa:bb::{index + 1}")).IsAcquired);

        Assert.False(limiter.AttemptAcquire(Request("/api/v1/orders", "2001:db8:aa:bb::99")).IsAcquired);
        Assert.False(limiter.AttemptAcquire(Request("/hubs/operations", "2001:db8:aa:bb::5")).IsAcquired);
        Assert.True(limiter.AttemptAcquire(Request("/api/v1/orders", "2001:db8:aa:cc::1")).IsAcquired);
        Assert.True(limiter.AttemptAcquire(Request("/api/v1/hooks/11111111-1111-1111-1111-111111111111/token", "2001:db8:aa:bb::5")).IsAcquired);
        Assert.True(limiter.AttemptAcquire(Request("/assets/app.js", "2001:db8:aa:bb::5")).IsAcquired);
    }

    [Fact]
    public void StepBucket_IsPerSessionCookie_AndPerNetworkWithoutOne()
    {
        var first = Request("/api/v1/auth/mfa/setup", "203.0.113.7", cookie: "token-a");
        var second = Request("/api/v1/auth/mfa/setup", "203.0.113.7", cookie: "token-b");
        var none = Request("/api/v1/auth/mfa/setup", "203.0.113.7");

        Assert.StartsWith("step:session:", RateLimitPolicies.StepPartition(first), StringComparison.Ordinal);
        Assert.NotEqual(RateLimitPolicies.StepPartition(first), RateLimitPolicies.StepPartition(second));
        Assert.DoesNotContain("token-a", RateLimitPolicies.StepPartition(first), StringComparison.Ordinal);
        Assert.Equal("step:network:203.0.113.7", RateLimitPolicies.StepPartition(none));
    }

    [Fact]
    public void WebhookDeliveries_AreReadAtMostThirtyTwoAtOnce()
    {
        using var limiter = WebhookRateLimits.Concurrency();
        var leases = Enumerable.Range(0, WebhookRateLimits.ConcurrentDeliveries).Select(_ => limiter.AttemptAcquire(Request("/api/v1/hooks/11111111-1111-1111-1111-111111111111/t", "198.51.100.1"))).ToList();

        Assert.All(leases, lease => Assert.True(lease.IsAcquired));
        Assert.False(limiter.AttemptAcquire(Request("/api/v1/hooks/22222222-2222-2222-2222-222222222222/t", "198.51.100.2")).IsAcquired);
        Assert.True(limiter.AttemptAcquire(Request("/api/v1/orders", "198.51.100.2")).IsAcquired);
        leases[0].Dispose();
        using var next = limiter.AttemptAcquire(Request("/api/v1/hooks/22222222-2222-2222-2222-222222222222/t", "198.51.100.2"));
        Assert.True(next.IsAcquired);
        leases.ForEach(lease => lease.Dispose());
    }

    // One marketplace address delivers for every connection: the address limit must not be the one that
    // refuses a real burst on a single connection.
    [Fact]
    public void WebhookAddressLimit_IsAboveTheConnectionLimit()
    {
        Assert.True(WebhookRateLimits.PerAddressPerMinute >= 2 * WebhookRateLimits.PerConnectionPerMinute);
        Assert.True(WebhookRateLimits.QueuedDeliveries >= 4 * WebhookRateLimits.ConcurrentDeliveries);
    }

    [Fact]
    public void ProductImageContent_HasItsOwnLimit_AndDoesNotUseUpTheGeneralOne()
    {
        using var limiter = RateLimitPolicies.PerNetwork(2, mediaPerMinute: 3);
        const string address = "203.0.113.40";
        var asset = Guid.NewGuid();
        for (var index = 0; index < 2; index++) Assert.True(limiter.AttemptAcquire(Request("/api/v1/orders", address)).IsAcquired);
        Assert.False(limiter.AttemptAcquire(Request("/api/v1/orders", address)).IsAcquired);

        Assert.True(limiter.AttemptAcquire(Request($"/api/v1/public/product-media/{asset:D}/content", address)).IsAcquired);
        Assert.True(limiter.AttemptAcquire(Request($"/api/v1/files/product-media/{asset:D}/content", address)).IsAcquired);
        Assert.True(limiter.AttemptAcquire(Request($"/api/v1/public/product-media/{asset:D}/content", address)).IsAcquired);
        Assert.False(limiter.AttemptAcquire(Request($"/api/v1/public/product-media/{asset:D}/content", address)).IsAcquired);

        Assert.True(RateLimitPolicies.IsMediaContent(Request($"/api/v1/files/product-media/{asset:D}/content", address).Request));
        Assert.False(RateLimitPolicies.IsMediaContent(Request("/api/v1/files/product-media-url", address).Request));
        Assert.False(RateLimitPolicies.IsMediaContent(Request($"/api/v1/files/product-media/{asset:D}/content", address, method: "POST").Request));
        // The public picture's typed addresses and HEAD count as picture content too; the signed-in one has no typed address.
        Assert.True(RateLimitPolicies.IsMediaContent(Request($"/api/v1/public/product-media/{asset:D}/content.jpg", address).Request));
        Assert.True(RateLimitPolicies.IsMediaContent(Request($"/api/v1/public/product-media/{asset:D}/content.png", address, method: "HEAD").Request));
        Assert.True(RateLimitPolicies.IsMediaContent(Request($"/api/v1/public/product-media/{asset:D}/content-1800.jpg", address, method: "HEAD").Request));
        Assert.False(RateLimitPolicies.IsMediaContent(Request($"/api/v1/public/product-media/{asset:D}/content-1801.jpg", address).Request));
        Assert.False(RateLimitPolicies.IsMediaContent(Request($"/api/v1/files/product-media/{asset:D}/content-1800.jpg", address).Request));
        Assert.False(RateLimitPolicies.IsMediaContent(Request($"/api/v1/public/product-media/{asset:D}/content.exe", address).Request));
        Assert.False(RateLimitPolicies.IsMediaContent(Request($"/api/v1/files/product-media/{asset:D}/content.jpg", address).Request));
    }

    private static DefaultHttpContext Request(string path, string address, string? cookie = null, string method = "GET")
    {
        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(new ConfigurationBuilder().Build()).BuildServiceProvider() };
        context.Request.Method = method;
        context.Request.Path = path;
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        if (cookie is not null) context.Request.Headers.Cookie = $"{SessionAuthMiddleware.ProductionCookieName}={cookie}";
        return context;
    }
}

public sealed class SignInThrottleTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FiveFailuresBlockOnlyTheSendingNetwork()
    {
        var clock = new Clock(Start);
        var throttle = new SignInThrottle(clock);
        var user = Guid.CreateVersion7();

        for (var attempt = 1; attempt < SignInThrottle.FailuresPerBlock; attempt++) Assert.False(throttle.RegisterFailure(user, "203.0.113.7"));
        Assert.True(throttle.RegisterFailure(user, "203.0.113.7"));

        Assert.True(throttle.IsBlocked(user, "203.0.113.7"));
        Assert.False(throttle.IsBlocked(user, "198.51.100.9"));
        Assert.False(throttle.IsBlocked(Guid.CreateVersion7(), "203.0.113.7"));
        clock.Now = Start + SignInThrottle.FirstBlock + TimeSpan.FromSeconds(1);
        Assert.False(throttle.IsBlocked(user, "203.0.113.7"));
    }

    [Fact]
    public void EachFurtherBlockLastsTwiceAsLong_UpToADay()
    {
        Assert.Equal(TimeSpan.FromMinutes(15), SignInThrottle.BlockLength(1));
        Assert.Equal(TimeSpan.FromMinutes(30), SignInThrottle.BlockLength(2));
        Assert.Equal(TimeSpan.FromMinutes(60), SignInThrottle.BlockLength(3));
        Assert.Equal(TimeSpan.FromHours(24), SignInThrottle.BlockLength(12));

        var clock = new Clock(Start);
        var throttle = new SignInThrottle(clock);
        var user = Guid.CreateVersion7();
        for (var attempt = 0; attempt < SignInThrottle.FailuresPerBlock; attempt++) throttle.RegisterFailure(user, "net");
        clock.Now += SignInThrottle.FirstBlock + TimeSpan.FromSeconds(1);
        for (var attempt = 0; attempt < SignInThrottle.FailuresPerBlock; attempt++) throttle.RegisterFailure(user, "net");
        clock.Now += SignInThrottle.FirstBlock + TimeSpan.FromSeconds(1);
        Assert.True(throttle.IsBlocked(user, "net"));
    }

    [Fact]
    public void ASuccessClearsTheNetworksCount()
    {
        var throttle = new SignInThrottle(new Clock(Start));
        var user = Guid.CreateVersion7();
        for (var attempt = 1; attempt < SignInThrottle.FailuresPerBlock; attempt++) throttle.RegisterFailure(user, "net");

        throttle.RegisterSuccess(user, "net");

        Assert.False(throttle.RegisterFailure(user, "net"));
        Assert.False(throttle.IsBlocked(user, "net"));
    }

    // Failures spread over many networks put the account "under attack": networks that failed are refused,
    // but the owner's trusted network and a network that never failed still get in.
    [Fact]
    public void AnAccountUnderAttack_RefusesOnlyNetworksThatFailed()
    {
        var clock = new Clock(Start);
        var throttle = new SignInThrottle(clock);
        var user = Guid.CreateVersion7();
        throttle.RegisterSuccess(user, "198.51.100.10");
        for (var failure = 0; failure < SignInThrottle.AccountFailuresPerWindow; failure++) throttle.RegisterFailure(user, $"203.0.113.{failure / 2}");

        Assert.True(throttle.IsAccountUnderAttack(user));
        Assert.False(throttle.IsAccountUnderAttack(Guid.CreateVersion7()));
        Assert.True(throttle.RefusesWhileUnderAttack(user, "203.0.113.0"));
        Assert.False(throttle.IsBlocked(user, "203.0.113.0"));
        Assert.False(throttle.RefusesWhileUnderAttack(user, "198.51.100.10"));
        Assert.False(throttle.RefusesWhileUnderAttack(user, "192.0.2.50"));
        throttle.RegisterFailure(user, "198.51.100.10");
        Assert.False(throttle.RefusesWhileUnderAttack(user, "198.51.100.10"));

        clock.Now += SignInThrottle.AccountWindow;
        Assert.False(throttle.IsAccountUnderAttack(user));
    }

    // The administrator's "Kilidi Aç": the running blocks end, and an attacker's next one is still twice the last.
    [Fact]
    public void ALiftedBlockKeepsWhatWasCounted_AndAnAttackLetsTheOwnersNetworkTryAgain()
    {
        var throttle = new SignInThrottle(new Clock(Start));
        var (user, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        foreach (var account in new[] { user, other })
            for (var attempt = 0; attempt < SignInThrottle.FailuresPerBlock; attempt++) throttle.RegisterFailure(account, "203.0.113.7");
        Assert.Equal(SignInThrottle.FirstBlock, throttle.Of(user)!.Until - throttle.Of(user)!.Since);

        throttle.Clear(user);
        Assert.False(throttle.IsBlocked(user, "203.0.113.7"));
        Assert.Null(throttle.Of(user));
        Assert.True(throttle.IsBlocked(other, "203.0.113.7"));
        for (var attempt = 0; attempt < SignInThrottle.FailuresPerBlock; attempt++) throttle.RegisterFailure(user, "203.0.113.7");
        Assert.Equal(SignInThrottle.FirstBlock * 2, throttle.Of(user)!.Until - throttle.Of(user)!.Since);

        for (var failure = 0; failure < SignInThrottle.AccountFailuresPerWindow; failure++) throttle.RegisterFailure(user, $"198.51.100.{failure}");
        Assert.True(throttle.IsAccountUnderAttack(user) && throttle.RefusesWhileUnderAttack(user, "198.51.100.3"));
        throttle.Clear(user);
        Assert.False(throttle.IsAccountUnderAttack(user));
        Assert.True(throttle.HasFailedRecently(user, "198.51.100.3"));

        // One short of an attack: the owner's next slip does not hold them back with nothing shown.
        for (var failure = 1; failure < SignInThrottle.AccountFailuresPerWindow; failure++) throttle.RegisterFailure(user, $"198.51.100.{failure}");
        throttle.Clear(user);
        throttle.RegisterFailure(user, "198.51.100.3");
        Assert.False(throttle.IsAccountUnderAttack(user));
    }

    [Fact]
    public void AnIPv6SenderThatFailedIsRememberedForItsWhole48()
    {
        var throttle = new SignInThrottle(new Clock(Start));
        var user = Guid.CreateVersion7();
        var first = ClientNetwork.PartitionKey(System.Net.IPAddress.Parse("2001:db8:1:1::5"));
        var sibling = ClientNetwork.PartitionKey(System.Net.IPAddress.Parse("2001:db8:1:2::9"));
        var other = ClientNetwork.PartitionKey(System.Net.IPAddress.Parse("2001:db8:2:1::9"));

        throttle.RegisterFailure(user, first);

        Assert.Equal("2001:db8:1::/48", ClientNetwork.WideGroup(first));
        Assert.Equal("203.0.113.7", ClientNetwork.WideGroup("203.0.113.7"));
        Assert.True(throttle.HasFailedRecently(user, sibling));
        Assert.False(throttle.HasFailedRecently(user, other));
    }

    [Fact]
    public void TrustLastsThirtyDays()
    {
        var clock = new Clock(Start);
        var throttle = new SignInThrottle(clock);
        var user = Guid.CreateVersion7();
        throttle.RegisterSuccess(user, "198.51.100.10");

        Assert.True(throttle.IsTrusted(user, "198.51.100.10"));
        Assert.False(throttle.IsTrusted(user, "198.51.100.11"));
        clock.Now += SignInThrottle.TrustFor;
        Assert.False(throttle.IsTrusted(user, "198.51.100.10"));
    }

    internal sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

public sealed class PasswordPolicyTests
{
    [Theory]
    [InlineData("Password123456!")]
    [InlineData("MarketplaceHub1!")]
    [InlineData("P@ssw0rd123456789!")]
    [InlineData("Galatasaray1905!!")]
    [InlineData("Fenerbahçe19071907")]
    [InlineData("Ravencia2026Ravencia")]
    [InlineData("TrendyolHepsiburada1!")]
    [InlineData("aaaaaaaaaaaaaaaaaa")]
    [InlineData("123456789012345")]
    [InlineData("Qwertyuiopasdfgh1!")]
    [InlineData("abcdefghijklmnop")]
    [InlineData("Short1!")]
    public void CommonOrDressedUpPasswordsAreRefused(string password)
    {
        Assert.False(PasswordPolicy.IsAcceptable(password));
    }

    [Theory]
    [InlineData("Kx9!mQ2#vT7$pL4@")]
    [InlineData("Mavi-Bulut 47 Kalem Defter!")]
    [InlineData("tren-raf-limon-9341-Kase")]
    public void LongUnusualPasswordsAreAccepted(string password)
    {
        Assert.True(PasswordPolicy.IsAcceptable(password));
    }

    [Fact]
    public void ThePersonsOwnNameOrEmailIsRefused()
    {
        Assert.False(PasswordPolicy.IsAcceptable("Kx9!Zeynepoglu#vT7", "zeynepoglu@example.com", "Ayşe Zeynepoğlu"));
        Assert.False(PasswordPolicy.IsAcceptable("Kx9!mQ2#Ayse#vT7$", "owner@example.com", "Ayşe Zeynepoğlu"));
        Assert.True(PasswordPolicy.IsAcceptable("Kx9!mQ2#vT7$pL4@", "owner@example.com", "Ayşe Zeynepoğlu"));
    }
}

public sealed class RecoveryCodeTests
{
    [Fact]
    public void NewCodesAreTwelveCrockfordSymbolsInThreeGroups()
    {
        var codes = Enumerable.Range(0, 50).Select(_ => RecoveryCodes.NewCode()).ToList();

        Assert.All(codes, code => Assert.Matches(new Regex("^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$"), code));
        Assert.Equal(codes.Count, codes.Distinct().Count());
    }

    [Fact]
    public void TypedLookAlikesReadAsDigits_AndEarlierCodesStillMatch()
    {
        var hasher = new TokenHasher(Enumerable.Repeat((byte)3, 32).ToArray());

        Assert.Equal("0123ABCD1111", RecoveryCodes.Canonical("o123-abcd-ilLI"));
        Assert.Contains(hasher.Hash("0123ABCD1111"), RecoveryCodes.Digests(hasher, "o123 abcd ilLI"));
        // A code of the earlier format (two base64url groups) is stored without dashes, upper case.
        Assert.Contains(hasher.Hash("AB_OLQ9X_Z"), RecoveryCodes.Digests(hasher, "ab_ol-q9x_z"));
    }
}

public sealed class BoundSecretTests
{
    private readonly IDataProtector purpose = new EphemeralDataProtectionProvider().CreateProtector("MarketplaceHub.PlatformCredential.v1");

    [Fact]
    public void ABoundSecretOnlyOpensForItsOwnTenantAndConnection()
    {
        var tenant = Guid.CreateVersion7(); var connection = Guid.CreateVersion7();
        var stored = BoundSecret.ProtectForConnection(purpose, tenant, connection, "{\"apiKey\":\"k\"}");

        Assert.StartsWith(BoundSecret.Prefix, stored, StringComparison.Ordinal);
        Assert.Equal("{\"apiKey\":\"k\"}", BoundSecret.UnprotectForConnection(purpose, tenant, connection, stored));
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => BoundSecret.UnprotectForConnection(purpose, tenant, Guid.CreateVersion7(), stored));
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => BoundSecret.UnprotectForConnection(purpose, Guid.CreateVersion7(), connection, stored));
    }

    [Fact]
    public void SecretsStoredBeforeBindingStillOpen()
    {
        var legacy = purpose.Protect("old");

        Assert.False(BoundSecret.IsBound(legacy));
        var before = Guid.CreateVersion7(new DateTimeOffset(2026, 8, 20, 9, 0, 0, TimeSpan.Zero));
        Assert.Equal("old", BoundSecret.UnprotectForConnection(purpose, Guid.CreateVersion7(), before, legacy));
    }

    [Fact]
    public void AnUnboundSecretOnAConnectionMadeSinceBindingWasCopiedThereAndStaysShut()
    {
        var made = Guid.CreateVersion7(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() => BoundSecret.UnprotectForConnection(purpose, Guid.CreateVersion7(), made, purpose.Protect("copied")));
    }
}

public sealed class CorrelationIdTests
{
    [Theory]
    [InlineData("4f8560a62b1748fd", true)]
    [InlineData("operation-4f8560a6-2b17-48fd-a3b2-66ae6fac6988", true)]
    [InlineData("a b", false)]
    [InlineData("line\nbreak", false)]
    [InlineData("<script>", false)]
    [InlineData("", false)]
    public void OnlyShortPlainTokensAreKept(string value, bool kept)
    {
        Assert.Equal(kept, CorrelationId.IsAcceptable(value));
        Assert.Equal(kept, CorrelationId.FromRequest(value) == value);
    }

    [Fact]
    public void ALongValueIsReplaced()
    {
        Assert.NotEqual(new string('a', 65), CorrelationId.FromRequest(new string('a', 65)));
    }
}

public sealed class IdempotencyKeyTests
{
    [Fact]
    public void KeysAreStoredPerUser()
    {
        var first = Guid.CreateVersion7(); var second = Guid.CreateVersion7();

        Assert.NotEqual(IdempotencyRequestDigest.StoredKey(first, "k"), IdempotencyRequestDigest.StoredKey(second, "k"));
        Assert.True(IdempotencyRequestDigest.StoredKey(first, new string('k', 256)).Length <= 256);
    }

    [Fact]
    public void TheRequestDigestNeedsTheServerKey()
    {
        var request = "POST\n/api/v1/invoices/1/cancellation-jobs\n\n{\"password\":\"guess\"}"u8.ToArray();
        var one = new TokenHasher(Enumerable.Repeat((byte)1, 32).ToArray()).HashBytes(IdempotencyRequestDigest.Prefix(request));
        var two = new TokenHasher(Enumerable.Repeat((byte)2, 32).ToArray()).HashBytes(IdempotencyRequestDigest.Prefix(request));

        Assert.NotEqual(one, two);
        Assert.NotEqual(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(request)), one);
    }

    [Theory]
    [InlineData("POST", "/api/v1/connections/11111111-1111-1111-1111-111111111111/instant-notifications", true)]
    [InlineData("POST", "/api/v1/connections/11111111-1111-1111-1111-111111111111/test-jobs", false)]
    [InlineData("POST", "/api/v1/settings/users", true)]
    [InlineData("POST", "/api/v1/settings/users/11111111-1111-1111-1111-111111111111/password-reset", true)]
    [InlineData("POST", "/api/v1/settings/users/11111111-1111-1111-1111-111111111111/mfa-reset", false)]
    public void SecretAnswersAreNotKeptForReplay(string method, string path, bool secret)
    {
        Assert.Equal(secret, SecretResponseRoutes.Matches(method, path));
    }
}

public sealed class HubSessionTests
{
    [Fact]
    public async Task AConnectionFromAnotherSiteIsAborted_APanelOneGoesOn()
    {
        var filter = new HubOriginFilter();
        var foreign = new FakeCaller("foreign", "https://evil.example", Guid.CreateVersion7());
        var own = new FakeCaller("own", "https://panel.example", Guid.CreateVersion7());
        var nextCalls = 0;

        await filter.OnConnectedAsync(new HubLifetimeContext(foreign, new ServiceCollection().BuildServiceProvider(), new OperationsHub(new OperationsHubConnections())), _ => { nextCalls++; return Task.CompletedTask; });
        await filter.OnConnectedAsync(new HubLifetimeContext(own, new ServiceCollection().BuildServiceProvider(), new OperationsHub(new OperationsHubConnections())), _ => { nextCalls++; return Task.CompletedTask; });

        Assert.True(foreign.Aborted);
        Assert.False(own.Aborted);
        Assert.Equal(1, nextCalls);
    }

    private sealed class FakeCaller(string id, string? origin = null, Guid? sessionId = null) : HubCallerContext
    {
        private readonly DefaultHttpContext http = CreateHttp(origin);
        public bool Aborted { get; private set; }
        public override string ConnectionId => id;
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => sessionId is { } session ? new ClaimsPrincipal(new ClaimsIdentity([new Claim("session_id", session.ToString())], "test")) : null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features => http.Features;
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() => Aborted = true;

        private static DefaultHttpContext CreateHttp(string? origin)
        {
            var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(new ConfigurationBuilder().Build()).BuildServiceProvider() };
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("panel.example");
            if (origin is not null) context.Request.Headers.Origin = origin;
            context.Features.Set<Microsoft.AspNetCore.Http.Connections.Features.IHttpContextFeature>(new HttpContextFeature { HttpContext = context });
            return context;
        }
    }

    private sealed class HttpContextFeature : Microsoft.AspNetCore.Http.Connections.Features.IHttpContextFeature
    {
        public HttpContext? HttpContext { get; set; }
    }
}

public sealed class SettingsSaveConflictTests
{
    [Fact]
    public void AConcurrentFirstSaveIsRecognisedAsAConflict()
    {
        var unique = new Microsoft.EntityFrameworkCore.DbUpdateException("save failed", new Npgsql.PostgresException("duplicate key", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.UniqueViolation));
        var other = new Microsoft.EntityFrameworkCore.DbUpdateException("save failed", new Npgsql.PostgresException("not null", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.NotNullViolation));

        Assert.True(SettingsEndpoints.IsUniqueViolation(unique));
        Assert.False(SettingsEndpoints.IsUniqueViolation(other));
    }
}

public sealed class ShippingLabelSettingsSchemaTests
{
    [Fact]
    public void UnknownFieldsAreDropped_AndValuesKeptInTheirRanges()
    {
        using var document = JsonDocument.Parse("""
            {"senderName":"Ravencia","stickerWidthMm":9000,"sectionGapMm":-3,"a4LabelsPerPage":3,"defaultFormat":"poster","showA4Button":false,
             "injected":"<script>","layout":{"a4":[{"kind":"address","fields":["address","address","password"],"align":"middle","inline":true,"position":{"x":500,"y":-1,"width":1,"height":50},"extra":1},"sender",{"kind":"orderInfo","inline":"yes","captionStyle":"beside","fieldsPerRow":2,"boxed":true,"uppercase":"yes","fitText":false,"barcodeText":"no","position":{"x":-80,"y":500}},{"kind":"sender","captionStyle":"sideways","fieldsPerRow":7},7],"other":[]}}
            """);

        var normalized = ShippingLabelSettingsSchema.Normalize(document.RootElement);

        Assert.Null(normalized["injected"]);
        Assert.Equal(300, normalized["stickerWidthMm"]!.GetValue<double>());
        Assert.Equal(0, normalized["sectionGapMm"]!.GetValue<double>());
        Assert.Equal(1, normalized["a4LabelsPerPage"]!.GetValue<int>());
        Assert.Equal("a4", normalized["defaultFormat"]!.GetValue<string>());
        Assert.False(normalized["showA4Button"]!.GetValue<bool>());
        var blocks = normalized["layout"]!["a4"]!.AsArray();
        Assert.Equal(4, blocks.Count);
        // The layout options: kept when valid and set, dropped otherwise; a turned block's box may start off the paper.
        Assert.Equal("beside", blocks[2]!["captionStyle"]!.GetValue<string>());
        Assert.Equal(2, blocks[2]!["fieldsPerRow"]!.GetValue<int>());
        Assert.True(blocks[2]!["boxed"]!.GetValue<bool>());
        Assert.Null(blocks[2]!["uppercase"]);
        Assert.False(blocks[2]!["fitText"]!.GetValue<bool>());
        Assert.Null(blocks[2]!["barcodeText"]);
        Assert.Equal(-50, blocks[2]!["position"]!["x"]!.GetValue<double>());
        // A short block may stand lower than 92 percent of the height, as the panel's designer lets it (shipping-label.ts).
        Assert.Equal(95, blocks[2]!["position"]!["y"]!.GetValue<double>());
        Assert.Null(blocks[3]!["captionStyle"]);
        Assert.Null(blocks[3]!["fieldsPerRow"]);
        Assert.Equal("left", blocks[0]!["align"]!.GetValue<string>());
        // Tek Satır is kept only as a real true.
        Assert.True(blocks[0]!["inline"]!.GetValue<bool>());
        Assert.Null(blocks[2]!["inline"]);
        Assert.Equal(["address"], blocks[0]!["fields"]!.AsArray().Select(field => field!.GetValue<string>()));
        Assert.Equal(92, blocks[0]!["position"]!["x"]!.GetValue<double>());
        Assert.Null(blocks[0]!["extra"]);
        Assert.Equal("sender", blocks[1]!.GetValue<string>());
        Assert.Null(normalized["layout"]!["other"]);
    }
}

public sealed class FileAndNetworkBoundaryTests
{
    [Fact]
    public async Task AStoredPathThatClimbsIntoAnotherTenantIsRefused_EvenWithTheRightPrefix()
    {
        var root = Path.Combine(Path.GetTempPath(), "marketplacehub-file-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var storage = new PrivateFileStorage(root);
            var mine = Guid.CreateVersion7(); var other = Guid.CreateVersion7();
            var stored = await storage.SaveAsync(other, "a.pdf", "application/pdf", new MemoryStream([1, 2, 3]), 1024, CancellationToken.None);

            await Assert.ThrowsAsync<PrivateFileBoundaryException>(() => storage.OpenReadAsync(mine, $"{mine:N}/../{stored}", CancellationToken.None));
            await Assert.ThrowsAsync<PrivateFileBoundaryException>(() => storage.DeleteAsync(mine, $"{mine:N}/../{stored}", CancellationToken.None));
            await using (var opened = await storage.OpenReadAsync(other, stored, CancellationToken.None)) Assert.Equal(3, opened.Length);
            Assert.True(await storage.DeleteAsync(other, stored, CancellationToken.None));
            Assert.False(await storage.DeleteAsync(other, stored, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("64:ff9b::a00:1")]          // NAT64 of 10.0.0.1
    [InlineData("64:ff9b::a9fe:a9fe")]      // NAT64 of 169.254.169.254
    [InlineData("64:ff9b:1::7f00:1")]       // local-use NAT64 of 127.0.0.1
    [InlineData("2002:c0a8:0101::1")]       // 6to4 of 192.168.1.1
    [InlineData("::a00:1")]                 // IPv4-compatible 10.0.0.1
    [InlineData("::ffff:0:a00:1")]          // IPv4-translated 10.0.0.1
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2")] // Teredo
    [InlineData("100::1")]                  // discard-only
    [InlineData("2001:db8::1")]
    [InlineData("3fff::1")]
    [InlineData("ff02::1")]
    [InlineData("::")]
    public void EmbeddedAndNonGlobalIpv6AddressesAreRefused(string address)
    {
        Assert.False(PublicNetwork.IsPublic(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("64:ff9b::808:808")]        // NAT64 of 8.8.8.8
    [InlineData("2002:808:808::1")]         // 6to4 of 8.8.8.8
    [InlineData("2a00:1450:4001:80b::200e")]
    public void EmbeddedPublicAndGlobalAddressesAreAllowed(string address)
    {
        Assert.True(PublicNetwork.IsPublic(IPAddress.Parse(address)));
    }

    [Fact]
    public void TheMediaClientIgnoresEnvironmentProxies()
    {
        using var handler = PublicNetwork.Handler();
        Assert.False(handler.UseProxy);
    }
}

public sealed class BreakGlassPasswordTests
{
    [Fact]
    public void TemporaryPasswordsMeetThePasswordRules()
    {
        var passwords = Enumerable.Range(0, 30).Select(_ => MarketplaceHub.Infrastructure.Identity.OneTimePassword.New()).ToList();

        Assert.All(passwords, password =>
        {
            Assert.Equal(24, password.Length);
            Assert.Contains(password, char.IsUpper);
            Assert.Contains(password, char.IsLower);
            Assert.Contains(password, char.IsDigit);
            Assert.Contains(password, character => !char.IsLetterOrDigit(character));
        });
        Assert.Equal(passwords.Count, passwords.Distinct().Count());
    }

    [Fact]
    public void TheManualSetupKeyIsGroupedBase32()
    {
        var key = AuthEndpoints.GroupedKey(AuthEndpoints.Base32(Enumerable.Range(1, 20).Select(value => (byte)value).ToArray()));

        Assert.Matches(new Regex("^([A-Z2-7]{4} )+[A-Z2-7]{1,4}$"), key);
        Assert.Equal(32, key.Replace(" ", "", StringComparison.Ordinal).Length);
    }
}
