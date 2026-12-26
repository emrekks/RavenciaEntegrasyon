using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// İşlem Takibi › "Görüldü Olarak İşaretle" and "Geri Al" (owner, 1 Dec 2026): the owner's statement that he has seen a
// failed job (dead, blocked or awaiting review). It writes the mark, its audit record and the reading of the job's own
// bell alert (JobFailureAlertPolicy.Href); it never retries, cancels or removes the job, which stays in İşlem Takibi.
// Genel Bakış's Entegrasyon Durumu counts only the failures nobody marked (DashboardIntegrationMatrix.ProblemQuery). When a
// mark holds is SeenMarks' rule (ARC-020: the job and problem "Görüldü" rules in one place); this class writes the marks.
public static class JobAcknowledgements
{
    public const string MarkedAction = "JOB_FAILURE_ACKNOWLEDGED";
    public const string ClearedAction = "JOB_FAILURE_ACKNOWLEDGEMENT_CLEARED";

    public static async Task<ServiceResult<JobAcknowledgeResult>> MarkAsync(AppDbContext db, Guid tenantId, Guid userId, JobAcknowledgeCommand command, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        if (Selection(command) is not { } ids)
            return ServiceResult<JobAcknowledgeResult>.Fail("JOB_ACK_SELECTION_INVALID", $"İşaretlemek için 1 ile {JobAcknowledgeCommand.MaximumJobs} arasında iş seçin.", 400);
        try
        {
            return await MarkOnceAsync(db, tenantId, userId, ids, now.ToUniversalTime(), correlationId, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Two marks of the same job at once: the other one stands; this one is read again.
            db.ChangeTracker.Clear();
            return await MarkOnceAsync(db, tenantId, userId, ids, now.ToUniversalTime(), correlationId, cancellationToken);
        }
    }

    private static async Task<ServiceResult<JobAcknowledgeResult>> MarkOnceAsync(AppDbContext db, Guid tenantId, Guid userId, Guid[] ids, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        var failed = SeenMarks.JobStatuses;
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && ids.Contains(job.Id) && failed.Contains(job.Status))
            .ToListAsync(cancellationToken);
        var jobIds = jobs.Select(job => job.Id).ToArray();
        var existing = await db.IntegrationJobAcknowledgements.Where(mark => mark.TenantId == tenantId && jobIds.Contains(mark.JobId)).ToDictionaryAsync(mark => mark.JobId, cancellationToken);
        var userName = await db.Users.AsNoTracking().Where(user => user.Id == userId).Select(user => user.DisplayName).SingleOrDefaultAsync(cancellationToken);
        int marked = 0, unchanged = 0;
        var markedIds = new List<Guid>();
        foreach (var job in jobs)
        {
            if (existing.TryGetValue(job.Id, out var mark) && SeenMarks.JobMarkHolds(job, mark)) { unchanged++; continue; }
            if (mark is null)
            {
                mark = new IntegrationJobAcknowledgement { Id = Guid.CreateVersion7(), TenantId = tenantId, JobId = job.Id };
                db.IntegrationJobAcknowledgements.Add(mark);
            }
            mark.AcknowledgedByUserId = userId;
            mark.AcknowledgedByName = userName;
            mark.AcknowledgedAt = now;
            db.AuditLogs.Add(Audit(tenantId, userId, MarkedAction, job, correlationId, now));
            markedIds.Add(job.Id);
            marked++;
        }
        await db.SaveChangesAsync(cancellationToken);
        // The job's own bell alert is read with it (an alert covering other jobs of the day keeps its state).
        var hrefs = markedIds.Select(JobFailureAlertPolicy.Href).ToArray();
        if (hrefs.Length > 0)
            await db.PanelNotifications
                .Where(notice => notice.TenantId == tenantId && notice.UserId == null && notice.ReadAt == null && notice.ClientKey.StartsWith(JobFailureAlertPolicy.KeyPrefix) && notice.Href != null && hrefs.Contains(notice.Href))
                .ExecuteUpdateAsync(set => set.SetProperty(notice => notice.ReadAt, now), cancellationToken);
        await ReadRelatedNoticesAsync(db, tenantId, jobs.Where(job => markedIds.Contains(job.Id)).ToList(), now, cancellationToken);
        return ServiceResult<JobAcknowledgeResult>.Ok(new(marked, unchanged, ids.Length - marked - unchanged));
    }

    // "Tümü Görüldü" (owner, 21 Dec 2026): every unseen failed job the list's filters hold, newest first, in
    // batches of MaximumJobs through the same mark as one job (audit row, bell alerts), at most MaximumMatching per request.
    // Only the tenant's jobs are read (FilteredJobs); a repeat finds nothing unseen and marks nothing.
    public static async Task<ServiceResult<JobAcknowledgeMatchingResult>> MarkMatchingAsync(AppDbContext db, Guid tenantId, Guid userId, JobListQuery query, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(query);
        // The filters alone pick the jobs: no ids, no paging, no search, no model rows.
        var filtered = JobOperationsService.FilteredJobs(db, tenantId, query with { Ids = null, Search = null, After = null, GroupByModel = false, HideSeen = false });
        if (filtered is null) return ServiceResult<JobAcknowledgeMatchingResult>.Ok(new(0, false));
        var failed = SeenMarks.JobStatuses;
        var unseen = filtered.Where(job => failed.Contains(job.Status)).Where(ReplacedJobs.IsNotReplaced).Where(SeenMarks.JobUnseen(db));
        var marked = 0;
        while (marked < JobAcknowledgeMatchingResult.MaximumMatching)
        {
            var take = Math.Min(JobAcknowledgeCommand.MaximumJobs, JobAcknowledgeMatchingResult.MaximumMatching - marked);
            var ids = await unseen.OrderByDescending(job => job.CreatedAt).ThenByDescending(job => job.Id).Select(job => job.Id).Take(take).ToArrayAsync(cancellationToken);
            if (ids.Length == 0) return ServiceResult<JobAcknowledgeMatchingResult>.Ok(new(marked, false));
            var batch = await MarkAsync(db, tenantId, userId, new(ids), now, correlationId, cancellationToken);
            if (!batch.Succeeded) return ServiceResult<JobAcknowledgeMatchingResult>.Fail(batch.Error!.Code, batch.Error.Message, batch.Error.Status);
            db.ChangeTracker.Clear();
            // A batch that marks nothing would be read again and again (a job whose mark cannot hold): stop.
            if (batch.Value!.Marked == 0) return ServiceResult<JobAcknowledgeMatchingResult>.Ok(new(marked, false));
            marked += batch.Value.Marked;
        }
        return ServiceResult<JobAcknowledgeMatchingResult>.Ok(new(marked, await unseen.AnyAsync(cancellationToken)));
    }

    public static async Task<ServiceResult<JobAcknowledgeClearResult>> ClearAsync(AppDbContext db, Guid tenantId, Guid userId, JobAcknowledgeCommand command, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        if (Selection(command) is not { } ids)
            return ServiceResult<JobAcknowledgeClearResult>.Fail("JOB_ACK_SELECTION_INVALID", $"İşaretini kaldırmak için 1 ile {JobAcknowledgeCommand.MaximumJobs} arasında iş seçin.", 400);
        var marks = await db.IntegrationJobAcknowledgements.Where(mark => mark.TenantId == tenantId && ids.Contains(mark.JobId)).ToListAsync(cancellationToken);
        var markedIds = marks.Select(mark => mark.JobId).ToArray();
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(job => job.TenantId == tenantId && markedIds.Contains(job.Id)).ToDictionaryAsync(job => job.Id, cancellationToken);
        now = now.ToUniversalTime();
        foreach (var mark in marks)
        {
            db.IntegrationJobAcknowledgements.Remove(mark);
            if (jobs.TryGetValue(mark.JobId, out var job)) db.AuditLogs.Add(Audit(tenantId, userId, ClearedAction, job, correlationId, now));
        }
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<JobAcknowledgeClearResult>.Ok(new(marks.Count));
    }

    // The notices that only stood for the marked jobs are read with them: a day's "N more" job-alert summary once no job
    // alert of that day is unread, and a read's open "Senkronizasyon Art Arda Başarısız" notice once its streak is all seen.
    private static async Task ReadRelatedNoticesAsync(AppDbContext db, Guid tenantId, IReadOnlyList<IntegrationJob> marked, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (marked.Count == 0) return;
        var prefix = JobFailureAlertPolicy.KeyPrefix;
        var summaries = await db.PanelNotifications
            .Where(notice => notice.TenantId == tenantId && notice.UserId == null && notice.ReadAt == null && notice.ClientKey.StartsWith(prefix) && notice.ClientKey.EndsWith(JobFailureAlertPolicy.SummarySuffix))
            .ToListAsync(cancellationToken);
        foreach (var summary in summaries)
        {
            var dayPrefix = JobFailureAlertPolicy.CountedPrefix(summary.ClientKey);
            // The invoices' alerts have a summary of their own ("…:invoice:summary"): the other jobs' one does not wait for them.
            var invoicePrefix = JobFailureAlertPolicy.IsInvoiceKey(summary.ClientKey) ? null : dayPrefix + JobFailureAlertPolicy.InvoiceKeyPart;
            var openOfDay = await db.PanelNotifications.AnyAsync(notice => notice.TenantId == tenantId && notice.UserId == null && notice.ReadAt == null
                && notice.ClientKey.StartsWith(dayPrefix) && !notice.ClientKey.EndsWith(JobFailureAlertPolicy.SummarySuffix) && (invoicePrefix == null || !notice.ClientKey.StartsWith(invoicePrefix)), cancellationToken);
            if (!openOfDay) summary.ReadAt = now;
        }
        foreach (var connectionId in marked.Where(job => job.ConnectionId != null).Select(job => job.ConnectionId!.Value).Distinct())
        {
            var cursorKey = $"attention:sync-cursor:{connectionId:N}:";
            var notices = await db.PanelNotifications
                .Where(notice => notice.TenantId == tenantId && notice.UserId == null && notice.ReadAt == null && notice.ClientKey.StartsWith(cursorKey))
                .ToListAsync(cancellationToken);
            if (notices.Count == 0) continue;
            var cursors = await db.SyncCursors.AsNoTracking()
                .Where(cursor => cursor.TenantId == tenantId && cursor.ConnectionId == connectionId)
                .Select(cursor => new { cursor.ResourceType, cursor.LastError, cursor.LastSuccessAt })
                .ToListAsync(cancellationToken);
            foreach (var cursor in cursors)
            {
                var ofCursor = notices.Where(notice => notice.ClientKey.StartsWith($"{cursorKey}{cursor.ResourceType}:", StringComparison.Ordinal)).ToList();
                if (ofCursor.Count == 0 || !await StreakSeenAsync(db, tenantId, connectionId, cursor.LastError, cursor.LastSuccessAt, cancellationToken)) continue;
                foreach (var notice in ofCursor) notice.ReadAt = now;
            }
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    // A read's failure streak (its sync cursor's last error, since its last success) whose failed jobs the owner has all
    // marked as seen, with none of that error still retrying: its "Senkronizasyon Art Arda Başarısız" notice is not raised
    // again (AttentionNoticeService) and its open one is read. A new failure of the streak is unmarked and raises it again.
    public static async Task<bool> StreakSeenAsync(AppDbContext db, Guid tenantId, Guid connectionId, string? lastError, DateTimeOffset? since, CancellationToken cancellationToken)
    {
        var code = lastError?.Split(':', 2)[0].Trim();
        if (string.IsNullOrEmpty(code)) return false;
        var from = since ?? DateTimeOffset.MinValue;
        var failed = SeenMarks.JobStatuses;
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && job.ConnectionId == connectionId && job.LastErrorCode == code)
            .Where(job => failed.Contains(job.Status) && (job.CompletedAt ?? job.CreatedAt) >= from
                || job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled)
            .Select(SeenMarks.Expand((IntegrationJob job) => new { job.Status, Seen = SeenMarks.JobSeen(db, job) }))
            .ToListAsync(cancellationToken);
        // Seen holds only for a failed job (SeenMarks): a job still retrying keeps the streak unseen.
        return jobs.Count > 0 && jobs.All(job => job.Seen);
    }

    private static Guid[]? Selection(JobAcknowledgeCommand command)
    {
        var ids = (command.JobIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        return ids.Length is 0 or > JobAcknowledgeCommand.MaximumJobs ? null : ids;
    }

    private static AuditLog Audit(Guid tenantId, Guid userId, string action, IntegrationJob job, string correlationId, DateTimeOffset now) => new()
    {
        TenantId = tenantId,
        ActorUserId = userId,
        Action = action,
        TargetType = "IntegrationJob",
        TargetId = job.Id.ToString("D"),
        Reason = $"{job.JobType}, {job.Status}, {job.LastErrorCode ?? "-"}",
        CorrelationId = correlationId,
        CreatedAt = now
    };
}
