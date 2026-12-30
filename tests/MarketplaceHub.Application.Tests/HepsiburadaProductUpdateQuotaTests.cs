using System.Net;
using System.Net.Http.Headers;
using MarketplaceHub.Application.Tests.QueueReplay;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Hepsiburada documents 100 product update (ticket-api) requests a minute per IP. Every account leaves through one IP, so the
// bucket is shared by all of them; it counts only (shadow) until Hepsiburada:ProductUpdateQuota says enforce. One collection with the
// other tests that pass the update gate, which the whole process shares.
[Collection("hepsiburada-product-update-gate")]
public sealed class HepsiburadaProductUpdateQuotaTests
{
    private const string UpdateKey = "hepsiburada:egress:product-update";
    private const string CatalogKey = "hepsiburada:egress:catalog";
    internal static readonly DateTimeOffset Start = new(2026, 12, 28, 1, 0, 0, TimeSpan.Zero);
    private static readonly Uri Catalog = new HepsiburadaOptions().ProductionCatalogBaseAddress!;
    internal static readonly Uri Upload = new(Catalog, HepsiburadaHttpClient.ProductUpdateUpload());
    private static readonly Uri Status = new(Catalog, "/ticket-api/api/integrator/status/t-1?version=1&page=0&size=100");
    internal static readonly Uri Import = new(Catalog, HepsiburadaHttpClient.ProductImportUpload());

    [Fact]
    public void EnforcedTwoAccountsTogetherNeverSendMoreThanAHundredUpdatesInAnyMinute() => Pumped((pump, clock) =>
    {
        var limiter = new Buckets(clock);
        using var remote = new Remote(clock);
        // Two processes (each with its own handler), two accounts, uploads and status reads mixed: 300 requests at once.
        using var first = Client(limiter, clock, remote, "enforce");
        using var second = Client(limiter, clock, remote, "enforce");
        var sends = Enumerable.Range(0, 300).Select(index => SendAsync(index % 2 == 0 ? first : second, index % 3 == 0 ? Status : Upload, $"store-{index % 2}")).ToList();

        RunUntil(pump, clock, () => sends.All(send => send.IsCompleted), TimeSpan.FromMinutes(10));

        Assert.All(sends, send => Assert.True(send.IsCompletedSuccessfully));
        Assert.Equal(300, remote.SentAt.Count);
        // Each request paid both quotas: the catalog's and the update's.
        Assert.Equal((300, 300), (limiter.Granted(UpdateKey), limiter.Granted(CatalogKey)));
        Assert.InRange(MostInAMinute(remote.SentAt), 60, 67);
    });

    // Hepsiburada counts the request a redirect leads to as well.
    [Fact]
    public async Task AFollowedRedirectOnTheCatalogTakesItsOwnTokens()
    {
        var limiter = new Buckets(TimeProvider.System);
        using var remote = new Redirects(new() { [Status.AbsolutePath] = new(Catalog, "/product/api/moved"), ["/product/api/moved"] = new("https://elsewhere.example.invalid/file") });
        using var client = Client(limiter, TimeProvider.System, new MarketplaceRedirectHandler(remote), "enforce");
        using var request = new HttpRequestMessage(HttpMethod.Get, Status);
        using var response = await client.SendAsync(request, CancellationToken.None);
        Assert.Equal((HttpStatusCode.OK, 3), (response.StatusCode, remote.Asked));
        Assert.Equal((1, 2), (limiter.Granted(UpdateKey), limiter.Granted(CatalogKey)));
    }

    // Updates parked behind their own bucket must not come out on top of a full minute of catalog calls.
    [Fact]
    public void EnforcedUpdatesAndCatalogCallsTogetherStayUnderTheCatalogQuota() => Pumped((pump, clock) =>
    {
        var limiter = new Buckets(clock);
        using var remote = new Remote(clock);
        using var client = Client(limiter, clock, remote, "enforce");
        var sends = Enumerable.Range(0, 80).Select(_ => SendAsync(client, Upload, "store-1")).ToList();
        clock.Schedule(Start + TimeSpan.FromSeconds(40), () => sends.AddRange(Enumerable.Range(0, 400).Select(_ => SendAsync(client, Import, "store-2"))));

        RunUntil(pump, clock, () => sends.Count == 480 && sends.All(send => send.IsCompleted), TimeSpan.FromMinutes(10));

        Assert.Equal(480, remote.SentAt.Count);
        Assert.InRange(MostInAMinute(remote.SentAt), 101, 180);
    });

    [Fact]
    public void ShadowHoldsNoUpdateBackAndCountsEachOne() => Pumped((pump, clock) =>
    {
        var limiter = new Buckets(clock);
        using var remote = new Remote(clock);
        using var client = Client(limiter, clock, remote, new HepsiburadaOptions().ProductUpdateQuota);
        var sends = Enumerable.Range(0, 300).Select(index => SendAsync(client, Upload, $"store-{index % 2}")).ToList();

        RunUntil(pump, clock, () => sends.All(send => send.IsCompleted), TimeSpan.FromMinutes(10));

        Assert.All(sends, send => Assert.True(send.IsCompletedSuccessfully));
        Assert.Equal(300, limiter.Granted(UpdateKey));
        // Only the catalog bucket (180 a minute) paced them, as before.
        Assert.Equal(300, limiter.Granted(CatalogKey));
        Assert.InRange(MostInAMinute(remote.SentAt), 101, 180);
    });

    [Fact]
    public void OnlyProductUpdateCallsTakeAnUpdateToken() => Pumped((pump, clock) =>
    {
        var limiter = new Buckets(clock);
        using var remote = new Remote(clock);
        using var client = Client(limiter, clock, remote, "enforce");
        var sends = new[] { Import, Upload, Status, new Uri("https://listing-external.hepsiburada.com/listings/merchantid/1") }.Select(uri => SendAsync(client, uri, "store-1")).ToList();

        RunUntil(pump, clock, () => sends.All(send => send.IsCompleted), TimeSpan.FromMinutes(1));

        Assert.Equal((2, 3), (limiter.Granted(UpdateKey), limiter.Granted(CatalogKey)));
    });

    [Fact]
    public async Task AnUpdateGoesOutWhenItCannotBeCounted()
    {
        using var remote = new Remote(TimeProvider.System);
        using var client = Client(new UpdateBucketDown(), TimeProvider.System, remote, "shadow");
        await SendAsync(client, Upload, "store-1");
        Assert.Single(remote.SentAt);
    }

    [Fact]
    public async Task ACountThatHangsIsGivenUpAndTheUpdateGoesOut()
    {
        using var remote = new Remote(TimeProvider.System);
        using var client = Client(new UpdateBucketHangs(), TimeProvider.System, remote, "shadow");
        await SendAsync(client, Upload, "store-1").WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Single(remote.SentAt);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(1e-9, 1)]
    [InlineData(0.5, TimeSpan.TicksPerSecond / 2)]
    public void ARefusalShorterThanATickIsStillAWait(double seconds, long ticks) =>
        Assert.Equal(ticks, PostgresSharedRateLimiter.WaitOf(seconds).Ticks);

    [Theory]
    [InlineData("enforce", true)]
    [InlineData(" Enforce ", true)]
    [InlineData("shadow", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("true", false)]
    public void OnlyTheWordEnforceHoldsRequestsBack(string? value, bool enforced) =>
        Assert.Equal(enforced, HepsiburadaOptions.EnforcesProductUpdateQuota(value));

    private static HttpMessageInvoker Client(ISharedRateLimiter limiter, TimeProvider clock, HttpMessageHandler remote, string mode) =>
        new(new HepsiburadaRateLimitHandler(clock, limiter, null, Options.Create(new HepsiburadaOptions { ProductUpdateQuota = mode })) { InnerHandler = remote }, disposeHandler: false);

    private static async Task SendAsync(HttpMessageInvoker client, Uri uri, string account)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", account);
        using var response = await client.SendAsync(request, CancellationToken.None);
    }

    internal static int MostInAMinute(List<DateTimeOffset> sentAt) =>
        sentAt.Max(from => sentAt.Count(at => at >= from && at < from + TimeSpan.FromMinutes(1)));

    internal static void Pumped(Action<ReplayPump, ReplayClock> body)
    {
        var pump = new ReplayPump();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(pump);
        try { body(pump, new ReplayClock(Start, pump)); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    internal static void RunUntil(ReplayPump pump, ReplayClock clock, Func<bool> done, TimeSpan limit)
    {
        pump.Drain();
        var until = clock.UtcNow + limit;
        while (!done() && clock.UtcNow < until && clock.AdvanceToNext()) pump.Drain();
    }

    // The buckets as PostgreSQL keeps them (integration.take_rate_token), on the simulated clock.
    internal sealed class Buckets(TimeProvider clock) : ISharedRateLimiter
    {
        private readonly Dictionary<string, (double Tokens, DateTimeOffset UpdatedAt)> buckets = [];
        private readonly Dictionary<string, int> granted = [];

        public int Granted(string key) => granted.GetValueOrDefault(key);

        public ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var (tokens, updatedAt) = buckets.GetValueOrDefault(key, (capacity, now));
            tokens = Math.Min(capacity, tokens + (now - updatedAt).TotalSeconds * tokensPerSecond);
            if (tokens < 1)
            {
                buckets[key] = (tokens, now);
                return ValueTask.FromResult(PostgresSharedRateLimiter.WaitOf((1 - tokens) / tokensPerSecond));
            }
            buckets[key] = (tokens - 1, now);
            granted[key] = Granted(key) + 1;
            return ValueTask.FromResult(TimeSpan.Zero);
        }
    }

    private sealed class UpdateBucketDown : ISharedRateLimiter
    {
        public ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken) =>
            key == UpdateKey ? throw new InvalidOperationException("database down") : ValueTask.FromResult(TimeSpan.Zero);
    }

    private sealed class UpdateBucketHangs : ISharedRateLimiter
    {
        public async ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken)
        {
            if (key == UpdateKey) await Task.Delay(Timeout.Infinite, cancellationToken);
            return TimeSpan.Zero;
        }
    }

    private sealed class Redirects(Dictionary<string, Uri> moved) : HttpMessageHandler
    {
        public int Asked { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked++;
            var response = new HttpResponseMessage(moved.TryGetValue(request.RequestUri!.AbsolutePath, out var target) ? HttpStatusCode.Redirect : HttpStatusCode.OK);
            response.Headers.Location = target;
            return Task.FromResult(response);
        }
    }

    internal sealed class Remote(TimeProvider clock) : HttpMessageHandler
    {
        public List<DateTimeOffset> SentAt { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SentAt.Add(clock.GetUtcNow());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
