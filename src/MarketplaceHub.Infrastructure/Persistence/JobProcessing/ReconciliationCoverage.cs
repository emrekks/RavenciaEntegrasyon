using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// How far a reconciliation tier has read completely (SyncCursor.CoveredThrough on the tier's own cursor,
// ReconciliationTierPolicy). Only a complete pass calls this; it never moves the coverage back.
internal static class ReconciliationCoverage
{
    public static void MarkCovered(SyncCursor tierCursor, DateTimeOffset coveredThrough)
    {
        var covered = coveredThrough.ToUniversalTime();
        if (tierCursor.CoveredThrough is { } previous && previous >= covered) return;
        tierCursor.CoveredThrough = covered;
        tierCursor.BumpVersion();
    }
}
