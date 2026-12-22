using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The invoice due scan's watch of refused invoices the owner replaced: one status read per record and Istanbul day,
// and the owner told once when the reads keep failing. Run by InvoiceDueScan.ScanDue on the scope's context (scoped in DI).
internal sealed class InvoiceRejectedReplacementWatch(AppDbContext db)
{
    // How long after its marker a lost notice is still written (TellOwnerRejectedWatchUnreadable): well inside the week the
    // notification center keeps a notice (PanelNotificationPolicy.Retention), so a notice purged later never reads as lost.
    internal static readonly TimeSpan NoticeRetryWindow = TimeSpan.FromDays(1);

    // B14A-05 (second review): a refused invoice (29 / 405) the owner replaced is read once a day (one INVOICE_RECONCILE
    // per Istanbul day, a status read only, never a write) for InvoiceProviderRejectionPolicy.RejectedReplacementWatch
    // after its replacement, then no more. A read that is neither refused nor cancelled raises the owner's alarm
    // (Reconcile, RejectedNowAcceptedCode) and ends the watch, as a cancelled read does.
    // Third review: the watch is chosen from the durable fact, the owner's replacement audit record within the window (in
    // the query), never from the record's error column. A day whose read failed is read again the next day (a failed
    // read does not change a refused record, Reconcile); a read still running is not doubled; and when the reads of
    // RejectedWatchUnreadableDays days in a row failed, the owner is told once (a notice, its operational issue the marker).
    // IC-1: everything is only tracked here and stored by ScanDue's one last save, so a scan cut short stores nothing and its
    // retry counts once. ScanDue writes the returned notices after that save: they need no row of it (raw SQL reads the
    // existing order and inserts the notice), but a notice goes out only once its marker issue is stored, never without it.
    internal async Task<IReadOnlyList<InvoiceProblemNotices.Change>> QueueRejectedReplacementWatch(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        List<InvoiceProblemNotices.Change> notices = [];
        var since = now - InvoiceProviderRejectionPolicy.RejectedReplacementWatch;
        var replacedTargets = await db.AuditLogs.AsNoTracking()
            .Where(log => log.TenantId == tenantId && log.Action == InvoiceProviderRejectionPolicy.ReplacedAuditAction && log.CreatedAt >= since && log.TargetId != null)
            .Select(log => log.TargetId!)
            .Distinct()
            .ToListAsync(cancellationToken);
        var replacedIds = replacedTargets.Select(target => Guid.TryParse(target, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToList();
        if (replacedIds.Count == 0) return notices;
        var candidates = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && replacedIds.Contains(x.Id) && x.Status == InvoiceStatus.Rejected && x.SequencePurpose == "REPLACED" && x.ExternalReference != null)
            .Select(x => new { x.Id, x.OrderId, x.ProviderConnectionId, x.ExternalReference })
            .ToListAsync(cancellationToken);
        var day = now.ToOffset(TurkeyClock.Offset).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        foreach (var candidate in candidates)
        {
            var prefix = $"{InvoicingJobTypes.InvoiceReconcile}:{candidate.Id}:rejected-watch:";
            var recent = await db.IntegrationJobs.AsNoTracking()
                .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.InvoiceReconcile && job.JobDedupKey.StartsWith(prefix))
                .OrderByDescending(job => job.CreatedAt)
                .Select(job => job.Status)
                .Take(InvoiceProviderRejectionPolicy.RejectedWatchUnreadableDays)
                .ToListAsync(cancellationToken);
            if (recent.Count > 0 && recent[0] is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled) continue;
            // The daily read works again: the record of its failure closes.
            if (recent.Count > 0 && recent[0] == JobStatus.Succeeded)
                await new IssueRecorder(db).ResolveAsync(tenantId, UnreadableKey(candidate.Id), now, cancellationToken);
            if (recent.Count == InvoiceProviderRejectionPolicy.RejectedWatchUnreadableDays && recent.All(status => status != JobStatus.Succeeded)
                && await TellOwnerRejectedWatchUnreadable(tenantId, candidate.Id, candidate.OrderId, candidate.ExternalReference, now, cancellationToken) is { } notice)
                notices.Add(notice);
            var dedup = $"{prefix}{day}";
            if (await Jobs.JobEnqueuer.KeyTakenAsync(db, tenantId, InvoicingJobTypes.InvoiceReconcile, dedup, cancellationToken)) continue;
            Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, candidate.ProviderConnectionId, InvoicingJobTypes.InvoiceReconcile,
                JsonSerializer.Serialize(new { invoiceId = candidate.Id }), dedup, $"rejected-watch:{candidate.Id:N}:{day}", now)
            { Priority = JobPriorityPolicy.For(InvoicingJobTypes.InvoiceReconcile, userInitiated: false) });
        }
        return notices;
    }

    internal static string UnreadableKey(Guid invoiceId) => $"invoice-rejected-watch-unreadable:{invoiceId:N}";

    // Once per record: its operational issue is the marker (and stays listed), the bell notice says it. The issue is only
    // tracked; the notice is returned for the scan to write after its save, so the marker is stored before the owner is told.
    private async Task<InvoiceProblemNotices.Change?> TellOwnerRejectedWatchUnreadable(Guid tenantId, Guid invoiceId, Guid orderId, string? externalReference, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = UnreadableKey(invoiceId);
        var notice = new InvoiceProblemNotices.Change(tenantId, invoiceId, orderId, InvoiceProblemNoticePolicy.State.ResultUnknown,
            InvoiceStatus.Rejected, InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode, externalReference, []);
        var marker = await db.OperationalIssues.SingleOrDefaultAsync(issue => issue.TenantId == tenantId && issue.DedupeKey == key, cancellationToken);
        if (marker is not null)
        {
            var lost = await NoticeLostAsync(tenantId, invoiceId, marker.Status, marker.FirstSeenAt, now, cancellationToken);
            // Failing again after a read that worked closed it: the record opens again; the owner was told once already.
            if (marker is { Status: IssueStatus.Resolved, ResolutionKind: OperationalIssueKinds.ResolvedAuto })
            {
                IssueRecorder.Reopen(marker, now);
                marker.LastSeenAt = now;
            }
            return lost ? notice : null;
        }
        db.OperationalIssues.Add(new OperationalIssue
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            DedupeKey = key,
            Code = InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode,
            Summary = "Yerine yenisi kesilen, E-Faturam'ın reddettiği bir faturanın günlük durum okuması üst üste yapılamadı.",
            Status = IssueStatus.Open,
            FirstSeenAt = now,
            LastSeenAt = now,
            OccurrenceCount = 1
        });
        return notice;
    }

    // The marker stood but its notice did not: the write after the scan's save failed (InvoiceProblemNotices swallows it) or
    // the process ended between the two. The notice is written again only while the marker is open (not acknowledged or
    // resolved) and younger than NoticeRetryWindow, and only when no notice of the watch's stem was written since the marker:
    // one the owner read, dismissed or marked handled, or that closed, counts as written, so the owner is never told twice.
    // A notice of the same stem from before the marker (the record's earlier life) does not count. Two scans writing it at
    // once meet on the notice's key (RecordOneAsync).
    private async Task<bool> NoticeLostAsync(Guid tenantId, Guid invoiceId, IssueStatus status, DateTimeOffset markedAt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (status != IssueStatus.Open || markedAt < now - NoticeRetryWindow) return false;
        var stem = InvoiceProblemNoticePolicy.KeyStem(invoiceId, InvoiceProblemNoticePolicy.State.ResultUnknown);
        // The notice is stamped with the database's clock right after the marker's save (the application's clock).
        var since = markedAt.ToUniversalTime() - NoticeClockTolerance;
        return !await db.PanelNotifications.AsNoTracking().AnyAsync(notification => notification.TenantId == tenantId && notification.UserId == null
            && notification.ClientKey.StartsWith(stem) && notification.CreatedAt >= since, cancellationToken);
    }

    private static readonly TimeSpan NoticeClockTolerance = TimeSpan.FromMinutes(2);
}
