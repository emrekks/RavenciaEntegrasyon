using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Infrastructure.Adapters.Http;

namespace MarketplaceHub.Infrastructure.Adapters;

// Circuit breaker for marketplace hosts without their own resilience handler (Hepsiburada, n11,
// Pazarama, Shopify), one circuit per API family and account. Five consecutive failures (5xx, 408,
// network errors, request timeouts, a 429 naming no wait) open the circuit for 30 s; a 429 with Retry-After opens it for
// that long (at most 15 min). While open, calls are answered locally: 429 for a quota stop, so the job is deferred without losing an attempt, otherwise 503. After the
// break one probe request is let through; its result closes or reopens the circuit. It sits outside the
// marketplace's rate-limit handler, so a call refused by an open circuit never takes a quota token.
public sealed class MarketplaceCircuitBreakerHandler(MarketplaceCircuitBreakerState state, TimeProvider timeProvider) : DelegatingHandler
{
    internal const int FailureThreshold = 5;
    internal static readonly TimeSpan BreakDuration = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan MaximumQuotaBreak = TimeSpan.FromMinutes(15);

    // G11: a request that will first wait for a quota token (its rate-limit handler calls PassProbeGate once the
    // token is taken) claims the half-open probe only then, so a probe queued for minutes behind the quota no
    // longer keeps every other request out with 503s.
    internal static readonly HttpRequestOptionsKey<Func<ValueTask<HttpResponseMessage?>>> ProbeGateKey = new("MarketplaceHub.Circuit.ProbeGate");

    // Called by a rate-limit handler right after the quota token: null lets the request go, otherwise the
    // local open-circuit answer is returned instead of sending it.
    internal static ValueTask<HttpResponseMessage?> PassProbeGateAsync(HttpRequestMessage request) =>
        request.Options.TryGetValue(ProbeGateKey, out var gate) ? gate() : ValueTask.FromResult<HttpResponseMessage?>(null);

    // A background read the owner started (Pazaryeri Karşılaştırması) that paces itself on a quota answer: its 429 is not
    // recorded, so a comparison running into the marketplace's limit never opens the store's circuit for its order reads
    // and sends. Its 5xx, timeouts and network errors still count (an outage is an outage).
    internal static readonly HttpRequestOptionsKey<bool> BackgroundReadKey = new("MarketplaceHub.Circuit.BackgroundRead");

    // Every quota-paced marketplace (Hepsiburada, n11, Pazarama, PTT AVM) names the shared quota option on its requests.
    private static bool WaitsForQuota(HttpRequestMessage request) => request.Options.TryGetValue(Http.MarketplaceQuota.AcquiredKey, out _);

    // Queue phase 4: how long a probe claimed in the shared store keeps the others out (released as soon as it ends).
    internal static readonly TimeSpan SharedProbeLease = TimeSpan.FromSeconds(60);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var circuitKey = CircuitKeyFor(request);
        var circuit = state.For(circuitKey);
        var shared = state.Shared;
        // Queue phase 4: an open circuit of another process (the API, the worker before a restart) is adopted first.
        if (shared is not null && await shared.GetAsync(circuitKey, cancellationToken) is { } sharedOpen) circuit.Adopt(sharedOpen.OpenUntil, sharedOpen.ForQuota);
        var deferProbe = WaitsForQuota(request);
        if (!circuit.TryEnter(timeProvider.GetUtcNow(), deferProbe, out var probe, out var openResponse)) return openResponse!;
        // Past the break the probe is one request in all processes: one that loses the shared claim is answered locally.
        // The shared claim goes with the local probe: at once for a request that sends at once, and only at the quota gate
        // (after the token, as the local probe) for a request that first waits for quota, so a probe queued behind the
        // quota never keeps the others out (G11).
        var sharedProbe = new SharedProbe(shared, circuitKey, ScopeFor(request));
        if (probe && !await sharedProbe.TryClaimAsync())
        {
            circuit.ReleaseProbe();
            return circuit.RefusedWhileProbing();
        }
        try
        {
            var response = await SendThroughCircuitAsync(request, circuit, deferProbe, probe, sharedProbe, cancellationToken);
            await ShareAsync(shared, circuitKey, request, circuit, sharedProbe.Owner);
            return response;
        }
        catch
        {
            await ShareAsync(shared, circuitKey, request, circuit, sharedProbe.Owner);
            throw;
        }
    }

    // This request's claim of the shared probe (none without the shared store: it always succeeds).
    private sealed class SharedProbe(ISharedCircuitStore? shared, string circuitKey, string scope)
    {
        public Guid? Owner { get; private set; }

        public async Task<bool> TryClaimAsync()
        {
            if (shared is null) return true;
            var owner = Guid.NewGuid();
            if (!await shared.TryClaimProbeAsync(circuitKey, scope, owner, SharedProbeLease)) return false;
            Owner = owner;
            return true;
        }
    }

    // Writes this request's change of the circuit (opened, closed) to the shared store; a probe claim that taught nothing
    // (cancelled, refused at the quota gate) is handed back.
    private static async Task ShareAsync(ISharedCircuitStore? shared, string circuitKey, HttpRequestMessage request, MarketplaceCircuit circuit, Guid? sharedProbe)
    {
        if (shared is null) return;
        switch (circuit.TakeChange(out var openUntil, out var forQuota))
        {
            case CircuitChange.Opened:
                await shared.OpenedAsync(circuitKey, ScopeFor(request), openUntil, forQuota, sharedProbe);
                return;
            case CircuitChange.Closed:
                await shared.ClosedAsync(circuitKey, sharedProbe);
                return;
        }
        if (sharedProbe is { } owner) await shared.ReleaseProbeAsync(circuitKey, owner);
    }

    // What the shared row names, without ids or accounts: the platform host and API family.
    internal static string ScopeFor(HttpRequestMessage request) => CircuitKeyFor(request.RequestUri);

    private async Task<HttpResponseMessage> SendThroughCircuitAsync(HttpRequestMessage request, MarketplaceCircuit circuit, bool deferProbe, bool probe, SharedProbe sharedProbe, CancellationToken cancellationToken)
    {
        var refusedAtGate = false;
        // A request that waits for a quota token is sent only once its rate-limit handler passes the gate; a
        // timeout before that (the quota stayed full) says nothing about the marketplace.
        var quotaHeld = !deferProbe;
        if (deferProbe)
            request.Options.Set(ProbeGateKey, async () =>
            {
                quotaHeld = true;
                if (!circuit.TryClaimDeferredProbe(timeProvider.GetUtcNow(), out var claimed, out var refused))
                {
                    refusedAtGate = true;
                    return refused;
                }
                // The local probe, now holding its quota token, claims the shared one (queue phase 4).
                if (claimed && !await sharedProbe.TryClaimAsync())
                {
                    circuit.ReleaseProbe();
                    refusedAtGate = true;
                    return circuit.RefusedWhileProbing();
                }
                probe = claimed;
                return null;
            });
        var recorded = false;
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            // Answered locally at the gate: nothing reached the marketplace, so the circuit learns nothing.
            if (refusedAtGate)
            {
                recorded = true;
                return response;
            }
            var status = (int)response.StatusCode;
            // ADAPTOR-TY-HB-7 (owner decision, 16 Nov 2026): a 429 naming no wait counts as a failure, as in Trendyol's
            // circuit; one with a wait breaks the circuit for that wait.
            if (status == 429 && request.Options.TryGetValue(BackgroundReadKey, out var background) && background)
            {
                // Taught nothing about the store's health: a claimed probe is handed back.
                if (probe) circuit.ReleaseProbe();
            }
            else if (status == 429 && RetryAfter(response.Headers.RetryAfter) is null)
                circuit.Record(timeProvider.GetUtcNow(), succeeded: false);
            else if (status == 429)
                circuit.RecordQuota(timeProvider.GetUtcNow(), RetryAfter(response.Headers.RetryAfter));
            else
                circuit.Record(timeProvider.GetUtcNow(), succeeded: status < 500 && status != 408);
            recorded = true;
            return response;
        }
        catch (HttpRequestException)
        {
            circuit.Record(timeProvider.GetUtcNow(), succeeded: false);
            recorded = true;
            throw;
        }
        // A request timeout (the adapter's own timeout token ran out, not the caller's) counts as a failure, so a
        // hanging platform opens the circuit; the caller's cancellation or a shutdown does not.
        catch (OperationCanceledException) when (quotaHeld && CallerCancellation.IsTimeout(request, cancellationToken))
        {
            circuit.Record(timeProvider.GetUtcNow(), succeeded: false);
            recorded = true;
            throw;
        }
        finally
        {
            if (probe && !recorded) circuit.ReleaseProbe();
        }
    }

    // One circuit per API family and account: one merchant's failures or quota stop must not block every
    // other tenant's calls to the same family. A request without a known account keeps the family key.
    internal static string CircuitKeyFor(HttpRequestMessage request)
    {
        var family = CircuitKeyFor(request.RequestUri);
        return AccountKeyFor(request) is { } account ? $"{family}#{account}" : family;
    }

    // The account the request is sent for, hashed so no credential is kept in a key: the shared quota account option its
    // rate-limit handler buckets by (MarketplaceQuota.AccountKey: Pazarama's seller key, PTT AVM's store key, n11's SOAP
    // app key), n11's REST appkey header, or a Basic Authorization header (Hepsiburada, the Pazarama token call). A
    // Bearer token is never used: it rotates, and each new token would start a new circuit. Shopify needs none, as its
    // host names the shop. The circuit key already starts with the host, so the account needs no marketplace name.
    internal static string? AccountKeyFor(HttpRequestMessage request)
    {
        string? identity = null;
        if (request.Options.TryGetValue(MarketplaceQuota.AccountKey, out var account) && !string.IsNullOrWhiteSpace(account))
            identity = "account:" + account;
        else if (request.Headers.TryGetValues("appkey", out var appKeys) && appKeys.FirstOrDefault() is { } appKey && !string.IsNullOrWhiteSpace(appKey))
            identity = "n11:" + appKey;
        else if (request.Headers.Authorization is { } authorization
            && string.Equals(authorization.Scheme, "Basic", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(authorization.Parameter))
            identity = "basic:" + authorization.Parameter;
        return identity is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
    }

    // Host plus the first two path segments: one failing API family (e.g. invoice delivery that keeps
    // answering 500 for one package) must not stop the other calls to the same host.
    internal static string CircuitKeyFor(Uri? uri)
    {
        if (uri is null) return "unknown";
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 0 ? uri.Host : $"{uri.Host}/{string.Join('/', segments.Take(2))}";
    }

    private TimeSpan? RetryAfter(RetryConditionHeaderValue? header) => RetryAfterHeader.Delay(header, timeProvider.GetUtcNow());
}

// Shared (queue phase 4) when the store is registered (Worker:Resilience:SharedCircuits); otherwise this process's memory only.
public sealed class MarketplaceCircuitBreakerState(ISharedCircuitStore? shared = null)
{
    private readonly ConcurrentDictionary<string, MarketplaceCircuit> circuits = new(StringComparer.OrdinalIgnoreCase);

    internal ISharedCircuitStore? Shared { get; } = shared;

    internal MarketplaceCircuit For(string host) => circuits.GetOrAdd(host, static _ => new MarketplaceCircuit());
}

internal enum CircuitChange { None, Opened, Closed }

internal sealed class MarketplaceCircuit
{
    private readonly object sync = new();
    private int consecutiveFailures;
    private DateTimeOffset? openUntil;
    private bool openedForQuota;
    private bool probeActive;
    // Queue phase 4: the last change not yet written to the shared store.
    private CircuitChange pendingChange;

    // A shared open state (another process's) is taken over when it reaches further than this circuit's own.
    public void Adopt(DateTimeOffset sharedOpenUntil, bool forQuota)
    {
        lock (sync)
        {
            if (openUntil is { } own && own >= sharedOpenUntil) return;
            openUntil = sharedOpenUntil;
            openedForQuota = forQuota;
        }
    }

    // The local answer to a request that lost the shared probe claim: another process is probing right now.
    public HttpResponseMessage RefusedWhileProbing()
    {
        lock (sync) return OpenResponse(openedForQuota, TimeSpan.FromSeconds(5));
    }

    public CircuitChange TakeChange(out DateTimeOffset until, out bool forQuota)
    {
        lock (sync)
        {
            var change = pendingChange;
            pendingChange = CircuitChange.None;
            until = openUntil ?? DateTimeOffset.MinValue;
            forQuota = openedForQuota;
            return change == CircuitChange.Opened && openUntil is null ? CircuitChange.None : change;
        }
    }

    // deferProbe: past the break the request is let on towards its quota wait without claiming the probe;
    // TryClaimDeferredProbe claims it once the token is held.
    public bool TryEnter(DateTimeOffset now, bool deferProbe, out bool probe, out HttpResponseMessage? openResponse)
    {
        lock (sync)
        {
            probe = false;
            openResponse = null;
            if (openUntil is null) return true;
            if (now < openUntil || probeActive)
            {
                openResponse = OpenResponse(openedForQuota, openUntil.Value > now ? openUntil.Value - now : TimeSpan.FromSeconds(1));
                return false;
            }
            if (deferProbe) return true;
            probeActive = true;
            probe = true;
            return true;
        }
    }

    public bool TryClaimDeferredProbe(DateTimeOffset now, out bool probe, out HttpResponseMessage? openResponse)
    {
        lock (sync)
        {
            probe = false;
            openResponse = null;
            // Another probe closed the circuit while this request waited: it goes as an ordinary request.
            if (openUntil is null) return true;
            if (now < openUntil || probeActive)
            {
                openResponse = OpenResponse(openedForQuota, openUntil.Value > now ? openUntil.Value - now : TimeSpan.FromSeconds(1));
                return false;
            }
            probeActive = true;
            probe = true;
            return true;
        }
    }

    public void Record(DateTimeOffset now, bool succeeded)
    {
        lock (sync)
        {
            probeActive = false;
            if (succeeded)
            {
                consecutiveFailures = 0;
                if (openUntil is not null) pendingChange = CircuitChange.Closed;
                openUntil = null;
                openedForQuota = false;
                return;
            }
            consecutiveFailures++;
            if (openUntil is not null || consecutiveFailures >= MarketplaceCircuitBreakerHandler.FailureThreshold)
            {
                openUntil = now.Add(MarketplaceCircuitBreakerHandler.BreakDuration);
                openedForQuota = false;
                pendingChange = CircuitChange.Opened;
            }
        }
    }

    public void RecordQuota(DateTimeOffset now, TimeSpan? retryAfter)
    {
        lock (sync)
        {
            probeActive = false;
            if (retryAfter is not { } wait || wait <= TimeSpan.Zero) return;
            openUntil = now.Add(wait > MarketplaceCircuitBreakerHandler.MaximumQuotaBreak ? MarketplaceCircuitBreakerHandler.MaximumQuotaBreak : wait);
            openedForQuota = true;
            pendingChange = CircuitChange.Opened;
        }
    }

    public void ReleaseProbe()
    {
        lock (sync) probeActive = false;
    }

    // The fault circuit's 503 is marked as local (LocalCircuitResponse), so no adapter takes it for a server fault.
    private static HttpResponseMessage OpenResponse(bool quota, TimeSpan retryAfter) =>
        LocalCircuitResponse.Create(quota ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable, retryAfter);
}
