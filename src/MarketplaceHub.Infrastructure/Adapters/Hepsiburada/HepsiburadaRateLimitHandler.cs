using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

// Hepsiburada's quotas are shared by the API process and every worker, so each request takes a token from a
// PostgreSQL bucket shared by all of them. The order services allow 1,000 requests a second; the panel keeps far
// below that. Catalog and listing (price and stock) calls follow their own documented minute quotas.
//
// Y3: the catalog (mpop) quota is documented per IP ("180 istek/1 dakika" for each IP, Katalog Ürün Giriş Önemli
// Bilgiler), not per merchant. Every Hepsiburada account the panel serves leaves through the same egress IP (one
// server), so they share one catalog bucket. The other buckets stay per account.
//
// Product updates (mpop ticket-api, upload and status) have a tighter documented quota of their own, also per IP ("100 istek/1
// dakika", Ürün Güncelleme Önemli Bilgiler). They take a token of the shared product-update bucket besides the catalog one.
// Hepsiburada:ProductUpdateQuota says whether that bucket only counts its requests (shadow, the default) or also holds back
// what is over the quota (enforce).
//
// Hepsiburada:CatalogPacing says how the catalog bucket hands its tokens out: "burst" (the default) up to 36 at once and 144 a minute after
// that, "even" one every 0.4 s, 150 a minute (tenant plan 5.2: a burst of many accounts from one IP is what may get the IP blocked).
//
// Hepsiburada:CatalogSharing "on": a request refused by the quota (429) marks the address, and every process asks at half the pace for the half hour
// after it (HepsiburadaAddress). The panel stays under the documented numbers by itself, so a refusal says the real ones are lower.
public sealed class HepsiburadaRateLimitHandler(
    TimeProvider timeProvider,
    ISharedRateLimiter? sharedLimiter = null,
    ILogger<HepsiburadaRateLimitHandler>? logger = null,
    IOptions<HepsiburadaOptions>? options = null,
    HepsiburadaCatalogShare? share = null,
    HepsiburadaAddress? address = null,
    HepsiburadaCatalogPlaces? places = null) : DelegatingHandler
{
    // Invoked once the request has its quota token, right before it is sent; the caller starts the request
    // timeout there, so time spent waiting for the quota is not counted as a timeout.
    public static readonly HttpRequestOptionsKey<Action> QuotaAcquiredKey = Http.MarketplaceQuota.AcquiredKey;

    internal const string CatalogBucket = "catalog";
    internal const string EgressScope = "egress";
    internal const string ProductUpdateBucket = "product-update";
    private const int CatalogLimitPerMinute = 180;
    private const int ProductUpdateLimitPerMinute = 100;
    // "even": no five seconds hold more than 13 requests, no minute more than 151.
    internal static readonly TimeSpan CatalogEvenSpacing = TimeSpan.FromSeconds(0.4);
    // Enforced, one update every 0.9 s, at most 67 in any minute. An update takes its own token first and then waits for the catalog's, one at a
    // time in each process: a request that holds a token and still waits is sent in a later minute than its token's, and so arrives one that is on
    // its way (HepsiburadaCatalogPlaces). The quota keeps room for all of them.
    internal static readonly TimeSpan ProductUpdateEvenSpacing = TimeSpan.FromSeconds(0.9);
    private static readonly SemaphoreSlim ProductUpdateGate = new(1, 1);
    // A count that takes longer than this is given up: counting never holds a request back.
    private static readonly TimeSpan CountTimeout = TimeSpan.FromSeconds(2);
    // Counting only: a bucket no real traffic can empty, so every request is written to the usage table and none waits.
    private static readonly (double Capacity, double TokensPerSecond) CountOnly = (1_000_000, 1_000_000);

    // D17: when the shared limiter cannot be reached, a catalog call does not go out unthrottled. This process spaces its catalog calls so far
    // apart that six processes (four workers, and two API copies while a deploy hands over) stay under the quota beside what the shared
    // bucket still hands out to those that reach it.
    internal static readonly TimeSpan CatalogFallbackSpacing = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan ProductUpdateFallbackSpacing = TimeSpan.FromMinutes(1);
    // One that waits for its place asks the shared limiter again this often: at these spacings nobody may wait on for a failure that is over.
    internal static readonly TimeSpan LimiterRetry = TimeSpan.FromSeconds(5);

    private readonly bool enforceProductUpdateQuota = HepsiburadaOptions.EnforcesProductUpdateQuota(options?.Value.ProductUpdateQuota);

    // Slowed down: half of the quota, one by one.
    private static readonly (double Capacity, double TokensPerSecond) SlowCatalogShape = SharedRateLimits.ForSpacing(2 * CatalogEvenSpacing);
    private static readonly (double Capacity, double TokensPerSecond) ProductUpdateShape = SharedRateLimits.ForSpacing(ProductUpdateEvenSpacing);
    private readonly (double Capacity, double TokensPerSecond) catalogShape = HepsiburadaOptions.PacesCatalogEvenly(options?.Value.CatalogPacing)
        ? SharedRateLimits.ForSpacing(CatalogEvenSpacing) : SharedRateLimits.ForWindow(CatalogLimitPerMinute, TimeSpan.FromMinutes(1));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var onCatalog = sharedLimiter is not null && BucketFor(request.RequestUri)?.Name == CatalogBucket;
        // Before the product update gate and the common bucket: a workspace waiting for its own allowance keeps nobody else waiting.
        var ofOther = onCatalog && share is not null && await WaitShareAsync(sharedLimiter!, share, request, cancellationToken);
        using var place = new HepsiburadaCatalogPlaces.Place(places);
        if (ofOther) await WaitingAsync(QuotaKey(request, CatalogBucket), place.EnterAsOtherAsync(cancellationToken));
        await TakeTokensAsync(request, place, cancellationToken);
        // The request before is answered: its place is free, and the next one stands in line without one like any other.
        request.Options.Set(MarketplaceRedirectHandler.BeforeHopKey, (next, time) =>
        {
            place.GiveBack();
            return TakeTokensAsync(next, place, time);
        });
        // The circuit's half-open probe is claimed only now that the token is held (G11).
        if (await MarketplaceCircuitBreakerHandler.PassProbeGateAsync(request) is { } refused) return refused;
        if (request.Options.TryGetValue(QuotaAcquiredKey, out var onQuotaAcquired)) onQuotaAcquired();
        HttpResponseMessage response;
        try { response = await base.SendAsync(request, cancellationToken); }
        catch (OperationCanceledException)
        {
            place.GiveBackLater();
            throw;
        }
        // The test host's refusal says nothing of the real one's quota.
        if (onCatalog && address is { Shares: true } && response.StatusCode == HttpStatusCode.TooManyRequests && request.RequestUri!.Host.StartsWith("mpop.", StringComparison.OrdinalIgnoreCase))
        {
            logger?.LogWarning("Hepsiburada refused the address's catalog quota; for {Minutes} minutes every process asks at half its pace", HepsiburadaAddress.SlowFor.TotalMinutes);
            await MarkAsync(sharedLimiter!, HepsiburadaAddress.RefusedKey, CancellationToken.None);
        }
        return response;
    }

    // The common tokens of one request to that address: also of one that follows a redirect (Hepsiburada counts that one too).
    private async Task TakeTokensAsync(HttpRequestMessage request, HepsiburadaCatalogPlaces.Place place, CancellationToken cancellationToken)
    {
        if (sharedLimiter is not null && enforceProductUpdateQuota && IsProductUpdate(request.RequestUri))
        {
            await WaitProductUpdateAsync(sharedLimiter, request, place, cancellationToken);
        }
        else if (sharedLimiter is not null && BucketFor(request.RequestUri) is { } bucket)
        {
            // A missing limiter does not stop marketplace traffic: the requests are spaced in this process instead.
            if (bucket.Name == CatalogBucket) await WaitCatalogAsync(sharedLimiter, request, place, cancellationToken);
            else if (SharedRateLimits.ForWindow(bucket.LimitPerMinute, TimeSpan.FromMinutes(1)) is var shape && !await TakeTokenAsync(sharedLimiter, request, bucket.Name, shape, cancellationToken))
                await SharedRateLimits.WaitLocallyAsync(QuotaKey(request, bucket.Name), shape, timeProvider, cancellationToken);
            if (IsProductUpdate(request.RequestUri)) await CountProductUpdateAsync(sharedLimiter, request, cancellationToken);
        }
    }

    private ValueTask<HepsiburadaAddress.State> AddressAsync(CancellationToken cancellationToken) =>
        address?.StateAsync(cancellationToken) ?? ValueTask.FromResult(new HepsiburadaAddress.State(OwnAsks: true, Slowed: false));

    // The limiter with the bucket's numbers as the address stands at each asking, not as it stood when the wait began: one that waits on with the
    // earlier numbers would refill everybody's bucket at the earlier pace.
    private ISharedRateLimiter Following(ISharedRateLimiter limiter, Func<HepsiburadaAddress.State, (double Capacity, double TokensPerSecond)> numbers) =>
        address is { Shares: true } ? new CurrentNumbers(limiter, address, numbers) : limiter;

    private sealed class CurrentNumbers(ISharedRateLimiter limiter, HepsiburadaAddress address, Func<HepsiburadaAddress.State, (double Capacity, double TokensPerSecond)> numbers) : ISharedRateLimiter
    {
        public async ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken)
        {
            var (now, perSecond) = numbers(await address.StateAsync(cancellationToken));
            return await limiter.TryTakeAsync(key, now, perSecond, cancellationToken);
        }
    }

    // A mark for the other processes, in the limiter's per-minute counts: nobody waits for it, and one that is lost changes nothing for the request.
    private async Task MarkAsync(ISharedRateLimiter limiter, string key, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CountTimeout);
        await ReachedAsync(CatalogBucket, async () => await limiter.TryTakeAsync(key, CountOnly.Capacity, CountOnly.TokensPerSecond, timeout.Token), cancellationToken);
    }

    // The tokens a workspace beside the installation's own takes before the common one (HepsiburadaCatalogShare); true for such a workspace.
    private async Task<bool> WaitShareAsync(ISharedRateLimiter limiter, HepsiburadaCatalogShare shares, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!request.Options.TryGetValue(HepsiburadaCatalogShare.WorkspaceKey, out var workspace)) return false;
        var place = await shares.PlaceAsync(workspace, cancellationToken);
        // What the installation's own workspace leaves unused is lent out only while it asks for nothing.
        if (place.IsOwn && address is { Shares: true }) await MarkAsync(limiter, HepsiburadaAddress.OwnAskedKey, cancellationToken);
        var buckets = HepsiburadaCatalogShare.Buckets(workspace, place, place.PerMinute is null ? default : await AddressAsync(cancellationToken));
        for (var index = 0; index < buckets.Count; index++)
        {
            var (asked, (key, perMinute)) = (index, buckets[index]);
            var shape = SharedRateLimits.ForWindow(perMinute, TimeSpan.FromMinutes(1));
            if (shares.Enforces)
            {
                var numbers = Following(limiter, state => SharedRateLimits.ForWindow(HepsiburadaCatalogShare.Buckets(workspace, place, state)[asked].PerMinute, TimeSpan.FromMinutes(1)));
                // Unreachable: a workspace a third of its allowance, all of them together every second place of the catalog's, so the installation's
                // own always finds one.
                var spacing = key == HepsiburadaCatalogShare.AllKey ? 2 * CatalogFallbackSpacing : TimeSpan.FromSeconds(3 / shape.TokensPerSecond);
                await WaitOrSpaceAsync(numbers, key, shape, spacing, cancellationToken);
                continue;
            }
            Jobs.JobQuotaScope.Current?.Record(key);
            var wait = TimeSpan.Zero;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CountTimeout);
            await ReachedAsync(CatalogBucket, async () => wait = await limiter.TryTakeAsync(key, shape.Capacity, shape.TokensPerSecond, timeout.Token), cancellationToken);
            if (wait > TimeSpan.Zero) shares.TellWouldWait(workspace, key, wait);
        }
        return buckets.Count > 0;
    }

    private async Task WaitCatalogAsync(ISharedRateLimiter limiter, HttpRequestMessage request, HepsiburadaCatalogPlaces.Place place, CancellationToken cancellationToken)
    {
        var key = QuotaKey(request, CatalogBucket);
        var asking = new HepsiburadaCatalogPlaces.Asking(Following(limiter, state => state.Slowed ? SlowCatalogShape : catalogShape), key, place);
        await WaitOrSpaceAsync(asking, key, catalogShape, CatalogFallbackSpacing, cancellationToken, place);
    }

    // The bucket's token; while the shared limiter cannot be reached, this process's next free place of that spacing. No place is reserved:
    // whoever waits asks the limiter again first, so the waiting ends with the failure and one that gave up holds nobody back.
    private async Task WaitOrSpaceAsync(ISharedRateLimiter limiter, string key, (double Capacity, double TokensPerSecond) shape, TimeSpan spacing, CancellationToken cancellationToken,
        HepsiburadaCatalogPlaces.Place? place = null)
    {
        for (var first = true; ; first = false)
        {
            if (await ReachedAsync(CatalogBucket, () => SharedRateLimits.WaitAsync(limiter, key, shape, timeProvider, cancellationToken), cancellationToken, tell: first)) return;
            // With the way free first: a turn of the spacing that then waited would be sent beside the next one's.
            if (place is not null) await place.HoldAsync(cancellationToken);
            var wait = SharedRateLimits.TakeLocalSlot(key, spacing, timeProvider.GetUtcNow());
            if (wait <= TimeSpan.Zero) return;
            place?.GiveBack();
            await WaitFallbackAsync(wait, cancellationToken);
        }
    }

    // A wait in this process counts like any other wait for the bucket (the job's token wait and the quota-aware lease see it).
    private async Task WaitingAsync(string key, Task until)
    {
        if (until.IsCompletedSuccessfully) return;
        var waitStarted = timeProvider.GetTimestamp();
        var waiter = Jobs.QuotaPressure.Shared.BeginWait(key, timeProvider.GetUtcNow());
        try { await until; }
        finally
        {
            waiter.End(timeProvider.GetUtcNow());
            Jobs.JobQuotaScope.RecordTokenWait(timeProvider.GetElapsedTime(waitStarted));
        }
    }

    // Enforce: both tokens, behind this process's gate. A request waiting at the gate waits for the update bucket like any other
    // waiter of a bucket (the job's token wait and the quota-aware lease see it).
    private async Task WaitProductUpdateAsync(ISharedRateLimiter limiter, HttpRequestMessage request, HepsiburadaCatalogPlaces.Place place, CancellationToken cancellationToken)
    {
        await WaitingAsync(QuotaKey(request, ProductUpdateBucket), ProductUpdateGate.WaitAsync(cancellationToken));
        try
        {
            for (var first = true; !await TakeTokenAsync(limiter, request, ProductUpdateBucket, ProductUpdateShape, cancellationToken, tell: first); first = false)
            {
                // Unreachable: this process's place, taken after the catalog's wait (only one update passes the gate at a time), so that no two leave
                // closer together than the spacing.
                var key = QuotaKey(request, ProductUpdateBucket);
                var wait = SharedRateLimits.LocalSlotIn(key, timeProvider.GetUtcNow());
                if (wait <= TimeSpan.Zero)
                {
                    await WaitCatalogAsync(limiter, request, place, cancellationToken);
                    SharedRateLimits.TakeLocalSlot(key, ProductUpdateFallbackSpacing, timeProvider.GetUtcNow());
                    return;
                }
                await WaitFallbackAsync(wait, cancellationToken);
            }
            await WaitCatalogAsync(limiter, request, place, cancellationToken);
            // Should the limiter fail right now, the next one's place counts from this one.
            SharedRateLimits.TakeLocalSlot(QuotaKey(request, ProductUpdateBucket), ProductUpdateFallbackSpacing, timeProvider.GetUtcNow());
        }
        finally { ProductUpdateGate.Release(); }
    }

    // True when the token was taken, false when the shared limiter could not be reached.
    private Task<bool> TakeTokenAsync(ISharedRateLimiter limiter, HttpRequestMessage request, string bucket, (double Capacity, double TokensPerSecond) shape, CancellationToken cancellationToken, bool tell = true) =>
        ReachedAsync(bucket, () => SharedRateLimits.WaitAsync(limiter, QuotaKey(request, bucket), shape, timeProvider, cancellationToken), cancellationToken, tell);

    // Shadow: the request is counted (and its bucket recorded for the quota card) and goes on at once, whatever the answer.
    private async Task CountProductUpdateAsync(ISharedRateLimiter limiter, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var key = QuotaKey(request, ProductUpdateBucket);
        Jobs.JobQuotaScope.Current?.Record(key);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CountTimeout);
        await ReachedAsync(ProductUpdateBucket, async () => await limiter.TryTakeAsync(key, CountOnly.Capacity, CountOnly.TokensPerSecond, timeout.Token), cancellationToken);
    }

    // Whether the shared limiter answered; the caller's own cancellation goes on up.
    private async Task<bool> ReachedAsync(string bucket, Func<Task> ask, CancellationToken cancellationToken, bool tell = true)
    {
        try
        {
            await ask();
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (tell) logger?.LogWarning(exception, "Shared Hepsiburada rate limiter unavailable for the {Bucket} bucket", bucket);
            return false;
        }
    }

    // Queue phase 0: the in-process spacing counts as a token wait of the running job. Not longer than until the limiter is asked again, and
    // never less than the shared bucket's shortest wait.
    private async Task WaitFallbackAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        var waitStarted = timeProvider.GetTimestamp();
        try { await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(wait.TotalMilliseconds, 10, LimiterRetry.TotalMilliseconds)), timeProvider, cancellationToken); }
        finally { Jobs.JobQuotaScope.RecordTokenWait(timeProvider.GetElapsedTime(waitStarted)); }
    }

    // A product update call (upload or status) on the catalog host.
    internal static bool IsProductUpdate(Uri? uri) =>
        uri is not null && uri.Host.StartsWith("mpop", StringComparison.OrdinalIgnoreCase) && HepsiburadaHttpClient.IsProductUpdatePath(uri.AbsolutePath);

    internal static (string Name, int LimitPerMinute)? BucketFor(Uri? uri)
    {
        var host = uri?.Host ?? "";
        string? name = null;
        if (host.StartsWith("oms-", StringComparison.OrdinalIgnoreCase)) name = "oms";
        else if (host.StartsWith("mpop", StringComparison.OrdinalIgnoreCase)) name = CatalogBucket;
        else if (host.StartsWith("listing-", StringComparison.OrdinalIgnoreCase)) name = "listing";
        // C18: the ask-to-seller (questions) host had no bucket at all. Its quota is not documented, so a
        // conservative 60 a minute is shared by the API and every worker.
        else if (host.StartsWith("api-asktoseller", StringComparison.OrdinalIgnoreCase)) name = "asktoseller";
        // The finance (muhasebe) host documents no quota either: the same cautious bucket.
        else if (host.StartsWith("mpfinance", StringComparison.OrdinalIgnoreCase)) name = "finance";
        return name is not null && LimitPerMinute(name) is { } limit ? (name, limit) : null;
    }

    // Each bucket's requests a minute (the quota card reads the same numbers).
    internal static int? LimitPerMinute(string bucket) => bucket switch
    {
        "oms" => 600,
        CatalogBucket => CatalogLimitPerMinute,
        ProductUpdateBucket => ProductUpdateLimitPerMinute,
        "listing" => 100,
        "asktoseller" => 60,
        "finance" => 60,
        _ => null
    };

    // The catalog and product update buckets are one per egress IP (shared by every account); the others are one per account.
    internal static string QuotaKey(HttpRequestMessage request, string bucket) =>
        bucket is CatalogBucket or ProductUpdateBucket ? $"hepsiburada:{EgressScope}:{bucket}" : $"hepsiburada:{AccountKey(request)}:{bucket}";

    private static string AccountKey(HttpRequestMessage request)
    {
        var authorization = request.Headers.Authorization?.ToString();
        return string.IsNullOrWhiteSpace(authorization)
            ? "shared"
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(authorization)))[..16];
    }
}
