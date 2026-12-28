using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// Which webhook addresses are the installation's own workspace's (tenant plan 5.1): the limits on deliveries run before anything is read, on
// the address alone, so the set is kept in memory. A delivery's own lookup reads it again once it is a minute old (WebhookRouteLookup).
// Until the first one, while no other workspace is open and while the limits are only counted, every address counts as the installation's,
// so all deliveries share its allowance as they always did. An address made within the last minute counts as another's.
public sealed class OwnWebhookAddresses(TenantQuotas quotas, TimeProvider timeProvider, IServiceScopeFactory scopes, ILogger<OwnWebhookAddresses>? logger = null)
{
    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestRead = TimeSpan.FromSeconds(2);
    private volatile IReadOnlySet<Guid>? own;
    private long readAt = long.MinValue;

    public bool IsAnothers(Guid address) => own is { } known && !known.Contains(address);

    // On its own time and in scopes of its own: anybody may send to an address, so neither a sender who hangs up nor one who is signed in
    // somewhere else may spoil the reading. A failed one keeps what is known, never the delivery, and the next delivery reads again.
    internal async ValueTask RefreshAsync()
    {
        if (!quotas.Enforces) return;
        var last = Interlocked.Read(ref readAt);
        if (last != long.MinValue && timeProvider.GetElapsedTime(last) < KeptFor) return;
        // One delivery of a burst reads; the others go on with what is known.
        var started = timeProvider.GetTimestamp();
        if (Interlocked.CompareExchange(ref readAt, started, last) != last) return;
        try
        {
            using var time = new CancellationTokenSource(LongestRead);
            own = await ReadAsync(time.Token);
        }
        catch (Exception exception) when (exception is Npgsql.NpgsqlException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            Interlocked.CompareExchange(ref readAt, last, started);
            logger?.LogWarning(exception, "The installation's own webhook addresses could not be read; the known ones stay");
        }
    }

    private async Task<IReadOnlySet<Guid>?> ReadAsync(CancellationToken cancellationToken)
    {
        await using var any = scopes.CreateAsyncScope();
        if (await quotas.HostBesideOthersAsync(any.ServiceProvider.GetRequiredService<AppDbContext>(), cancellationToken) is not { } host) return null;
        await using var scope = scopes.CreateTenantScope(host);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stores = await db.PlatformConnections.AsNoTracking().Where(store => store.TenantId == host).Select(store => store.PublicId).ToListAsync(cancellationToken);
        var routes = await db.WebhookSubscriptions.AsNoTracking().Where(route => route.TenantId == host && route.RoutePublicId != null).Select(route => route.RoutePublicId!.Value).ToListAsync(cancellationToken);
        return new HashSet<Guid>([.. stores, .. routes]);
    }
}
