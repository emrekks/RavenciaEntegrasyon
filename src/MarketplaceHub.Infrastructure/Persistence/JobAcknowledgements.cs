using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// İşlem Takibi › "Görüldü Olarak İşaretle" and "Geri Al" (owner, 1 Dec 2026): the owner's statement that he has seen a
// failed job (dead, blocked or awaiting review). It writes the mark, its audit record and the reading of the job's own
// bell alert (JobFailureAlertPolicy.Href); it never retries, cancels or removes the job, which stays in İşlem Takibi.
// Genel Bakış's Entegrasyon Durumu counts only the failures nobody marked (DashboardIntegrationMatrix.ProblemQuery).
public static class JobAcknowledgements
{
    public const string MarkedAction = "JOB_FAILURE_ACKNOWLEDGED";
    public const string ClearedAction = "JOB_FAILURE_ACKNOWLEDGEMENT_CLEARED";

    public static readonly JobStatus[] Acknowledgeable = [JobStatus.Dead, JobStatus.ManualReview, JobStatus.Blocked];

    // A mark holds while the job is still the failure that was seen: failed, and not failed again after the mark (a job
    // retried by hand that fails once more is to be seen again).
    public static bool Holds(IntegrationJob job, IntegrationJobAcknowledgement mark) =>
        Acknowledgeable.Contains(job.Status) && mark.AcknowledgedAt >= (job.CompletedAt ?? job.CreatedAt);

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
        var failed = Acknowledgeable;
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
            if (existing.TryGetValue(job.Id, out var mark) && Holds(job, mark)) { unchanged++; continue; }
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
        return ServiceResult<JobAcknowledgeResult>.Ok(new(marked, unchanged, ids.Length - marked - unchanged));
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
        Reason = $"{job.JobType} · {job.Status} · {job.LastErrorCode ?? "-"}",
        CorrelationId = correlationId,
        CreatedAt = now
    };
}
