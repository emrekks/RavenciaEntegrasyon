using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class InstantNotificationPolicyTests
{
    [Theory]
    [InlineData("https://panel.ravencia.com/", "https://panel.ravencia.com")]
    [InlineData("http://panel.ravencia.com", null)]
    [InlineData("https://trendyol-panel.example.com", null)]
    [InlineData("https://dolap.example.com", null)]
    [InlineData("https://localhost:5001", null)]
    [InlineData("", null)]
    public void ReceivingAddressMustBeHttpsAndAvoidWordsTrendyolRejects(string configured, string? expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Marketplace:PublicBaseUrl"] = configured }).Build();
        var service = new InstantNotificationService(null!, null!, new TokenHasher(new byte[32]), new EphemeralDataProtectionProvider(), configuration, TimeProvider.System, NullLogger<InstantNotificationService>.Instance);

        Assert.Equal(expected, service.PublicBaseUrl());
    }

    [Fact]
    public void WebhookStatusCacheKeepsAnAnswerPerTenantAndConnectionUntilAChange()
    {
        var cache = new WebhookStatusCache(new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 }));
        var connectionId = Guid.CreateVersion7();
        var subscriptionId = Guid.CreateVersion7();
        var key = new WebhookStatusCache.Key(Guid.CreateVersion7(), connectionId, 3, subscriptionId, "remote-1");
        IReadOnlyList<RemoteWebhook> listed = [new RemoteWebhook("remote-1", "https://panel.ravencia.com/api/v1/hooks/x/y", "ACTIVE", "ravencia-1")];

        cache.Set(key, cache.CurrentGeneration, listed);
        Assert.True(cache.TryGet(key, out var kept));
        Assert.Same(listed, kept);
        // Another tenant, a new connection version (credentials changed) or another registration never sees it.
        Assert.False(cache.TryGet(key with { TenantId = Guid.CreateVersion7() }, out _));
        Assert.False(cache.TryGet(key with { ConnectionVersion = 4 }, out _));
        Assert.False(cache.TryGet(key with { ExternalSubscriptionId = "remote-2" }, out _));

        // A change at the marketplace clears it.
        cache.InvalidateAll();
        Assert.False(cache.TryGet(key, out _));

        // An answer read while a change ran is not kept.
        var generation = cache.CurrentGeneration;
        cache.InvalidateAll();
        cache.Set(key, generation, listed);
        Assert.False(cache.TryGet(key, out _));
    }

    [Fact]
    public void HepsiburadaDefinitionIsPreparedWhenItsVersion7IdWasMade()
    {
        var made = DateTimeOffset.Parse("2026-10-22T18:12:16.824Z");

        Assert.Equal(made, InstantNotificationService.PreparedAt(Guid.CreateVersion7(made)));
        Assert.Equal(DateTimeOffset.Parse("2026-10-22T18:12:16.784Z"), InstantNotificationService.PreparedAt(Guid.Parse("01a164d0-5310-7b34-b7c6-ca8c607ba86c")));
    }

    [Fact]
    public void ShopifyRegistrationIsActiveOnlyWhileEveryTopicIsListed()
    {
        RemoteWebhook Listed(string id) => new(id, "https://panel.ravencia.com/api/v1/hooks/x/y", "ACTIVE", null);

        Assert.Equal("ACTIVE", InstantNotificationService.RemoteState("11,12", [Listed("11"), Listed("12"), Listed("99")]));
        Assert.Equal("PASSIVE", InstantNotificationService.RemoteState("11,12", [Listed("12")]));
        Assert.Equal("MISSING", InstantNotificationService.RemoteState("11,12", [Listed("99")]));
        Assert.Equal("ACTIVE", InstantNotificationService.RemoteState("remote-webhook-1", [Listed("remote-webhook-1")]));
    }

    [Theory]
    [InlineData("ACTIVE", false, true, "WAITING")]
    [InlineData("ACTIVE", false, false, "WAITING")]
    [InlineData("ACTIVE", true, true, "ACTIVE")]
    [InlineData("ACTIVE", true, false, "QUIET")]
    [InlineData("PASSIVE", true, true, "PASSIVE")]
    [InlineData("MISSING", false, true, "MISSING")]
    public void RegisteredWebhookIsOpenOnlyOnceNotificationsCome(string remote, bool received, bool healthy, string expected)
    {
        DateTimeOffset? lastReceivedAt = received ? DateTimeOffset.Parse("2026-11-05T10:00:00Z") : null;
        Assert.Equal(expected, InstantNotificationService.RegisteredState(remote, lastReceivedAt, healthy));
    }

    // The screen titles a note by its code: only Hepsiburada's, registered by hand, is no warning.
    [Fact]
    public void AWebhookNoteCarriesWhatHappened()
    {
        Assert.Null(InstantNotificationTexts.NoticeCode(true, null));
        Assert.Equal(WebhookNoticeCodes.ByHand, InstantNotificationTexts.NoticeCode(false, InstantNotificationService.HepsiburadaPauseNote));
        foreach (var platform in new[] { "Trendyol", "Shopify" })
            foreach (var closed in new[] { InstantNotificationTexts.ServerSwitch, InstantNotificationTexts.ConnectionSwitch })
            {
                Assert.Equal(WebhookNoticeCodes.NotClosed, InstantNotificationTexts.NoticeCode(false, InstantNotificationTexts.NotPaused(platform, platform == "Trendyol", closed)));
                Assert.Equal(WebhookNoticeCodes.NotOpened, InstantNotificationTexts.NoticeCode(true, InstantNotificationTexts.NotResumed(platform, null, closed)));
                Assert.Equal(WebhookNoticeCodes.NotOpened, InstantNotificationTexts.NoticeCode(true, InstantNotificationTexts.NotReopened(platform, missing: true, retried: true, closed)));
            }
    }

    [Fact]
    public void RegisteredWebhookMessagesNameTheirOwnMarketplace()
    {
        foreach (var state in new[] { "MISSING", "PASSIVE", "WAITING", "QUIET", "ACTIVE" })
            Assert.DoesNotContain("Trendyol", InstantNotificationService.RegisteredMessage("SHOPIFY", state, healthy: state != "QUIET", 8));
        Assert.StartsWith("Henüz bildirim gelmedi", InstantNotificationService.RegisteredMessage("SHOPIFY", "WAITING", healthy: true, 8));
        Assert.Contains("Shopify'dan bildirim gelmedi", InstantNotificationService.RegisteredMessage("SHOPIFY", "WAITING", healthy: false, 3));
        Assert.Contains("3 dakikada", InstantNotificationService.RegisteredMessage("TRENDYOL", "QUIET", healthy: false, 3));
        Assert.DoesNotContain("düzenli geliyor", InstantNotificationService.RegisteredMessage("TRENDYOL", "WAITING", healthy: true, 8));
        Assert.Contains("düzenli geliyor", InstantNotificationService.RegisteredMessage("TRENDYOL", "ACTIVE", healthy: true, 8));
        // With the external writes off nothing is promised that the panel will not do.
        foreach (var platform in new[] { "TRENDYOL", "SHOPIFY" })
            foreach (var state in new[] { "MISSING", "PASSIVE" })
            {
                var message = InstantNotificationService.RegisteredMessage(platform, state, healthy: true, 8, InstantNotificationTexts.ConnectionSwitch);
                Assert.Contains("dış yazma kapalı olduğu için panel yeniden açmıyor", message);
                Assert.DoesNotContain("bir saat içinde", message);
            }
        Assert.Contains("bir saat içinde", InstantNotificationService.RegisteredMessage("SHOPIFY", "PASSIVE", healthy: true, 8));
    }

    [Theory]
    [InlineData("shpat_0123456789abcdef", true)]
    [InlineData(" shpca_x", true)]
    [InlineData("shppa_x", true)]
    [InlineData("shpss_0123456789abcdef", false)]
    [InlineData("0123456789abcdef0123456789abcdef", false)]
    public void AShopifyAccessTokenIsNotTakenForTheAppSecret(string value, bool expected) =>
        Assert.Equal(expected, InstantNotificationService.IsShopifyAccessToken(value));

    [Fact]
    public void ShopifyRefusalSaysWhichKeySignsTheDeliveries()
    {
        Assert.Equal("SHOPIFY_WEBHOOK_SIGNATURE_INVALID", MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyWebhookVerifier.SignatureInvalidCode);
        Assert.Contains("API secret key", MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyWebhookVerifier.SignatureInvalidMessage);
        Assert.True(MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyWebhookVerifier.SignatureInvalidMessage.Length < 900);
    }

    [Fact]
    public void ShopifySubscriptionIdsAreKeptAsTheirNumber()
    {
        Assert.Equal("1234567890", MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient.CompactWebhookId("gid://shopify/WebhookSubscription/1234567890"));
        Assert.Equal("gid://shopify/WebhookSubscription/1234567890", MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient.WebhookGid("1234567890"));
        Assert.True(string.Join(',', Enumerable.Repeat("12345678901234", MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient.WebhookTopics.Length)).Length <= 256);
    }

    [Theory]
    [InlineData("""{"orderNumber":"1","orderCountryCode":"ro"}""", "RO")]
    [InlineData("""{"orderNumber":"1","orderCountryCode":"TR"}""", "TR")]
    [InlineData("""{"orderNumber":"1","orderCountryCode":"US"}""", null)]
    [InlineData("""{"orderNumber":"1"}""", null)]
    [InlineData("not json", null)]
    public void WebhookPackageStorefrontComesFromTheOrderCountry(string raw, string? expected)
    {
        Assert.Equal(expected, OrderReadService.TrendyolWebhookStorefront(raw));
    }
}
