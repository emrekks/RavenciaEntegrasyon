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
public class HepsiburadaCatalogShare(IServiceScopeFactory scopes, TenantQuotas quotas, TimeProvider timeProvider, ILogger<HepsiburadaCatalogShare>? logger = null)
{
    // The workspace a request is sent for (HepsiburadaHttpClient.ApplyAuthentication).
    internal static readonly HttpRequestOptionsKey<Guid> WorkspaceKey = new("MarketplaceHub.Hepsiburada.Workspace");

    internal const string AllBucket = "workspaces";
    internal const string OwnBucket = "workspace-";
    private static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<Guid, (int? PerMinute, long ReadAt)> kept = new();

    public bool Enforces => quotas.Enforces;

    // The buckets the workspace asks before the common one, its own first; empty: none.
    internal async ValueTask<IReadOnlyList<(string Key, int PerMinute)>> BucketsAsync(Guid workspace, CancellationToken cancellationToken) =>
        await PerMinuteAsync(workspace, cancellationToken) is { } perMinute
            ? [(KeyOf($"{OwnBucket}{workspace:N}"), perMinute), (KeyOf(AllBucket), WorkspacePackageService.CatalogRequestPool)] : [];

    // A refused quota of the catalog host is the IP's, so every workspace's (PlatformBlocks): its own code says so.
    internal static AdapterError NamedForCatalog(AdapterError error, Uri? uri) =>
        error.Class == AdapterErrorClass.RateLimit && HepsiburadaRateLimitHandler.BucketFor(uri)?.Name == HepsiburadaRateLimitHandler.CatalogBucket ? error with { Code = "HEPSIBURADA" + PlatformBlockPolicy.IpQuotaSuffix } : error;

    private static string KeyOf(string who) => $"hepsiburada:{who}:{HepsiburadaRateLimitHandler.CatalogBucket}";

    internal void TellWouldWait(Guid workspace, string key, TimeSpan wait) => quotas.TellWouldWaitForCatalog(workspace, key, wait);

    // Null: no allowance of its own.
    internal virtual async ValueTask<int?> PerMinuteAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        if (kept.TryGetValue(tenantId, out var known) && timeProvider.GetElapsedTime(known.ReadAt) < KeptFor) return known.PerMinute;
        var readAt = timeProvider.GetTimestamp();
        try
        {
            await using var scope = scopes.CreateTenantScope(tenantId);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var perMinute = await quotas.HostBesideOthersAsync(db, cancellationToken) is { } host && host != tenantId
                && await quotas.LimitsAsync(db, tenantId, cancellationToken) is { } limits ? limits.CatalogRequests : (int?)null;
            kept[tenantId] = (perMinute, readAt);
            return perMinute;
        }
        catch (Exception exception) when (exception is Npgsql.NpgsqlException or TimeoutException)
        {
            // What was known last goes on; the common quota is asked in any case.
            logger?.LogWarning(exception, "The Hepsiburada catalog share of workspace {TenantId} could not be read", tenantId);
            return known.PerMinute;
        }
    }
}
