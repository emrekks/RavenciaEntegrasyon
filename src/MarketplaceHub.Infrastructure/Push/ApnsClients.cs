using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Options;

namespace MarketplaceHub.Infrastructure.Push;

// The APNs clients of each tenant's key, one per host, kept between passes so the connections and the signed token are reused. A tenant's
// credentials are read again after five minutes: a key saved in the panel works, and a removed one stops, without a restart. One per
// worker. Everything but TryStartPass is used by the one running pass alone.
public sealed class ApnsClients(IOptions<ApnsOptions> options, TimeProvider timeProvider, Func<HttpMessageHandler>? newHandler = null) : IDisposable
{
    internal static readonly TimeSpan CredentialsFor = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan PauseFor = TimeSpan.FromMinutes(15);

    private sealed record Entry(ApnsCredentials? Credentials, DateTimeOffset ReadAt);

    // Environment: PushEnvironments, which names the APNs host.
    private sealed record Line(ApnsCredentials Credentials, string Environment);

    private readonly Dictionary<Guid, Entry> tenants = [];
    private readonly Dictionary<ApnsCredentials, ApnsTokenSource> tokens = [];
    private readonly Dictionary<Line, ApnsClient> clients = [];
    private readonly Dictionary<Line, DateTimeOffset> pausedUntil = [];
    private bool saidNoKey;
    private int passRunning;

    // Null while another pass of this worker runs: a push loop may outlive the leadership it began under and meet the next one's.
    public IDisposable? TryStartPass() => Interlocked.CompareExchange(ref passRunning, 1, 0) == 0 ? new Pass(this) : null;

    // True once per worker start, so a server without a key says so in one log line and not every 15 seconds.
    public bool FirstPassWithoutAKey() => !saidNoKey && (saidNoKey = true);

    // False: the tenant has no key, or one that can sign nothing. A paused key is a key.
    public async Task<bool> HasKeyAsync(AppDbContext db, PushApnsStore store, Guid tenantId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (!tenants.TryGetValue(tenantId, out var entry) || now - entry.ReadAt >= CredentialsFor)
        {
            tenants[tenantId] = entry = new(await store.ReadAsync(db, tenantId, cancellationToken), now);
            ForgetUnused();
        }
        return entry.Credentials is { } credentials && Tokens(credentials).IsConfigured;
    }

    // When the host may be asked again with the tenant's key; null: now.
    public DateTimeOffset? PausedUntil(Guid tenantId, string environment) =>
        LineOf(tenantId, environment) is { } line && pausedUntil.TryGetValue(line, out var until) && timeProvider.GetUtcNow() < until ? until : null;

    // The client of a tenant that has a key (HasKeyAsync) for one host.
    public ApnsClient For(Guid tenantId, string environment)
    {
        var line = LineOf(tenantId, environment) ?? throw new InvalidOperationException("The tenant has no APNs key.");
        if (!clients.TryGetValue(line, out var client))
            clients[line] = client = new(Tokens(line.Credentials), options.Value.Topic, timeProvider, newHandler is null ? ApnsClient.NewHandler() : newHandler());
        return client;
    }

    // This host refuses the tenant's key: nothing is sent to it with the key for a quarter of an hour, and then over new connections (as
    // Apple asks after a refused key). The token stays until Apple allows a new one: signing one too soon is itself refused. Returns when
    // the pause ends.
    public DateTimeOffset Pause(Guid tenantId, string environment)
    {
        var until = timeProvider.GetUtcNow() + PauseFor;
        if (LineOf(tenantId, environment) is not { } line) return until;
        pausedUntil[line] = until;
        Tokens(line.Credentials).RenewWhenAllowed();
        if (clients.Remove(line, out var client)) client.Dispose();
        return until;
    }

    private Line? LineOf(Guid tenantId, string environment) => tenants.GetValueOrDefault(tenantId)?.Credentials is { } credentials ? new(credentials, environment) : null;

    private ApnsTokenSource Tokens(ApnsCredentials credentials)
    {
        if (!tokens.TryGetValue(credentials, out var source))
            tokens[credentials] = source = new(credentials.KeyId, credentials.TeamId, credentials.PrivateKeyPem, timeProvider);
        return source;
    }

    private void ForgetUnused()
    {
        var used = tenants.Values.Select(entry => entry.Credentials).OfType<ApnsCredentials>().ToHashSet();
        foreach (var line in clients.Keys.Where(line => !used.Contains(line.Credentials)).ToList())
        {
            clients.Remove(line, out var client);
            client?.Dispose();
        }
        foreach (var line in pausedUntil.Keys.Where(line => !used.Contains(line.Credentials)).ToList()) pausedUntil.Remove(line);
        foreach (var credentials in tokens.Keys.Where(key => !used.Contains(key)).ToList()) tokens.Remove(credentials);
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
