using Microsoft.Extensions.Caching.Memory;

namespace MarketplaceHub.Infrastructure.Persistence;

// The number of problems of each workspace, for the Admin Paneli's list and the menu's badge: the window's own count (PlatformTenantProblems), kept for a
// minute, so a list of many workspaces does not judge every one of them at each poll. The window judges anew and leaves its count here.
public sealed class PlatformTenantProblemCounts(IMemoryCache cache)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);
    private sealed record Key(Guid TenantId);

    public int? Get(Guid tenantId) => cache.TryGetValue(new Key(tenantId), out int count) ? count : null;
    public void Set(Guid tenantId, int count) => cache.Set(new Key(tenantId), count, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Lifetime, Size = 1 });

    public void Forget(Guid tenantId)
    {
        var key = new Key(tenantId);
        cache.Remove(key);
    }
}
