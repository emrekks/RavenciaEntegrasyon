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
    // Owner, 23 Dec 2026: a draft set aside on his "Sağlayıcıda Fatura Yok" (InvoiceReplacedDraftRead) is watched the same way; one
    // that turned up is read on for as long after it was found, until the provider reads it as cancelled.
    internal async Task<IReadOnlyList<InvoiceProblemNotices.Change>> QueueRejectedReplacementWatch(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        List<InvoiceProblemNotices.Change> notices = [];
        var since = now - InvoiceProviderRejectionPolicy.RejectedReplacementWatch;
        var replacedTargets = await db.AuditLogs.AsNoTracking()
            .Where(log => log.TenantId == tenantId && (log.Action == InvoiceProviderRejectionPolicy.ReplacedAuditAction || log.Action == InvoiceReplacedDraftRead.AuditAction) && log.CreatedAt >= since && log.TargetId != null)
            .Select(log => log.TargetId!)
            .Distinct()
            .ToListAsync(cancellationToken);
        var replacedIds = replacedTargets.Select(target => Guid.TryParse(target, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToList();
        var candidates = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.SequencePurpose == "REPLACED"
                && (replacedIds.Contains(x.Id) && (x.Status == InvoiceStatus.Rejected && x.ExternalReference != null || x.Status == InvoiceStatus.CancelledLocal && x.LastErrorCode == InvoiceReplacedDraftRead.RedraftedCode)
                    || x.Status == InvoiceStatus.ManualReview && x.LastErrorCode == InvoiceReplacedDraftRead.FoundCode && x.UpdatedAt >= since))
            .Select(x => new { x.Id, x.OrderId, x.ProviderConnectionId, x.ExternalReference, x.Status })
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
            // The reads work again: the marker's condition cleared, and three new failed days are news once more.
            if (recent.Count > 0 && recent[0] == JobStatus.Succeeded && await ReadsWorkAgainAsync(tenantId, candidate.Id, candidate.OrderId, candidate.Status, now, cancellationToken) is { } settled)
                notices.Add(settled);
            if (recent.Count == InvoiceProviderRejectionPolicy.RejectedWatchUnreadableDays && recent.All(status => status != JobStatus.Succeeded)
                && await TellOwnerRejectedWatchUnreadable(tenantId, candidate.Id, candidate.OrderId, candidate.ExternalReference, candidate.Status, now, cancellationToken) is { } notice)
                notices.Add(notice);
            var dedup = $"{prefix}{day}";
            if (await Jobs.JobEnqueuer.KeyTakenAsync(db, tenantId, InvoicingJobTypes.InvoiceReconcile, dedup, cancellationToken)) continue;
            Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, candidate.ProviderConnectionId, InvoicingJobTypes.InvoiceReconcile,
                JsonSerializer.Serialize(new { invoiceId = candidate.Id }), dedup, $"rejected-watch:{candidate.Id:N}:{day}", now)
            { Priority = JobPriorityPolicy.For(InvoicingJobTypes.InvoiceReconcile, userInitiated: false) });
        }
        return notices;
    }

    private static string MarkerKey(Guid invoiceId) => $"invoice-rejected-watch-unreadable:{invoiceId:N}";

    // The marker closes, and with it the watch's own notice while it still stands open (78-1): one open notice stands per stem, so an
    // old one would keep the next three failed days from ringing. A record that turned up issued (ManualReview) has its own notice
    // under the same stem; that one is about the old invoice and stays.
    private async Task<InvoiceProblemNotices.Change?> ReadsWorkAgainAsync(Guid tenantId, Guid invoiceId, Guid orderId, InvoiceStatus status, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = MarkerKey(invoiceId);
        var markedAt = await db.OperationalIssues.AsNoTracking().Where(issue => issue.TenantId == tenantId && issue.DedupeKey == key && issue.Status != IssueStatus.Resolved)
            .Select(issue => (DateTimeOffset?)(issue.ReopenedAt ?? issue.FirstSeenAt)).SingleOrDefaultAsync(cancellationToken);
        if (markedAt is not { } marked) return null;
        await new IssueRecorder(db).ResolveAsync(tenantId, key, now, cancellationToken);
        if (status == InvoiceStatus.ManualReview) return null;
        var stem = InvoiceProblemNoticePolicy.KeyStem(invoiceId, InvoiceProblemNoticePolicy.State.ResultUnknown);
        var since = marked.ToUniversalTime() - NoticeClockTolerance;
        var open = InvoiceProblemNoticePolicy.OpenSeverities.ToArray();
        return await db.PanelNotifications.AsNoTracking().AnyAsync(notification => notification.TenantId == tenantId && notification.UserId == null
                && notification.ClientKey.StartsWith(stem) && open.Contains(notification.Severity) && notification.CreatedAt >= since, cancellationToken)
            ? new(tenantId, invoiceId, orderId, null, default, null, null, [(InvoiceProblemNoticePolicy.State.ResultUnknown, InvoiceProblemNoticePolicy.WatchReadsAgain)])
            : null;
    }

    // Once per run of failed days: its operational issue is the marker (and stays listed), the bell notice says it. The issue is only
    // tracked; the notice is returned for the scan to write after its save, so the marker is stored before the owner is told.
    private async Task<InvoiceProblemNotices.Change?> TellOwnerRejectedWatchUnreadable(Guid tenantId, Guid invoiceId, Guid orderId, string? externalReference, InvoiceStatus status, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var refused = status == InvoiceStatus.Rejected;
        var code = refused ? InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode : InvoiceReplacedDraftPolicy.WatchUnreadableCode;
        var key = MarkerKey(invoiceId);
        var notice = new InvoiceProblemNotices.Change(tenantId, invoiceId, orderId, InvoiceProblemNoticePolicy.State.ResultUnknown,
            status, code, externalReference, []);
        var marker = await db.OperationalIssues.SingleOrDefaultAsync(issue => issue.TenantId == tenantId && issue.DedupeKey == key, cancellationToken);
        // Closed by a read that worked (never one the owner closed): the reads broke again.
        if (marker is { Status: IssueStatus.Resolved, ResolutionKind: OperationalIssueKinds.ResolvedAuto })
        {
            IssueRecorder.Reopen(marker, now);
            marker.LastSeenAt = now;
            marker.OccurrenceCount++;
            return notice;
        }
        if (marker is not null)
            return await NoticeLostAsync(tenantId, invoiceId, marker.Status, marker.ReopenedAt ?? marker.FirstSeenAt, now, cancellationToken) ? notice : null;
        db.OperationalIssues.Add(new OperationalIssue
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            DedupeKey = key,
            Code = code,
            Summary = refused ? "Yerine yenisi kesilen, E-Faturam'ın reddettiği bir faturanın günlük durum okuması üst üste yapılamadı."
                : "Yerine yenisi hazırlanan eski bir faturanın E-Faturam'daki günlük kontrolü üst üste yapılamadı.",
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
