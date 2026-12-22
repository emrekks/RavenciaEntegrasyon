using Microsoft.Extensions.Options;

namespace MarketplaceHub.Infrastructure.Push;

// The APNs clients of the installation's key, one per host, kept between passes so the connections and the one signed token are reused.
// One per worker. Everything but TryStartPass is used by the one running pass alone. Environment: PushEnvironments, which names the host.
public sealed class ApnsClients(ApnsKey key, IOptions<ApnsOptions> options, TimeProvider timeProvider, Func<HttpMessageHandler>? newHandler = null) : IDisposable
{
    internal static readonly TimeSpan PauseFor = TimeSpan.FromMinutes(15);

    private readonly ApnsTokenSource? token = key.Credentials is { } credentials ? new(credentials.KeyId, credentials.TeamId, credentials.PrivateKeyPem, timeProvider) : null;
    private readonly Dictionary<string, ApnsClient> clients = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> pausedUntil = new(StringComparer.Ordinal);
    private bool saidNoKey;
    private int passRunning;

    // Null while another pass of this worker runs: a push loop may outlive the leadership it began under and meet the next one's.
    public IDisposable? TryStartPass() => Interlocked.CompareExchange(ref passRunning, 1, 0) == 0 ? new Pass(this) : null;

    // False: no key is installed, or one that cannot be used. A paused key is a key.
    public bool HasKey => token is not null;

    // Why the installed key cannot be used, when it is time to log it again.
    public string? KeyProblemToLog() => key.ProblemToLog();

    // True once per worker start, so a server without a key says so in one log line and not every 15 seconds.
    public bool FirstPassWithoutAKey() => key.Problem is null && !saidNoKey && (saidNoKey = true);

    // When the host may be asked again; null: now.
    public DateTimeOffset? PausedUntil(string environment) => pausedUntil.TryGetValue(environment, out var until) && timeProvider.GetUtcNow() < until ? until : null;

    public ApnsClient For(string environment)
    {
        if (!clients.TryGetValue(environment, out var client))
            clients[environment] = client = new(token ?? throw new InvalidOperationException("No APNs key is installed."), options.Value.Topic, timeProvider, newHandler is null ? ApnsClient.NewHandler() : newHandler());
        return client;
    }

    // This host refuses the key: nothing is sent to it for a quarter of an hour, whichever tenant's push met it, and then over new
    // connections (as Apple asks after a refused key). The token stays until Apple allows a new one: signing one too soon is itself
    // refused. Returns when the pause ends.
    public DateTimeOffset Pause(string environment)
    {
        var until = pausedUntil[environment] = timeProvider.GetUtcNow() + PauseFor;
        token?.RenewWhenAllowed();
        if (clients.Remove(environment, out var client)) client.Dispose();
        return until;
    }

    public void Dispose()
    {
        foreach (var client in clients.Values) client.Dispose();
        clients.Clear();
    }

    private sealed class Pass(ApnsClients owner) : IDisposable
    {
        public void Dispose() => Volatile.Write(ref owner.passRunning, 0);
    }
}
