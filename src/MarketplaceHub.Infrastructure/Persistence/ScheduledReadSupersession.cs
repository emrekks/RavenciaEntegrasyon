using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A scheduled read that ended blocked or dead (P9 of the 1 Nov 2026 review: 107 Pazarama order reads of 19 Oct still
// counted as errors for 30 days) is closed once a later run of the same read on the same connection succeeded: the
// later run read the same data again, so the old failure no longer stands for anything. It becomes CANCELLED with the
// code SUPERSEDED_BY_LATER_RUN. Only untargeted scheduled reads qualify (the scheduler's "scheduled:" key, a read job
// type from the list below, the same key series without its time bucket); a write, a user request, or a targeted read
// (one order, one package) is never touched. A marketplace list read (the reference syncs) is answered by any later successful
// read of the same list, whoever started it (CloseReferenceReadsAsync, below).
// A read that went to manual review for a passing cause is closed the same way (audit 2026-11-06 O1: 7 Pazarama reads
// on a refused token of 4 Nov and 24 Trendyol return reads on an unreadable answer of 5 Nov stayed in review although
// the next runs read the same data): only the codes below qualify, never a review a person has to settle.
public static class ScheduledReadSupersession
{
    public const string Code = "SUPERSEDED_BY_LATER_RUN";
    public const string ScheduledPrefix = "scheduled:";

    // Manual-review codes of a read that the next successful run of the same read makes moot: a token the marketplace
    // refused for a while, an answer that could not be read once.
    internal static readonly IReadOnlySet<string> TransientReviewCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "PAZARAMA_TOKEN_INVALID", "REMOTE_CONTRACT_INVALID"
    };

    public static bool IsClosableFailure(JobStatus status, string? errorCode) =>
        status is JobStatus.Blocked or JobStatus.Dead
        || status == JobStatus.ManualReview && errorCode is not null && TransientReviewCodes.Contains(errorCode);

    internal static readonly IReadOnlySet<string> ReadJobTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        MarketplaceJobTypes.OrderSync, MarketplaceJobTypes.ShopifyOrderSync, MarketplaceJobTypes.HepsiburadaOrderSync, MarketplaceJobTypes.N11OrderSync, MarketplaceJobTypes.PazaramaOrderSync, MarketplaceJobTypes.PttAvmOrderSync,
        MarketplaceJobTypes.OrderRecoverySync, MarketplaceJobTypes.ShopifyOrderRecoverySync, MarketplaceJobTypes.HepsiburadaOrderRecoverySync,
            MarketplaceJobTypes.N11OrderRecoverySync, MarketplaceJobTypes.PazaramaOrderRecoverySync, MarketplaceJobTypes.PttAvmOrderRecoverySync,
        MarketplaceJobTypes.OrderStatusSync, MarketplaceJobTypes.ShopifyOrderStatusSync, MarketplaceJobTypes.HepsiburadaOrderStatusSync, MarketplaceJobTypes.PazaramaOrderStatusSync, MarketplaceJobTypes.PttAvmOrderStatusSync,
        MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation, MarketplaceJobTypes.OrderReconciliation, MarketplaceJobTypes.ShopifyOrderReconciliation,
        MarketplaceJobTypes.OrderInvoiceReconciliation, MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation, MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation,
        MarketplaceJobTypes.ReturnSync, MarketplaceJobTypes.HepsiburadaReturnSync, MarketplaceJobTypes.ReturnStatusSync, MarketplaceJobTypes.ReturnReconciliation,
        MarketplaceJobTypes.ReferenceSync, MarketplaceJobTypes.HepsiburadaReferenceSync, MarketplaceJobTypes.N11ReferenceSync, MarketplaceJobTypes.PazaramaReferenceSync, MarketplaceJobTypes.PttAvmReferenceSync,
        MarketplaceJobTypes.QuestionSync, MarketplaceJobTypes.TrendyolFinanceSync, MarketplaceJobTypes.PazaramaFinanceSync, MarketplaceJobTypes.N11SettlementSync, MarketplaceJobTypes.HepsiburadaFinanceSync
    };

    public static bool IsScheduledRead(string jobType, string dedupKey) =>
        dedupKey.StartsWith(ScheduledPrefix, StringComparison.Ordinal) && ReadJobTypes.Contains(jobType) && dedupKey.LastIndexOf(':') > ScheduledPrefix.Length;

    // The key without its time bucket: "scheduled:orders:{connection}:{bucket}" → "scheduled:orders:{connection}".
    public static string Series(string dedupKey) => dedupKey[..dedupKey.LastIndexOf(':')];

    public static bool Supersedes(
        (Guid ConnectionId, string JobType, string DedupKey, JobStatus Status, DateTimeOffset CreatedAt) failed,
        (Guid ConnectionId, string JobType, string DedupKey, JobStatus Status, DateTimeOffset CreatedAt) later,
        string? failedErrorCode = null) =>
        IsClosableFailure(failed.Status, failedErrorCode)
        && later.Status == JobStatus.Succeeded
        && failed.ConnectionId == later.ConnectionId
        && string.Equals(failed.JobType, later.JobType, StringComparison.Ordinal)
        && IsScheduledRead(failed.JobType, failed.DedupKey) && IsScheduledRead(later.JobType, later.DedupKey)
        && string.Equals(Series(failed.DedupKey), Series(later.DedupKey), StringComparison.Ordinal)
        && later.CreatedAt > failed.CreatedAt;

    internal const string Summary =
        "Aynı mağazadaki aynı okumanın sonraki çalışması başarılı oldu; bu eski hata kaydı kapatıldı.";

    // Scan 23 Nov 2026: a read the user asked for (not a scheduled one) that stopped in manual review because the
    // marketplace refused the store's credentials waits there for ever once the credentials work again (3 Pazarama
    // question reads of 17 Nov; every later question read of the store succeeded). Such a read is run again, never closed
    // (review 24 Nov 2026: a hand-started read may cover a window no scheduled read covers, a recovery sweep of old orders,
    // so closing it would leave that window unread): once a run of the same read type on the same connection succeeded
    // after the read went to review, it goes back to the queue as an operator retry would put it (JobStateMachine.Retry),
    // with its own payload. A scheduled read stays with CloseAsync (same series, a later window covers it). Only the
    // credential codes below qualify; a read that fails again waits for a success after that failure.
    internal static readonly IReadOnlySet<string> CredentialReviewCodes = new HashSet<string>(StringComparer.Ordinal) { "PAZARAMA_TOKEN_INVALID" };

    public static bool CredentialsRecovered(
        (Guid ConnectionId, string JobType, string DedupKey, JobStatus Status, string? ErrorCode, DateTimeOffset InReviewSince) failed,
        (Guid ConnectionId, string JobType, JobStatus Status, DateTimeOffset CreatedAt) later) =>
        failed.Status == JobStatus.ManualReview && failed.ErrorCode is not null && CredentialReviewCodes.Contains(failed.ErrorCode)
        && ReadJobTypes.Contains(failed.JobType)
        && !IsScheduledRead(failed.JobType, failed.DedupKey)
        && later.Status == JobStatus.Succeeded
        && failed.ConnectionId == later.ConnectionId
        && string.Equals(failed.JobType, later.JobType, StringComparison.Ordinal)
        && later.CreatedAt > failed.InReviewSince;

    // Runs again the reads CredentialsRecovered names; returns how many.
    internal static async Task<int> RetryCredentialReviewsAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var types = ReadJobTypes.ToArray();
        var codes = CredentialReviewCodes.ToArray();
        var waiting = await db.IntegrationJobs.AcrossTenants("IntegrationJob@ScheduledReadSupersession.RetryCredentialReviewsAsync")
            .Where(x => x.Status == JobStatus.ManualReview && x.LastErrorCode != null && codes.Contains(x.LastErrorCode)
                && x.ConnectionId != null && types.Contains(x.JobType))
            .OrderBy(x => x.CreatedAt)
            .Take(200)
            .ToListAsync(cancellationToken);
        var retried = 0;
        foreach (var group in waiting.GroupBy(x => (x.TenantId, ConnectionId: x.ConnectionId!.Value, x.JobType)))
        {
            using var part = db.ServeTenant(group.Key.TenantId);
            var latest = await db.IntegrationJobs.AsNoTracking()
                .Where(x => x.TenantId == group.Key.TenantId && x.ConnectionId == group.Key.ConnectionId && x.JobType == group.Key.JobType && x.Status == JobStatus.Succeeded)
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => (DateTimeOffset?)x.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (latest is null) continue;
            foreach (var job in group.Where(x => CredentialsRecovered(
                         (group.Key.ConnectionId, x.JobType, x.JobDedupKey, x.Status, x.LastErrorCode, x.CompletedAt ?? x.CreatedAt),
                         (group.Key.ConnectionId, group.Key.JobType, JobStatus.Succeeded, latest.Value))))
            {
                Jobs.JobStateMachine.Retry(db, job, now, Jobs.JobEvent.Publish);
                retried++;
            }
        }
        if (retried > 0) await db.SaveChangesAsync(cancellationToken);
        return retried;
    }

    // A marketplace list read (the reference syncs) reads its whole list each time, so any later successful read of the same list
    // answers an earlier failed or waiting one, whoever started either (owner's problem rule, 2 Dec 2026: an old error drops once a
    // later run of the same thing succeeds). Live 18 Dec 2026: the scheduled Trendyol brand read stopped BLOCKED as
    // REFERENCE_LIST_SHRANK at 03:43 UTC, the owner's read of 16:26 UTC applied 825,743 brands, and the scheduled series (weekly)
    // had not run again, so the block and its problem stayed open. The same list: the same connection, job type, resourceType
    // and parentExternalId; a read with values (includeValues) or following the mapped categories (followMappedCategories) is
    // answered only by a read that did the same. The failure is BLOCKED, DEAD or waiting for its retry (RETRY_SCHEDULED); a
    // review stays with the rules above. It becomes CANCELLED with Code and ReferenceSummary.
    internal sealed record ReferenceTarget(string ResourceType, string? ParentExternalId, bool IncludeValues, bool FollowMappedCategories);

    internal static readonly IReadOnlySet<string> ReferenceJobTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        MarketplaceJobTypes.ReferenceSync, MarketplaceJobTypes.HepsiburadaReferenceSync, MarketplaceJobTypes.N11ReferenceSync,
        MarketplaceJobTypes.PazaramaReferenceSync, MarketplaceJobTypes.PttAvmReferenceSync
    };

    internal static readonly JobStatus[] ReferenceClosableStatuses = [JobStatus.Blocked, JobStatus.Dead, JobStatus.RetryScheduled];

    // The list a reference read's payload names; null when it cannot be read (unknown stays unknown: never closed).
    internal static ReferenceTarget? ReferenceTargetOf(string payloadJson)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object
                || !root.TryGetProperty("resourceType", out var resource) || resource.ValueKind != System.Text.Json.JsonValueKind.String
                || resource.GetString() is not { Length: > 0 } resourceType) return null;
            string? parent = root.TryGetProperty("parentExternalId", out var parentElement) && parentElement.ValueKind == System.Text.Json.JsonValueKind.String ? parentElement.GetString() : null;
            static bool Flag(System.Text.Json.JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.True;
            return new(resourceType, string.IsNullOrEmpty(parent) ? null : parent, Flag(root, "includeValues"), Flag(root, "followMappedCategories"));
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    public static bool ReferenceReadCovers(string failedPayloadJson, string laterPayloadJson) =>
        ReferenceTargetOf(failedPayloadJson) is { } failed && ReferenceTargetOf(laterPayloadJson) is { } later
        && string.Equals(failed.ResourceType, later.ResourceType, StringComparison.Ordinal)
        && string.Equals(failed.ParentExternalId, later.ParentExternalId, StringComparison.Ordinal)
        && (!failed.IncludeValues || later.IncludeValues)
        && (!failed.FollowMappedCategories || later.FollowMappedCategories);

    internal const string ReferenceSummary =
        "Aynı mağazadaki aynı listenin sonraki okuması başarılı oldu; bu eski hata kaydı kapatıldı.";

    internal sealed record ReferenceFailure(Guid Id, Guid TenantId, Guid ConnectionId, string JobType, JobStatus Status, DateTimeOffset CreatedAt, string? LastErrorCode, string PayloadJson);

    // The reference reads still failed or waiting, of every tenant (the job pass's one cross-tenant read, CloseAsync).
    private static IQueryable<ReferenceFailure> ReferenceFailures(IQueryable<IntegrationJob> jobs)
    {
        var types = ReferenceJobTypes.ToArray();
        var statuses = ReferenceClosableStatuses;
        return jobs.AsNoTracking()
            .Where(x => statuses.Contains(x.Status) && x.ConnectionId != null && types.Contains(x.JobType))
            .OrderBy(x => x.CreatedAt)
            .Select(x => new ReferenceFailure(x.Id, x.TenantId, x.ConnectionId!.Value, x.JobType, x.Status, x.CreatedAt, x.LastErrorCode, x.PayloadJson))
            .Take(2000);
    }

    // Closes the reference reads a later successful read of the same list answered; returns how many. Every query here carries
    // the failed job's tenant.
    internal static async Task<int> CloseReferenceReadsAsync(AppDbContext db, IReadOnlyList<ReferenceFailure> failed, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var closed = 0;
        var byTenant = new Dictionary<Guid, int>();
        // One query per list: the successes of the same connection and type whose payload names the list (the exact check is
        // ReferenceReadCovers; the text match only narrows what is read).
        foreach (var group in failed.Select(x => (Job: x, Target: ReferenceTargetOf(x.PayloadJson))).Where(x => x.Target is not null)
                     .GroupBy(x => (x.Job.TenantId, x.Job.ConnectionId, x.Job.JobType, x.Target!.ResourceType, x.Target.ParentExternalId), x => x.Job))
        {
            using var part = db.ServeTenant(group.Key.TenantId);
            var since = group.Min(x => x.CreatedAt);
            var resource = $"\"{group.Key.ResourceType}\"";
            var parent = group.Key.ParentExternalId is { } id ? $"\"{id}\"" : null;
            var successes = await db.IntegrationJobs.AsNoTracking()
                .Where(x => x.TenantId == group.Key.TenantId && x.ConnectionId == group.Key.ConnectionId && x.JobType == group.Key.JobType
                    && x.Status == JobStatus.Succeeded && x.CreatedAt > since && x.PayloadJson.Contains(resource) && (parent == null || x.PayloadJson.Contains(parent)))
                .Select(x => new { x.CreatedAt, x.PayloadJson })
                .ToListAsync(cancellationToken);
            foreach (var job in group.Where(job => successes.Any(success => success.CreatedAt > job.CreatedAt && ReferenceReadCovers(job.PayloadJson, success.PayloadJson))))
            {
                var one = await Jobs.JobStateMachine.CancelWhereAsync(
                    db.IntegrationJobs.Where(x => x.Id == job.Id && x.TenantId == job.TenantId && x.Status == job.Status && x.LastErrorCode == job.LastErrorCode),
                    now, Code, ReferenceSummary, keepEarlierCompletedAt: true, cancellationToken);
                closed += one;
                byTenant[job.TenantId] = byTenant.GetValueOrDefault(job.TenantId) + one;
            }
        }
        await Jobs.JobStateMachine.PublishBulkAsync(db, byTenant, now, JobStatus.Cancelled, cancellationToken);
        return closed;
    }

    // Closes the superseded failures; returns how many. Each pass looks at a bounded number of failures.
    internal static async Task<int> CloseAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Marketplace list reads first: any later successful read of the same list answers them (CloseReferenceReadsAsync).
        var referenceFailures = await ReferenceFailures(db.IntegrationJobs.AcrossTenants("IntegrationJob@ScheduledReadSupersession.CloseAsync")).ToListAsync(cancellationToken);
        var references = await CloseReferenceReadsAsync(db, referenceFailures, now, cancellationToken);
        var types = ReadJobTypes.ToArray();
        var reviewCodes = TransientReviewCodes.ToArray();
        var failed = (await db.IntegrationJobs.AcrossTenants("IntegrationJob@ScheduledReadSupersession.CloseAsync").AsNoTracking()
                .Where(x => (x.Status == JobStatus.Blocked || x.Status == JobStatus.Dead
                        || x.Status == JobStatus.ManualReview && x.LastErrorCode != null && reviewCodes.Contains(x.LastErrorCode))
                    && x.ConnectionId != null
                    && x.JobDedupKey.StartsWith(ScheduledPrefix) && types.Contains(x.JobType))
                .OrderBy(x => x.CreatedAt)
                .Select(x => new { x.Id, x.TenantId, ConnectionId = x.ConnectionId!.Value, x.JobType, x.JobDedupKey, x.Status, x.CreatedAt, x.LastErrorCode })
                .Take(2000)
                .ToListAsync(cancellationToken))
            .Where(x => IsScheduledRead(x.JobType, x.JobDedupKey))
            .ToList();
        var closed = 0;
        var byTenant = new Dictionary<Guid, int>();
        foreach (var series in failed.GroupBy(x => (x.TenantId, x.ConnectionId, x.JobType, Series: Series(x.JobDedupKey))))
        {
            using var part = db.ServeTenant(series.Key.TenantId);
            var prefix = series.Key.Series + ":";
            var successes = await db.IntegrationJobs.AsNoTracking()
                .Where(x => x.TenantId == series.Key.TenantId && x.ConnectionId == series.Key.ConnectionId && x.JobType == series.Key.JobType
                    && x.Status == JobStatus.Succeeded && x.JobDedupKey.StartsWith(prefix))
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => new { x.JobDedupKey, x.CreatedAt })
                .Take(20)
                .ToListAsync(cancellationToken);
            var latest = successes.FirstOrDefault(x => IsScheduledRead(series.Key.JobType, x.JobDedupKey) && Series(x.JobDedupKey) == series.Key.Series);
            if (latest is null) continue;
            foreach (var job in series.Where(x => Supersedes(
                         (x.ConnectionId, x.JobType, x.JobDedupKey, x.Status, x.CreatedAt),
                         (series.Key.ConnectionId, series.Key.JobType, latest.JobDedupKey, JobStatus.Succeeded, latest.CreatedAt), x.LastErrorCode)))
            {
                var summary = Summary;
                var one = await Jobs.JobStateMachine.CancelWhereAsync(
                    db.IntegrationJobs.Where(x => x.Id == job.Id && x.TenantId == job.TenantId && x.Status == job.Status && x.LastErrorCode == job.LastErrorCode),
                    now, Code, summary, keepEarlierCompletedAt: true, cancellationToken);
                closed += one;
                byTenant[job.TenantId] = byTenant.GetValueOrDefault(job.TenantId) + one;
            }
        }
        // K2: one "jobs" event per tenant for the whole sweep, not one per closed job.
        await Jobs.JobStateMachine.PublishBulkAsync(db, byTenant, now, JobStatus.Cancelled, cancellationToken);
        return references + closed;
    }
}
