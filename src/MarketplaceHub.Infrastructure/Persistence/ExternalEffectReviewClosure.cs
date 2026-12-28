using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The checks that wait for review because no read could tell an action's outcome (ExternalEffectUnresolvedNotice), closed
// once the action's own problem record closed: the outcome showed later, so nothing is left to review (the owner's rule: a
// later success drops the old failure). The check becomes CANCELLED with Code, as every stopped job a later result answers
// (ScheduledReadSupersession), and the issue sync then closes the record that stood for the waiting check. A record closed
// for its age alone (STALE) says nothing about the outcome: its check stays with the owner.
internal static class ExternalEffectReviewClosure
{
    public const string Code = "EXTERNAL_EFFECT_SETTLED_LATER";
    private const string Summary = "Sonucu doğrulanamayan işlemin sonucu sonradan belli oldu; bu inceleme kapatıldı.";
    private const string KeyPrefix = "effect-reconcile:";

    // Returns how many checks it closed. Judged from the stored records, so a check whose record closed another way, or in a
    // pass that was cut off, is closed too.
    public static async Task<int> CloseAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var waiting = await db.IntegrationJobs.AcrossTenants("IntegrationJob@ExternalEffectReviewClosure.CloseAsync").AsNoTracking()
            .Where(x => x.JobType == MarketplaceJobTypes.ExternalEffectReconcile && x.Status == JobStatus.ManualReview && x.LastErrorCode == ReturnPendingStockPolicy.UnresolvedCode)
            .Select(x => new { x.Id, x.TenantId, x.JobDedupKey })
            .ToListAsync(cancellationToken);
        var closed = new Dictionary<Guid, int>();
        foreach (var tenant in waiting.GroupBy(x => x.TenantId))
        {
            using var part = db.ServeTenant(tenant.Key);
            var checks = tenant.Select(x => (x.Id, IssueKey: IssueKey(x.JobDedupKey))).Where(x => x.IssueKey is not null).ToList();
            var keys = checks.Select(x => x.IssueKey!).Distinct().ToArray();
            var settled = await db.OperationalIssues.AsNoTracking()
                .Where(x => x.TenantId == tenant.Key && keys.Contains(x.DedupeKey) && x.Status == IssueStatus.Resolved
                    && (x.ResolutionKind == null || x.ResolutionKind != OperationalIssueKinds.ResolvedStale))
                .Select(x => x.DedupeKey)
                .ToListAsync(cancellationToken);
            var ids = checks.Where(x => settled.Contains(x.IssueKey!)).Select(x => x.Id).ToArray();
            if (ids.Length == 0) continue;
            // Only while it still waits: one the owner ran again meanwhile is left to its run.
            closed[tenant.Key] = await Jobs.JobStateMachine.CancelWhereAsync(
                db.IntegrationJobs.Where(x => x.TenantId == tenant.Key && ids.Contains(x.Id) && x.Status == JobStatus.ManualReview && x.LastErrorCode == ReturnPendingStockPolicy.UnresolvedCode),
                now.ToUniversalTime(), Code, Summary, keepEarlierCompletedAt: true, cancellationToken);
        }
        await Jobs.JobStateMachine.PublishBulkAsync(db, closed, now, JobStatus.Cancelled, cancellationToken);
        return closed.Values.Sum();
    }

    // The problem record of the effect a check is for ("effect-reconcile:{effect}", ":2" and on for a later check).
    internal static string? IssueKey(string jobDedupKey) =>
        jobDedupKey.StartsWith(KeyPrefix, StringComparison.Ordinal) && Guid.TryParseExact(jobDedupKey[KeyPrefix.Length..].Split(':')[0], "N", out var effectId)
            ? ExternalEffectIssues.Key(effectId) : null;
}
