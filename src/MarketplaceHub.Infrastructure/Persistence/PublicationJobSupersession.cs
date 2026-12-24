using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A product publish or approval check that ended blocked or in manual review (O4 of the 2 Nov 2026 catalog review: 65 of
// 85 such jobs live) is closed once a later publish or approval check of the same listing profile (one product on one
// connection) succeeded: the later send went out and the old failure no longer stands for anything, but it stayed in the
// job queue and in the "inceleme gerekli" counts for good, because a new send only retires jobs of its own dedup key.
// It becomes CANCELLED with the code SUPERSEDED_BY_LATER_SUCCESS, the way ScheduledReadSupersession closes old reads.
// Only BLOCKED and MANUAL_REVIEW jobs of the two job types with a strictly later SUCCEEDED job of the same tenant,
// connection and profile are touched, so the pass is idempotent: a closed job is not BLOCKED or MANUAL_REVIEW any more.
public static class PublicationJobSupersession
{
    public const string Code = "SUPERSEDED_BY_LATER_SUCCESS";

    // The sync cursor that keeps where each connection's sweep stopped (FailedJobSweep).
    internal const string CursorResource = "PUBLICATION_SUPERSESSION";

    internal static readonly string[] JobTypes = [MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductApprovalReconcile];

    // Checks that finished without a yes: the marketplace holds the product nowhere, or a late re-read changed or learned nothing.
    internal static readonly string[] NoAnswerCodes =
    [
        NotFoundCode, ProductJobService.LateReadUnchangedCode, ProductJobService.LateReadInReviewCode, ProductJobService.LateReadUnreadCode, ProductJobService.LateReadStoppedCode
    ];

    // An approval check that ended because the marketplace has the product on none of its lists.
    internal const string NotFoundCode = "PRODUCT_NOT_FOUND_ON_MARKETPLACE";

    // What such a check adds to the key of the jobs it answers (ProductJobService.ResetMissingPublication).
    internal const string NotFoundKeyMark = ":not-found:";

    public static bool Supersedes(
        (Guid ConnectionId, string JobType, Guid ProfileId, JobStatus Status, DateTimeOffset CreatedAt) failed,
        (Guid ConnectionId, string JobType, Guid ProfileId, JobStatus Status, DateTimeOffset CreatedAt) later) =>
        failed.Status is JobStatus.Blocked or JobStatus.ManualReview
        && later.Status == JobStatus.Succeeded
        && failed.ConnectionId == later.ConnectionId
        && failed.ProfileId != Guid.Empty && failed.ProfileId == later.ProfileId
        && JobTypes.Contains(failed.JobType, StringComparer.Ordinal) && JobTypes.Contains(later.JobType, StringComparer.Ordinal)
        && later.CreatedAt > failed.CreatedAt;

    // The listing profile a publication job's payload names (both job types carry "ProfileId" at the top).
    public static Guid ProfileIdOf(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("ProfileId", out var value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out var profileId) ? profileId : Guid.Empty;
        }
        catch (JsonException) { return Guid.Empty; }
    }

    internal const string Summary =
        "Aynı ürünün bu mağazadaki sonraki yayını ya da onay kontrolü başarılı oldu; bu eski hata kaydı kapatıldı.";

    internal const int PageSize = 500;

    // How many pages of effect records one pass reads at most (one query each).
    internal const int MaxPages = 20;

    // Closes the superseded failures; returns how many. A pass reads at most four pages of failures, each connection's
    // from where its last pass stopped and kept in its sync cursor (FailedJobSweep), so failures nothing answers (cards
    // nobody sent again) no longer hold every pass on the oldest 500 (scan 2 Dec 2026, UK-3, and its review).
    internal static async Task<int> CloseAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken, Guid? tenantId = null)
    {
        var byTenant = new Dictionary<Guid, int>();
        var closed = await FailedJobSweep.PagesAsync(db, CursorResource,
            x => (x.Status == JobStatus.Blocked || x.Status == JobStatus.ManualReview) && JobTypes.Contains(x.JobType),
            now, page => CloseSupersededAsync(db, [.. page.Select(x => (x.Id, x.TenantId, x.ConnectionId, x.JobType, x.Status, x.CreatedAt, ProfileId: ProfileIdOf(x.PayloadJson))).Where(x => x.ProfileId != Guid.Empty)],
                byTenant, now, cancellationToken), cancellationToken, tenantId);
        // K2: one "jobs" event per tenant for the whole sweep, not one per closed job.
        await Jobs.JobStateMachine.PublishBulkAsync(db, byTenant, now, JobStatus.Cancelled, cancellationToken);
        await SettleCreateEffectsAsync(db, now, cancellationToken);
        return closed;
    }

    private static async Task<int> CloseSupersededAsync(AppDbContext db, IReadOnlyList<(Guid Id, Guid TenantId, Guid ConnectionId, string JobType, JobStatus Status, DateTimeOffset CreatedAt, Guid ProfileId)> failed,
        Dictionary<Guid, int> byTenant, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var closed = 0;
        foreach (var profile in failed.GroupBy(x => (x.TenantId, x.ConnectionId, x.ProfileId)))
        {
            var profileText = profile.Key.ProfileId.ToString("D");
            var earliest = profile.Min(x => x.CreatedAt);
            // The payload names the profile; the text match narrows the rows, the parsed id decides.
            var successes = (await db.IntegrationJobs.AsNoTracking()
                    .Where(x => x.TenantId == profile.Key.TenantId && x.ConnectionId == profile.Key.ConnectionId && JobTypes.Contains(x.JobType)
                        && x.Status == JobStatus.Succeeded && x.CreatedAt > earliest && x.PayloadJson.Contains(profileText)
                        && !x.JobDedupKey.Contains(NotFoundKeyMark) && (x.LastErrorCode == null || !NoAnswerCodes.Contains(x.LastErrorCode)))
                    .OrderByDescending(x => x.CreatedAt)
                    .Select(x => new { x.JobType, x.CreatedAt, x.PayloadJson })
                    .Take(20)
                    .ToListAsync(cancellationToken))
                .Where(x => ProfileIdOf(x.PayloadJson) == profile.Key.ProfileId)
                .ToList();
            var latest = successes.FirstOrDefault();
            if (latest is null) continue;
            foreach (var job in profile.Where(x => Supersedes(
                         (x.ConnectionId, x.JobType, x.ProfileId, x.Status, x.CreatedAt),
                         (profile.Key.ConnectionId, latest.JobType, profile.Key.ProfileId, JobStatus.Succeeded, latest.CreatedAt))))
            {
                var summary = Summary;
                var one = await Jobs.JobStateMachine.CancelWhereAsync(
                    db.IntegrationJobs.Where(x => x.Id == job.Id && x.TenantId == job.TenantId && (x.Status == JobStatus.Blocked || x.Status == JobStatus.ManualReview)),
                    now, Code, summary, keepEarlierCompletedAt: true, cancellationToken);
                closed += one;
                byTenant[job.TenantId] = byTenant.GetValueOrDefault(job.TenantId) + one;
            }
        }
        return closed;
    }

    // A superseded product publish that had ended in EXTERNAL_EFFECT_AMBIGUOUS still held its open PRODUCT_CREATE effect
    // record, which the effect sweep closed a week later as unresolved with an "check the marketplace panel" notice (live
    // 4 Nov 2026: 24 notices for two Shopify products that a later publish had long put live). A later success of the same
    // product on the same connection answers what that notice asks, so the record is settled as superseded and its notice
    // resolved; a record the sweep already closed as unresolved is settled the same way. Idempotent: a settled record no
    // longer matches.
    // Read a page at a time like the jobs (UK-3), at most MaxPages pages per pass.
    internal static async Task<int> SettleCreateEffectsAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settledCount = 0;
        DateTimeOffset? afterAt = null;
        var afterId = Guid.Empty;
        for (var page = 0; page < MaxPages; page++)
        {
            var query = db.ExternalEffectRecords.AcrossTenants("ExternalEffectRecord@PublicationJobSupersession.SettleCreateEffectsAsync")
                .Where(x => x.EffectType == MarketplaceJobTypes.ProductCreate && (x.CompletedAt == null || x.Outcome == ExternalEffectReconcilePolicy.UnresolvedOutcome));
            if (afterAt is { } at) query = query.Where(x => x.CreatedAt > at || x.CreatedAt == at && x.Id.CompareTo(afterId) > 0);
            var effects = await query.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(PageSize).ToListAsync(cancellationToken);
            if (effects.Count == 0) break;
            (afterAt, afterId) = (effects[^1].CreatedAt, effects[^1].Id);
            settledCount += await SettleAsync(db, effects, now, cancellationToken);
            if (effects.Count < PageSize) break;
        }
        return settledCount;
    }

    private static async Task<int> SettleAsync(AppDbContext db, List<ExternalEffectRecord> effects, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var keys = effects.Select(x => x.IdempotencyKey).Distinct(StringComparer.Ordinal).ToArray();
        // On the records' tenants too (ARC-011): a job is matched by (TenantId, key) below, so the answer is the same.
        var effectTenants = effects.Select(x => x.TenantId).Distinct().ToArray();
        var superseded = (await db.IntegrationJobs.AsNoTracking()
                .Where(x => effectTenants.Contains(x.TenantId) && x.JobType == MarketplaceJobTypes.ProductCreate && x.Status == JobStatus.Cancelled
                    && (x.LastErrorCode == Code || x.LastErrorCode == ProductWriteSupersession.Code)
                    && keys.Contains(x.EffectIdempotencyKey))
                .Select(x => new { x.TenantId, x.EffectIdempotencyKey })
                .ToListAsync(cancellationToken))
            .Select(x => (x.TenantId, x.EffectIdempotencyKey))
            .ToHashSet();
        var settled = effects.Where(x => superseded.Contains((x.TenantId, x.IdempotencyKey))).ToList();
        if (settled.Count == 0) return 0;
        foreach (var effect in settled)
        {
            effect.CompletedAt ??= now;
            effect.Outcome = ExternalEffectReconcilePolicy.SupersededOutcome;
        }
        var issueKeys = settled.Select(x => $"external-effect:{x.Id}").ToArray();
        var tenantIds = settled.Select(x => x.TenantId).Distinct().ToArray();
        var issues = await db.OperationalIssues
            .Where(x => x.TenantId != null && tenantIds.Contains(x.TenantId.Value) && issueKeys.Contains(x.DedupeKey) && x.Status != IssueStatus.Resolved)
            .ToListAsync(cancellationToken);
        foreach (var issue in issues.Where(issue => settled.Any(effect => effect.TenantId == issue.TenantId && issue.DedupeKey == $"external-effect:{effect.Id}")))
        {
            issue.Status = IssueStatus.Resolved;
            issue.ResolvedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        return settled.Count;
    }
}
