using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// How far a reconciliation tier has read completely (SyncCursor.CoveredThrough on the tier's own cursor,
// ReconciliationTierPolicy). Only a complete pass calls this; it never moves the coverage back.
internal static class ReconciliationCoverage
{
    // A pass of a tier with a failure streak reads its usual window, which may begin after the last complete pass ended. The
    // days between were not read, so such a pass leaves the coverage where it was: its success ends the streak and the next
    // pass resumes from there (ReconciliationTierPolicy.ResumeWindowStart). A gap longer than ShortResumeCap is the daily
    // tier's to close, so it moves the coverage as before.
    public static void MarkCovered(SyncCursor tierCursor, DateTimeOffset coveredThrough, DateTimeOffset windowStart)
    {
        var covered = coveredThrough.ToUniversalTime();
        if (tierCursor.CoveredThrough is { } previous && (previous >= covered || previous < windowStart && covered - previous <= ReconciliationTierPolicy.ShortResumeCap)) return;
        tierCursor.CoveredThrough = covered;
        tierCursor.BumpVersion();
    }
}
