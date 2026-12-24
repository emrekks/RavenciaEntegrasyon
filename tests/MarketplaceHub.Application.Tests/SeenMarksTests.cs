using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-020: the owner's "Görüldü" rules live in SeenMarks. These pin that the job rule and the listing rule read the same in
// memory and in the queries (Expand puts the rule itself in, so EF translates it), and each kind's rule of when a problem
// mark stops holding. The PostgreSQL behaviour is the readers' own tests (OpenJobFailures, the matrix, the monitor, the issue sync).
public sealed class SeenMarksTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_job_mark_holds_only_on_a_failed_job_not_failed_again_after_it()
    {
        foreach (var status in Enum.GetValues<JobStatus>())
        {
            var failed = SeenMarks.JobStatuses.Contains(status);
            Assert.Equal(failed, SeenMarks.JobMarkHolds(status, Now, Now));
            Assert.Equal(failed, SeenMarks.JobMarkHolds(status, Now, Now.AddMinutes(1)));
            Assert.False(SeenMarks.JobMarkHolds(status, Now, Now.AddMinutes(-1)));
        }
        var job = new IntegrationJob { Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), JobType = "T", JobDedupKey = "k", PayloadJson = "{}", PayloadHash = "h", EffectIdempotencyKey = "e", CorrelationId = "c", Status = JobStatus.Dead, CreatedAt = Now.AddHours(-2), CompletedAt = Now };
        var mark = new IntegrationJobAcknowledgement { Id = Guid.NewGuid(), TenantId = job.TenantId, JobId = job.Id, AcknowledgedAt = Now.AddMinutes(5) };
        Assert.True(SeenMarks.JobMarkHolds(job, mark));
        // Retried by hand and failed again after the mark: to be seen again.
        job.CompletedAt = Now.AddMinutes(10);
        Assert.False(SeenMarks.JobMarkHolds(job, mark));
    }

    [Fact]
    public void A_listing_mark_holds_while_the_link_stays_in_the_state_it_was_marked_in()
    {
        Assert.False(SeenMarks.ListingMarkHolds(null, Now, Now));
        Assert.True(SeenMarks.ListingMarkHolds(Now, null, null));
        Assert.True(SeenMarks.ListingMarkHolds(Now, Now, Now));
        Assert.True(SeenMarks.ListingMarkHolds(Now, Now, Now.AddMinutes(-1)));
        Assert.False(SeenMarks.ListingMarkHolds(Now, Now, Now.AddMinutes(1)));
        Assert.False(SeenMarks.ListingMarkHolds(Now, null, Now));
    }

    [Theory]
    [InlineData("WEBHOOK_RESUME_FAILED", "Neden: 5 dakika sonra", false)]
    [InlineData("WEBHOOK_RESUME_FAILED", "Neden: 12 dakika sonra", false)]
    [InlineData("WEBHOOK_RESUME_FAILED", "Neden: yetki yok", true)]
    [InlineData("WEBHOOK_PASSIVE_LEFT", "Neden: 5 dakika sonra", true)]
    public void A_webhook_note_mark_holds_while_the_note_says_the_same_reason(string code, string summary, bool outlived)
    {
        var note = new OperationalIssue { DedupeKey = "webhook-resume-pending:x", Code = "WEBHOOK_RESUME_FAILED", Summary = "Neden: 5 dakika sonra" };
        Assert.False(SeenMarks.NoteMarkOutlived(note, code, summary));
        SeenMarks.Mark(note, Now, Guid.NewGuid(), "Sahip");
        Assert.Equal(outlived, SeenMarks.NoteMarkOutlived(note, code, summary));
    }

    [Fact]
    public void The_job_rule_reaches_every_reader_query_as_sql()
    {
        using var db = DashboardOrderVisibilityTests.MetadataOnlyContext();
        var unseen = db.IntegrationJobs.Where(SeenMarks.JobUnseen(db)).ToQueryString();
        Assert.Contains("job_acknowledgements", unseen, StringComparison.Ordinal);
        Assert.Contains("NOT EXISTS", unseen, StringComparison.Ordinal);
        Assert.Contains("COALESCE", unseen, StringComparison.Ordinal);
        Assert.Contains("'DEAD'", unseen, StringComparison.Ordinal);
        var grouped = db.IntegrationJobs.GroupBy(SeenMarks.Expand((IntegrationJob x) => new { x.Status, Seen = SeenMarks.JobSeen(db, x) }))
            .Select(group => new { group.Key.Status, group.Key.Seen, Count = group.Count() }).ToQueryString();
        Assert.Contains("job_acknowledgements", grouped, StringComparison.Ordinal);
        var seenAt = db.IntegrationJobs.Select(SeenMarks.Expand((IntegrationJob x) => new { x.Id, Seen = SeenMarks.JobSeenAt(db, x) })).ToQueryString();
        Assert.Contains("\"AcknowledgedAt\"", seenAt, StringComparison.Ordinal);
        var links = SeenMarks.UnseenLinks(db, db.MarketplaceVariantLinks.AsNoTracking()).ToQueryString();
        Assert.Contains("operational_issues", links, StringComparison.Ordinal);
        Assert.Contains("\"AcknowledgedStateAt\"", links, StringComparison.Ordinal);
    }

    [Fact]
    public void The_query_markers_never_run_in_memory()
    {
        using var db = DashboardOrderVisibilityTests.MetadataOnlyContext();
        var job = new IntegrationJob { Id = Guid.NewGuid(), TenantId = Guid.NewGuid(), JobType = "T", JobDedupKey = "k", PayloadJson = "{}", PayloadHash = "h", EffectIdempotencyKey = "e", CorrelationId = "c", Status = JobStatus.Dead, CreatedAt = Now };
        Assert.Throws<NotSupportedException>(() => SeenMarks.JobSeen(db, job));
        Assert.Throws<NotSupportedException>(() => SeenMarks.JobSeenAt(db, job));
    }

    private static OperationalIssue Issue(string kind) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        DedupeKey = "k",
        Code = kind,
        Summary = "s",
        Kind = kind,
        Status = IssueStatus.Open,
        FirstSeenAt = Now,
        LastSeenAt = Now,
        OccurrenceCount = 3
    };

    [Fact]
    public void A_record_follows_its_jobs_marks_and_a_job_without_one_undoes_it()
    {
        var issue = Issue(OperationalIssueKinds.JobFailed);
        var who = Guid.NewGuid();
        SeenMarks.FollowJobMarks(issue, [new SeenMarks.JobMark(Now.AddMinutes(-5), Guid.NewGuid(), "Eski"), new SeenMarks.JobMark(Now, who, "Yeni")]);
        Assert.Equal((Now, who, "Yeni"), (issue.AcknowledgedAt!.Value, issue.AcknowledgedByUserId!.Value, issue.AcknowledgedByName));
        Assert.Equal(1, issue.OpenCount);
        SeenMarks.FollowJobMarks(issue, [new SeenMarks.JobMark(Now, who, "Yeni"), null]);
        Assert.Null(issue.AcknowledgedAt);
        // Undone by a new failure: the bell rings once more.
        Assert.Equal(2, issue.OpenCount);
    }

    [Fact]
    public void A_read_mark_is_outlived_by_another_error_class_or_a_day()
    {
        var issue = Issue(OperationalIssueKinds.SyncFailing);
        Assert.False(SeenMarks.ReadMarkOutlived(issue, "HTTP_503: x", Now));
        SeenMarks.Mark(issue, Now, Guid.NewGuid(), "Sahip");
        issue.AcknowledgedStateAt = Now;
        issue.AcknowledgedStateCode = OperationalProblemText.ErrorClass("HTTP_503: x");
        Assert.False(SeenMarks.ReadMarkOutlived(issue, "HTTP_503: y", Now.AddHours(23)));
        Assert.True(SeenMarks.ReadMarkOutlived(issue, "HTTP_503: y", Now + SeenMarks.ReadMarkHoldsFor));
        Assert.True(SeenMarks.ReadMarkOutlived(issue, "AUTH_FAILED: x", Now.AddMinutes(1)));
    }

    [Fact]
    public void A_reconcile_mark_keeps_the_count_it_was_set_at_and_clear_takes_every_part()
    {
        var issue = Issue(OperationalIssueKinds.ReconcileOpenDiff);
        Assert.Null(SeenMarks.MarkedCount(issue));
        SeenMarks.Mark(issue, Now, Guid.NewGuid(), "Sahip");
        issue.AcknowledgedStateCode = "7";
        Assert.Equal(7, SeenMarks.MarkedCount(issue));
        issue.AcknowledgedStateAt = Now;
        SeenMarks.Clear(issue);
        Assert.Equal((null, null, null, null, null), (issue.AcknowledgedAt, issue.AcknowledgedByUserId, issue.AcknowledgedByName, issue.AcknowledgedStateAt, issue.AcknowledgedStateCode));
        Assert.Null(SeenMarks.MarkedCount(issue));
        Assert.Equal(1, issue.OpenCount);
    }

    [Fact]
    public void The_problem_tabs_split_open_records_by_their_mark()
    {
        var open = Issue(OperationalIssueKinds.ListingMissing);
        var seen = Issue(OperationalIssueKinds.ListingMissing);
        SeenMarks.Mark(seen, Now, null, null);
        var closed = Issue(OperationalIssueKinds.ListingMissing);
        closed.Status = IssueStatus.Resolved;
        closed.AcknowledgedAt = Now;
        var unseenRule = SeenMarks.IssueUnseen.Compile();
        var seenRule = SeenMarks.IssueSeen.Compile();
        Assert.Equal((true, false), (unseenRule(open), seenRule(open)));
        Assert.Equal((false, true), (unseenRule(seen), seenRule(seen)));
        Assert.Equal((false, false), (unseenRule(closed), seenRule(closed)));
    }
}
