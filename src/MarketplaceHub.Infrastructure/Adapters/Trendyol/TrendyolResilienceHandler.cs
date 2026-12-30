using System.Net;
using MarketplaceHub.Infrastructure.Adapters.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MarketplaceHub.Infrastructure.Adapters.Trendyol;

public sealed class TrendyolResilienceHandler : DelegatingHandler
{
    // Invoked once the request has its quota token, right before it is sent; the caller starts the
    // network timeout there so time spent queueing for the quota is not counted as a timeout.
    public static readonly HttpRequestOptionsKey<Action> QuotaAcquiredKey = Http.MarketplaceQuota.AcquiredKey;

    private readonly TrendyolOptions options;
    private readonly TimeProvider timeProvider;
    private readonly TrendyolResilienceState state;
    private readonly ISharedRateLimiter? sharedLimiter;
    private readonly ILogger<TrendyolResilienceHandler>? logger;

    public TrendyolResilienceHandler(IOptions<TrendyolOptions> options, TimeProvider timeProvider, TrendyolResilienceState state, ISharedRateLimiter? sharedLimiter = null, ILogger<TrendyolResilienceHandler>? logger = null)
    {
        this.options = options.Value;
        this.timeProvider = timeProvider;
        this.state = state;
        this.sharedLimiter = sharedLimiter;
        this.logger = logger;
    }

    // Queue phase 4 (Worker:Resilience:SharedCircuits): the circuit's open state and probe shared with the other processes
    // (ISharedCircuitStore). A probe that loses the shared claim is answered locally; changes are written after the request.
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (state.Shared is not { } shared) return await SendThroughCircuitAsync(request, cancellationToken);
        var circuitKey = CircuitKeyFor(request);
        if (await shared.GetAsync(circuitKey, cancellationToken) is { } sharedOpen) AdoptShared(circuitKey, sharedOpen);
        var sharedProbe = Guid.NewGuid();
        var claim = new SharedProbeClaim(async () => await shared.TryClaimProbeAsync(circuitKey, SharedScopeFor(request), sharedProbe, MarketplaceCircuitBreakerHandler.SharedProbeLease));
        request.Options.Set(SharedProbeClaimKey, claim);
        try
        {
            return await SendThroughCircuitAsync(request, cancellationToken);
        }
        finally
        {
            var owner = claim.Claimed ? sharedProbe : (Guid?)null;
            switch (TakeChange(circuitKey, out var openUntil, out var forQuota))
            {
                case CircuitChange.Opened: await shared.OpenedAsync(circuitKey, SharedScopeFor(request), openUntil, forQuota, owner); break;
                case CircuitChange.Closed: await shared.ClosedAsync(circuitKey, owner); break;
                default: if (owner is { } held) await shared.ReleaseProbeAsync(circuitKey, held); break;
            }
        }
    }

    internal static readonly HttpRequestOptionsKey<SharedProbeClaim> SharedProbeClaimKey = new("MarketplaceHub.Trendyol.SharedProbeClaim");

    internal sealed class SharedProbeClaim(Func<Task<bool>> claim)
    {
        public bool Claimed { get; private set; }

        public async Task<bool> TryAsync() => Claimed = await claim();
    }

    // What the shared row names: the host and the endpoint family, without the seller id.
    internal static string SharedScopeFor(HttpRequestMessage request) => $"{request.RequestUri?.Host ?? "unknown"}:{EndpointFamily(request)}";

    private void AdoptShared(string circuitKey, SharedCircuitState shared)
    {
        lock (state.SyncRoot)
        {
            var circuit = state.CircuitFor(circuitKey);
            circuit.LastTouchedAt = timeProvider.GetUtcNow();
            if (circuit.OpenUntil is { } own && own >= shared.OpenUntil) return;
            circuit.OpenUntil = shared.OpenUntil;
            circuit.OpenedForQuota = shared.ForQuota;
            circuit.ConsecutiveFailures = Math.Max(circuit.ConsecutiveFailures, Math.Clamp(options.CircuitFailureThreshold, 2, 50));
        }
    }

    private CircuitChange TakeChange(string circuitKey, out DateTimeOffset openUntil, out bool forQuota)
    {
        lock (state.SyncRoot)
        {
            var circuit = state.CircuitFor(circuitKey);
            var change = circuit.PendingChange;
            circuit.PendingChange = CircuitChange.None;
            openUntil = circuit.OpenUntil ?? DateTimeOffset.MinValue;
            forQuota = circuit.OpenedForQuota;
            return change == CircuitChange.Opened && circuit.OpenUntil is null ? CircuitChange.None : change;
        }
    }

    private async Task<HttpResponseMessage> SendThroughCircuitAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // An open circuit answers before the quota is touched: a request that is refused locally must not
        // spend a token of the seller's quota (or wait for one).
        var circuitKey = CircuitKeyFor(request);
        // The half-open probe is claimed before any quota token is taken, so only the probe spends one; the
        // others are refused locally. A probe still queueing for its token after ProbeQuotaWaitLimit no longer
        // keeps the family out (G11): the next request may take the probe over.
        if (!TryEnterCircuit(circuitKey, out var probe, out var circuitRetryAfter, out var openedForQuota)) return CircuitOpenResponse(circuitRetryAfter, openedForQuota);
        var halfOpen = probe is not null;
        var resultRecorded = false;
        var concurrencyHeld = false;
        SemaphoreSlim? concurrency = null;
        try
        {
            // Wait for the quota before taking a concurrency slot, so reads queued behind the order-read
            // spacing do not hold the slots that product and stock requests need.
            await WaitForQuotaAsync(request, cancellationToken);
            if (probe is not null && !TryStartProbe(circuitKey, probe, out halfOpen, out circuitRetryAfter, out openedForQuota))
                return CircuitOpenResponse(circuitRetryAfter, openedForQuota);
            // Queue phase 4: the probe is one request in all processes. It claims the shared probe only now, holding its
            // quota token, so a probe queued behind the quota keeps no other process out and the takeover above still works;
            // another process probing now answers this one locally.
            if (halfOpen && request.Options.TryGetValue(SharedProbeClaimKey, out var sharedClaim) && !await sharedClaim.TryAsync())
            {
                ReleaseHalfOpen(circuitKey, probe!);
                halfOpen = false;
                return CircuitOpenResponse(TimeSpan.FromSeconds(5), openedForQuota);
            }
            concurrency = state.ConcurrencyOf(SellerOf(request));
            await concurrency.WaitAsync(cancellationToken);
            concurrencyHeld = true;
            if (request.Options.TryGetValue(QuotaAcquiredKey, out var onQuotaAcquired)) onQuotaAcquired();
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                var statusCode = (int)response.StatusCode;
                var circuitSucceeded = statusCode < 500 && statusCode is not (408 or 429);
                var remoteRetryAfter = statusCode == 429 ? RetryAfterDelay(response.Headers.RetryAfter) : null;
                if (statusCode == 429 && RateBucketFor(request) is { } rateLimitedBucket)
                    LogTierChange(rateLimitedBucket, tier => tier.RecordRateLimited(timeProvider.GetUtcNow()));
                // A 429 naming no wait counts as a failure, here and in the shared circuit (ADAPTOR-TY-HB-7).
                RecordResult(circuitKey, circuitSucceeded, halfOpen, remoteRetryAfter);
                resultRecorded = true;
                return response;
            }
            catch (HttpRequestException)
            {
                RecordResult(circuitKey, false, halfOpen);
                resultRecorded = true;
                throw;
            }
            // A request timeout (the adapter's timeout token ran out, not the caller's) counts as a failure, so a
            // hanging Trendyol opens the circuit; the caller's cancellation or a shutdown does not.
            catch (OperationCanceledException) when (CallerCancellation.IsTimeout(request, cancellationToken))
            {
                RecordResult(circuitKey, false, halfOpen);
                resultRecorded = true;
                throw;
            }
        }
        finally
        {
            if (halfOpen && !resultRecorded && probe is not null) ReleaseHalfOpen(circuitKey, probe);
            if (concurrencyHeld) concurrency!.Release();
        }
    }

    // How long a claimed probe may queue for its quota token before another request may take the probe over.
    internal static readonly TimeSpan ProbeQuotaWaitLimit = TimeSpan.FromSeconds(10);

    // probe: the break is over and this request now owns the half-open probe; it is claimed here, before the
    // quota is touched, so requests refused in the meantime spend no token. A probe that is already sent, or that
    // has queued for its token for less than ProbeQuotaWaitLimit, keeps the others out.
    private bool TryEnterCircuit(string circuitKey, out object? probe, out TimeSpan? retryAfter, out bool openedForQuota)
    {
        lock (state.SyncRoot)
        {
            var now = timeProvider.GetUtcNow();
            state.TrimIdleState(now, TimeSpan.FromMinutes(1));
            var circuit = state.CircuitFor(circuitKey);
            circuit.LastTouchedAt = now;
            probe = null;
            retryAfter = null;
            openedForQuota = circuit.OpenedForQuota;
            if (circuit.OpenUntil is null) return true;
            if (now < circuit.OpenUntil)
            {
                retryAfter = circuit.OpenUntil.Value - now;
                return false;
            }
            if (circuit.HalfOpenRequestActive
                && (circuit.ProbeSent || now - circuit.ProbeClaimedAt < ProbeQuotaWaitLimit))
                return false;
            probe = new object();
            circuit.HalfOpenRequestActive = true;
            circuit.ProbeOwner = probe;
            circuit.ProbeClaimedAt = now;
            circuit.ProbeSent = false;
            return true;
        }
    }

    // The probe holds its quota token: it is sent if it still owns the probe. If a later request took the probe
    // over (this one queued too long), it goes as an ordinary request once that probe closed the circuit and is
    // refused otherwise.
    private bool TryStartProbe(string circuitKey, object probe, out bool halfOpen, out TimeSpan? retryAfter, out bool openedForQuota)
    {
        lock (state.SyncRoot)
        {
            var now = timeProvider.GetUtcNow();
            var circuit = state.CircuitFor(circuitKey);
            circuit.LastTouchedAt = now;
            retryAfter = null;
            openedForQuota = circuit.OpenedForQuota;
            if (ReferenceEquals(circuit.ProbeOwner, probe) && circuit.HalfOpenRequestActive)
            {
                circuit.ProbeSent = true;
                halfOpen = true;
                return true;
            }
            halfOpen = false;
            if (circuit.OpenUntil is null) return true;
            if (now < circuit.OpenUntil) retryAfter = circuit.OpenUntil.Value - now;
            return false;
        }
    }

    private void RecordResult(string circuitKey, bool succeeded, bool halfOpen, TimeSpan? remoteRetryAfter = null)
    {
        lock (state.SyncRoot)
        {
            var now = timeProvider.GetUtcNow();
            var circuit = state.CircuitFor(circuitKey);
            circuit.LastTouchedAt = now;
            if (succeeded)
            {
                circuit.ConsecutiveFailures = 0;
                if (circuit.OpenUntil is not null) circuit.PendingChange = CircuitChange.Closed;
                circuit.OpenUntil = null;
                circuit.OpenedForQuota = false;
                circuit.HalfOpenRequestActive = false;
                circuit.ProbeOwner = null;
                circuit.ProbeSent = false;
                return;
            }

            circuit.HalfOpenRequestActive = false;
            circuit.ProbeOwner = null;
            circuit.ProbeSent = false;
            circuit.ConsecutiveFailures++;
            if (remoteRetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero)
            {
                var boundedRetryAfter = TimeSpan.FromMinutes(Math.Min(retryAfter.TotalMinutes, 15));
                circuit.ConsecutiveFailures = Math.Max(circuit.ConsecutiveFailures, Math.Clamp(options.CircuitFailureThreshold, 2, 50));
                circuit.OpenUntil = now.Add(boundedRetryAfter);
                circuit.OpenedForQuota = true;
                circuit.PendingChange = CircuitChange.Opened;
                return;
            }
            if (halfOpen || circuit.ConsecutiveFailures >= Math.Clamp(options.CircuitFailureThreshold, 2, 50))
            {
                circuit.OpenUntil = circuit.LastTouchedAt.Add(options.CircuitBreakDuration <= TimeSpan.Zero ? TimeSpan.FromSeconds(30) : options.CircuitBreakDuration);
                circuit.OpenedForQuota = false;
                circuit.PendingChange = CircuitChange.Opened;
            }
        }
    }

    private void ReleaseHalfOpen(string circuitKey, object probe)
    {
        lock (state.SyncRoot)
        {
            var circuit = state.CircuitFor(circuitKey);
            circuit.LastTouchedAt = timeProvider.GetUtcNow();
            if (!ReferenceEquals(circuit.ProbeOwner, probe)) return;
            circuit.HalfOpenRequestActive = false;
            circuit.ProbeOwner = null;
            circuit.ProbeSent = false;
        }
    }

    // The seller quota is shared by the API and every worker, so it is counted in PostgreSQL. If the
    // shared limiter cannot be reached, the in-process windows keep this process within the quota; with several worker copies
    // (Worker:Replicas, second worker A2) each copy's windows hold its share of the limit (TrendyolResilienceState.ProcessShareOf).
    private async Task WaitForQuotaAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var globalBucket = GlobalRateBucketFor(request);
        int? learnedTotal = null;
        if (RateBucketFor(request) is { } sellerBucket)
            lock (state.SyncRoot) learnedTotal = state.OrderTierFor(sellerBucket).Limit(options.OrderRequestsPerInterval);
        var orderQuota = OrderQuotaFor(request, options, TrendyolQuotaLane.IsBackground, learnedTotal);
        var groupQuota = GroupQuotaFor(request, options);
        var quotaWaitStarted = timeProvider.GetTimestamp();
        if (sharedLimiter is not null)
        {
            try
            {
                await SharedRateLimits.WaitAsync(sharedLimiter, $"trendyol:{globalBucket}", SharedRateLimits.ForWindow(options.RequestsPerInterval, options.RequestInterval), timeProvider, cancellationToken);
                if (groupQuota is { SlidingSlots: true } slotted)
                    await SharedRateLimits.WaitAnySlotAsync(sharedLimiter, $"trendyol:{slotted.Bucket}", slotted.Limit, slotted.Interval, timeProvider, cancellationToken);
                else if (groupQuota is { } group)
                    await SharedRateLimits.WaitAsync(sharedLimiter, $"trendyol:{group.Bucket}", SharedRateLimits.ForWindow(group.Limit, group.Interval), timeProvider, cancellationToken);
                if (orderQuota is { } quota)
                {
                    quotaWaitStarted = timeProvider.GetTimestamp();
                    // The foreground share is a sliding window, so the handful of requests of one order read go one after the other. ForWindow let 2 of the 12
                    // go and then one every 6 s, while the read held the connection's orders lock and a delivered notification
                    // waited for it (live, 16-30 Dec 2026: order read 24 s at the median, 23 s of it this wait; 7 % of the
                    // notifications waited over 5 s, the longest 31 s).
                    // The background share keeps the even pace: its reads are long and hand the lock over between slices, which a
                    // full window (up to a minute until it frees) would stretch.
                    if (quota.Sliding)
                        await SharedRateLimits.WaitSlidingAsync(sharedLimiter, $"trendyol:{quota.Bucket}", quota.Limit, options.OrderRequestInterval, timeProvider, cancellationToken);
                    else
                        await SharedRateLimits.WaitAsync(sharedLimiter, $"trendyol:{quota.Bucket}", SharedRateLimits.ForWindow(quota.Limit, options.OrderRequestInterval), timeProvider, cancellationToken);
                    RecordQuotaPressure(request, quotaWaitStarted, quota.Sliding ? quota.Limit : null);
                    if (quota.Spacing > TimeSpan.Zero)
                        await SharedRateLimits.WaitAsync(sharedLimiter, $"trendyol:{quota.SpacingBucket}", SharedRateLimits.ForSpacing(quota.Spacing), timeProvider, cancellationToken);
                    // B-1: the pages of one query run in this process, so the page spacing is also kept here: the
                    // shared spacing bucket does not know when this query's first page went out.
                    await KeepPageSpacingAsync(quota, cancellationToken);
                }
                return;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger?.LogWarning(exception, "Shared Trendyol rate limiter unavailable; using the in-process limiter");
            }
        }
        await WaitForRateWindowAsync(globalBucket, state.ProcessShareOf(options.RequestsPerInterval), options.RequestInterval, cancellationToken);
        if (groupQuota is { } localGroup)
            await WaitForRateWindowAsync(localGroup.Bucket, state.ProcessShareOf(localGroup.Limit), localGroup.Interval, cancellationToken);
        if (orderQuota is { } localQuota)
        {
            quotaWaitStarted = timeProvider.GetTimestamp();
            await WaitForRateWindowAsync(localQuota.Bucket, state.ProcessShareOf(localQuota.Limit), options.OrderRequestInterval, cancellationToken);
            RecordQuotaPressure(request, quotaWaitStarted);
            if (localQuota.Spacing > TimeSpan.Zero)
                await WaitForRateWindowAsync(localQuota.SpacingBucket, int.MaxValue, options.OrderRequestInterval, cancellationToken, localQuota.Spacing);
            MarkPageSpacingStarted(localQuota);
        }
    }

    // The next page of a stream query waits for the page spacing since this process's last stream page; a first page
    // starts that clock (B-1), so page 2 never follows page 1 sooner than OrderRequestMinimumInterval.
    private async Task KeepPageSpacingAsync(OrderQuota quota, CancellationToken cancellationToken)
    {
        if (quota.PageSpacingBucket is not null) MarkPageSpacingStarted(quota);
        else if (quota.Spacing > TimeSpan.Zero)
            await WaitForRateWindowAsync(quota.SpacingBucket, int.MaxValue, options.OrderRequestInterval, cancellationToken, quota.Spacing);
    }

    private void MarkPageSpacingStarted(OrderQuota quota)
    {
        if (quota.PageSpacingBucket is not { } bucket) return;
        lock (state.SyncRoot)
        {
            var now = timeProvider.GetUtcNow();
            state.TrimIdleState(now, options.OrderRequestInterval <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : options.OrderRequestInterval);
            if (!state.RequestStarts.TryGetValue(bucket, out var starts))
            {
                starts = new Queue<DateTimeOffset>();
                state.RequestStarts[bucket] = starts;
            }
            starts.Enqueue(now);
            state.RateBucketLastStarted[bucket] = now;
            state.RateBucketLastTouched[bucket] = now;
        }
    }

    // A read that had to wait for the order quota itself (not for the page spacing) shows the quota is full.
    // slidingLimit: the wait was for a sliding window, which frees in a burst, so it counts for the requests the quota would have
    // let through meanwhile (TrendyolOrderTier.RecordWindowWait).
    private void RecordQuotaPressure(HttpRequestMessage request, long waitStarted, int? slidingLimit = null)
    {
        var waited = timeProvider.GetElapsedTime(waitStarted);
        if (waited < TimeSpan.FromMilliseconds(500) || RateBucketFor(request) is not { } sellerBucket) return;
        var now = timeProvider.GetUtcNow();
        LogTierChange(sellerBucket, tier => slidingLimit is { } limit ? tier.RecordWindowWait(now, waited, limit, options.OrderRequestInterval) : tier.RecordPressure(now));
    }

    private void LogTierChange(string sellerBucket, Func<TrendyolOrderTier, bool> record)
    {
        int? limit = null;
        lock (state.SyncRoot)
        {
            var tier = state.OrderTierFor(sellerBucket);
            if (record(tier)) limit = tier.Limit(options.OrderRequestsPerInterval);
        }
        if (limit is { } changed) logger?.LogInformation("Trendyol order quota for {SellerBucket} is now taken as {Limit} requests a minute", sellerBucket, changed);
    }

    // Sliding: kept as a sliding window (SharedRateLimits.WaitSlidingAsync), the foreground share.
    // PageSpacingBucket is set on the first page of a stream query: it starts the page-spacing clock the next page waits on.
    internal sealed record OrderQuota(string Bucket, int Limit, string SpacingBucket, TimeSpan Spacing, string? PageSpacingBucket = null, bool Sliding = false);

    // The seller's order quota covers the stream and Order V2. It is split so background reads
    // can never use up what a new-order read or a user action needs. Trendyol recommends five
    // seconds between stream calls; that spacing is kept between the pages of one query, while
    // a read that starts a new query waits only for the shorter start spacing.
    internal static OrderQuota? OrderQuotaFor(HttpRequestMessage request, TrendyolOptions options, bool background, int? learnedTotal = null)
    {
        if (RateBucketFor(request) is not { } orderBucket) return null;
        var (foreground, backgroundLimit) = OrderQuotaSplit(options, learnedTotal);
        var limit = background ? backgroundLimit : foreground;
        var bucket = $"{orderBucket}:{(background ? "bg" : "fg")}";
        if (!IsOrderStream(request)) return new(bucket, limit, $"{orderBucket}:spacing", TimeSpan.Zero, Sliding: !background);
        var nextPage = request.RequestUri?.Query.Contains("nextCursor=", StringComparison.OrdinalIgnoreCase) == true;
        return nextPage
            ? new(bucket, limit, $"{orderBucket}:spacing", options.OrderRequestMinimumInterval, Sliding: !background)
            : new(bucket, limit, $"{orderBucket}:spacing:start", options.OrderStreamStartMinimumInterval, $"{orderBucket}:spacing", Sliding: !background);
    }

    // Requests per order interval for new-order reads and user actions, and for everything else.
    internal static (int Foreground, int Background) OrderQuotaSplit(TrendyolOptions options, int? learnedTotal = null)
    {
        var total = Math.Max(2, learnedTotal ?? options.OrderRequestsPerInterval);
        var foreground = Math.Clamp((int)Math.Round(total * Math.Clamp(options.OrderForegroundShare, 0.1, 0.9)), 1, total - 1);
        return (foreground, total - foreground);
    }

    // The most slots the foreground window can have: its share at the highest tier.
    internal static int MostOrderSlots(TrendyolOptions options) =>
        OrderQuotaSplit(options, Math.Max(options.OrderRequestsPerInterval, TrendyolOrderTier.Tiers[^1])).Foreground;

    // SlidingSlots: kept as a true sliding window (SharedRateLimits.WaitAnySlotAsync), so the whole limit can go at once.
    internal sealed record GroupQuota(string Bucket, int Limit, TimeSpan Interval, bool SlidingSlots = false);

    // Trendyol's per-seller group limits that are tighter than the general window: claim approve/reject
    // (5 a minute) and finance (100 a minute). Order reads have their own learned quota (OrderQuotaFor).
    internal static GroupQuota? GroupQuotaFor(HttpRequestMessage request, TrendyolOptions options)
    {
        if (request.RequestUri is not { } uri || SellerIdOf(uri.AbsolutePath) is not { } sellerId) return null;
        var interval = options.GroupRequestInterval <= TimeSpan.Zero ? TimeSpan.FromMinutes(1) : options.GroupRequestInterval;
        // Claim approve/reject: 5 a minute as a sliding window, so a bulk approval of up to 5 returns goes at once
        // instead of one every 15 s (owner, 1 Dec 2026: "İadeleri çok yavaş onaylıyor").
        if (IsClaimAction(request)) return new($"claim-actions:{uri.Host}:{sellerId}", Math.Max(1, options.ClaimActionRequestsPerInterval), interval, SlidingSlots: true);
        if (uri.AbsolutePath.Contains("/finance/che/sellers/", StringComparison.OrdinalIgnoreCase))
            return new($"finance:{uri.Host}:{sellerId}", Math.Max(1, options.FinanceRequestsPerInterval), interval);
        return null;
    }

    // A claim approve (PUT claims/{id}/items/approve) or reject (POST claims/{id}/issue): every write under a
    // claim. Reads (the claim list, a claim item's audit) are GETs and stay in the claim read family.
    internal static bool IsClaimAction(HttpRequestMessage request) =>
        request.Method != HttpMethod.Get
        && request.RequestUri?.AbsolutePath.Contains("/claims/", StringComparison.OrdinalIgnoreCase) == true;

    private static string? SellerIdOf(string path)
    {
        const string marker = "/sellers/";
        var sellerStart = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (sellerStart < 0) return null;
        sellerStart += marker.Length;
        var sellerEnd = path.IndexOf('/', sellerStart);
        if (sellerEnd < 0) sellerEnd = path.Length;
        var sellerId = path[sellerStart..sellerEnd];
        return string.IsNullOrWhiteSpace(sellerId) ? null : sellerId;
    }

    internal static bool IsOrderStream(HttpRequestMessage request) =>
        request.RequestUri?.AbsolutePath.Contains("/orders/stream", StringComparison.OrdinalIgnoreCase) == true;

    private async Task WaitForRateWindowAsync(string bucket, int configuredLimit, TimeSpan configuredInterval, CancellationToken cancellationToken, TimeSpan? minimumSpacing = null)
    {
        var limit = Math.Clamp(configuredLimit, 1, 10_000);
        var interval = configuredInterval <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : configuredInterval;
        var spacing = minimumSpacing is { } configuredSpacing && configuredSpacing > TimeSpan.Zero ? configuredSpacing : TimeSpan.Zero;
        // Queue phase 0: an in-process wait (page spacing, or the fallback windows) counts as a token wait of the running job.
        long? waitStarted = null;
        try
        {
            await WaitForRateWindowCoreAsync(bucket, limit, interval, spacing, () => waitStarted ??= timeProvider.GetTimestamp(), cancellationToken);
        }
        finally
        {
            if (waitStarted is { } started) MarketplaceHub.Infrastructure.Jobs.JobQuotaScope.RecordTokenWait(timeProvider.GetElapsedTime(started));
        }
    }

    private async Task WaitForRateWindowCoreAsync(string bucket, int limit, TimeSpan interval, TimeSpan spacing, Action waiting, CancellationToken cancellationToken)
    {
        while (true)
        {
            TimeSpan delay;
            lock (state.SyncRoot)
            {
                var now = timeProvider.GetUtcNow();
                state.TrimIdleState(now, interval);
                if (!state.RequestStarts.TryGetValue(bucket, out var starts))
                {
                    starts = new Queue<DateTimeOffset>();
                    state.RequestStarts[bucket] = starts;
                }
                state.RateBucketLastTouched[bucket] = now;
                while (starts.TryPeek(out var oldest) && now - oldest >= interval) starts.Dequeue();
                var spacingDelay = state.RateBucketLastStarted.TryGetValue(bucket, out var lastStarted)
                    ? lastStarted.Add(spacing) - now
                    : TimeSpan.Zero;
                var windowDelay = starts.Count < limit ? TimeSpan.Zero : interval - (now - starts.Peek());
                delay = spacingDelay > windowDelay ? spacingDelay : windowDelay;
                if (delay <= TimeSpan.Zero)
                {
                    starts.Enqueue(now);
                    state.RateBucketLastStarted[bucket] = now;
                    return;
                }
                state.RateBucketWaiters[bucket] = state.RateBucketWaiters.GetValueOrDefault(bucket) + 1;
            }
            waiting();
            try
            {
                await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(10), timeProvider, cancellationToken);
            }
            finally
            {
                lock (state.SyncRoot)
                {
                    if (state.RateBucketWaiters.TryGetValue(bucket, out var waiters))
                    {
                        if (waiters <= 1) state.RateBucketWaiters.Remove(bucket);
                        else state.RateBucketWaiters[bucket] = waiters - 1;
                    }
                    state.RateBucketLastTouched[bucket] = timeProvider.GetUtcNow();
                }
            }
        }
    }

    internal static string? RateBucketFor(HttpRequestMessage request)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri is not { } uri) return null;
        var path = uri.AbsolutePath;
        if (!path.Contains("/orders/stream", StringComparison.OrdinalIgnoreCase) && !path.Contains("/v2/orders", StringComparison.OrdinalIgnoreCase)) return null;
        const string marker = "/sellers/";
        var sellerStart = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (sellerStart < 0) return null;
        sellerStart += marker.Length;
        var sellerEnd = path.IndexOf('/', sellerStart);
        if (sellerEnd <= sellerStart) return null;
        var sellerId = path[sellerStart..sellerEnd];
        return string.IsNullOrWhiteSpace(sellerId) ? null : $"orders:{uri.Host}:{sellerId}";
    }

    // Trendyol's general limit (50 requests in 10 seconds) is per endpoint, so each endpoint family has its own
    // window: a burst of stock updates no longer slows order, claim or invoice calls.
    internal static string GlobalRateBucketFor(HttpRequestMessage request)
    {
        var host = request.RequestUri?.Host ?? "unknown";
        var identity = UserAgentOf(request);
        return $"global:{host}:{(string.IsNullOrWhiteSpace(identity) ? "anonymous" : identity)}:{EndpointFamily(request)}";
    }

    // The raw User-Agent: it is added without validation, so the typed collection may not hold it.
    private static string UserAgentOf(HttpRequestMessage request) =>
        request.Headers.NonValidated.TryGetValues("User-Agent", out var values) ? values.ToString() : string.Empty;

    // The endpoint without its ids: the seller-scoped family (see CircuitFamily), or the first path segments.
    internal static string EndpointFamily(HttpRequestMessage request)
    {
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        const string marker = "/sellers/";
        var markerStart = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerStart >= 0)
        {
            var sellerStart = markerStart + marker.Length;
            var sellerEnd = path.IndexOf('/', sellerStart);
            if (sellerEnd < 0) sellerEnd = path.Length;
            if (sellerEnd > sellerStart) return CircuitFamily(request, path, markerStart, sellerEnd);
        }
        return string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries).Take(3)).ToLowerInvariant();
    }

    // One circuit per seller and endpoint family. Trendyol counts its quotas per service, so a 429 from
    // the order read quota (stream and Order V2) must not stop the seller's stock, price, claim or
    // invoice requests, which have quotas of their own.
    // Whose request it is: the seller in the path, else the client's own name (it starts with the seller's id).
    internal static string SellerOf(HttpRequestMessage request)
    {
        const string marker = "/sellers/";
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        var start = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return UserAgentOf(request).Split(' ', '-')[0];
        start += marker.Length;
        var end = path.IndexOf('/', start);
        return end < 0 ? path[start..] : path[start..end];
    }

    internal static string CircuitKeyFor(HttpRequestMessage request)
    {
        var uri = request.RequestUri;
        if (uri is null) return "unknown:global";
        const string marker = "/sellers/";
        var path = uri.AbsolutePath;
        var markerStart = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerStart >= 0)
        {
            var sellerStart = markerStart + marker.Length;
            var sellerEnd = path.IndexOf('/', sellerStart);
            if (sellerEnd < 0) sellerEnd = path.Length;
            if (sellerEnd > sellerStart)
                return $"{uri.Host}:seller:{path[sellerStart..sellerEnd]}:{CircuitFamily(request, path, markerStart, sellerEnd)}";
        }
        var identity = UserAgentOf(request);
        return string.IsNullOrWhiteSpace(identity) ? $"{uri.Host}:global" : $"{uri.Host}:client:{identity}";
    }

    // "order-reads" for the shared order quota; "order:claim-actions" for claim approve/reject, whose 5 a minute
    // quota must not open the claim read circuit (new returns would stop reaching the panel); otherwise the
    // service before /sellers/ and the resource after the seller id, e.g. "inventory:products", "order:claims",
    // "integration:seller-invoice-links".
    private static string CircuitFamily(HttpRequestMessage request, string path, int markerStart, int sellerEnd)
    {
        if (RateBucketFor(request) is not null) return "order-reads";
        if (IsClaimAction(request)) return "order:claim-actions";
        var before = path[..markerStart].TrimEnd('/');
        var service = before[(before.LastIndexOf('/') + 1)..];
        var resource = path[sellerEnd..].Split('/', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(segment => !segment.Equals("v2", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        return $"{(service.Length == 0 ? "root" : service)}:{resource}".ToLowerInvariant();
    }

    private TimeSpan? RetryAfterDelay(System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter) => RetryAfterHeader.Delay(retryAfter, timeProvider.GetUtcNow());

    // A circuit opened by Trendyol's own 429 answers 429 as well, so the job keeps its attempt and the
    // connection backs off (as the shared circuit breaker does); any other open circuit answers a 503 marked as local
    // (LocalCircuitResponse), which the adapter answers as TRENDYOL_LOCAL_CIRCUIT_OPEN, never as a server fault.
    private static HttpResponseMessage CircuitOpenResponse(TimeSpan? retryAfter, bool openedForQuota)
    {
        var delay = retryAfter is { } configuredDelay && configuredDelay > TimeSpan.Zero ? configuredDelay : TimeSpan.FromSeconds(1);
        return LocalCircuitResponse.Create(openedForQuota ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable, delay);
    }
}

// HttpClientFactory creates the delegating handler per handler lifetime. The
// limiter and circuit state must outlive that handler, otherwise every worker
// scope gets a fresh limiter and concurrent jobs can collectively exceed the
// seller's Trendyol quota.
public sealed class TrendyolResilienceState
{
    internal const int MaxTrackedStateEntries = 4096;

    public TrendyolResilienceState(IOptions<TrendyolOptions> options, ISharedCircuitStore? shared = null, Microsoft.Extensions.Configuration.IConfiguration? configuration = null)
    {
        maximumConcurrency = Math.Clamp(options.Value.MaxConcurrency, 1, 64);
        Shared = shared;
        Copies = Math.Clamp(configuration is null ? 1 : Microsoft.Extensions.Configuration.ConfigurationBinder.GetValue(configuration, "Worker:Replicas", 1), 1, 4);
    }

    // Second worker A2: how many worker copies run (Worker:Replicas); the fallback windows (the shared limiter unreachable) hold
    // this process's share of a limit, at least one request. One copy: the limit as configured.
    internal int Copies { get; }

    internal int ProcessShareOf(int limit) => Copies <= 1 ? limit : Math.Max(1, limit / Copies);

    // Queue phase 4: the shared circuit store (Worker:Resilience:SharedCircuits); null = this process's memory only.
    internal ISharedCircuitStore? Shared { get; }

    // The requests under way at once, for each seller: a seller Trendyol answers slowly keeps no other waiting (tenant plan 5.2).
    private readonly int maximumConcurrency;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> concurrency = new(StringComparer.Ordinal);

    internal SemaphoreSlim ConcurrencyOf(string seller) => concurrency.GetOrAdd(seller, _ => new SemaphoreSlim(maximumConcurrency));

    public object SyncRoot { get; } = new();
    public Dictionary<string, Queue<DateTimeOffset>> RequestStarts { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, int> RateBucketWaiters { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, DateTimeOffset> RateBucketLastTouched { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, DateTimeOffset> RateBucketLastStarted { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, TrendyolCircuitState> Circuits { get; } = new(StringComparer.Ordinal);
    // The learned order quota tier per seller (one entry per Trendyol seller this process serves).
    private Dictionary<string, TrendyolOrderTier> OrderTiers { get; } = new(StringComparer.Ordinal);

    internal TrendyolOrderTier OrderTierFor(string sellerBucket)
    {
        if (!OrderTiers.TryGetValue(sellerBucket, out var tier))
        {
            tier = new TrendyolOrderTier();
            OrderTiers[sellerBucket] = tier;
        }
        return tier;
    }

    internal void TrimIdleState(DateTimeOffset now, TimeSpan rateInterval)
    {
        var staleRateKeys = RequestStarts
            .Where(pair => pair.Value.Count == 0
                && !RateBucketWaiters.ContainsKey(pair.Key)
                && RateBucketLastTouched.TryGetValue(pair.Key, out var touched)
                && now - touched >= rateInterval)
            .OrderBy(pair => RateBucketLastTouched[pair.Key])
            .Take(Math.Max(0, RequestStarts.Count - MaxTrackedStateEntries))
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var key in staleRateKeys)
        {
            RequestStarts.Remove(key);
            RateBucketLastTouched.Remove(key);
            RateBucketLastStarted.Remove(key);
        }

        var staleCircuitKeys = Circuits
            .Where(pair => !pair.Value.HalfOpenRequestActive
                && (pair.Value.OpenUntil is null || pair.Value.OpenUntil <= now)
                && pair.Value.ConsecutiveFailures == 0
                && now - pair.Value.LastTouchedAt >= rateInterval)
            .OrderBy(pair => pair.Value.LastTouchedAt)
            .Take(Math.Max(0, Circuits.Count - MaxTrackedStateEntries))
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var key in staleCircuitKeys) Circuits.Remove(key);
    }

    public TrendyolCircuitState CircuitFor(string key)
    {
        if (!Circuits.TryGetValue(key, out var circuit))
        {
            circuit = new TrendyolCircuitState();
            Circuits[key] = circuit;
        }
        return circuit;
    }
}

public sealed class TrendyolCircuitState
{
    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? OpenUntil { get; set; }
    // The circuit was opened by a 429 with Retry-After (a quota stop), not by failures.
    public bool OpenedForQuota { get; set; }
    public bool HalfOpenRequestActive { get; set; }
    // The request that owns the half-open probe, when it claimed it, and whether it has been sent (it holds its
    // quota token). A claimed probe that is not sent yet is still queueing for its token.
    internal object? ProbeOwner { get; set; }
    internal DateTimeOffset ProbeClaimedAt { get; set; }
    internal bool ProbeSent { get; set; }
    public DateTimeOffset LastTouchedAt { get; set; }
    // Queue phase 4: the last change not yet written to the shared store (ISharedCircuitStore).
    internal CircuitChange PendingChange { get; set; }
}
