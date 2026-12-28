using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Which webhook addresses are the installation's own workspace's (tenant plan 5.1): the limits on deliveries run before anything is read, on
// the address alone, so the set is kept in memory. A delivery's own lookup reads it again once it is a minute old (WebhookRouteLookup).
// Until the first one, while no other workspace is open and while the limits are only counted, every address counts as the installation's,
// so all deliveries share its allowance as they always did. An address made within the last minute counts as another's.
public sealed class OwnWebhookAddresses(TenantQuotas quotas, TimeProvider timeProvider)
{
    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(1);
    private volatile IReadOnlySet<Guid>? own;
    private long readAt = long.MinValue;

    public bool IsAnothers(Guid address) => own is { } known && !known.Contains(address);

    internal async ValueTask RefreshAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        if (!quotas.Enforces) return;
        var last = Interlocked.Read(ref readAt);
        if (last != long.MinValue && timeProvider.GetElapsedTime(last) < KeptFor) return;
        // One delivery of a burst reads; the others go on with what is known.
        if (Interlocked.CompareExchange(ref readAt, timeProvider.GetTimestamp(), last) != last) return;
        if (await quotas.HostBesideOthersAsync(db, cancellationToken) is not { } host) { own = null; return; }
        using var part = db.ServeTenant(host);
        var stores = await db.PlatformConnections.AsNoTracking().Where(store => store.TenantId == host).Select(store => store.PublicId).ToListAsync(cancellationToken);
        var routes = await db.WebhookSubscriptions.AsNoTracking().Where(route => route.TenantId == host && route.RoutePublicId != null).Select(route => route.RoutePublicId!.Value).ToListAsync(cancellationToken);
        own = new HashSet<Guid>([.. stores, .. routes]);
    }
}
