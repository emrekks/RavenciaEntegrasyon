using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Stok ve Fiyat Kontrolü (Gecelik)" (plan of 2 Dec 2026, §6.3, phase A4): the lines a scheduled SHADOW or DIFF night really
// left open (NightlyReconcileOutcomes.CountsAsProblem: the marketplace still shows another value, refused it, answered unclear,
// the batch never went or the send could not take the offer) become one problem record per connection (OperationalIssueKinds.ReconcileOpenDiff), written here
// only, after the run's end. Its count (OccurrenceCount) is those lines.
// - It opens only when two judged nights in a row leave such lines (a difference of one night is no problem yet).
// - A judged night that leaves none closes it (AUTO). A difference that night could not read (NightlyReconcileOutcomes.SaysNothing)
//   is not closed: it stays in the count until a night reads it (UnansweredAsync, B13-1). A run that did not judge (its read fell back, its proof failed, it was
//   ended in its proof) and a FULL run leave it as it is, and so do switching the connection to FULL (which sends and reads
//   nothing back) and the record's age (OperationalIssueRetentionService): only a read that finds the differences gone closes it (C-01).
// - A SHADOW or DIFF run started by hand reads the connection's whole list as a night does: judged, with nothing open and nothing unread
//   that a night left open, it closes the record (CloseByManualAsync). It never opens one or changes its count.
// - While no control that reads is scheduled (off, or Tam Gönderim without hourly cycles) the summary says that the differences are not
//   checked any more, when they last were and what the owner can do (WithSchedule); while none can start at all (the start's own condition,
//   FullStockReconcileRuns.SkipReason: a SHADOW run needs the writes too) it says why instead. Written when the schedule is saved, after each
//   judged run and by the daily upkeep, and taken out again once a reading control is scheduled and can start.
// - A scheduled hourly cycle that found nothing open, and could read every variant the nights left open, closes it too (CloseByHourlyAsync, 20 Dec 2026), with
//   a summary naming the hourly check; an hourly cycle never opens it or changes its count.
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
        if (run.Mode == FullStockReconcileModes.Full || run.FallbackReason is not null) return;
        var tally = FullStockReconcileNightly.Tally(run.OutcomeJson);
        if (!FullStockReconcileNightly.Proven(tally)) return;
        var count = tally.GetValueOrDefault(NightlyReconcileOutcomes.ProblemCountKey);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (run.Trigger == FullStockReconcilePolicy.ScheduledTrigger) await ApplyAsync(db, run, count, now, cancellationToken);
                else await CloseByManualAsync(db, run, count, now, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < Attempts)
            {
                foreach (var entry in db.ChangeTracker.Entries<OperationalIssue>().ToList()) entry.State = EntityState.Detached;
            }
        }
    }

    private static readonly TimeZoneInfo Istanbul = DashboardReadService.ResolveTimezone("Europe/Istanbul");

    // Owner, 20 Dec 2026 ("eski hata sonraki başarıyla düşer"): a scheduled SHADOW or DIFF hourly cycle that tripped no breaker, did
    // not fall back and found no difference in the connection's whole list (HourlyReconcilePolicy.ClearsOpenDiff, judged by the caller)
    // closes the open record (AUTO) unless a variant it could not read (unread) is one the nights left open (UnansweredAsync), its summary saying which check closed it;
    // notListed: how many of the unread have no listing there, named apart in that summary. It never opens one or changes its count. Its own save,
    // after the cycle's: an owner's mark at the same moment (xmin) is read again; a record that still cannot be saved stays for the
    // next cycle or night, and the cycle goes on.
    internal static async Task CloseByHourlyAsync(AppDbContext db, FullStockReconcileRun run, IReadOnlyCollection<Guid> unread, int notListed, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (run.Cycle != FullStockReconcileCycles.Hourly || run.Mode == FullStockReconcileModes.Full || run.Trigger != FullStockReconcilePolicy.ScheduledTrigger
            || run.FallbackReason is not null || run.Breaker is not null) return;
        var key = Key(run.ConnectionId);
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            var issue = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.DedupeKey == key, cancellationToken);
            if (issue is not { Status: not IssueStatus.Resolved }) return;
            if (unread.Count > 0 && await UnansweredAsync(db, run, issue, now, cancellationToken, unread) > 0) return;
            IssueRecorder.Close(issue, now);
            issue.Summary = NightlySummaryText.ClosedByHourly(issue.OccurrenceCount, TimeZoneInfo.ConvertTime(now, Istanbul), unread.Count - notListed, notListed);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException)
            {
                db.Entry(issue).State = EntityState.Detached;
            }
        }
    }

    // A run the owner started by hand, judged by its proof: only a read of the connection's whole list that left nothing open closes.
    private static async Task CloseByManualAsync(AppDbContext db, FullStockReconcileRun run, int count, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = Key(run.ConnectionId);
        var issue = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.DedupeKey == key, cancellationToken);
        if (issue is not { Status: not IssueStatus.Resolved }) return;
        var whole = await db.MarketplaceComparisonRuns.AsNoTracking().AnyAsync(x => x.TenantId == run.TenantId && x.Id == run.ReadComparisonRunId
            && x.Status == MarketplaceComparisonStatuses.Completed && x.Scope == MarketplaceComparisonPolicy.ScopeAll, cancellationToken);
        if (count > 0 || !whole || await UnansweredAsync(db, run, issue, now, cancellationToken) > 0)
        {
            issue.Summary = await WithScheduleAsync(db, run.TenantId, run.ConnectionId, issue.Summary, now, globalWrites: true, cancellationToken);
            return;
        }
        IssueRecorder.Close(issue, now);
        issue.Summary = NightlySummaryText.ClosedByManual(issue.OccurrenceCount, TimeZoneInfo.ConvertTime(now, Istanbul));
    }

    // The open record's summary as the connection's schedule is now: saved schedules (SetScheduleAsync) and the daily upkeep. Its own save; a
    // record another writer changed at the same moment is read again, and one that still cannot be saved waits for the next upkeep.
    internal static async Task RefreshScheduleAsync(AppDbContext db, Guid tenantId, Guid connectionId, bool globalWrites, CancellationToken cancellationToken)
    {
        using var part = db.ServeTenant(tenantId);
        var key = Key(connectionId);
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            var issue = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, cancellationToken);
            if (issue is not { Status: not IssueStatus.Resolved }) return;
            var summary = await WithScheduleAsync(db, tenantId, connectionId, issue.Summary, null, globalWrites, cancellationToken);
            if (summary == issue.Summary) return;
            issue.Summary = summary;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException)
            {
                db.Entry(issue).State = EntityState.Detached;
            }
        }
    }

    // checkedAt: the end of the judged run in hand; null: the connection's last run that read and judged its list. globalWrites: the host's
    // write switch (a run that has just been judged ran with it on).
    private static async Task<string> WithScheduleAsync(AppDbContext db, Guid tenantId, Guid connectionId, string summary, DateTimeOffset? checkedAt, bool globalWrites,
        CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        var blocked = connection is null ? null
            : FullStockReconcileRuns.SkipReason(connection, await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, connectionId, cancellationToken), globalWrites);
        var schedule = await db.FullStockReconcileSchedules.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId, cancellationToken);
        if (blocked is null && FullStockReconcilePolicy.ReadsBack(schedule?.Frequency, schedule?.Mode)) return NightlySummaryText.Checked(summary);
        if (checkedAt is null)
        {
            var runs = await db.FullStockReconcileRuns.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Mode != FullStockReconcileModes.Full && x.Phase == FullStockReconcilePhases.Done
                    && x.CompletedAt != null && x.FallbackReason == null && x.Breaker == null)
                .OrderByDescending(x => x.CompletedAt).Take(NightsBack).Select(x => new { x.CompletedAt, x.Cycle, x.OutcomeJson }).ToListAsync(cancellationToken);
            checkedAt = runs.FirstOrDefault(x => x.Cycle != null || FullStockReconcileNightly.Proven(FullStockReconcileNightly.Tally(x.OutcomeJson)))?.CompletedAt;
        }
        DateTimeOffset? local = checkedAt is { } at ? TimeZoneInfo.ConvertTime(at, Istanbul) : null;
        return blocked is not null ? NightlySummaryText.CannotCheck(summary, local, blocked)
            : NightlySummaryText.NotChecked(summary, local, FullStockReconcileModes.Allowed(connection?.PlatformCode ?? "", FullStockReconcileModes.Diff));
    }

    private static async Task ApplyAsync(AppDbContext db, FullStockReconcileRun run, int count, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = Key(run.ConnectionId);
        var issue = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.DedupeKey == key, cancellationToken);
        var read = count;
        if (issue is { Status: not IssueStatus.Resolved }) count += await UnansweredAsync(db, run, issue, now, cancellationToken);
        if (count == 0)
        {
            if (issue is not { Status: not IssueStatus.Resolved }) return;
            IssueRecorder.Close(issue, now);
            issue.Summary = NightlySummaryText.Checked(issue.Summary);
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
            var baseCount = SeenMarks.MarkedCount(issue) is { } seen ? seen
                : int.TryParse(issue.Subject, out var rung) ? rung : issue.OccurrenceCount;
            if (Grew(baseCount, count))
            {
                SeenMarks.UndoneByNewFailure(issue);
                issue.Subject = Base(count);
            }
        }
        issue.Code = Code;
        var summary = NightlySummaryText.IssueSummary(read, count - read, read == 0 ? [] : await OpenModelsAsync(db, run, cancellationToken));
        issue.Summary = await WithScheduleAsync(db, run.TenantId, run.ConnectionId, summary, now, globalWrites: true, cancellationToken);
        issue.LastSeenAt = now;
        issue.OccurrenceCount = count;
        issue.ConnectionId ??= run.ConnectionId;
        issue.Kind ??= OperationalIssueKinds.ReconcileOpenDiff;
    }

    // The model codes of the night's own open lines (the ones its count counts), in the order of the codes.
    private static async Task<List<string>> OpenModelsAsync(AppDbContext db, FullStockReconcileRun run, CancellationToken cancellationToken)
    {
        string[] codes = [.. NightlyReconcileOutcomes.RealOpenCodes];
        var lines = await (from line in db.FullStockReconcileLines.AsNoTracking()
                           join variant in db.ProductVariants.AsNoTracking() on new { line.TenantId, Id = line.VariantId } equals new { variant.TenantId, variant.Id }
                           where line.TenantId == run.TenantId && line.RunId == run.Id && line.Outcome != null && codes.Contains(line.Outcome) && variant.ModelCode != null
                           select new { line.Outcome, line.ReadOutcome, line.MarketStockAtRead, variant.ModelCode }).ToListAsync(cancellationToken);
        return [.. lines.Where(x => NightlyReconcileOutcomes.CountsAsProblem(x.Outcome, x.ReadOutcome, x.MarketStockAtRead))
            .Select(x => x.ModelCode!.Trim()).Where(code => code.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)];
    }

    private static string Base(int count) => count.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private const int NightsBack = 10;

    private sealed record EarlierNight(Guid Id, DateTimeOffset CreatedAt, DateTimeOffset CompletedAt, Dictionary<string, int> Tally);

    // The connection's previous judged scheduled nights with their tallies, newest first: its last ten, or (since) every night
    // from that moment on and the ten before it.
    private static async Task<List<EarlierNight>> EarlierNightsAsync(AppDbContext db, FullStockReconcileRun run, DateTimeOffset? since, CancellationToken cancellationToken)
    {
        var nights = db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && x.Id != run.Id && x.CompletedAt != null && x.Trigger == FullStockReconcilePolicy.ScheduledTrigger
                && x.Mode != FullStockReconcileModes.Full && x.Phase == FullStockReconcilePhases.Done && x.FallbackReason == null && x.Cycle == null)
            .OrderByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id).Select(x => new { x.Id, x.CreatedAt, CompletedAt = x.CompletedAt!.Value, x.OutcomeJson });
        var later = since is null ? 0 : await nights.CountAsync(x => x.CompletedAt >= since, cancellationToken);
        var earlier = await nights.Take(later + NightsBack).ToListAsync(cancellationToken);
        return earlier.Select(x => new EarlierNight(x.Id, x.CreatedAt, x.CompletedAt, FullStockReconcileNightly.Tally(x.OutcomeJson)))
            .Where(x => FullStockReconcileNightly.Proven(x.Tally)).ToList();
    }

    // The problem count of the connection's previous judged scheduled night (null: none, or it left no count).
    private static async Task<int?> PreviousCountAsync(AppDbContext db, FullStockReconcileRun run, CancellationToken cancellationToken) =>
        await EarlierNightsAsync(db, run, null, cancellationToken) is [var night, ..] && night.Tally.TryGetValue(NightlyReconcileOutcomes.ProblemCountKey, out var count) ? count : null;

    // The differences earlier nights left open that this night says nothing of: walking back, a variant is one when the last
    // night that could read it left it open. The walk goes back past the night that opened the record, however many nights
    // could not read since. The lines go after 30 days: when those of a night since the opening may be gone, what the last night
    // carried unread and no line left explains is carried on (which variants it was is no longer known), as many as are still
    // unread, so the record never closes for lack of evidence. hourlyUnread: what an hourly cycle could not read, judged in
    // place of a night's lines; without a judged night to compare with, all of it counts (and all a run started by hand could not read).
    private static async Task<int> UnansweredAsync(AppDbContext db, FullStockReconcileRun run, OperationalIssue issue, DateTimeOffset now, CancellationToken cancellationToken,
        IReadOnlyCollection<Guid>? hourlyUnread = null)
    {
        var opened = issue.ReopenedAt ?? issue.FirstSeenAt;
        var linesKeptFrom = now - TimeSpan.FromDays(MarketplaceComparisonRetention.ReconcileLinesKeptDays);
        var nights = await EarlierNightsAsync(db, run, opened, cancellationToken);
        if (nights.Count == 0 && hourlyUnread is not null) return hourlyUnread.Count;
        if (nights.Count == 0 && run.Trigger == FullStockReconcilePolicy.ScheduledTrigger) return 0;
        Guid[] read = [run.Id, .. nights.Select(x => x.Id)];
        string[] codes = [.. NightlyReconcileOutcomes.RealOpenCodes, .. NightlyReconcileOutcomes.NotProvenCodes, NightlyReconcileOutcomes.NotSentNotListed];
        var lines = (await db.FullStockReconcileLines.AsNoTracking()
                .Where(x => x.TenantId == run.TenantId && read.Contains(x.RunId) && x.Outcome != null && codes.Contains(x.Outcome))
                .Select(x => new { x.RunId, x.VariantId, x.Outcome, x.ReadOutcome, x.MarketStockAtRead }).ToListAsync(cancellationToken))
            .ToLookup(x => x.RunId);
        HashSet<Guid> Unread(Guid runId) => lines[runId].Where(x => NightlyReconcileOutcomes.SaysNothing(x.Outcome, x.ReadOutcome, x.MarketStockAtRead)).Select(x => x.VariantId).ToHashSet();
        // The night's unread variants that a line of the nights before it left open, and how many are still unread where the lines end.
        (int Open, int Unexplained) Walk(Guid runId, IEnumerable<EarlierNight> before)
        {
            var unknown = runId == run.Id && hourlyUnread is not null ? [.. hourlyUnread] : Unread(runId);
            var open = 0;
            foreach (var night in before)
            {
                if (unknown.Count == 0) break;
                if (night.CreatedAt < linesKeptFrom) return (open, night.CompletedAt >= opened ? unknown.Count : 0);
                open += lines[night.Id].Where(x => NightlyReconcileOutcomes.CountsAsProblem(x.Outcome, x.ReadOutcome, x.MarketStockAtRead)).Select(x => x.VariantId).Distinct().Count(unknown.Contains);
                unknown.IntersectWith(Unread(night.Id));
            }
            return (open, 0);
        }

        if (nights.Count == 0) return Unread(run.Id).Count;
        var tonight = Walk(run.Id, nights);
        if (tonight.Unexplained == 0) return tonight.Open;
        var carried = issue.OccurrenceCount - nights[0].Tally.GetValueOrDefault(NightlyReconcileOutcomes.ProblemCountKey) - Walk(nights[0].Id, nights.Skip(1)).Open;
        return tonight.Open + Math.Clamp(carried, 0, tonight.Unexplained);
    }
}
