using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace MarketplaceHub.Infrastructure.Persistence;

// The number of problems of each workspace, for the Admin Paneli's list and the menu's badge: the window's own count (PlatformTenantProblems), kept for a
// minute, so a list of many workspaces does not judge every one of them at each poll. The window judges anew and leaves its count here.
public sealed class PlatformTenantProblemCounts(IMemoryCache cache)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);
    private sealed record Key(Guid TenantId);
    // One entry per workspace of the installation.
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> gates = new();

    public int? Get(Guid tenantId) => cache.TryGetValue(new Key(tenantId), out int count) ? count : null;
    public void Set(Guid tenantId, int count) => cache.Set(new Key(tenantId), count, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Lifetime, Size = 1 });

    // Of the polls that find no count at once, one judges and the others take what it found.
    public async Task<int> GetOrJudgeAsync(Guid tenantId, Func<Task<int>> judge, CancellationToken cancellationToken)
    {
        if (Get(tenantId) is { } known) return known;
        var gate = gates.GetOrAdd(tenantId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (Get(tenantId) is { } found) return found;
            var count = await judge();
            Set(tenantId, count);
            return count;
        }
        finally { gate.Release(); }
    }

    public void Forget(Guid tenantId)
    {
        var key = new Key(tenantId);
        cache.Remove(key);
    }
}
