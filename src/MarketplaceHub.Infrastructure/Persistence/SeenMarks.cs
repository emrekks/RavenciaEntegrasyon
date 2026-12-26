using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-020: the owner's "Görüldü" rules in one place (owner, 1-4 Dec 2026). A mark exists on two levels, apart:
// - a failed job: İşlem Takibi's eye (integration.job_acknowledgements; JobAcknowledgements writes it with its audit row);
// - a problem record: Sorunlar' "Görüldü" (ops.operational_issues.AcknowledgedAt; OperationalIssueService and the lost-links
//   window write it through Mark).
// A mark takes its job or problem off the counters and the bell; it never closes, retries or cancels anything. A problem
// closes when its condition clears (a later success, the link healthy again, the read working) or, only for the kinds that
// cannot close by themselves, by the owner's limited "Çözüldü" (OperationalIssueResolveRules; never an invoice).
// When a mark holds:
// | Level / kind              | The mark holds while                                                                    |
// |---------------------------|------------------------------------------------------------------------------------------|
// | a job                     | the job is still the failure that was seen: failed, and not failed again after the mark  |
// | JOB_FAILED / JOB_PARTIAL  | every failure the record lists carries a holding job mark (one truth: the jobs' marks;   |
// |                           | marking the record marks its jobs, OperationalIssueService)                              |
// | LISTING_MISSING           | the link stays in the health state it was marked in                                      |
// | SYNC_FAILING              | the same error class keeps failing, for a day from the mark                              |
// | RECONCILE_OPEN_DIFF       | the open line count does not grow clearly past the count it was marked at               |
// | ORDER_LINE_UNMATCHED      | the panel gets no newer order with that code (UnmatchedOrderLineNotices)                 |
// | a webhook note            | the note says the same reason (NoteMarkOutlived)                                         |
// | any other kind            | the record stays open                                                                    |
// A record that closes keeps its mark as history; one that opens again loses it (IssueRecorder.Reopen); a mark a new failure
// or a new state undid makes the bell ring once more (UndoneByNewFailure). The order and return quarantines keep their own
// SeenAt (an entry seen, not a failure): they are not marks of this kind.
// The database's readers get the job and link rules through Expand: the rule is written once as an expression, the queries
// call JobSeen / JobSeenAt / ListingMarkHolds in their own lambdas, and Expand puts the rule in for EF; memory compiles the same.
internal static class SeenMarks
{
    // ---- Job level ----

    // The failed statuses a job mark is for (dead, awaiting review, blocked).
    public static readonly JobStatus[] JobStatuses = [JobStatus.Dead, JobStatus.ManualReview, JobStatus.Blocked];

    // The job rule, once: (status, the time the job ended, the time of the mark). The statuses are JobStatuses, written out
    // so that memory and EF read the same plain comparisons (SeenMarksTests pins that they agree).
    private static readonly Expression<Func<JobStatus, DateTimeOffset, DateTimeOffset, bool>> JobMarkRule =
        (status, endedAt, markedAt) => (status == JobStatus.Dead || status == JobStatus.ManualReview || status == JobStatus.Blocked) && markedAt >= endedAt;

    private static readonly Func<JobStatus, DateTimeOffset, DateTimeOffset, bool> JobMarkInMemory = JobMarkRule.Compile();

    // A job ended (CompletedAt, else CreatedAt) at endedAt and marked at markedAt: the mark holds (a job retried by hand that
    // fails once more is to be seen again).
    public static bool JobMarkHolds(JobStatus status, DateTimeOffset endedAt, DateTimeOffset markedAt) => JobMarkInMemory(status, endedAt, markedAt);

    public static bool JobMarkHolds(IntegrationJob job, IntegrationJobAcknowledgement mark)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(mark);
        return JobMarkHolds(job.Status, job.CompletedAt ?? job.CreatedAt, mark.AcknowledgedAt);
    }

    // In a query only (Expand puts the rule in): the job carries a mark that holds.
    public static bool JobSeen(AppDbContext db, IntegrationJob job) => throw QueriesOnly();

    // In a query only (Expand puts the rule in): when the job's holding mark was set; null when unseen.
    public static DateTimeOffset? JobSeenAt(AppDbContext db, IntegrationJob job) => throw QueriesOnly();

    // A mark is its job's tenant's (JobAcknowledgements writes it so): the job's tenant correlates it as well as the job's id, so the subquery
    // carries its own tenant condition (ARC-011) and the answer is the same.
    private static readonly Expression<Func<AppDbContext, IntegrationJob, bool>> JobSeenQuery =
        (db, job) => db.IntegrationJobAcknowledgements.Any(mark => mark.TenantId == job.TenantId && mark.JobId == job.Id && JobMarkHolds(job.Status, job.CompletedAt ?? job.CreatedAt, mark.AcknowledgedAt));

    private static readonly Expression<Func<AppDbContext, IntegrationJob, DateTimeOffset?>> JobSeenAtQuery =
        (db, job) => db.IntegrationJobAcknowledgements.Where(mark => mark.TenantId == job.TenantId && mark.JobId == job.Id && JobMarkHolds(job.Status, job.CompletedAt ?? job.CreatedAt, mark.AcknowledgedAt))
            .Select(mark => (DateTimeOffset?)mark.AcknowledgedAt).FirstOrDefault();

    // The jobs nobody saw (or whose mark a later failure outlived): every reader that counts open failures.
    public static Expression<Func<IntegrationJob, bool>> JobUnseen(AppDbContext db) => Expand<IntegrationJob, bool>(job => !JobSeen(db, job));

    // A job mark for a problem record (the newest holding mark of its jobs).
    internal sealed record JobMark(DateTimeOffset At, Guid? UserId, string? Name);

    // JOB_FAILED / JOB_PARTIAL follow their jobs' marks: the record is seen while every failure it lists carries a holding mark
    // (null: a failure without one); the newest mark names who saw it. A failure without one undoes the record's mark.
    internal static void FollowJobMarks(OperationalIssue issue, IReadOnlyCollection<JobMark?> marks)
    {
        ArgumentNullException.ThrowIfNull(issue);
        ArgumentNullException.ThrowIfNull(marks);
        if (marks.All(mark => mark is not null))
        {
            if (issue.AcknowledgedAt is null && marks.OrderByDescending(mark => mark!.At).FirstOrDefault() is { } newest)
                Mark(issue, newest.At, newest.UserId, newest.Name);
        }
        else if (issue.AcknowledgedAt is not null) UndoneByNewFailure(issue);
    }

    // ---- Problem level ----

    // Counted (Sorunlar' Açık tab, every problem counter, the bell): open and not seen.
    public static readonly Expression<Func<OperationalIssue, bool>> IssueUnseen = issue => issue.Status != IssueStatus.Resolved && issue.AcknowledgedAt == null;

    // Sorunlar' Görülenler tab: open and seen.
    public static readonly Expression<Func<OperationalIssue, bool>> IssueSeen = issue => issue.Status != IssueStatus.Resolved && issue.AcknowledgedAt != null;

    // The owner's mark on a problem record: who and when. A kind whose mark is for a state sets it next (MarkAsync).
    internal static void Mark(OperationalIssue issue, DateTimeOffset at, Guid? userId, string? userName)
    {
        ArgumentNullException.ThrowIfNull(issue);
        issue.AcknowledgedAt = at;
        issue.AcknowledgedByUserId = userId;
        issue.AcknowledgedByName = userName;
    }

    // The owner's "Görüldü" on a record (Sorunlar): the mark, with the state it is for where the kind has one. A job kind's
    // jobs are marked by the caller first (OperationalIssueService).
    internal static async Task MarkAsync(AppDbContext db, Guid tenantId, OperationalIssue issue, DateTimeOffset now, Guid userId, string? userName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        Mark(issue, now, userId, userName);
        // A missing listing's mark is for the link's state now (ListingMarkHolds).
        if (issue.Kind == OperationalIssueKinds.ListingMissing && issue.ConnectionId is { } connectionId && Guid.TryParse(issue.Subject, out var variantId))
            issue.AcknowledgedStateAt = await db.MarketplaceVariantLinks.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == variantId)
                .Select(x => x.HealthChangedAt).FirstOrDefaultAsync(cancellationToken);
        // The nightly check's open lines: the mark is for the count at this moment (MarkedCount).
        if (issue.Kind == OperationalIssueKinds.ReconcileOpenDiff) issue.AcknowledgedStateCode = issue.OccurrenceCount.ToString(CultureInfo.InvariantCulture);
        // A failing read's mark is for its error class, for a day (ReadMarkOutlived): the time of the mark and the class.
        if (issue.Kind == OperationalIssueKinds.SyncFailing && issue.ConnectionId is { } readConnectionId)
        {
            issue.AcknowledgedStateAt = now;
            issue.AcknowledgedStateCode = OperationalProblemText.ErrorClass(await db.SyncCursors.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == readConnectionId && x.ResourceType == issue.Subject)
                .Select(x => x.LastError).FirstOrDefaultAsync(cancellationToken));
        }
    }

    // The owner's "Geri Al", and every reopen: no mark, no state it was for. Rings nothing by itself.
    internal static void Clear(OperationalIssue issue)
    {
        ArgumentNullException.ThrowIfNull(issue);
        issue.AcknowledgedAt = null;
        issue.AcknowledgedByUserId = null;
        issue.AcknowledgedByName = null;
        issue.AcknowledgedStateAt = null;
        issue.AcknowledgedStateCode = null;
    }

    // A seen problem a new failure (or a new state of its link, a grown count) made unseen again: for the bell it opens once
    // more (stage 5 review), so the next issue alert pass rings for it. Distinct from the owner's own "Geri Al" (Clear).
    internal static void UndoneByNewFailure(OperationalIssue issue)
    {
        Clear(issue);
        issue.OpenCount++;
    }

    // LISTING_MISSING (owner, 3 Dec 2026: a known problem is not a new one): the mark keeps the link's HealthChangedAt of that
    // moment (AcknowledgedStateAt) and holds while the link is in that state. The nightly re-check of a code still missing
    // writes nothing and keeps it; any change of the link's health after the mark (healed and broken again, even between two
    // issue-sync passes, or REJECTED become NOT_FOUND) is a new state that counts again.
    private static readonly Expression<Func<DateTimeOffset?, DateTimeOffset?, DateTimeOffset?, bool>> ListingMarkRule =
        (markedAt, stateAt, healthChangedAt) => markedAt != null && (healthChangedAt == null || stateAt != null && healthChangedAt <= stateAt);

    private static readonly Func<DateTimeOffset?, DateTimeOffset?, DateTimeOffset?, bool> ListingMarkInMemory = ListingMarkRule.Compile();

    public static bool ListingMarkHolds(DateTimeOffset? acknowledgedAt, DateTimeOffset? acknowledgedStateAt, DateTimeOffset? healthChangedAt) =>
        ListingMarkInMemory(acknowledgedAt, acknowledgedStateAt, healthChangedAt);

    // The broken links whose LISTING_MISSING record is not open with a holding mark: the links the counters count.
    public static IQueryable<MarketplaceVariantLink> UnseenLinks(AppDbContext db, IQueryable<MarketplaceVariantLink> links)
    {
        ArgumentNullException.ThrowIfNull(links);
        var kind = OperationalIssueKinds.ListingMissing;
        return links.Where(Expand<MarketplaceVariantLink, bool>(x => !db.OperationalIssues.Any(issue => issue.TenantId == x.TenantId && issue.ConnectionId == x.ConnectionId && issue.Kind == kind
            && issue.Subject == x.VariantId.ToString() && issue.Status != IssueStatus.Resolved && ListingMarkHolds(issue.AcknowledgedAt, issue.AcknowledgedStateAt, x.HealthChangedAt))));
    }

    // SYNC_FAILING (owner, 4 Dec 2026: "gördüm ama hep sorun var zannediyorum"): the mark holds while the same error class
    // keeps failing, for a day from the mark. Another class outlives it at once; still failing a day after the mark, it comes
    // back once (counts again, rings at most once a day). A success ends the record; a new break is a reopen.
    internal static readonly TimeSpan ReadMarkHoldsFor = TimeSpan.FromHours(24);

    internal static bool ReadMarkOutlived(OperationalIssue issue, string? lastError, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(issue);
        return issue.AcknowledgedAt is not null && issue.AcknowledgedStateAt is { } markedAt
            && (issue.AcknowledgedStateCode is { } markedClass && OperationalProblemText.ErrorClass(lastError) is { } currentClass && currentClass != markedClass
                || now - markedAt >= ReadMarkHoldsFor);
    }

    // A webhook note (WebhookPendingNotes) keeps one record per connection and direction, so another reason lands on the same
    // record: the mark was for the reason it was set on. A text that differs only in its numbers (a wait) says the same.
    internal static bool NoteMarkOutlived(OperationalIssue issue, string code, string summary)
    {
        ArgumentNullException.ThrowIfNull(issue);
        return issue.AcknowledgedAt is not null && (issue.Code != code || WithoutDigits(issue.Summary) != WithoutDigits(summary));
    }

    private static string WithoutDigits(string text) => string.Concat(text.Where(character => !char.IsDigit(character)));

    // UndoneByNewFailure for a writer that updates the row in one statement.
    internal static void UndoneByNewFailure(UpdateSettersBuilder<OperationalIssue> setters) => setters
        .SetProperty(x => x.AcknowledgedAt, (DateTimeOffset?)null)
        .SetProperty(x => x.AcknowledgedByUserId, (Guid?)null)
        .SetProperty(x => x.AcknowledgedByName, (string?)null)
        .SetProperty(x => x.AcknowledgedStateAt, (DateTimeOffset?)null)
        .SetProperty(x => x.AcknowledgedStateCode, (string?)null)
        .SetProperty(x => x.OpenCount, x => x.OpenCount + 1);

    // RECONCILE_OPEN_DIFF: the open line count the mark was set at (null: no mark, or none recorded). The nightly check undoes
    // the mark when its count grows clearly past it (FullStockReconcileIssues).
    internal static int? MarkedCount(OperationalIssue issue)
    {
        ArgumentNullException.ThrowIfNull(issue);
        return issue.AcknowledgedAt is not null && int.TryParse(issue.AcknowledgedStateCode, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seen) ? seen : null;
    }

    // ---- The rules in queries ----

    // The query with every JobSeen, JobSeenAt, JobMarkHolds and ListingMarkHolds call replaced by the rule itself (its
    // parameters by the call's arguments), so EF translates the rule as if it were written in the query.
    public static Expression<Func<T, TResult>> Expand<T, TResult>(Expression<Func<T, TResult>> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return (Expression<Func<T, TResult>>)new Expander().Visit(query);
    }

    private static readonly MethodInfo JobSeenMethod = typeof(SeenMarks).GetMethod(nameof(JobSeen))!;
    private static readonly MethodInfo JobSeenAtMethod = typeof(SeenMarks).GetMethod(nameof(JobSeenAt))!;
    private static readonly MethodInfo JobMarkHoldsMethod = typeof(SeenMarks).GetMethod(nameof(JobMarkHolds), [typeof(JobStatus), typeof(DateTimeOffset), typeof(DateTimeOffset)])!;
    private static readonly MethodInfo ListingMarkHoldsMethod = typeof(SeenMarks).GetMethod(nameof(ListingMarkHolds))!;

    private sealed class Expander : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            LambdaExpression? rule = node.Method == JobSeenMethod ? JobSeenQuery
                : node.Method == JobSeenAtMethod ? JobSeenAtQuery
                : node.Method == JobMarkHoldsMethod ? JobMarkRule
                : node.Method == ListingMarkHoldsMethod ? ListingMarkRule
                : null;
            if (rule is null) return base.VisitMethodCall(node);
            var arguments = node.Arguments.Select(argument => Visit(argument)!).ToArray();
            // The rule's own body may call another rule (JobSeen calls JobMarkHolds): expanded too.
            return Visit(PolicyExpressions.Inline(rule, arguments));
        }
    }

    private static NotSupportedException QueriesOnly() => new("SeenMarks.JobSeen / JobSeenAt are for queries passed through SeenMarks.Expand.");
}
