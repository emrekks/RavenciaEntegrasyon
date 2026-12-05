using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Stok ve Fiyat Kontrolü (Gecelik)" (plan of 2 Dec 2026, §6.3, phase A4): the lines a scheduled SHADOW or DIFF night really
// left open (NightlyReconcileOutcomes.CountsAsProblem: the marketplace still shows another value, refused it, answered unclear,
// or the batch never went) become one problem record per connection (OperationalIssueKinds.ReconcileOpenDiff), written here
// only, after the run's end. Its count (OccurrenceCount) is those lines.
// - It opens only when two judged nights in a row leave such lines (a difference of one night is no problem yet).
// - A judged night that leaves none closes it (AUTO). A night that did not judge (its read fell back, its proof failed, it was
//   ended in its proof), a manual run and a FULL run leave it as it is; switching the connection to FULL closes it.
// - The bell (OperationalIssueAlerts) rings when it opens and when its count grows clearly past the count it last rang for or
//   was marked "Görüldü" at (at least 5 more and a quarter more): 40 → 38 → 41 rings nothing. The base is kept in Subject (the
//   count it last rang for) and, for a mark, in AcknowledgedStateCode (the count at the mark).
// A concurrent change of the record (xmin: an owner's mark) is read again and the night applied once more.
internal static class FullStockReconcileIssues
{
    internal static string Key(Guid connectionId) => $"fullstock-diff-open:{connectionId:N}";
    internal const string Code = "RECONCILE_OPEN_DIFF";
    private const int Attempts = 3;

    // The growth that rings again: at least 5 lines and a quarter more than the base.
    internal static bool Grew(int baseCount, int count) => count >= baseCount + Math.Max(5, (int)Math.Ceiling(baseCount * 0.25));

    internal static async Task RecordAsync(AppDbContext db, FullStockReconcileRun run, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (run.Mode == FullStockReconcileModes.Full || run.Trigger != FullStockReconcilePolicy.ScheduledTrigger || run.FallbackReason is not null) return;
        var tally = FullStockReconcileNightly.Tally(run.OutcomeJson);
        if (!FullStockReconcileNightly.Proven(tally)) return;
        var count = tally.GetValueOrDefault(NightlyReconcileOutcomes.ProblemCountKey);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await ApplyAsync(db, run, count, now, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < Attempts)
            {
                foreach (var entry in db.ChangeTracker.Entries<OperationalIssue>().ToList()) entry.State = EntityState.Detached;
            }
        }
    }

    // Closes the connection's open record (the connection went back to FULL: no nightly proof any more).
    internal static async Task CloseAsync(AppDbContext db, Guid tenantId, Guid connectionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = Key(connectionId);
        if (await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, cancellationToken) is { Status: not IssueStatus.Resolved } issue)
            IssueRecorder.Close(issue, now);
    }

    private static async Task ApplyAsync(AppDbContext db, FullStockReconcileRun run, int count, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = Key(run.ConnectionId);
        var issue = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.DedupeKey == key, cancellationToken);
        if (count == 0)
        {
            if (issue is { Status: not IssueStatus.Resolved }) IssueRecorder.Close(issue, now);
            return;
        }
        if (issue is null || issue.Status == IssueStatus.Resolved)
        {
            // Opens only on the second judged night in a row with open lines.
            if (await PreviousCountAsync(db, run, cancellationToken) is not > 0) return;
            if (issue is null)
            {
                issue = new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = run.TenantId, DedupeKey = key, Code = Code, Summary = "", Status = IssueStatus.Open, FirstSeenAt = now, LastSeenAt = now, OccurrenceCount = count };
                db.OperationalIssues.Add(issue);
            }
            else IssueRecorder.Reopen(issue, now);
            issue.Subject = Base(count);
        }
        else
        {
            var baseCount = issue.AcknowledgedAt is not null && int.TryParse(issue.AcknowledgedStateCode, out var seen) ? seen
                : int.TryParse(issue.Subject, out var rung) ? rung : issue.OccurrenceCount;
            if (Grew(baseCount, count))
            {
                IssueRecorder.SeenUndoneByNewFailure(issue);
                issue.Subject = Base(count);
            }
        }
        issue.Code = Code;
        issue.Summary = NightlySummaryText.IssueSummary(count);
        issue.LastSeenAt = now;
        issue.OccurrenceCount = count;
        issue.ConnectionId ??= run.ConnectionId;
        issue.Kind ??= OperationalIssueKinds.ReconcileOpenDiff;
    }

    private static string Base(int count) => count.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // The problem count of the connection's previous judged scheduled night (null: none, or it left no count).
    private static async Task<int?> PreviousCountAsync(AppDbContext db, FullStockReconcileRun run, CancellationToken cancellationToken)
    {
        var earlier = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && x.Id != run.Id && x.CompletedAt != null && x.Trigger == FullStockReconcilePolicy.ScheduledTrigger
                && x.Mode != FullStockReconcileModes.Full && x.Phase == FullStockReconcilePhases.Done && x.FallbackReason == null && x.Cycle == null)
            .OrderByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id).Select(x => x.OutcomeJson).Take(10).ToListAsync(cancellationToken);
        foreach (var json in earlier)
        {
            var tally = FullStockReconcileNightly.Tally(json);
            if (!FullStockReconcileNightly.Proven(tally)) continue;
            return tally.TryGetValue(NightlyReconcileOutcomes.ProblemCountKey, out var count) ? count : null;
        }
        return null;
    }
}
