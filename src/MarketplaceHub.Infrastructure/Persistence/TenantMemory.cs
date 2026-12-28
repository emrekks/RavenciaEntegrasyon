using System.Collections.Concurrent;

namespace MarketplaceHub.Infrastructure.Persistence;

// The answers a summary keeps in the server's memory, the workspace's id first in each key (tenant plan 5.1, gap 17).
internal static class TenantMemory
{
    internal const int Kept = 1000;

    // Called before an answer is kept. A full memory drops what ran out, whoever's it is, and the answers of the workspace that adds one, once
    // they are Kept themselves: no workspace's good answers are dropped for another's.
    internal static void MakeRoom<T>(ConcurrentDictionary<string, T> memory, Guid tenantId, Func<T, bool> ranOut)
    {
        if (memory.Count <= Kept) return;
        foreach (var (key, answer) in memory) if (ranOut(answer)) memory.TryRemove(key, out _);
        var own = memory.Keys.Where(key => key.StartsWith($"{tenantId:N}|", StringComparison.Ordinal)).ToList();
        if (own.Count >= Kept) foreach (var key in own) memory.TryRemove(key, out _);
    }
}
