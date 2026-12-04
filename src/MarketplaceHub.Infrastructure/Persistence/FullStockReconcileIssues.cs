using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Stok ve Fiyat Kontrolü (Gecelik)" (plan of 2 Dec 2026, §6.3, phase A4): the lines a nightly SHADOW or DIFF run left not
// closed or not proven become one problem record per connection (OperationalIssueKinds.ReconcileOpenDiff), written here only,
// by the run at its end, in its unit of work. Its count (OccurrenceCount) is those lines and its subject the run (the window
// lists the lines). A night that leaves none closes it (AUTO); a night that could not prove (its read fell back) leaves it as
// it is. The bell (OperationalIssueAlerts) rings when it opens and when its count grows; an owner's "Görüldü" holds while the
// count does not grow, for a day from the mark (as a failing read's mark, OperationalIssueSync), then it counts again.
internal static class FullStockReconcileIssues
{
    internal static string Key(Guid connectionId) => $"fullstock-diff-open:{connectionId:N}";
    internal const string Code = "RECONCILE_OPEN_DIFF";
    internal static readonly TimeSpan SeenHolds = TimeSpan.FromHours(24);

    internal static async Task RecordAsync(AppDbContext db, FullStockReconcileRun run, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (run.Mode == FullStockReconcileModes.Full || run.FallbackReason is not null) return;
        var count = (run.OpenDiffCount ?? 0) + (run.NotProvenCount ?? 0);
        var key = Key(run.ConnectionId);
        var issue = db.OperationalIssues.Local.FirstOrDefault(x => x.TenantId == run.TenantId && x.DedupeKey == key)
            ?? await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.DedupeKey == key, cancellationToken);
        if (count == 0)
        {
            if (issue is { Status: not IssueStatus.Resolved }) IssueRecorder.Close(issue, now);
            return;
        }
        var summary = NightlySummaryText.IssueSummary(run.OpenDiffCount ?? 0, run.NotProvenCount ?? 0);
        if (issue is null)
        {
            db.OperationalIssues.Add(new OperationalIssue
            {
                Id = Guid.CreateVersion7(),
                TenantId = run.TenantId,
                DedupeKey = key,
                Code = Code,
                Summary = summary,
                Status = IssueStatus.Open,
                FirstSeenAt = now,
                LastSeenAt = now,
                OccurrenceCount = count,
                ConnectionId = run.ConnectionId,
                Kind = OperationalIssueKinds.ReconcileOpenDiff,
                Subject = run.Id.ToString("N")
            });
            return;
        }
        if (issue.Status == IssueStatus.Resolved) IssueRecorder.Reopen(issue, now);
        else if (count > issue.OccurrenceCount || issue.AcknowledgedAt is { } seen && now - seen >= SeenHolds) IssueRecorder.SeenUndoneByNewFailure(issue);
        issue.Code = Code;
        issue.Summary = summary;
        issue.LastSeenAt = now;
        issue.OccurrenceCount = count;
        issue.ConnectionId ??= run.ConnectionId;
        issue.Kind ??= OperationalIssueKinds.ReconcileOpenDiff;
        issue.Subject = run.Id.ToString("N");
    }
}
