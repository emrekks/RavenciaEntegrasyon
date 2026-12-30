using System.Net;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class TrendyolResilienceHandlerTests
{
    [Fact]
    public void OrderRead_UsesSellerScopedRateLimitBucket()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/order/sellers/seller-42/orders/stream?size=1");

        Assert.Equal("orders:unit.test:seller-42", TrendyolResilienceHandler.RateBucketFor(request));
    }

    [Fact]
    public void ProductRead_DoesNotUseOrderRateLimitBucket()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/product/sellers/seller-42/products/approved");

        Assert.Null(TrendyolResilienceHandler.RateBucketFor(request));
    }

    [Fact]
    public void GlobalRateLimit_IsCountedPerEndpoint()
    {
        using var stock = new HttpRequestMessage(HttpMethod.Post, "https://unit.test/integration/inventory/sellers/seller-1/products/price-and-inventory");
        using var orders = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/order/sellers/seller-1/orders/stream");
        using var claims = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/order/sellers/seller-1/claims");
        using var categories = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/product/categories/411/attributes");

        var buckets = new[] { stock, orders, claims, categories }.Select(TrendyolResilienceHandler.GlobalRateBucketFor).ToArray();
        Assert.Equal(4, buckets.Distinct().Count());
        Assert.EndsWith(":integration/product/categories", buckets[3]);
    }

    [Fact]
    public void GlobalRateLimit_IsolatedByMarketplaceClientIdentity()
    {
        using var first = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/product/sellers/seller-1/products/approved");
        using var sameClient = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/product/sellers/seller-2/products/approved");
        using var second = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/product/sellers/seller-2/products/approved");
        first.Headers.TryAddWithoutValidation("User-Agent", "seller-1 - Integrator");
        sameClient.Headers.TryAddWithoutValidation("User-Agent", "seller-1 - Integrator");
        second.Headers.TryAddWithoutValidation("User-Agent", "seller-2 - Integrator");

        Assert.Equal(TrendyolResilienceHandler.GlobalRateBucketFor(first), TrendyolResilienceHandler.GlobalRateBucketFor(sameClient));
        Assert.NotEqual(TrendyolResilienceHandler.GlobalRateBucketFor(first), TrendyolResilienceHandler.GlobalRateBucketFor(second));
    }

    [Fact]
    public async Task OrderStream_RespectsMinimumSpacing()
    {
        var options = Options.Create(new TrendyolOptions
        {
            MaxConcurrency = 2,
            RequestsPerInterval = 100,
            RequestInterval = TimeSpan.FromMilliseconds(1),
            OrderRequestsPerInterval = 100,
            OrderRequestInterval = TimeSpan.FromMinutes(1),
            OrderRequestMinimumInterval = TimeSpan.FromMilliseconds(80)
        });
        var state = new TrendyolResilienceState(options);
        var clock = NewSteppingClock();
        using var downstream = new SequenceHandler(HttpStatusCode.OK, HttpStatusCode.OK);
        using var resilience = new TrendyolResilienceHandler(options, clock, state) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);

        using var first = await client.GetAsync("https://unit.test/integration/order/sellers/seller-42/orders/stream?nextCursor=a");
        var started = clock.GetUtcNow();
        using var second = await client.GetAsync("https://unit.test/integration/order/sellers/seller-42/orders/stream?nextCursor=b");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.True(clock.GetUtcNow() - started >= TimeSpan.FromMilliseconds(80), (clock.GetUtcNow() - started).ToString());
    }

    // B-1: the first page of a stream query used only the short start spacing and the second page the page-spacing
    // bucket, which the first page never touched, so page 2 could follow page 1 at once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrderStream_SecondPageWaitsThePageSpacingAfterTheFirstPage(bool shared)
    {
        var options = Options.Create(new TrendyolOptions
        {
            MaxConcurrency = 2,
            RequestsPerInterval = 100,
            RequestInterval = TimeSpan.FromMilliseconds(1),
            OrderRequestsPerInterval = 100,
            OrderRequestInterval = TimeSpan.FromMinutes(1),
            OrderStreamStartMinimumInterval = TimeSpan.FromMilliseconds(1),
            OrderRequestMinimumInterval = TimeSpan.FromMilliseconds(150)
        });
        var clock = NewSteppingClock();
        using var downstream = new SequenceHandler(HttpStatusCode.OK, HttpStatusCode.OK);
        using var resilience = new TrendyolResilienceHandler(options, clock, new TrendyolResilienceState(options), shared ? new RecordingSharedLimiter() : null) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);

        using var first = await client.GetAsync("https://unit.test/integration/order/sellers/seller-42/orders/stream?size=200");
        var started = clock.GetUtcNow();
        using var second = await client.GetAsync("https://unit.test/integration/order/sellers/seller-42/orders/stream?size=200&nextCursor=b");

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.True(clock.GetUtcNow() - started >= TimeSpan.FromMilliseconds(150), (clock.GetUtcNow() - started).ToString());
    }

    [Fact]
    public async Task QuotaAcquiredCallback_RunsAfterTheQuotaWaitAndBeforeSending()
    {
        var options = Options.Create(new TrendyolOptions
        {
            MaxConcurrency = 2,
            RequestsPerInterval = 100,
            RequestInterval = TimeSpan.FromMilliseconds(1),
            OrderRequestsPerInterval = 100,
            OrderRequestInterval = TimeSpan.FromMinutes(1),
            OrderRequestMinimumInterval = TimeSpan.FromMilliseconds(120)
        });
        var clock = NewSteppingClock();
        using var downstream = new SequenceHandler(HttpStatusCode.OK, HttpStatusCode.OK);
        using var resilience = new TrendyolResilienceHandler(options, clock, new TrendyolResilienceState(options)) { InnerHandler = downstream };
        using var invoker = new HttpMessageInvoker(resilience);
        using var first = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/order/sellers/seller-42/orders/stream?nextCursor=a");
        using var second = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/order/sellers/seller-42/orders/stream?nextCursor=b");
        var released = new List<(DateTimeOffset At, int SentBefore)>();
        second.Options.Set(TrendyolResilienceHandler.QuotaAcquiredKey, () => released.Add((clock.GetUtcNow(), downstream.RequestCount)));

        using var firstResponse = await invoker.SendAsync(first, CancellationToken.None);
        var queuedAt = clock.GetUtcNow();
        using var secondResponse = await invoker.SendAsync(second, CancellationToken.None);

        // The second read waited for the 120 ms spacing on the handler's clock; the timeout clock only starts after that, once,
        // while only the first read had been sent.
        var (at, sentBefore) = Assert.Single(released);
        Assert.True(at - queuedAt >= TimeSpan.FromMilliseconds(120), (at - queuedAt).ToString());
        Assert.Equal(1, sentBefore);
        Assert.Equal(2, downstream.RequestCount);
    }

    [Fact]
    public void SharedWindowBucket_NeverExceedsTheSlidingWindowLimit()
    {
        var (capacity, perSecond) = SharedRateLimits.ForWindow(30, TimeSpan.FromMinutes(1));

        Assert.Equal(6, capacity);
        Assert.True(capacity + perSecond * 60 <= 30.000001);
        Assert.Equal((1d, 0.2d), SharedRateLimits.ForSpacing(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task SharedLimiter_CountsGlobalOrderAndSpacingBucketsAcrossProcesses()
    {
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 1, OrderRequestMinimumInterval = TimeSpan.FromSeconds(5) });
        var shared = new RecordingSharedLimiter();
        using var downstream = new SequenceHandler(HttpStatusCode.OK);
        using var resilience = new TrendyolResilienceHandler(options, TimeProvider.System, new TrendyolResilienceState(options), shared) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);

        using var response = await client.GetAsync("https://unit.test/integration/order/sellers/seller-42/orders/stream?nextCursor=a");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["trendyol:global:unit.test:anonymous:order-reads", "trendyol:orders:unit.test:seller-42:fg#0", "trendyol:orders:unit.test:seller-42:spacing"], shared.Keys);
    }

    [Fact]
    public void OrderQuota_KeepsAForegroundShareAndSpacesOnlyThePagesOfOneStreamQuery()
    {
        var options = new TrendyolOptions { OrderRequestsPerInterval = 30, OrderForegroundShare = 0.4, OrderRequestMinimumInterval = TimeSpan.FromSeconds(5), OrderStreamStartMinimumInterval = TimeSpan.FromSeconds(1) };
        using var start = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/order/sellers/seller-42/orders/stream?size=200");
        using var page = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/order/sellers/seller-42/orders/stream?size=200&nextCursor=abc");
        using var package = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/order/sellers/seller-42/v2/orders?shipmentPackageIds=1");

        var foregroundStart = TrendyolResilienceHandler.OrderQuotaFor(start, options, background: false)!;
        var backgroundPage = TrendyolResilienceHandler.OrderQuotaFor(page, options, background: true)!;
        var backgroundPackage = TrendyolResilienceHandler.OrderQuotaFor(package, options, background: true)!;

        Assert.Equal(("orders:unit.test:seller-42:fg", 12, TimeSpan.FromSeconds(1)), (foregroundStart.Bucket, foregroundStart.Limit, foregroundStart.Spacing));
        Assert.Equal(("orders:unit.test:seller-42:bg", 18, TimeSpan.FromSeconds(5)), (backgroundPage.Bucket, backgroundPage.Limit, backgroundPage.Spacing));
        Assert.Equal(TimeSpan.Zero, backgroundPackage.Spacing);
        Assert.NotEqual(foregroundStart.SpacingBucket, backgroundPage.SpacingBucket);
    }

    [Fact]
    public async Task BackgroundLane_DrawsFromTheBackgroundShare()
    {
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 1 });
        var shared = new RecordingSharedLimiter();
        using var downstream = new SequenceHandler(HttpStatusCode.OK);
        using var resilience = new TrendyolResilienceHandler(options, TimeProvider.System, new TrendyolResilienceState(options), shared) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);

        using (TrendyolQuotaLane.Enter(isBackground: true))
        {
            using var response = await client.GetAsync("https://unit.test/integration/order/sellers/seller-42/v2/orders?shipmentPackageIds=1");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(["trendyol:global:unit.test:anonymous:order-reads", "trendyol:orders:unit.test:seller-42:bg#0"], shared.Keys);
        Assert.False(TrendyolQuotaLane.IsBackground);
    }

    [Fact]
    public async Task PackageRead_SharesTheOrderQuotaButNotTheStreamSpacing()
    {
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 1, OrderRequestMinimumInterval = TimeSpan.FromSeconds(5) });
        var shared = new RecordingSharedLimiter();
        using var downstream = new SequenceHandler(HttpStatusCode.OK);
        using var resilience = new TrendyolResilienceHandler(options, TimeProvider.System, new TrendyolResilienceState(options), shared) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);

        using var response = await client.GetAsync("https://unit.test/integration/order/sellers/seller-42/v2/orders?shipmentPackageIds=1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["trendyol:global:unit.test:anonymous:order-reads", "trendyol:orders:unit.test:seller-42:fg#0"], shared.Keys);
    }

    [Fact]
    public async Task SharedLimiterFailure_FallsBackToTheInProcessLimiter()
    {
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 1, RequestsPerInterval = 100, RequestInterval = TimeSpan.FromMilliseconds(1) });
        using var downstream = new SequenceHandler(HttpStatusCode.OK);
        using var resilience = new TrendyolResilienceHandler(options, TimeProvider.System, new TrendyolResilienceState(options), new ThrowingSharedLimiter()) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);

        using var response = await client.GetAsync("https://unit.test/integration/product/sellers/seller-42/products/approved");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // Tenant plan 5.2: a seller whose requests Trendyol answers slowly keeps no other seller waiting.
    [Fact]
    public async Task ASellersSlowAnswersKeepNoOtherSellerWaiting()
    {
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 1, RequestsPerInterval = 100, RequestInterval = TimeSpan.FromMilliseconds(1) });
        using var downstream = new HeldSeller("seller-1");
        using var resilience = new TrendyolResilienceHandler(options, TimeProvider.System, new TrendyolResilienceState(options)) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);
        Task<HttpResponseMessage> Ask(string seller) => client.GetAsync($"https://unit.test/integration/product/sellers/{seller}/products/approved");
        var held = Ask("seller-1");
        var behind = Ask("seller-1");
        using (var other = await Ask("seller-2").WaitAsync(TimeSpan.FromSeconds(20))) Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.False(behind.IsCompleted);
        Assert.Equal(1, downstream.Held);
        downstream.Answer.SetResult();
        (await held).Dispose();
        (await behind).Dispose();
    }

    [Theory]
    [InlineData("https://unit.test/integration/order/sellers/42/orders", "42 - Panel", "42")]
    [InlineData("https://unit.test/integration/product/brands", "42 - Panel", "42")]
    [InlineData("https://unit.test/integration/product/brands", null, "")]
    public void ARequestCountsForTheSellerItIsSentFor(string uri, string? agent, string seller)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (agent is not null) request.Headers.TryAddWithoutValidation("User-Agent", agent);
        Assert.Equal(seller, TrendyolResilienceHandler.SellerOf(request));
    }

    private sealed class HeldSeller(string seller) : HttpMessageHandler
    {
        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Held { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.Contains($"/{seller}/", StringComparison.Ordinal)) { Held++; await Answer.Task; }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class RecordingSharedLimiter : MarketplaceHub.Infrastructure.Adapters.ISharedRateLimiter
    {
        public List<string> Keys { get; } = [];
        public ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken)
        {
            Keys.Add(key);
            return ValueTask.FromResult(TimeSpan.Zero);
        }
    }

    private sealed class ThrowingSharedLimiter : MarketplaceHub.Infrastructure.Adapters.ISharedRateLimiter
    {
        public ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("database unavailable");
    }

    [Fact]
    public async Task TooManyRequests_WithRetryAfter_OpensCircuitForRemoteDelay()
    {
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 1, RequestsPerInterval = 100, RequestInterval = TimeSpan.FromMilliseconds(1), CircuitFailureThreshold = 5 });
        var state = new TrendyolResilienceState(options);
        using var downstream = new RetryAfterHandler(TimeSpan.FromSeconds(30));
        using var resilience = new TrendyolResilienceHandler(options, TimeProvider.System, state) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);

        using var first = await client.GetAsync("https://unit.test/first");
        using var second = await client.GetAsync("https://unit.test/second");

        Assert.Equal(HttpStatusCode.TooManyRequests, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.True(second.Headers.RetryAfter?.Delta >= TimeSpan.FromSeconds(29));
        Assert.Equal(1, downstream.RequestCount);
    }

    [Fact]
    public async Task OrderQuota429_DoesNotStopTheSellersStockAndInvoiceRequests()
    {
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 1, RequestsPerInterval = 100, RequestInterval = TimeSpan.FromMilliseconds(1), OrderRequestsPerInterval = 100, OrderRequestInterval = TimeSpan.FromMilliseconds(1), OrderRequestMinimumInterval = TimeSpan.Zero, OrderStreamStartMinimumInterval = TimeSpan.Zero, CircuitFailureThreshold = 5 });
        var state = new TrendyolResilienceState(options);
        using var downstream = new RetryAfterHandler(TimeSpan.FromSeconds(30));
        using var resilience = new TrendyolResilienceHandler(options, TimeProvider.System, state) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);

        using var orders = await client.GetAsync("https://unit.test/integration/order/sellers/seller-1/orders/stream");
        using var ordersAgain = await client.GetAsync("https://unit.test/integration/order/sellers/seller-1/v2/orders");
        using var stock = await client.PostAsync("https://unit.test/integration/inventory/sellers/seller-1/products/price-and-inventory", new StringContent("{}"));
        using var invoice = await client.PostAsync("https://unit.test/integration/sellers/seller-1/seller-invoice-links", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.TooManyRequests, orders.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, ordersAgain.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, stock.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, invoice.StatusCode);
        Assert.Equal(3, downstream.RequestCount);
    }

    [Fact]
    public void Circuit_IsolatedBySeller()
    {
        using var first = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/order/sellers/seller-1/orders/stream");
        using var second = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/order/sellers/seller-2/orders/stream");

        Assert.NotEqual(TrendyolResilienceHandler.CircuitKeyFor(first), TrendyolResilienceHandler.CircuitKeyFor(second));
    }

    [Fact]
    public void ClaimApproveAndReject_HaveTheirOwnCircuitAndFiveAMinuteQuota()
    {
        var options = new TrendyolOptions();
        using var read = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/order/sellers/seller-1/claims?claimItemStatus=Created");
        using var audit = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/order/sellers/seller-1/claims/items/line-1/audit");
        using var approve = new HttpRequestMessage(HttpMethod.Put, "https://unit.test/integration/order/sellers/seller-1/claims/claim-1/items/approve");
        using var reject = new HttpRequestMessage(HttpMethod.Post, "https://unit.test/integration/order/sellers/seller-1/claims/claim-1/issue?claimIssueReasonId=1");
        using var finance = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/integration/finance/che/sellers/seller-1/settlements?page=0");

        Assert.EndsWith(":order:claims", TrendyolResilienceHandler.CircuitKeyFor(read));
        Assert.Equal(TrendyolResilienceHandler.CircuitKeyFor(read), TrendyolResilienceHandler.CircuitKeyFor(audit));
        Assert.EndsWith(":order:claim-actions", TrendyolResilienceHandler.CircuitKeyFor(approve));
        Assert.Equal(TrendyolResilienceHandler.CircuitKeyFor(approve), TrendyolResilienceHandler.CircuitKeyFor(reject));
        Assert.Null(TrendyolResilienceHandler.GroupQuotaFor(read, options));
        Assert.Null(TrendyolResilienceHandler.GroupQuotaFor(audit, options));
        Assert.Equal(new TrendyolResilienceHandler.GroupQuota("claim-actions:unit.test:seller-1", 5, TimeSpan.FromMinutes(1), SlidingSlots: true), TrendyolResilienceHandler.GroupQuotaFor(approve, options));
        Assert.Equal(TrendyolResilienceHandler.GroupQuotaFor(approve, options), TrendyolResilienceHandler.GroupQuotaFor(reject, options));
        Assert.Equal(new TrendyolResilienceHandler.GroupQuota("finance:unit.test:seller-1", 100, TimeSpan.FromMinutes(1)), TrendyolResilienceHandler.GroupQuotaFor(finance, options));
    }

    [Fact]
    public async Task ClaimApproval429_DoesNotStopClaimReads()
    {
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 1, RequestsPerInterval = 100, RequestInterval = TimeSpan.FromMilliseconds(1), CircuitFailureThreshold = 5 });
        using var downstream = new ApprovalThrottledHandler();
        using var resilience = new TrendyolResilienceHandler(options, TimeProvider.System, new TrendyolResilienceState(options)) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);

        using var approve = await client.PutAsync("https://unit.test/integration/order/sellers/seller-1/claims/claim-6/items/approve", new StringContent("{}"));
        using var approveAgain = await client.PutAsync("https://unit.test/integration/order/sellers/seller-1/claims/claim-7/items/approve", new StringContent("{}"));
        using var read = await client.GetAsync("https://unit.test/integration/order/sellers/seller-1/claims?claimItemStatus=Created");

        Assert.Equal(HttpStatusCode.TooManyRequests, approve.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, approveAgain.StatusCode);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        // The second approval was refused locally by the open approval circuit; the read went out.
        Assert.Equal(2, downstream.RequestCount);
    }

    [Fact]
    public async Task ClaimApprovals_WaitForTheirQuotaInsteadOfBeingSentOverIt()
    {
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 1, RequestsPerInterval = 100, RequestInterval = TimeSpan.FromMilliseconds(1), ClaimActionRequestsPerInterval = 2, GroupRequestInterval = TimeSpan.FromMilliseconds(200) });
        var clock = NewSteppingClock();
        using var downstream = new SequenceHandler(HttpStatusCode.OK);
        using var resilience = new TrendyolResilienceHandler(options, clock, new TrendyolResilienceState(options)) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);

        var started = clock.GetUtcNow();
        for (var i = 0; i < 2; i++)
            using (await client.PutAsync($"https://unit.test/integration/order/sellers/seller-1/claims/claim-{i}/items/approve", new StringContent("{}"))) { }
        using (await client.GetAsync("https://unit.test/integration/order/sellers/seller-1/claims")) { }
        // The two approvals of the window and the read go out without waiting on the handler's clock (the read has its own
        // quota); the over-quota rule is that the third approval is not sent before the window ends. Read on the handler's
        // clock (28 Nov 2026: no timing assertion outside the Load lane).
        Assert.Equal(TimeSpan.Zero, clock.GetUtcNow() - started);
        using var third = await client.PutAsync("https://unit.test/integration/order/sellers/seller-1/claims/claim-3/items/approve", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        Assert.True(clock.GetUtcNow() - started >= TimeSpan.FromMilliseconds(200), (clock.GetUtcNow() - started).ToString());
        Assert.Equal(4, downstream.RequestCount);
    }

    [Fact]
    public async Task SharedLimiter_CountsTheClaimActionQuotaAcrossProcesses()
    {
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 1 });
        var shared = new RecordingSharedLimiter();
        using var downstream = new SequenceHandler(HttpStatusCode.OK);
        using var resilience = new TrendyolResilienceHandler(options, TimeProvider.System, new TrendyolResilienceState(options), shared) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);

        using var response = await client.PutAsync("https://unit.test/integration/order/sellers/seller-1/claims/claim-1/items/approve", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The claim action quota is a sliding window kept as slots: the first free slot is taken.
        Assert.Equal(["trendyol:global:unit.test:anonymous:order:claim-actions", "trendyol:claim-actions:unit.test:seller-1#0"], shared.Keys);
    }

    // Owner, 1 Dec 2026: "İadeleri çok yavaş onaylıyor". Live 30 Nov: the claim action bucket (ForWindow: 1 at once, then
    // one every 15 s) held each Trendyol approval after the first 14.3-14.8 s. As slots, five go at once, the sixth waits
    // for a slot to free (never more than five in a window), and no wall clock is read.
    [Fact]
    public async Task ClaimActionSlots_LetTheWholeLimitGoAtOnce_AndHoldTheNext()
    {
        var start = DateTimeOffset.Parse("2026-12-01T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var clock = new SteppingClock(start);
        var limiter = new SlotBucketLimiter(clock);
        for (var i = 0; i < 5; i++)
        {
            var taken = SharedRateLimits.WaitAnySlotAsync(limiter, "trendyol:claim-actions:h:s", 5, TimeSpan.FromMinutes(1), clock, CancellationToken.None);
            Assert.True(taken.IsCompletedSuccessfully, $"approval {i + 1} waited");
        }
        Assert.Equal(start, clock.GetUtcNow());
        // The sixth waits on the handler's clock until a slot frees: a window (+1 s) after the first went.
        await SharedRateLimits.WaitAnySlotAsync(limiter, "trendyol:claim-actions:h:s", 5, TimeSpan.FromMinutes(1), clock, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(6, limiter.Taken);
        Assert.True(clock.GetUtcNow() - start >= TimeSpan.FromSeconds(60), (clock.GetUtcNow() - start).ToString());
        Assert.Equal(["trendyol:claim-actions:h:s#0", "trendyol:claim-actions:h:s#1", "trendyol:claim-actions:h:s#2", "trendyol:claim-actions:h:s#3", "trendyol:claim-actions:h:s#4"], limiter.TakenKeys.Take(5));
    }

    // Owner, 30 Dec 2026: "Trendyol webhook yavaş mı yakalıyor". Live: an order read (one request a storefront) held the orders
    // lock 24 s at the median, 23 s of it waiting for the order quota (2 at once, then one every 6 s), and a delivered
    // notification waited for that lock. The whole share goes within the read now; the next request waits for the window.
    [Fact]
    public async Task OrderQuota_LetsOneReadsRequestsGoWithoutWaitingForTokens_AndNeverPassesTheShareInAWindow()
    {
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 1 });
        var clock = NewSteppingClock();
        var limiter = new SlotBucketLimiter(clock);
        var sent = new List<DateTimeOffset>();
        using var downstream = new SequenceHandler([.. Enumerable.Repeat(HttpStatusCode.OK, 36)]);
        using var resilience = new TrendyolResilienceHandler(options, clock, new TrendyolResilienceState(options), limiter) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);
        // Three full windows: after them the seller's tier, and with it the share, is learned higher.
        for (var request = 0; request < 36; request++)
        {
            using var response = await client.GetAsync("https://unit.test/integration/order/sellers/seller-42/orders/stream?size=200");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            sent.Add(clock.GetUtcNow());
        }

        // Seven storefronts: only the 1 s between two queries (it was 2 at once and then 6 s each, 30 s).
        Assert.True(sent[6] - sent[0] < TimeSpan.FromSeconds(8), (sent[6] - sent[0]).ToString());
        for (var request = 12; request < sent.Count; request++)
            Assert.True(sent[request] - sent[request - 12] > TimeSpan.FromMinutes(1), $"request {request + 1}: {sent[request] - sent[request - 12]}");
        // And not slower over a long read than before (2 at once + 10 a minute: 36 requests in 204 s).
        Assert.True(sent[^1] - sent[0] < TimeSpan.FromSeconds(204), (sent[^1] - sent[0]).ToString());
    }

    // The tier is still learned while the window frees in bursts: one long wait counts for the requests it held back.
    [Fact]
    public async Task OrderQuota_AFullWindowStillTeachesTheHigherTier()
    {
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 1 });
        var clock = NewSteppingClock();
        var state = new TrendyolResilienceState(options);
        using var downstream = new SequenceHandler([.. Enumerable.Repeat(HttpStatusCode.OK, 60)]);
        using var resilience = new TrendyolResilienceHandler(options, clock, state, new SlotBucketLimiter(clock)) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);
        using (TrendyolQuotaLane.Enter(isBackground: true))
            for (var request = 0; request < 60; request++)
                using (await client.GetAsync("https://unit.test/integration/order/sellers/seller-42/v2/orders?shipmentPackageIds=1")) { }

        lock (state.SyncRoot) Assert.True(state.OrderTierFor("orders:unit.test:seller-42").Limit(30) > 30);
    }

    // A job's quota record, its line and its pressure see the bucket, never its slots.
    [Fact]
    public async Task OrderQuota_RecordsTheBucketsOwnKeyForTheJob()
    {
        var options = Options.Create(new TrendyolOptions { MaxConcurrency = 1 });
        using var downstream = new SequenceHandler(HttpStatusCode.OK);
        using var resilience = new TrendyolResilienceHandler(options, TimeProvider.System, new TrendyolResilienceState(options), new RecordingSharedLimiter()) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);
        using var scope = MarketplaceHub.Infrastructure.Jobs.JobQuotaScope.Enter();
        using (await client.GetAsync("https://unit.test/integration/order/sellers/seller-42/v2/orders?shipmentPackageIds=1")) { }

        Assert.Contains("trendyol:orders:unit.test:seller-42:fg", scope.Keys);
        Assert.DoesNotContain(scope.Keys, key => key.Contains('#'));
    }

    // integration.take_rate_token in memory: a bucket per key, a failed take consumes nothing.
    private sealed class SlotBucketLimiter(TimeProvider clock) : ISharedRateLimiter
    {
        private readonly Dictionary<string, (double Tokens, DateTimeOffset At)> buckets = [];
        public int Taken => TakenKeys.Count;
        public List<string> TakenKeys { get; } = [];

        public ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var (tokens, at) = buckets.TryGetValue(key, out var bucket) ? bucket : (capacity, now);
            tokens = Math.Min(capacity, tokens + (now - at).TotalSeconds * tokensPerSecond);
            if (tokens >= 1)
            {
                buckets[key] = (tokens - 1, now);
                TakenKeys.Add(key);
                return ValueTask.FromResult(TimeSpan.Zero);
            }
            buckets[key] = (tokens, now);
            return ValueTask.FromResult(TimeSpan.FromSeconds((1 - tokens) / tokensPerSecond));
        }
    }

    private sealed class ApprovalThrottledHandler : HttpMessageHandler
    {
        private int requestCount;

        public int RequestCount => requestCount;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requestCount);
            if (request.Method == HttpMethod.Get) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task IdleRateAndCircuitState_IsBounded_WhenManySellerKeysWereSeen()
    {
        var options = Options.Create(new TrendyolOptions
        {
            MaxConcurrency = 4,
            RequestsPerInterval = 100,
            RequestInterval = TimeSpan.FromMilliseconds(1),
            OrderRequestsPerInterval = 100,
            OrderRequestInterval = TimeSpan.FromMilliseconds(1)
        });
        var state = new TrendyolResilienceState(options);
        var old = DateTimeOffset.UtcNow.Subtract(TimeSpan.FromHours(1));
        lock (state.SyncRoot)
        {
            for (var index = 0; index < TrendyolResilienceState.MaxTrackedStateEntries + 100; index++)
            {
                var rateKey = $"orders:stale-{index}";
                state.RequestStarts[rateKey] = new Queue<DateTimeOffset>();
                state.RateBucketLastTouched[rateKey] = old;
                state.Circuits[$"unit.test:seller:stale-{index}"] = new TrendyolCircuitState { LastTouchedAt = old };
            }
        }

        using var downstream = new SequenceHandler(HttpStatusCode.OK);
        using var resilience = new TrendyolResilienceHandler(options, TimeProvider.System, state) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);
        using var response = await client.GetAsync("https://unit.test/integration/order/sellers/fresh/orders/stream");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.InRange(state.RequestStarts.Count, 0, TrendyolResilienceState.MaxTrackedStateEntries + 1);
        Assert.InRange(state.Circuits.Count, 0, TrendyolResilienceState.MaxTrackedStateEntries + 1);
    }

    [Fact]
    public async Task TooManyRequests_OpensCircuitAfterConfiguredFailures()
    {
        using var downstream = new SequenceHandler(HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests, HttpStatusCode.OK);
        using var resilience = new TrendyolResilienceHandler(
            Options.Create(new TrendyolOptions
            {
                MaxConcurrency = 1,
                RequestsPerInterval = 100,
                RequestInterval = TimeSpan.FromMilliseconds(1),
                CircuitFailureThreshold = 2,
                CircuitBreakDuration = TimeSpan.FromMinutes(1)
            }),
            TimeProvider.System,
            new TrendyolResilienceState(Options.Create(new TrendyolOptions
            {
                MaxConcurrency = 1
            })))
        {
            InnerHandler = downstream
        };
        using var client = new HttpClient(resilience);

        using var first = await client.GetAsync("https://unit.test/first");
        using var second = await client.GetAsync("https://unit.test/second");
        using var third = await client.GetAsync("https://unit.test/third");

        Assert.Equal(HttpStatusCode.TooManyRequests, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, third.StatusCode);
        Assert.Equal("{\"code\":\"LOCAL_CIRCUIT_OPEN\"}", await third.Content.ReadAsStringAsync());
        Assert.Equal(2, downstream.RequestCount);
    }

    [Fact]
    public async Task CallerCancellationDuringHalfOpenAttempt_ReleasesHalfOpenOwnership()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-09T10:00:00Z"));
        var options = Options.Create(new TrendyolOptions
        {
            MaxConcurrency = 1,
            RequestsPerInterval = 100,
            RequestInterval = TimeSpan.FromMilliseconds(1),
            CircuitFailureThreshold = 1,
            CircuitBreakDuration = TimeSpan.FromMinutes(1)
        });
        var state = new TrendyolResilienceState(options);
        using var downstream = new BlockingHandler();
        using var resilience = new TrendyolResilienceHandler(options, clock, state) { InnerHandler = downstream };
        using var client = new HttpClient(resilience);

        using var first = await client.GetAsync("https://unit.test/first");
        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);

        clock.Advance(TimeSpan.FromMinutes(1));
        using var cancellation = new CancellationTokenSource();
        var halfOpen = client.GetAsync("https://unit.test/half-open", cancellation.Token);
        await downstream.WaitUntilEntered;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => halfOpen);

        using var recovered = await client.GetAsync("https://unit.test/recovered");
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal(3, downstream.RequestCount);
    }

    // The adapter's linked timeout token runs out while Trendyol hangs: the caller did not cancel, so it counts
    // as a failure and the circuit opens instead of letting every request hang for the full timeout.
    [Fact]
    public async Task RequestTimeoutAfterTheQuota_CountsAsACircuitFailure()
    {
        var options = Options.Create(new TrendyolOptions
        {
            MaxConcurrency = 1,
            RequestsPerInterval = 100,
            RequestInterval = TimeSpan.FromMilliseconds(1),
            CircuitFailureThreshold = 2,
            CircuitBreakDuration = TimeSpan.FromMinutes(1)
        });
        using var downstream = new HangingHandler();
        using var resilience = new TrendyolResilienceHandler(options, TimeProvider.System, new TrendyolResilienceState(options)) { InnerHandler = downstream };
        using var invoker = new HttpMessageInvoker(resilience);

        for (var i = 0; i < 2; i++)
        {
            using var caller = new CancellationTokenSource();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/hanging");
            CallerCancellation.Mark(request, caller.Token);
            var sending = invoker.SendAsync(request, timeout.Token);
            await downstream.WaitUntilEntered(i + 1);
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        }
        using var refusedRequest = new HttpRequestMessage(HttpMethod.Get, "https://unit.test/hanging");
        using var refused = await invoker.SendAsync(refusedRequest, CancellationToken.None);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal(2, downstream.RequestCount);
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        private readonly SemaphoreSlim entered = new(0);
        private int requestCount;

        public int RequestCount => requestCount;

        public async Task WaitUntilEntered(int count)
        {
            while (Volatile.Read(ref requestCount) < count) await entered.WaitAsync();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requestCount);
            entered.Release();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) entered.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class SequenceHandler(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        private int requestCount;

        public int RequestCount => requestCount;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var requestNumber = Interlocked.Increment(ref requestCount);
            var status = statuses[Math.Min(requestNumber - 1, statuses.Length - 1)];
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int requestCount;

        public int RequestCount => requestCount;
        public Task WaitUntilEntered => entered.Task;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var requestNumber = Interlocked.Increment(ref requestCount);
            if (requestNumber == 1) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (requestNumber == 2)
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class RetryAfterHandler(TimeSpan retryAfter) : HttpMessageHandler
    {
        private int requestCount;

        public int RequestCount => requestCount;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requestCount);
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter);
            return Task.FromResult(response);
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset utcNow = initial;

        public override DateTimeOffset GetUtcNow() => utcNow;
        public void Advance(TimeSpan duration) => utcNow = utcNow.Add(duration);
    }

    // 28 Nov 2026 (no timing assertion outside the Load lane): a clock that moves only by the handler's own waits (each
    // timer moves it by its due time and fires at once), so a spacing is read on the handler's clock instead of measured.
    private sealed class SteppingClock(DateTimeOffset start) : TimeProvider
    {
        private long advancedTicks;

        public override DateTimeOffset GetUtcNow() => start + TimeSpan.FromTicks(Interlocked.Read(ref advancedTicks));

        // Elapsed times are read on this clock too, not on the machine's.
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref advancedTicks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero) Interlocked.Add(ref advancedTicks, dueTime.Ticks);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new FiredTimer();
        }

        private sealed class FiredTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static SteppingClock NewSteppingClock() => new(DateTimeOffset.Parse("2026-11-28T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
}
