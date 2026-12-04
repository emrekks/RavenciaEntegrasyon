using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ISLEYICI-9 stage 1 / ISLEYICI-12 point 5 (16 Nov 2026): the one place an operational issue is opened, reopened or
// resolved by its key. The job processor, the finance handlers and the invoice adjustment tracking each kept a copy of
// this code. It works on the caller's AppDbContext (the same unit of work) and never saves: the change goes with the
// caller's next save, as before. An issue this unit of work already holds is found first, so one opened and resolved
// before the next save is resolved, not added twice (ISLEYICI-8).
internal sealed class IssueRecorder(AppDbContext db)
{
    // Opens the issue under its key, or reopens it with the new code and summary and counts the occurrence.
    public async Task RecordAsync(Guid tenantId, string key, string code, string summary, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var issue = await FindAsync(tenantId, key, cancellationToken);
        if (issue is null)
        {
            db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenantId, DedupeKey = key, Code = code, Summary = summary, Status = IssueStatus.Open, FirstSeenAt = now, LastSeenAt = now, OccurrenceCount = 1 });
            return;
        }
        if (issue.Status == IssueStatus.Resolved) Reopen(issue, now);
        issue.Status = IssueStatus.Open;
        issue.Code = code;
        issue.Summary = summary;
        issue.LastSeenAt = now;
        issue.OccurrenceCount++;
    }

    // A resolved issue seen again is a regression (plan 2 Dec 2026, principle 4): it opens with the time it reopened, and
    // the owner's "Görüldü" and the way it was closed go, so it counts again. An issue still open keeps its mark: the same
    // ongoing problem seen once more is not a new one. ResolvedAt stays (when it was last resolved).
    internal static void Reopen(OperationalIssue issue, DateTimeOffset now)
    {
        issue.Status = IssueStatus.Open;
        issue.ReopenedAt = now;
        issue.OpenCount++;
        issue.ResolutionKind = null;
        ClearAcknowledgement(issue);
    }

    // A seen problem a new failure (or a new state of its link) made unseen again: for the bell it opens once more (stage 5
    // review), so the next issue alert pass rings for it. Distinct from the owner's own "Geri Al", which rings nothing.
    internal static void SeenUndoneByNewFailure(OperationalIssue issue)
    {
        ClearAcknowledgement(issue);
        issue.OpenCount++;
    }

    internal static void ClearAcknowledgement(OperationalIssue issue)
    {
        issue.AcknowledgedAt = null;
        issue.AcknowledgedByUserId = null;
        issue.AcknowledgedByName = null;
        issue.AcknowledgedStateAt = null;
        issue.AcknowledgedStateCode = null;
    }

    // Closes the issue the way the caller names (AUTO by default: the condition cleared).
    internal static void Close(OperationalIssue issue, DateTimeOffset now, string resolutionKind = OperationalIssueKinds.ResolvedAuto)
    {
        issue.Status = IssueStatus.Resolved;
        issue.ResolvedAt = now;
        issue.ResolutionKind = resolutionKind;
    }

    // Resolves the issue under its key when it is not resolved yet. The stamps are what each caller wrote before: the
    // processor stamps ResolvedAt, the finance handlers ResolvedAt and LastSeenAt, the invoice adjustment tracking
    // LastSeenAt only.
    public async Task ResolveAsync(Guid tenantId, string key, DateTimeOffset now, CancellationToken cancellationToken, IssueResolveStamps stamps = IssueResolveStamps.ResolvedAt)
    {
        var issue = await FindAsync(tenantId, key, cancellationToken);
        if (issue is null || issue.Status == IssueStatus.Resolved) return;
        issue.Status = IssueStatus.Resolved;
        issue.ResolutionKind = OperationalIssueKinds.ResolvedAuto;
        if (stamps.HasFlag(IssueResolveStamps.ResolvedAt)) issue.ResolvedAt = now;
        if (stamps.HasFlag(IssueResolveStamps.LastSeenAt)) issue.LastSeenAt = now;
    }

    // Resolves the open issue under its key, reading the clock only when there is one; onlyIf narrows it to the issue the
    // caller's own check wrote (a key two writers may share). Says whether it resolved one.
    public async Task<bool> ResolveIfOpenAsync(Guid tenantId, string key, TimeProvider clock, CancellationToken cancellationToken, Func<OperationalIssue, bool>? onlyIf = null)
    {
        var issue = await FindAsync(tenantId, key, cancellationToken);
        if (issue is null || issue.Status == IssueStatus.Resolved || onlyIf?.Invoke(issue) == false) return false;
        Close(issue, clock.GetUtcNow());
        return true;
    }

    // ISLEYICI-12 point 5 (16 Nov 2026): the issues of one code under one key prefix, by key, read in one query with those
    // this unit of work already holds: for a caller that opens and resolves many in one pass (the finance record issues),
    // which keeps its own open/resolve rules (a reopen counts only a resolved issue, the code never changes).
    public async Task<Dictionary<string, OperationalIssue>> ByPrefixAsync(Guid tenantId, string code, string prefix, CancellationToken cancellationToken)
    {
        var found = await db.OperationalIssues
            .Where(x => x.TenantId == tenantId && x.Code == code && x.DedupeKey.StartsWith(prefix))
            .ToListAsync(cancellationToken);
        foreach (var local in db.OperationalIssues.Local.Where(x => x.TenantId == tenantId && x.Code == code && x.DedupeKey.StartsWith(prefix, StringComparison.Ordinal)))
            if (!found.Contains(local)) found.Add(local);
        return found.GroupBy(x => x.DedupeKey, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
    }

    private async Task<OperationalIssue?> FindAsync(Guid tenantId, string key, CancellationToken cancellationToken) =>
        db.OperationalIssues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.DedupeKey == key)
        ?? await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, cancellationToken);
}

[Flags]
internal enum IssueResolveStamps
{
    None = 0,
    ResolvedAt = 1,
    LastSeenAt = 2
}
