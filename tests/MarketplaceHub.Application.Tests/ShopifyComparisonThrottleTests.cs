using System.Net;
using System.Text.Json;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Pazaryeri Karşılaştırması on Shopify: the inventory-level reads share the store's cost bucket and circuit. A throttle only
// slows the comparison (a bounded wait for the cost to restore, then a pause from its cursor); it never opens the store's
// circuit, so its order reads and sends go on.
public sealed class ShopifyComparisonThrottleTests
{
    // A synthetic THROTTLED answer (HTTP 200 with the error in the body) asking 350 points with 50 left at 50 a second.
    private static AdapterError Throttled() =>
        ShopifyHttpClient.GraphQlError(JsonDocument.Parse("""{"errors":[{"message":"Throttled","extensions":{"code":"THROTTLED"}}],"extensions":{"cost":{"requestedQueryCost":350,"throttleStatus":{"maximumAvailable":1000,"currentlyAvailable":50,"restoreRate":50}}}}""").RootElement, 200, null)!;

    [Fact]
    public async Task A_throttled_query_waits_for_the_cost_to_restore_and_asks_again_a_bounded_number_of_times()
    {
        var clock = new ImmediateClock();
        var throttled = Throttled();
        Assert.Equal((AdapterErrorClass.RateLimit, TimeSpan.FromSeconds(6)), (throttled.Class, throttled.RetryAfter));
        var answers = new Queue<AdapterResult<int>>([AdapterResult<int>.Failure(throttled), AdapterResult<int>.Failure(throttled), AdapterResult<int>.Success(7)]);
        var result = await ShopifyHttpClient.WaitingOutThrottleAsync(() => Task.FromResult(answers.Dequeue()), clock, CancellationToken.None);
        Assert.Equal(7, result.Value);
        Assert.Equal([TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(6)], clock.Waits);

        // Still throttled after the bounded waits (each at most 30 s): the answer goes back and the comparison pauses.
        var always = new ImmediateClock();
        var sends = 0;
        var longWait = throttled with { RetryAfter = TimeSpan.FromMinutes(2) };
        var given = await ShopifyHttpClient.WaitingOutThrottleAsync(() => { sends++; return Task.FromResult(AdapterResult<int>.Failure(longWait)); }, always, CancellationToken.None);
        Assert.Equal((AdapterErrorClass.RateLimit, 1 + ShopifyHttpClient.ThrottleRetries), (given.Error!.Class, sends));
        Assert.All(always.Waits, wait => Assert.Equal(ShopifyHttpClient.ThrottleWaitCap, wait));
        // The job pauses the comparison on it and never backs the connection off.
        Assert.Equal(TimeSpan.FromMinutes(2), MarketplaceComparisonJob.ComparisonThrottleWait(longWait.RetryAfter));
        Assert.Equal(TimeSpan.FromSeconds(30), MarketplaceComparisonJob.ComparisonThrottleWait(null));
    }

    [Fact]
    public void Below_the_reserve_the_comparison_leaves_the_bucket_to_the_store_first()
    {
        Assert.Equal(TimeSpan.FromSeconds(20), ShopifyHttpClient.ReserveWait(new RateLimitMetadata(100, null, TimeSpan.FromSeconds(40))));
        Assert.Equal(TimeSpan.FromSeconds(3), ShopifyHttpClient.ReserveWait(new RateLimitMetadata(300, null, TimeSpan.FromSeconds(3))));
        Assert.Null(ShopifyHttpClient.ReserveWait(new RateLimitMetadata(900, null, TimeSpan.FromSeconds(2))));
        Assert.Null(ShopifyHttpClient.ReserveWait(null));
    }

    [Fact]
    public async Task A_429_on_a_background_read_never_opens_the_stores_circuit()
    {
        var downstream = new QuotaAnswers();
        using var client = new HttpClient(new MarketplaceCircuitBreakerHandler(new MarketplaceCircuitBreakerState(), TimeProvider.System) { InnerHandler = downstream });
        HttpRequestMessage Request(bool background)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "https://shop.myshopify.com/admin/api/2026-01/graphql.json");
            if (background) request.Options.Set(MarketplaceCircuitBreakerHandler.BackgroundReadKey, true);
            return request;
        }
        for (var i = 0; i < 6; i++) (await client.SendAsync(Request(background: true))).Dispose();
        // Every background request reached Shopify, and the store's own next request does too: the circuit stayed closed.
        using var orderRead = await client.SendAsync(Request(background: false));
        Assert.Equal(7, downstream.Calls);
        Assert.False(LocalCircuitResponse.IsLocal(orderRead));
        // The same 429 on the store's own request opens the circuit for the wait it named (the rule as before).
        using var refused = await client.SendAsync(Request(background: false));
        Assert.Equal(7, downstream.Calls);
    }

    private sealed class QuotaAnswers : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var response = new HttpResponseMessage((HttpStatusCode)429);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
            return Task.FromResult(response);
        }
    }

    // A clock whose timers fire at once and remember the wait they were asked for (no wall-clock wait in the test).
    private sealed class ImmediateClock : TimeProvider
    {
        public List<TimeSpan> Waits { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                Waits.Add(dueTime);
                callback(state);
            }
            return new Done();
        }

        private sealed class Done : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
