using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A connection's problem records and the owner's actions on them (plan 2 Dec 2026, stage 3). Panel records only: no job is
// retried or cancelled and nothing is sent to a marketplace.
public sealed class OperationalIssueService(AppDbContext db, TimeProvider timeProvider) : IOperationalIssueService
{
    public const string AcknowledgedAction = "OPERATIONAL_ISSUE_ACKNOWLEDGED";
    public const string AcknowledgementClearedAction = "OPERATIONAL_ISSUE_ACKNOWLEDGEMENT_CLEARED";
    public const string ResolvedAction = "OPERATIONAL_ISSUE_RESOLVED";

    public async Task<ServiceResult<OperationalIssuesView>> ListAsync(Guid tenantId, Guid connectionId, string? state, int page, int pageSize, CancellationToken cancellationToken)
    {
        var history = (state?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "open" => false,
            "history" => true,
            _ => throw new ArgumentException("state open ya da history olmalıdır.")
        };
        if (!await db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.Status != "DELETED", cancellationToken))
            return ServiceResult<OperationalIssuesView>.Fail("CONNECTION_NOT_FOUND", "Pazaryeri bağlantısı bulunamadı.", 404);
        var query = db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Kind != null)
            .Where(x => history ? x.Status == IssueStatus.Resolved : x.Status != IssueStatus.Resolved);
        var total = await query.CountAsync(cancellationToken);
        var ordered = history
            ? query.OrderByDescending(x => x.ResolvedAt).ThenByDescending(x => x.Id)
            : query.OrderByDescending(x => x.LastSeenAt).ThenByDescending(x => x.Id);
        var items = await ordered.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        return ServiceResult<OperationalIssuesView>.Ok(new(items.Select(View).ToList(), page, pageSize, total));
    }

    // The issue sync and the bell's pass write the record too (xmin): an owner's action that met one of them is read again and
    // retried, so "Görüldü" and "Çözüldü" win over the background passes (stage 5 review).
    private const int ActionAttempts = 3;

    public Task<ServiceResult<OperationalIssueView>> AcknowledgeAsync(Guid tenantId, Guid issueId, bool clear, Guid actorUserId, string correlationId, CancellationToken cancellationToken) =>
        RetriedAsync(() => AcknowledgeOnceAsync(tenantId, issueId, clear, actorUserId, correlationId, cancellationToken));

    public Task<ServiceResult<OperationalIssueView>> ResolveAsync(Guid tenantId, Guid issueId, Guid actorUserId, string correlationId, CancellationToken cancellationToken) =>
        RetriedAsync(() => ResolveOnceAsync(tenantId, issueId, actorUserId, correlationId, cancellationToken));

    private static async Task<ServiceResult<OperationalIssueView>> RetriedAsync(Func<Task<ServiceResult<OperationalIssueView>>> action)
    {
        var result = await action();
        for (var attempt = 1; attempt < ActionAttempts && result.Error?.Code == "ISSUE_CHANGED"; attempt++) result = await action();
        return result;
    }

    private async Task<ServiceResult<OperationalIssueView>> AcknowledgeOnceAsync(Guid tenantId, Guid issueId, bool clear, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        var issue = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == issueId, cancellationToken);
        if (issue is null) return NotFound();
        if (issue.Status == IssueStatus.Resolved && !clear)
            return ServiceResult<OperationalIssueView>.Fail("ISSUE_RESOLVED", "Bu sorun zaten kapandı.", 409);
        var now = timeProvider.GetUtcNow();
        // A job kind's mark is its jobs' marks (one truth: İşlem Takibi's marks); the issue mirrors them at once.
        if (IsJobKind(issue.Kind))
        {
            var ids = await IssueJobsQuery(tenantId, issue, includeAcknowledged: clear).Select(x => x.Id).ToListAsync(cancellationToken);
            foreach (var chunk in ids.Chunk(JobAcknowledgeCommand.MaximumJobs))
            {
                var command = new JobAcknowledgeCommand(chunk);
                if (clear) await JobAcknowledgements.ClearAsync(db, tenantId, actorUserId, command, now, correlationId, cancellationToken);
                else await JobAcknowledgements.MarkAsync(db, tenantId, actorUserId, command, now, correlationId, cancellationToken);
            }
            // The marks saved on their own (and may have cleared the tracker after a concurrent mark): the issue is read again.
            issue = await db.OperationalIssues.SingleAsync(x => x.TenantId == tenantId && x.Id == issueId, cancellationToken);
        }
        if (clear ? issue.AcknowledgedAt is null : issue.AcknowledgedAt is not null) return ServiceResult<OperationalIssueView>.Ok(View(issue));
        if (clear) IssueRecorder.ClearAcknowledgement(issue);
        else
        {
            issue.AcknowledgedAt = now;
            issue.AcknowledgedByUserId = actorUserId;
            issue.AcknowledgedByName = await UserNameAsync(actorUserId, cancellationToken);
            // A missing listing's mark is for the link's state now (PriceStockMonitorService.MarkHolds).
            if (issue.Kind == OperationalIssueKinds.ListingMissing && issue.ConnectionId is { } connectionId && Guid.TryParse(issue.Subject, out var variantId))
                issue.AcknowledgedStateAt = await db.MarketplaceVariantLinks.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == variantId)
                    .Select(x => x.HealthChangedAt).FirstOrDefaultAsync(cancellationToken);
            // The nightly check's open lines: the mark is for the count at this moment (FullStockReconcileIssues rings again only
            // when the count grows clearly past it).
            if (issue.Kind == OperationalIssueKinds.ReconcileOpenDiff) issue.AcknowledgedStateCode = issue.OccurrenceCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // A failing read's mark is for its error class, for a day (OperationalIssueSync): the time of the mark and the class.
            if (issue.Kind == OperationalIssueKinds.SyncFailing && issue.ConnectionId is { } readConnectionId)
            {
                issue.AcknowledgedStateAt = now;
                issue.AcknowledgedStateCode = OperationalProblemText.ErrorClass(await db.SyncCursors.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ConnectionId == readConnectionId && x.ResourceType == issue.Subject)
                    .Select(x => x.LastError).FirstOrDefaultAsync(cancellationToken));
            }
        }
        db.AuditLogs.Add(Audit(tenantId, actorUserId, clear ? AcknowledgementClearedAction : AcknowledgedAction, issue,
            clear ? "Sorunun 'Görüldü' işareti kaldırıldı." : "Sorun 'Görüldü' olarak işaretlendi; sorun kapanmadı, yalnız sayaçtan çıktı.", correlationId, now));
        if (await SaveAsync(cancellationToken) is { } changedAnswer) return changedAnswer;
        // Its bell entries are read with it (stage 5): a seen problem asks for nothing.
        if (!clear) await OperationalIssueAlerts.ReadForAsync(db, tenantId, [issue.Id], now, cancellationToken);
        return ServiceResult<OperationalIssueView>.Ok(View(issue));
    }

    private async Task<ServiceResult<OperationalIssueView>> ResolveOnceAsync(Guid tenantId, Guid issueId, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        var issue = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == issueId, cancellationToken);
        if (issue is null) return NotFound();
        if (issue.Status == IssueStatus.Resolved) return ServiceResult<OperationalIssueView>.Ok(View(issue));
        if (!OperationalIssueResolveRules.UserMayResolve(issue))
            return ServiceResult<OperationalIssueView>.Fail("ISSUE_NOT_RESOLVABLE", "Bu sorun elle kapatılamaz: koşulu düzelince kendiliğinden kapanır ya da sahibin kendi incelemesini bekler.", 409);
        var now = timeProvider.GetUtcNow();
        // A review job kind: its jobs are marked seen too, so İşlem Takibi and every counter agree. A later failure that
        // ends after this close reopens the issue (OperationalIssueSync).
        if (IsJobKind(issue.Kind))
        {
            var ids = await IssueJobsQuery(tenantId, issue, includeAcknowledged: false).Select(x => x.Id).ToListAsync(cancellationToken);
            foreach (var chunk in ids.Chunk(JobAcknowledgeCommand.MaximumJobs))
                await JobAcknowledgements.MarkAsync(db, tenantId, actorUserId, new JobAcknowledgeCommand(chunk), now, correlationId, cancellationToken);
            issue = await db.OperationalIssues.SingleAsync(x => x.TenantId == tenantId && x.Id == issueId, cancellationToken);
        }
        IssueRecorder.Close(issue, now, OperationalIssueKinds.ResolvedUser);
        db.AuditLogs.Add(Audit(tenantId, actorUserId, ResolvedAction, issue, "Sorun 'Çözüldü' olarak işaretlendi; pazaryerine bir şey gönderilmedi, iş yeniden denenmedi.", correlationId, now));
        if (await SaveAsync(cancellationToken) is { } changedAnswer) return changedAnswer;
        await OperationalIssueAlerts.ReadForAsync(db, tenantId, [issue.Id], now, cancellationToken);
        return ServiceResult<OperationalIssueView>.Ok(View(issue));
    }

    // The record changed after it was read (the issue sync or another owner saved it: xmin): nothing is written, the owner
    // is asked to look again.
    private async Task<ServiceResult<OperationalIssueView>?> SaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return ServiceResult<OperationalIssueView>.Fail("ISSUE_CHANGED", "Sorun kaydı bu sırada değişti; listeyi yenileyip yeniden deneyin.", 409);
        }
    }

    private static bool IsJobKind(string? kind) => kind is OperationalIssueKinds.JobFailed or OperationalIssueKinds.JobPartial;

    // The failed jobs an issue of a job kind stands for: OpenJobFailures' jobs of its connection, job type and status kind.
    private IQueryable<IntegrationJob> IssueJobsQuery(Guid tenantId, OperationalIssue issue, bool includeAcknowledged)
    {
        JobStatus[] statuses = issue.Kind == OperationalIssueKinds.JobPartial ? [JobStatus.ManualReview] : [JobStatus.Dead, JobStatus.Blocked];
        var connectionId = issue.ConnectionId;
        var jobType = issue.Subject ?? "";
        return OpenJobFailures.Query(db, tenantId, statuses, includeAcknowledged)
            .Where(x => x.ConnectionId == connectionId && x.JobType == jobType);
    }

    private Task<string?> UserNameAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Users.AsNoTracking().Where(user => user.Id == userId).Select(user => user.DisplayName).SingleOrDefaultAsync(cancellationToken);

    private static AuditLog Audit(Guid tenantId, Guid actorUserId, string action, OperationalIssue issue, string reason, string correlationId, DateTimeOffset now) => new()
    {
        TenantId = tenantId,
        ActorUserId = actorUserId,
        Action = action,
        TargetType = nameof(OperationalIssue),
        TargetId = issue.Id.ToString("D"),
        Reason = $"{reason} ({issue.Kind ?? issue.Code})",
        CorrelationId = correlationId,
        CreatedAt = now
    };

    private static ServiceResult<OperationalIssueView> NotFound() => ServiceResult<OperationalIssueView>.Fail("ISSUE_NOT_FOUND", "Sorun kaydı bulunamadı.", 404);

    internal static OperationalIssueView View(OperationalIssue issue) => new(
        issue.Id, issue.ConnectionId, issue.Kind ?? "", issue.Subject, issue.Code, issue.Summary, issue.Status.ToString(), issue.FirstSeenAt, issue.LastSeenAt,
        issue.OccurrenceCount, issue.ReopenedAt, issue.ResolvedAt, issue.ResolutionKind, issue.AcknowledgedAt, issue.AcknowledgedByName, issue.LastJobId,
        OperationalIssueResolveRules.UserMayResolve(issue));
}
