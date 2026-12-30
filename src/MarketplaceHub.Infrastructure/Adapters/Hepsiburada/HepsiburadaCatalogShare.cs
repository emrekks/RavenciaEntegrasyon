using System.Collections.Concurrent;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

// Hepsiburada counts catalog requests per IP, so every workspace's share one quota (tenant plan 5.1, HepsiburadaRateLimitHandler). A
// workspace beside the installation's own takes a token of its own allowance (WorkspaceLimits.CatalogRequests) and one of all such
// workspaces' together before it asks for the common one, so the installation's own always finds the rest. While the limits are only counted
// (Tenants:Quotas) the tokens are taken without waiting and the log says what would have waited. The installation's own workspace, and
// everybody while no other is open, asks for the common token alone.
//
// With Hepsiburada:CatalogSharing on the numbers follow the address (HepsiburadaAddress). While the installation's own workspace asks for nothing the
// others may take twice as much, one by one and together (120 of the 150 a minute that go out, so its first request waits for
// the few that asked before it at most); while the address is slowed down they take half together.
public class HepsiburadaCatalogShare(IServiceScopeFactory scopes, TenantQuotas quotas, TimeProvider timeProvider, ILogger<HepsiburadaCatalogShare>? logger = null)
{
    // The workspace a request is sent for (HepsiburadaHttpClient.ApplyAuthentication).
    internal static readonly HttpRequestOptionsKey<Guid> WorkspaceKey = new("MarketplaceHub.Hepsiburada.Workspace");

    internal const string AllBucket = "workspaces";
    internal const string OwnBucket = "workspace-";
    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<Guid, (Place Place, long ReadAt)> kept = new();

    // PerMinute null: no allowance of its own. IsOwn: the installation's own workspace, with others beside it that its unused share is lent to.
    internal readonly record struct Place(int? PerMinute, bool IsOwn);

    public bool Enforces => quotas.Enforces;

    // The buckets the workspace asks before the common one, its own first; empty: none.
    internal static IReadOnlyList<(string Key, int PerMinute)> Buckets(Guid workspace, Place place, HepsiburadaAddress.State address)
    {
        if (place.PerMinute is not { } perMinute) return [];
        var (own, together) = address switch
        {
            { Slowed: true } => (perMinute, WorkspacePackageService.CatalogRequestPool / 2),
            { OwnAsks: false } => (perMinute * LentTimes, WorkspacePackageService.CatalogRequestPool * LentTimes),
            _ => (perMinute, WorkspacePackageService.CatalogRequestPool)
        };
        return [(KeyOf($"{OwnBucket}{workspace:N}"), own), (AllKey, together)];
    }

    internal const int LentTimes = 2;

    internal static string AllKey { get; } = KeyOf(AllBucket);

    // A refused quota of the catalog host is the IP's, so every workspace's (PlatformBlocks): its own code says so.
    internal static AdapterError NamedForCatalog(AdapterError error, Uri? uri) =>
        error.Class == AdapterErrorClass.RateLimit && HepsiburadaRateLimitHandler.BucketFor(uri)?.Name == HepsiburadaRateLimitHandler.CatalogBucket ? error with { Code = "HEPSIBURADA" + PlatformBlockPolicy.IpQuotaSuffix } : error;

    private static string KeyOf(string who) => $"hepsiburada:{who}:{HepsiburadaRateLimitHandler.CatalogBucket}";

    internal void TellWouldWait(Guid workspace, string key, TimeSpan wait) => quotas.TellWouldWaitForCatalog(workspace, key, wait);

    // A reading that fails or takes long stops no request: what was known last goes on for another minute, and
    // the common quota is asked in any case.
    internal virtual async ValueTask<Place> PlaceAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        if (kept.TryGetValue(tenantId, out var known) && timeProvider.GetElapsedTime(known.ReadAt) < KeptFor) return known.Place;
        var readAt = timeProvider.GetTimestamp();
        var (read, place) = await SideRead.TryAsync($"The Hepsiburada catalog share of workspace {tenantId}", async time =>
        {
            await using var scope = scopes.CreateTenantScope(tenantId);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (await quotas.HostBesideOthersAsync(db, time) is not { } host) return default;
            return host == tenantId ? new(null, IsOwn: true) : new Place((await quotas.LimitsAsync(db, tenantId, time))?.CatalogRequests, IsOwn: false);
        }, logger, cancellationToken);
        if (!read) place = known.Place;
        kept[tenantId] = (place, readAt);
        return place;
    }
}
