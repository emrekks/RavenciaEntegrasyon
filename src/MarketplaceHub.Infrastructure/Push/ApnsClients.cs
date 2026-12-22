using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Options;

namespace MarketplaceHub.Infrastructure.Push;

// The APNs client of each tenant's key, kept between passes so the connections and the signed token are reused. A tenant's credentials
// are read again after five minutes: a key saved in the panel works, and a removed one stops, without a restart. One per worker, used by
// the leader's push loop alone (one pass at a time).
public sealed class ApnsClients(IOptions<ApnsOptions> options, TimeProvider timeProvider, Func<HttpMessageHandler>? newHandler = null) : IDisposable
{
    internal static readonly TimeSpan CredentialsFor = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan PauseFor = TimeSpan.FromMinutes(15);

    private sealed record Entry(ApnsCredentials? Credentials, DateTimeOffset ReadAt);

    private readonly Dictionary<Guid, Entry> tenants = [];
    private readonly Dictionary<ApnsCredentials, ApnsClient> clients = [];
    private readonly Dictionary<ApnsCredentials, DateTimeOffset> pausedUntil = [];
    private bool saidNoKey;

    // True once per worker start, so a server without a key says so in one log line and not every 15 seconds.
    public bool FirstPassWithoutAKey() => !saidNoKey && (saidNoKey = true);

    // Null: the tenant has no usable key, or its key is paused after a refusal.
    public async Task<ApnsClient?> ForTenantAsync(AppDbContext db, PushApnsStore store, Guid tenantId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (!tenants.TryGetValue(tenantId, out var entry) || now - entry.ReadAt >= CredentialsFor)
        {
            tenants[tenantId] = entry = new(await store.ReadAsync(db, tenantId, cancellationToken), now);
            ForgetUnused();
        }
        if (entry.Credentials is not { } credentials) return null;
        if (pausedUntil.TryGetValue(credentials, out var until))
        {
            if (now < until) return null;
            pausedUntil.Remove(credentials);
        }
        if (!clients.TryGetValue(credentials, out var client))
            clients[credentials] = client = new(new ApnsTokenSource(credentials.KeyId, credentials.TeamId, credentials.PrivateKeyPem, timeProvider), options.Value.Topic, timeProvider,
                newHandler is null ? ApnsClient.NewHandler() : newHandler());
        return client.IsConfigured ? client : null;
    }

    // APNs refuses this tenant's key: nothing is sent with it for a quarter of an hour, and then over new connections with a new token
    // (Apple asks for new connections after a refused or changed key). Returns when it ends.
    public DateTimeOffset Pause(Guid tenantId)
    {
        var until = timeProvider.GetUtcNow() + PauseFor;
        if (tenants.GetValueOrDefault(tenantId)?.Credentials is not { } credentials) return until;
        pausedUntil[credentials] = until;
        if (clients.Remove(credentials, out var client)) client.Dispose();
        return until;
    }

    private void ForgetUnused()
    {
        var used = tenants.Values.Select(entry => entry.Credentials).OfType<ApnsCredentials>().ToHashSet();
        foreach (var credentials in clients.Keys.Where(key => !used.Contains(key)).ToList())
        {
            clients.Remove(credentials, out var client);
            client?.Dispose();
        }
        foreach (var credentials in pausedUntil.Keys.Where(key => !used.Contains(key)).ToList()) pausedUntil.Remove(credentials);
    }

    public void Dispose()
    {
        foreach (var client in clients.Values) client.Dispose();
        clients.Clear();
    }
}
