using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The issue record keys of the state-derived kinds: one record per connection, kind and subject (plan 2 Dec 2026).
public static class OperationalIssueKeys
{
    public const string Prefix = "issue:";

    public static string Job(string kind, Guid? connectionId, string jobType) => $"{Prefix}{kind}:{Connection(connectionId)}:{jobType}";

    public static string Listing(Guid connectionId, Guid variantId) => $"{Prefix}{OperationalIssueKinds.ListingMissing}:{connectionId:N}:{variantId:N}";

    public static string Sync(Guid connectionId, string resourceType) => $"{Prefix}{OperationalIssueKinds.SyncFailing}:{connectionId:N}:{resourceType}";

    public static string Stalled(Guid connectionId) => $"{Prefix}{OperationalIssueKinds.ReadStalled}:{connectionId:N}:{OrderReadStallPolicy.Resource}";

    public static string ReconcileCapped(Guid connectionId) => $"{Prefix}{OperationalIssueKinds.ReconcileCapped}:{connectionId:N}";
    public static string ReconcileStalled(Guid connectionId) => $"{Prefix}{OperationalIssueKinds.ReconcileStalled}:{connectionId:N}";

    public static string StockShortfall(Guid modelId) => $"{Prefix}{OperationalIssueKinds.StockShortfall}:{modelId:N}";

    // A job with no connection (a tenant-wide job) is the tenant's.
    private static string Connection(Guid? connectionId) => connectionId is { } id ? id.ToString("N") : "tenant";

    // The kind a failed job's issue has: a job awaiting review is a review, any other failure a failure.
    public static string JobKind(JobStatus status) => status == JobStatus.ManualReview ? OperationalIssueKinds.JobPartial : OperationalIssueKinds.JobFailed;
}

// Which issues the owner may close with "Çözüldü İşaretle" (owner, 2 Dec 2026): only the ones that cannot close by
// themselves, never an invoice (the owner's review decides those), never one whose writer keeps a state with it.
public static class OperationalIssueResolveRules
{
    // The invoice job types, by name: a review of one of these is the owner's own decision and is never closed here.
    public static readonly string[] InvoiceJobTypes =
    [
        InvoicingJobTypes.InvoiceSubmit, InvoicingJobTypes.InvoiceReconcile, InvoicingJobTypes.InvoiceDocumentFetch, InvoicingJobTypes.MarketplaceDelivery,
        InvoicingJobTypes.ManualOrderInvoiceDelivery, InvoicingJobTypes.InvoiceCancellation, InvoicingJobTypes.InvoiceDueScan,
        MarketplaceJobTypes.OrderInvoiceReconciliation, MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation, MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation
    ];

    // Only a problem record (Kind set) of a kind nothing closes by itself: a job awaiting review (JOB_PARTIAL) that is not an
    // invoice job. The older issues without a kind are not offered (their writers keep their own state).
    public static bool UserMayResolve(OperationalIssue issue) =>
        issue.Status != IssueStatus.Resolved
        && issue.Kind == OperationalIssueKinds.JobPartial
        && !InvoiceJobTypes.Contains(issue.Subject, StringComparer.Ordinal);
}

// The issue sync (plan 2 Dec 2026, stage 3): the state-derived issue records follow the live state they describe, for every
// tenant in one pass, so they open, reopen and close the way the counters already judge (durum tabanlı):
// - JOB_FAILED / JOB_PARTIAL: the failed jobs OpenJobFailures still lists (marked ones included: a mark is not a close),
//   per connection, job type and kind. Closes AUTO when the rule lists none any more; a resolved issue reopens only for a
//   failure that ended after it was resolved (a USER close of a review stays closed for the jobs it covered). Its "Görüldü"
//   follows the jobs' marks: seen while every job it lists is marked, cleared by a new unmarked failure (each kind's mark
//   rule is SeenMarks').
// - LISTING_MISSING: a NOT_FOUND or REJECTED variant link of a connection not deleted. Closes AUTO when the link is healthy
//   again or gone; reopens when the link breaks after the close. Its mark holds while the link stays in the state it was marked in.
// - SYNC_FAILING: a read cursor failing three times in a row (the bell's rule). Closes AUTO on the success that ends it;
//   one that leaves the rule without a success (its connection paused or disabled, the 14-day window over) is closed
//   STALE, never called solved.
// - READ_STALLED: an active connection whose new-order read has not completed within its threshold (OrderReadStallPolicy,
//   audit OPS-010). Closes AUTO when the read completes again, STALE when the connection leaves the rule.
// - RECONCILE_CAPPED: a connection's hourly check that stopped at its difference cap (ReconcileCaps). Closes AUTO on the next
//   cycle under it.
// - RECONCILE_STALLED: a connection's stock and price check that stands still (ReconcileStallPolicy). Closes AUTO on the next
//   completed check, STALE when nothing expects a check any more (its schedule or its writes were turned off).
// - STOCK_SHORTFALL: a model with an open "could not be taken from the stock" notice of an order line (StockShortfallNotices).
//   Closes AUTO with the last of them; a notice written after the "Görüldü" undoes it.
// No other issue is touched; nothing outside ops.operational_issues is written. Each tenant is saved on its own; the
// records carry PostgreSQL's xmin as a concurrency token, so an owner's "Görüldü" or close saved meanwhile is never
// overwritten: the tenant's pass is read again and retried (MaxAttempts), else left to the next pass.
public sealed class OperationalIssueSync(AppDbContext db, TimeProvider timeProvider, IConfiguration? configuration = null)
{
    public sealed record Result(int Opened, int Reopened, int Resolved);

    internal const int MaxAttempts = 3;
    private Guid tenant;

    public async Task<Result> RunAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var total = new Counter();
        foreach (var tenantId in await TenantGate.OpenTenants(db).Select(x => x.Id).ToListAsync(cancellationToken))
        {
            using var part = db.ServeTenant(tenantId);
            tenant = tenantId;
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                var counts = new Counter();
                db.ChangeTracker.Clear();
                try
                {
                    await SyncJobsAsync(now, counts, cancellationToken);
                    await SyncListingsAsync(now, counts, cancellationToken);
                    await SyncCursorsAsync(now, counts, cancellationToken);
                    await SyncStalledReadsAsync(now, counts, cancellationToken);
                    await SyncReconcileStallsAsync(now, counts, cancellationToken);
                    await SyncReconcileCapsAsync(now, counts, cancellationToken);
                    await SyncStockShortfallsAsync(now, counts, cancellationToken);
                    await SyncOffersAsync(cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                    (total.Opened, total.Reopened, total.Resolved) = (total.Opened + counts.Opened, total.Reopened + counts.Reopened, total.Resolved + counts.Resolved);
                    break;
                }
                catch (DbUpdateException) when (attempt < MaxAttempts)
                {
                    // An owner's mark or close (or another writer's record under the same key) came in between: read again.
                }
                catch (DbUpdateException)
                {
                    db.ChangeTracker.Clear();
                }
            }
        }
        db.ChangeTracker.Clear();
        return new Result(total.Opened, total.Reopened, total.Resolved);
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
        public bool Marked => MarkAt is { } at && SeenMarks.JobMarkHolds(Status, EndedAt, at);
    }

    // Found by key (the record's identity under the unique index), not by Kind: a row whose Kind was lost still holds its key.
    private async Task<Dictionary<(Guid TenantId, string Key), OperationalIssue>> IssuesAsync(string[] kinds, CancellationToken cancellationToken)
    {
        var found = new List<OperationalIssue>();
        foreach (var kind in kinds)
        {
            var prefix = $"{OperationalIssueKeys.Prefix}{kind}:";
            found.AddRange(await db.OperationalIssues.Where(issue => issue.TenantId == tenant && issue.DedupeKey.StartsWith(prefix)).ToListAsync(cancellationToken));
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
                from job in OpenJobFailures.Query(db, tenant, includeAcknowledged: true)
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
            // Turkish only (stage 4): the code's text or a Turkish summary, never the marketplace's English sentence.
            var summary = OperationalProblemText.JobReason(kind, latest.Code, latest.Summary);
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
            // The issue is seen while every failure it lists carries a holding mark; a new unmarked one clears it (SeenMarks).
            SeenMarks.FollowJobMarks(issue, [.. group.Select(job => job.Marked ? new SeenMarks.JobMark(job.MarkAt!.Value, job.MarkUserId, job.MarkName) : null)]);
        }
        counts.Resolved += CloseGone(issues, live, now);
    }

    private async Task SyncListingsAsync(DateTimeOffset now, Counter counts, CancellationToken cancellationToken)
    {
        var broken = await (
                from link in db.MarketplaceVariantLinks.AsNoTracking()
                join connection in db.PlatformConnections.AsNoTracking() on new { link.TenantId, Id = link.ConnectionId } equals new { connection.TenantId, connection.Id }
                where link.TenantId == tenant && connection.Status != "DELETED"
                    && (link.HealthStatus == MarketplaceVariantLinkHealth.NotFound || link.HealthStatus == MarketplaceVariantLinkHealth.Rejected)
                select new { link.TenantId, link.ConnectionId, link.VariantId, link.HealthStatus, link.HealthReason, link.HealthChangedAt, connection.PlatformCode })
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
            // A mark the link outlived (its health changed after the mark, even healed and broken again between two passes)
            // is stale; the nightly re-check of a code still missing changes nothing and keeps it (SeenMarks.ListingMarkHolds).
            if (issue.AcknowledgedAt is not null && !SeenMarks.ListingMarkHolds(issue.AcknowledgedAt, issue.AcknowledgedStateAt, link.HealthChangedAt)) SeenMarks.UndoneByNewFailure(issue);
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
        return OperationalProblemText.Turkish(reason) is { } turkish ? $"{state} {turkish}" : state;
    }

    // The offer issues (PriceInventoryOfferIssues) carry no kind from their writer: the record is named here (kind, connection,
    // variant) so the problem list and the one count read it. Nothing else of the record changes; it opens, reopens and
    // closes as its writer and "Sorun Yok" decide.
    private async Task SyncOffersAsync(CancellationToken cancellationToken)
    {
        var prefix = PriceInventoryOfferIssues.KeyPrefix;
        var unnamed = await db.OperationalIssues.Where(issue => issue.TenantId == tenant && issue.Kind == null && issue.DedupeKey.StartsWith(prefix)).ToListAsync(cancellationToken);
        foreach (var issue in unnamed)
            if (PriceInventoryOfferIssues.Parse(issue.DedupeKey) is { } parsed)
                Describe(issue, OperationalIssueKinds.OfferUnsendable, parsed.ConnectionId, parsed.VariantId.ToString("D"));
    }

    private async Task SyncCursorsAsync(DateTimeOffset now, Counter counts, CancellationToken cancellationToken)
    {
        var threshold = AttentionNoticePolicy.ConsecutiveFailureThreshold;
        var cursors = await (
                from cursor in db.SyncCursors.AsNoTracking()
                join connection in db.PlatformConnections.AsNoTracking() on new { cursor.TenantId, Id = cursor.ConnectionId } equals new { connection.TenantId, connection.Id }
                where cursor.TenantId == tenant && cursor.ConsecutiveFailureCount >= threshold
                select new { cursor.TenantId, cursor.ConnectionId, cursor.ResourceType, cursor.ConsecutiveFailureCount, cursor.LastErrorAt, cursor.LastError, ConnectionStatus = connection.Status })
            .ToListAsync(cancellationToken);
        var failing = cursors.Where(x => (x.ConnectionStatus == "ACTIVE" || x.ConnectionStatus == "VERIFIED") && AttentionNoticePolicy.IsReadResource(x.ResourceType)
                && AttentionNoticePolicy.IsFailing(x.ConsecutiveFailureCount, x.LastErrorAt, now)
                && !AttentionNoticePolicy.CoveredByOwnNotice(x.ResourceType, x.LastError)
                && !MarketplaceRejectionPolicy.IsItemRejection(x.LastError))
            .ToList();
        // Only a cursor whose run of failures a success ended (below the threshold again) closes its record AUTO; one still
        // failing but out of the rule (connection paused or disabled, the 14-day window over, an error another notice
        // covers) or gone (connection deleted or reset) closes STALE: nothing says the read works again.
        var recovered = (await db.SyncCursors.AsNoTracking().Where(x => x.TenantId == tenant && x.ConsecutiveFailureCount < threshold)
                .Select(x => new { x.ConnectionId, x.ResourceType }).ToListAsync(cancellationToken))
            .Select(x => (tenant, OperationalIssueKeys.Sync(x.ConnectionId, x.ResourceType))).ToHashSet();
        var issues = await IssuesAsync([OperationalIssueKinds.SyncFailing], cancellationToken);
        var live = new HashSet<(Guid, string)>();
        foreach (var cursor in failing)
        {
            var key = OperationalIssueKeys.Sync(cursor.ConnectionId, cursor.ResourceType);
            live.Add((cursor.TenantId, key));
            var summary = OperationalProblemText.SyncFailing(cursor.ResourceType, cursor.ConsecutiveFailureCount, cursor.LastError);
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
            // A "Görüldü" holds while the same error class keeps failing, for a day from the mark (SeenMarks.ReadMarkOutlived).
            if (SeenMarks.ReadMarkOutlived(issue, cursor.LastError, now)) SeenMarks.UndoneByNewFailure(issue);
        }
        counts.Resolved += CloseGone(issues, live, now, recovered);
    }

    // READ_STALLED (OPS-010): an active connection whose new-order read has not completed within its threshold
    // (OrderReadStalls). One record per connection; closes AUTO on the next completed read, STALE when the connection or its
    // order read is turned off meanwhile (nothing says the read works again). Its count is the passes that saw it.
    private async Task SyncStalledReadsAsync(DateTimeOffset now, Counter counts, CancellationToken cancellationToken)
    {
        var judged = await OrderReadStalls.JudgeAsync(db, tenant, now, cancellationToken);
        var issues = await IssuesAsync([OperationalIssueKinds.ReadStalled], cancellationToken);
        var live = new HashSet<(Guid, string)>();
        foreach (var stall in judged.Where(x => x.Stalled))
        {
            var key = OperationalIssueKeys.Stalled(stall.ConnectionId);
            live.Add((stall.TenantId, key));
            var since = stall.Since;
            var summary = OrderReadStallPolicy.Summary(stall.PlatformCode, since, now);
            if (!issues.TryGetValue((stall.TenantId, key), out var issue))
            {
                db.OperationalIssues.Add(new OperationalIssue
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = stall.TenantId,
                    DedupeKey = key,
                    Kind = OperationalIssueKinds.ReadStalled,
                    ConnectionId = stall.ConnectionId,
                    Subject = OrderReadStallPolicy.Resource,
                    Code = OperationalIssueKinds.ReadStalled,
                    Summary = summary,
                    Status = IssueStatus.Open,
                    FirstSeenAt = since + stall.Threshold,
                    LastSeenAt = now,
                    OccurrenceCount = 1
                });
                counts.Opened++;
                continue;
            }
            Describe(issue, OperationalIssueKinds.ReadStalled, stall.ConnectionId, OrderReadStallPolicy.Resource);
            if (issue.Status == IssueStatus.Resolved)
            {
                // A stall seen again after any close of the record reopens it: an AUTO close meant the read moved again, a STALE
                // close meant the connection or its order flow was switched off, and the new count starts at its switch-on
                // (review B6, 7 Dec 2026). Only an owner's USER close holds for the stall it closed.
                if (issue.ResolutionKind == OperationalIssueKinds.ResolvedUser && issue.ResolvedAt is { } resolved && since <= resolved) continue;
                IssueRecorder.Reopen(issue, now);
                issue.OccurrenceCount = 0;
                counts.Reopened++;
            }
            issue.Summary = summary;
            issue.LastSeenAt = now;
            issue.OccurrenceCount++;
        }
        // A record no longer stalled closes AUTO while its connection is still judged (active, order read on: its read
        // completed again); STALE when it left the rule (the connection or its order read turned off, the connection gone).
        var readAgain = judged.Where(x => !x.Stalled).Select(x => (x.TenantId, OperationalIssueKeys.Stalled(x.ConnectionId))).ToHashSet();
        counts.Resolved += CloseGone(issues, live, now, readAgain);
    }

    // RECONCILE_STALLED: one record per connection (ReconcileStalls). Only a check that completed after the record opened closes
    // it AUTO: a run the owner ended, or one that only started, solved nothing yet and leaves it open. A pause already rang
    // through the run's own notice, so the bell counts that open as announced; a check that merely stopped coming rings.
    private async Task SyncReconcileStallsAsync(DateTimeOffset now, Counter counts, CancellationToken cancellationToken)
    {
        var judged = await ReconcileStalls.JudgeAsync(db, tenant, now, configuration, cancellationToken);
        var issues = await IssuesAsync([OperationalIssueKinds.ReconcileStalled], cancellationToken);
        var live = new HashSet<(Guid, string)>();
        var completed = new HashSet<(Guid, string)>();
        foreach (var check in judged)
        {
            var key = (tenant, OperationalIssueKeys.ReconcileStalled(check.ConnectionId));
            issues.TryGetValue(key, out var issue);
            if (check.Problem is not { } summary)
            {
                if (issue is not { Status: not IssueStatus.Resolved }) continue;
                if (check.CompletedAt > (issue.ReopenedAt ?? issue.FirstSeenAt)) completed.Add(key);
                else if (!check.Off) live.Add(key);
                continue;
            }
            live.Add(key);
            if (issue is null)
            {
                issue = new OperationalIssue
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant,
                    DedupeKey = key.Item2,
                    Kind = OperationalIssueKinds.ReconcileStalled,
                    ConnectionId = check.ConnectionId,
                    Subject = FullStockReconcileHourly.HealthCursor,
                    Code = OperationalIssueKinds.ReconcileStalled,
                    Summary = summary,
                    Status = IssueStatus.Open,
                    FirstSeenAt = check.Since,
                    LastSeenAt = now,
                    OccurrenceCount = 1
                };
                db.OperationalIssues.Add(issue);
                if (check.Rang) issue.NotifiedOpenCount = issue.OpenCount;
                counts.Opened++;
                continue;
            }
            Describe(issue, OperationalIssueKinds.ReconcileStalled, check.ConnectionId, FullStockReconcileHourly.HealthCursor);
            if (issue.Status == IssueStatus.Resolved)
            {
                IssueRecorder.Reopen(issue, now);
                issue.OccurrenceCount++;
                if (check.Rang) issue.NotifiedOpenCount = issue.OpenCount;
                counts.Reopened++;
            }
            if (issue.Summary != summary) issue.Summary = summary;
            issue.LastSeenAt = now;
        }
        counts.Resolved += CloseGone(issues, live, now, completed);
    }

    // RECONCILE_CAPPED: one record per connection (ReconcileCaps), its count the offers that differ. While the cycles keep stopping
    // the record only follows the newest one's figures (the bell rang when it opened); a cycle under the cap closes it AUTO, a
    // connection without a sending hourly check STALE.
    private async Task SyncReconcileCapsAsync(DateTimeOffset now, Counter counts, CancellationToken cancellationToken)
    {
        var judged = await ReconcileCaps.JudgeAsync(db, tenant, now, configuration, cancellationToken);
        var issues = await IssuesAsync([OperationalIssueKinds.ReconcileCapped], cancellationToken);
        var live = new HashSet<(Guid, string)>();
        foreach (var check in judged.Where(x => x.Problem is not null))
        {
            var key = (tenant, OperationalIssueKeys.ReconcileCapped(check.ConnectionId));
            live.Add(key);
            issues.TryGetValue(key, out var issue);
            if (issue is null or { Status: IssueStatus.Resolved } && !check.Fresh) continue;
            if (issue is null)
            {
                issue = new OperationalIssue
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant,
                    DedupeKey = key.Item2,
                    Code = OperationalIssueKinds.ReconcileCapped,
                    Summary = check.Problem!,
                    Status = IssueStatus.Open,
                    FirstSeenAt = check.Since,
                    LastSeenAt = now
                };
                db.OperationalIssues.Add(issue);
                counts.Opened++;
            }
            else if (issue.Status == IssueStatus.Resolved)
            {
                IssueRecorder.Reopen(issue, now);
                counts.Reopened++;
            }
            Describe(issue, OperationalIssueKinds.ReconcileCapped, check.ConnectionId, FullStockReconcileHourly.HealthCursor);
            (issue.Summary, issue.OccurrenceCount, issue.LastSeenAt) = (check.Problem!, check.Offers, now);
        }
        counts.Resolved += CloseGone(issues, live, now, judged.Select(x => (tenant, OperationalIssueKeys.ReconcileCapped(x.ConnectionId))).ToHashSet());
    }

    // STOCK_SHORTFALL: one record per model (StockShortfallNotices.OpenByModelAsync), its count the open notices of its order lines.
    private async Task SyncStockShortfallsAsync(DateTimeOffset now, Counter counts, CancellationToken cancellationToken)
    {
        var issues = await IssuesAsync([OperationalIssueKinds.StockShortfall], cancellationToken);
        var live = new HashSet<(Guid, string)>();
        foreach (var model in await StockShortfallNotices.OpenByModelAsync(db, tenant, cancellationToken))
        {
            var key = (tenant, OperationalIssueKeys.StockShortfall(model.ModelId));
            live.Add(key);
            var summary = StockShortfallNotices.ModelSummary(model.ModelCode);
            if (!issues.TryGetValue(key, out var issue))
            {
                issue = new OperationalIssue
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant,
                    DedupeKey = key.Item2,
                    Kind = OperationalIssueKinds.StockShortfall,
                    Code = OperationalIssueKinds.StockShortfall,
                    Summary = summary,
                    Status = IssueStatus.Open,
                    FirstSeenAt = model.FirstSeenAt
                };
                db.OperationalIssues.Add(issue);
                counts.Opened++;
            }
            else if (issue.Status == IssueStatus.Resolved)
            {
                IssueRecorder.Reopen(issue, now);
                counts.Reopened++;
            }
            else if (model.LastSeenAt > issue.AcknowledgedAt) SeenMarks.UndoneByNewFailure(issue);
            (issue.Subject, issue.Summary, issue.OccurrenceCount, issue.LastSeenAt) = (model.ModelCode, summary, model.Notices, model.LastSeenAt);
        }
        counts.Resolved += CloseGone(issues, live, now);
    }

    // The open records of these kinds whose condition no longer holds close AUTO (STALE where autoOnly is given and does not hold the
    // record: the condition left the rule without clearing); their mark stays as history. A closed record (an owner's USER close included) is never touched.
    private static int CloseGone(Dictionary<(Guid TenantId, string Key), OperationalIssue> issues, HashSet<(Guid, string)> live, DateTimeOffset now, HashSet<(Guid, string)>? autoOnly = null)
    {
        var closed = 0;
        foreach (var ((tenantId, key), issue) in issues)
        {
            if (issue.Status == IssueStatus.Resolved || live.Contains((tenantId, key))) continue;
            IssueRecorder.Close(issue, now, autoOnly is null || autoOnly.Contains((tenantId, key)) ? OperationalIssueKinds.ResolvedAuto : OperationalIssueKinds.ResolvedStale);
            closed++;
        }
        return closed;
    }
}
