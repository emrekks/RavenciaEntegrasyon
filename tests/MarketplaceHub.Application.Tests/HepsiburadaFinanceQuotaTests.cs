using System.Net;
using System.Net.Http.Headers;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The accounting (muhasebe) host documents no quota: both of its addresses take a token of the store's own 60-a-minute bucket
// before a request leaves, apart from the other Hepsiburada services' buckets.
public sealed class HepsiburadaFinanceQuotaTests
{
    [Fact]
    public async Task TheFinanceHostsTakeOneTokenOfTheStoresOwnSixtyAMinuteBucket()
    {
        var options = new HepsiburadaOptions();
        var limiter = new RecordingLimiter();
        using var remote = new Remote(() => limiter.Taken.Count);
        using var client = new HttpMessageInvoker(new HepsiburadaRateLimitHandler(TimeProvider.System, limiter) { InnerHandler = remote });

        foreach (var (address, account) in new[]
        {
            (options.ProductionFinanceBaseAddress, "store-1"), (options.StageFinanceBaseAddress, "store-1"), (options.ProductionFinanceBaseAddress, "store-2"),
            (options.ProductionOmsBaseAddress, "store-1")
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "transactions/merchantid/m-1"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", account);
            using var response = await client.SendAsync(request, CancellationToken.None);
        }

        // Each request left only after its own token was taken.
        Assert.Equal([1, 2, 3, 4], remote.TokensTakenBefore);
        var (capacity, perSecond) = SharedRateLimits.ForWindow(60, TimeSpan.FromMinutes(1));
        Assert.All(limiter.Taken.Take(3), token =>
        {
            Assert.EndsWith(":finance", token.Key, StringComparison.Ordinal);
            Assert.Equal((capacity, perSecond), (token.Capacity, token.PerSecond));
        });
        // The live and the test address share the store's bucket; another store has its own, and so do the store's orders.
        Assert.Equal(limiter.Taken[0].Key, limiter.Taken[1].Key);
        Assert.Equal(3, limiter.Taken.Select(token => token.Key).Distinct().Count());
    }

    private sealed class RecordingLimiter : ISharedRateLimiter
    {
        public List<(string Key, double Capacity, double PerSecond)> Taken { get; } = [];

        public ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken)
        {
            Taken.Add((key, capacity, tokensPerSecond));
            return ValueTask.FromResult(TimeSpan.Zero);
        }
    }

    private sealed class Remote(Func<int> tokensTaken) : HttpMessageHandler
    {
        public List<int> TokensTakenBefore { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            TokensTakenBefore.Add(tokensTaken());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
