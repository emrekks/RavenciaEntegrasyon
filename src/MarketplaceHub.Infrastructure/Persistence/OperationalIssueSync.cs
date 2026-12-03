using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The issue record keys of the state-derived kinds: one record per connection, kind and subject (plan 2 Dec 2026).
public static class OperationalIssueKeys
{
    public const string Prefix = "issue:";

    public static string Job(string kind, Guid? connectionId, string jobType) => $"{Prefix}{kind}:{Connection(connectionId)}:{jobType}";

    public static string Listing(Guid connectionId, Guid variantId) => $"{Prefix}{OperationalIssueKinds.ListingMissing}:{connectionId:N}:{variantId:N}";

    public static string Sync(Guid connectionId, string resourceType) => $"{Prefix}{OperationalIssueKinds.SyncFailing}:{connectionId:N}:{resourceType}";

    // A job with no connection (a tenant-wide job) is the tenant's.
    private static string Connection(Guid? connectionId) => connectionId is { } id ? id.ToString("N") : "tenant";

    // The kind a failed job's issue has: a job awaiting review is a review, any other failure a failure.
    public static string JobKind(JobStatus status) => status == JobStatus.ManualReview ? OperationalIssueKinds.JobPartial : OperationalIssueKinds.JobFailed;
}

// Which issues the owner may close with "Çözüldü İşaretle" (owner, 2 Dec 2026): only the ones that cannot close by
// themselves, never an invoice (the owner's review decides those), never one whose writer keeps a state with it.
public static class OperationalIssueResolveRules
{
    // Codes whose open record drives behaviour or is closed only by its own evidence: a refused Trendyol price (the row goes
    // stock-only while it is open), an order not imported yet (shown until the import takes it), the offer issues (they
    // have their own "Sorun Yok", which keeps the values it was marked for).
    private static readonly string[] ProtectedCodes = [TrendyolPriceRefusal.Code, OperationalIssueRetentionService.OrderNotImportedCode];

    public static bool UserMayResolve(OperationalIssue issue)
    {
        if (issue.Status == IssueStatus.Resolved) return false;
        if (MentionsInvoice(issue.Code) || MentionsInvoice(issue.DedupeKey) || MentionsInvoice(issue.Subject)) return false;
        return issue.Kind switch
        {
            OperationalIssueKinds.JobPartial => true,
            null => !ProtectedCodes.Contains(issue.Code, StringComparer.Ordinal)
                && !PriceStockOfferIssueCodes.IsOfferProblem(issue.Code)
                && !issue.DedupeKey.StartsWith(PriceInventoryOfferIssues.KeyPrefix, StringComparison.Ordinal),
            _ => false
        };
    }

    private static bool MentionsInvoice(string? value) =>
        value is not null && (value.Contains("INVOICE", StringComparison.OrdinalIgnoreCase) || value.Contains("FATURA", StringComparison.OrdinalIgnoreCase));
}

// The issue sync (plan 2 Dec 2026, stage 3): the state-derived issue records follow the live state they describe, for every
// tenant in one pass, so they open, reopen and close the way the counters already judge (durum tabanlı):
// - JOB_FAILED / JOB_PARTIAL: the failed jobs OpenJobFailures still lists (marked ones included: a mark is not a close),
//   per connection, job type and kind. Closes AUTO when the rule lists none any more; a resolved issue reopens only for a
//   failure that ended after it was resolved (a USER close of a review stays closed for the jobs it covered). Its "Görüldü"
//   follows the jobs' marks: seen while every job it lists is marked, cleared by a new unmarked failure.
// - LISTING_MISSING: a NOT_FOUND or REJECTED variant link of a connection not deleted. Closes AUTO when the link is healthy
//   again or gone; reopens when the link breaks after the close. Its mark holds while the link stays broken (MarkHolds).
// - SYNC_FAILING: a read cursor failing three times in a row (the bell's rule). Closes AUTO on the success that ends it.
// No other issue is touched; nothing outside ops.operational_issues is written.
public sealed class OperationalIssueSync(AppDbContext db, TimeProvider timeProvider)
{
    public sealed record Result(int Opened, int Reopened, int Resolved);

    public async Task<Result> RunAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var counts = new Counter();
        await SyncJobsAsync(now, counts, cancellationToken);
        await SyncListingsAsync(now, counts, cancellationToken);
        await SyncCursorsAsync(now, counts, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return new Result(counts.Opened, counts.Reopened, counts.Resolved);
    }

    private sealed class Counter
    {
        public int Opened;
        public int Reopened;
        public int Resolved;
    }

    private sealed record FailedJob(Guid Id, Guid TenantId, Guid? ConnectionId, string JobType, JobStatus Status, string? Code, string? Summary, DateTimeOffset EndedAt,
        DateTimeOffset? MarkAt, Guid? MarkUserId, string? MarkName)
    {
        public bool Marked => MarkAt is { } at && at >= EndedAt;
    }

    // Found by key (the record's identity under the unique index), not by Kind: a row whose Kind was lost still holds its key.
    private async Task<Dictionary<(Guid TenantId, string Key), OperationalIssue>> IssuesAsync(string[] kinds, CancellationToken cancellationToken)
    {
        var found = new List<OperationalIssue>();
        foreach (var kind in kinds)
        {
            var prefix = $"{OperationalIssueKeys.Prefix}{kind}:";
            found.AddRange(await db.OperationalIssues.Where(issue => issue.TenantId != null && issue.DedupeKey.StartsWith(prefix)).ToListAsync(cancellationToken));
        }
        return found.GroupBy(issue => (issue.TenantId!.Value, issue.DedupeKey)).ToDictionary(group => group.Key, group => group.First());
    }

    // The record's own fields from its key's parts, where they are missing.
    private static void Describe(OperationalIssue issue, string kind, Guid? connectionId, string subject)
    {
        issue.Kind ??= kind;
        issue.ConnectionId ??= connectionId;
        issue.Subject ??= subject;
    }

    private async Task SyncJobsAsync(DateTimeOffset now, Counter counts, CancellationToken cancellationToken)
    {
        var failures = await (
                from job in OpenJobFailures.QueryAllTenants(db, includeAcknowledged: true)
                join mark in db.IntegrationJobAcknowledgements.AsNoTracking() on job.Id equals mark.JobId into marks
                from mark in marks.DefaultIfEmpty()
                select new FailedJob(job.Id, job.TenantId, job.ConnectionId, job.JobType, job.Status, job.LastErrorCode, job.LastErrorSummary, job.CompletedAt ?? job.CreatedAt,
                    mark == null ? null : mark.AcknowledgedAt, mark == null ? null : mark.AcknowledgedByUserId, mark == null ? null : mark.AcknowledgedByName))
            .ToListAsync(cancellationToken);
        var issues = await IssuesAsync([OperationalIssueKinds.JobFailed, OperationalIssueKinds.JobPartial], cancellationToken);
        var live = new HashSet<(Guid, string)>();
        foreach (var group in failures.GroupBy(job => (job.TenantId, job.ConnectionId, job.JobType, Kind: OperationalIssueKeys.JobKind(job.Status))))
        {
            var (tenantId, connectionId, jobType, kind) = group.Key;
            var key = OperationalIssueKeys.Job(kind, connectionId, jobType);
            live.Add((tenantId, key));
            var latest = group.OrderByDescending(job => job.EndedAt).ThenByDescending(job => job.Id).First();
            var summary = JobErrorMessages.Display(latest.Code, latest.Summary) ?? latest.Code ?? "İş tamamlanamadı.";
            if (!issues.TryGetValue((tenantId, key), out var issue))
            {
                issue = new OperationalIssue
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    DedupeKey = key,
                    Kind = kind,
                    ConnectionId = connectionId,
                    Subject = jobType,
                    Code = kind,
                    Summary = summary,
                    Status = IssueStatus.Open,
                    FirstSeenAt = group.Min(job => job.EndedAt),
                    LastSeenAt = latest.EndedAt,
                    OccurrenceCount = group.Count(),
                    LastJobId = latest.Id
                };
                db.OperationalIssues.Add(issue);
                counts.Opened++;
            }
            else
            {
                Describe(issue, kind, connectionId, jobType);
                var since = issue.Status == IssueStatus.Resolved ? issue.ResolvedAt ?? issue.LastSeenAt : issue.LastSeenAt;
                var newer = group.Count(job => job.EndedAt > since);
                if (issue.Status == IssueStatus.Resolved)
                {
                    if (newer == 0) continue;
                    IssueRecorder.Reopen(issue, now);
                    counts.Reopened++;
                }
                issue.OccurrenceCount += newer;
                if (latest.EndedAt > issue.LastSeenAt) issue.LastSeenAt = latest.EndedAt;
                issue.Summary = summary;
                issue.LastJobId = latest.Id;
            }
            // The issue is seen while every failure it lists carries a holding mark; a new unmarked one clears it.
            if (group.All(job => job.Marked))
            {
                if (issue.AcknowledgedAt is null)
                {
                    var mark = group.OrderByDescending(job => job.MarkAt).First();
                    (issue.AcknowledgedAt, issue.AcknowledgedByUserId, issue.AcknowledgedByName) = (mark.MarkAt, mark.MarkUserId, mark.MarkName);
                }
            }
            else if (issue.AcknowledgedAt is not null) IssueRecorder.ClearAcknowledgement(issue);
        }
        counts.Resolved += CloseGone(issues, live, now);
    }

    private async Task SyncListingsAsync(DateTimeOffset now, Counter counts, CancellationToken cancellationToken)
    {
        var broken = await (
                from link in db.MarketplaceVariantLinks.AsNoTracking()
                join connection in db.PlatformConnections.AsNoTracking() on new { link.TenantId, Id = link.ConnectionId } equals new { connection.TenantId, connection.Id }
                where connection.Status != "DELETED"
                    && (link.HealthStatus == MarketplaceVariantLinkHealth.NotFound || link.HealthStatus == MarketplaceVariantLinkHealth.Rejected)
                select new { link.TenantId, link.ConnectionId, link.VariantId, link.HealthStatus, link.HealthReason, link.HealthChangedAt, link.LastSeenAt, connection.PlatformCode })
            .ToListAsync(cancellationToken);
        var issues = await IssuesAsync([OperationalIssueKinds.ListingMissing], cancellationToken);
        var live = new HashSet<(Guid, string)>();
        foreach (var link in broken)
        {
            var key = OperationalIssueKeys.Listing(link.ConnectionId, link.VariantId);
            live.Add((link.TenantId, key));
            var summary = ListingSummary(link.PlatformCode, link.HealthStatus!, link.HealthReason);
            var brokeAt = link.HealthChangedAt ?? now;
            if (!issues.TryGetValue((link.TenantId, key), out var issue))
            {
                db.OperationalIssues.Add(NewListingIssue(link.TenantId, link.ConnectionId, link.VariantId, link.HealthStatus!, summary, brokeAt));
                counts.Opened++;
                continue;
            }
            Describe(issue, OperationalIssueKinds.ListingMissing, link.ConnectionId, link.VariantId.ToString("D"));
            if (issue.Status == IssueStatus.Resolved)
            {
                // Broken again after the close (or a close that could not be dated against the break).
                if (link.HealthChangedAt is { } changed && issue.ResolvedAt is { } resolved && changed <= resolved) continue;
                IssueRecorder.Reopen(issue, now);
                issue.OccurrenceCount++;
                counts.Reopened++;
            }
            if (issue.Summary != summary) issue.Summary = summary;
            if (brokeAt > issue.LastSeenAt) issue.LastSeenAt = brokeAt;
            // A mark the link outlived (it healed after the mark and broke again between two passes) is stale; a code still
            // missing at the nightly re-check, or REJECTED become NOT_FOUND, keeps it (PriceStockMonitorService.MarkHolds).
            if (issue.AcknowledgedAt is not null && !PriceStockMonitorService.MarkHolds(issue.AcknowledgedAt, link.LastSeenAt, link.HealthChangedAt)) IssueRecorder.ClearAcknowledgement(issue);
        }
        counts.Resolved += CloseGone(issues, live, now);
    }

    internal static OperationalIssue NewListingIssue(Guid tenantId, Guid connectionId, Guid variantId, string healthStatus, string summary, DateTimeOffset brokeAt) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        DedupeKey = OperationalIssueKeys.Listing(connectionId, variantId),
        Kind = OperationalIssueKinds.ListingMissing,
        ConnectionId = connectionId,
        Subject = variantId.ToString("D"),
        Code = OperationalIssueKinds.ListingMissing,
        Summary = summary,
        Status = IssueStatus.Open,
        FirstSeenAt = brokeAt,
        LastSeenAt = brokeAt,
        OccurrenceCount = 1
    };

    internal static string ListingSummary(string? platformCode, string healthStatus, string? reason)
    {
        var platform = ListingVerificationPolicy.PlatformName(platformCode);
        var state = healthStatus == MarketplaceVariantLinkHealth.NotFound
            ? $"{platform} bu varyantın ilanını bulamıyor."
            : $"{platform} bu varyantın kodunu reddetti; toplu fiyat-stok gönderimine katılmıyor.";
        return string.IsNullOrWhiteSpace(reason) ? state : $"{state} {reason.Trim()}";
    }

    private async Task SyncCursorsAsync(DateTimeOffset now, Counter counts, CancellationToken cancellationToken)
    {
        var threshold = AttentionNoticePolicy.ConsecutiveFailureThreshold;
        var cursors = await (
                from cursor in db.SyncCursors.AsNoTracking()
                join connection in db.PlatformConnections.AsNoTracking() on new { cursor.TenantId, Id = cursor.ConnectionId } equals new { connection.TenantId, connection.Id }
                where (connection.Status == "ACTIVE" || connection.Status == "VERIFIED") && cursor.ConsecutiveFailureCount >= threshold
                select new { cursor.TenantId, cursor.ConnectionId, cursor.ResourceType, cursor.ConsecutiveFailureCount, cursor.LastErrorAt, cursor.LastError })
            .ToListAsync(cancellationToken);
        var failing = cursors.Where(x => AttentionNoticePolicy.IsReadResource(x.ResourceType)
                && AttentionNoticePolicy.IsFailing(x.ConsecutiveFailureCount, x.LastErrorAt, now)
                && !AttentionNoticePolicy.CoveredByOwnNotice(x.ResourceType, x.LastError)
                && !MarketplaceRejectionPolicy.IsItemRejection(x.LastError))
            .ToList();
        var issues = await IssuesAsync([OperationalIssueKinds.SyncFailing], cancellationToken);
        var live = new HashSet<(Guid, string)>();
        foreach (var cursor in failing)
        {
            var key = OperationalIssueKeys.Sync(cursor.ConnectionId, cursor.ResourceType);
            live.Add((cursor.TenantId, key));
            var summary = AttentionNoticePolicy.FailingMessage(cursor.ResourceType, cursor.ConsecutiveFailureCount, cursor.LastError);
            var at = cursor.LastErrorAt ?? now;
            if (!issues.TryGetValue((cursor.TenantId, key), out var issue))
            {
                db.OperationalIssues.Add(new OperationalIssue
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = cursor.TenantId,
                    DedupeKey = key,
                    Kind = OperationalIssueKinds.SyncFailing,
                    ConnectionId = cursor.ConnectionId,
                    Subject = cursor.ResourceType,
                    Code = OperationalIssueKinds.SyncFailing,
                    Summary = summary,
                    Status = IssueStatus.Open,
                    FirstSeenAt = at,
                    LastSeenAt = at,
                    OccurrenceCount = cursor.ConsecutiveFailureCount
                });
                counts.Opened++;
                continue;
            }
            Describe(issue, OperationalIssueKinds.SyncFailing, cursor.ConnectionId, cursor.ResourceType);
            if (issue.Status == IssueStatus.Resolved)
            {
                if (cursor.LastErrorAt is { } errorAt && issue.ResolvedAt is { } resolved && errorAt <= resolved) continue;
                IssueRecorder.Reopen(issue, now);
                counts.Reopened++;
            }
            if (issue.Summary != summary) issue.Summary = summary;
            if (at > issue.LastSeenAt) issue.LastSeenAt = at;
            if (cursor.ConsecutiveFailureCount != issue.OccurrenceCount) issue.OccurrenceCount = cursor.ConsecutiveFailureCount;
        }
        counts.Resolved += CloseGone(issues, live, now);
    }

    // The open records of these kinds whose condition no longer holds close AUTO; their mark stays as history.
    private static int CloseGone(Dictionary<(Guid TenantId, string Key), OperationalIssue> issues, HashSet<(Guid, string)> live, DateTimeOffset now)
    {
        var closed = 0;
        foreach (var ((tenantId, key), issue) in issues)
        {
            if (issue.Status == IssueStatus.Resolved || live.Contains((tenantId, key))) continue;
            IssueRecorder.Close(issue, now);
            closed++;
        }
        return closed;
    }
}
