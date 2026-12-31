using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The webhook notes on a connection (operational issues): what InstantNotificationService could not open or close at the
// marketplace. One record per connection and direction; it is what the hourly retry works from.
internal sealed class WebhookPendingNotes(AppDbContext db, TimeProvider timeProvider)
{
    public Task<int> ResolveAsync(Guid tenantId, string key, CancellationToken cancellationToken) => ResolveAsync(tenantId, [key], cancellationToken);

    // The notes of a deleted connection close however the webhook's removal at the marketplace ended: nothing tries again for a
    // connection that is gone, and the deletion's own notice tells what is left to do there.
    public Task<int> CloseForDeletedConnectionAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        ResolveAsync(tenantId, [InstantNotificationService.WritesOffPendingKey(connectionId), InstantNotificationService.PausePendingKey(connectionId), InstantNotificationService.ResumePendingKey(connectionId)], cancellationToken);

    private Task<int> ResolveAsync(Guid tenantId, string[] keys, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        return db.OperationalIssues.Where(x => x.TenantId == tenantId && keys.Contains(x.DedupeKey) && x.Status != IssueStatus.Resolved)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, IssueStatus.Resolved).SetProperty(x => x.ResolvedAt, now), cancellationToken);
    }

    // Before a retry calls the marketplace: a note that is already open keeps its reason (and the owner's "Görüldü" on it), it
    // is what brings the next retry; without one, this one is there should the call be cut off midway.
    public async Task BeginAsync(Guid tenantId, string key, string code, string summary, CancellationToken cancellationToken)
    {
        if (!await db.OperationalIssues.AnyAsync(x => x.TenantId == tenantId && x.DedupeKey == key && x.Status != IssueStatus.Resolved, cancellationToken))
            await NoteAsync(tenantId, key, code, summary, cancellationToken);
    }

    // BeginAsync for a caller that saves the note together with its own change.
    public static async Task StageAsync(AppDbContext db, Guid tenantId, string key, string code, string summary, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stored = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, cancellationToken);
        if (stored is { Status: not IssueStatus.Resolved }) return;
        if (stored is null)
        {
            db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenantId, DedupeKey = key, Code = code, Summary = summary, Status = IssueStatus.Open, FirstSeenAt = now, LastSeenAt = now, OccurrenceCount = 1 });
            return;
        }
        (stored.Status, stored.Code, stored.Summary, stored.LastSeenAt, stored.ReopenedAt, stored.ResolvedAt, stored.ResolutionKind) = (IssueStatus.Open, code, summary, now, now, null, null);
        stored.OccurrenceCount++;
        SeenMarks.UndoneByNewFailure(stored);
    }

    // The mark rules are SeenMarks': a note that opens again, or takes another reason, is to be seen again.
    public async Task NoteAsync(Guid tenantId, string key, string code, string summary, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (summary.Length > 1000) summary = summary[..1000];
        var stored = await db.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, cancellationToken);
        var reopened = stored?.Status == IssueStatus.Resolved;
        var touched = stored is null ? 0 : await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.DedupeKey == key)
            .ExecuteUpdateAsync(setters =>
            {
                setters.SetProperty(x => x.Status, IssueStatus.Open)
                    .SetProperty(x => x.Code, code)
                    .SetProperty(x => x.Summary, summary)
                    .SetProperty(x => x.LastSeenAt, now)
                    .SetProperty(x => x.ResolvedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.OccurrenceCount, x => x.OccurrenceCount + 1);
                if (reopened) setters.SetProperty(x => x.ReopenedAt, now).SetProperty(x => x.ResolutionKind, (string?)null);
                if (reopened || SeenMarks.NoteMarkOutlived(stored, code, summary)) SeenMarks.UndoneByNewFailure(setters);
            }, cancellationToken);
        if (touched > 0) return;
        db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenantId, DedupeKey = key, Code = code, Summary = summary, Status = IssueStatus.Open, FirstSeenAt = now, LastSeenAt = now, OccurrenceCount = 1 });
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation }) { db.ChangeTracker.Clear(); }
    }

    // The write switches are on but the marketplace did not open the webhook: an open "writes off" note takes the real reason.
    public async Task NotRestoredAsync(Guid tenantId, Guid connectionId, string platform, string? reason, CancellationToken cancellationToken)
    {
        var key = InstantNotificationService.WritesOffPendingKey(connectionId);
        if (!await db.OperationalIssues.AnyAsync(x => x.TenantId == tenantId && x.DedupeKey == key && x.Status != IssueStatus.Resolved, cancellationToken)) return;
        var name = await db.PlatformConnections.Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.DisplayName).SingleAsync(cancellationToken);
        await NoteAsync(tenantId, key, "WEBHOOK_RESUME_FAILED", $"{name}: {InstantNotificationTexts.NotRestored(platform, reason)}", cancellationToken);
    }

    // The hourly check read Trendyol's list: the webhook is active there, or it is gone. A gone one is not made again unasked: the
    // note tells the owner to close and open it, and stays until a check finds it active or the owner opens or closes it.
    public Task ListedAsync(PlatformConnection connection, bool gone, string? closedSwitch, CancellationToken cancellationToken)
    {
        var key = InstantNotificationService.WritesOffPendingKey(connection.Id);
        if (!gone) return ResolveAsync(connection.TenantId, key, cancellationToken);
        var platform = MarketplaceDisplayNames.Of(connection.PlatformCode, "Pazaryeri");
        return NoteAsync(connection.TenantId, key, "WEBHOOK_RESUME_FAILED", $"{connection.DisplayName}: {InstantNotificationTexts.Gone(platform, closedSwitch)}", cancellationToken);
    }

    // The hourly check broke off with an error of its own while the write switches are on. The "writes off" note must not go on
    // blaming a switch. A registration the check had closed to open it anew (PAUSED) gets the resume note the retry works from,
    // or nothing would open it again.
    public async Task CheckFailedAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        const string reason = "panelin denetimi beklenmeyen bir hatayla yarıda kaldı";
        var platform = MarketplaceDisplayNames.Of(connection.PlatformCode, "Pazaryeri");
        try
        {
            db.ChangeTracker.Clear();
            if (await db.WebhookSubscriptions.AnyAsync(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && x.Status == InstantNotificationService.PausedStatus, cancellationToken)
                && !await db.WebhookSubscriptions.AnyAsync(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && x.Status == "ACTIVE" && x.ExternalSubscriptionId != null, cancellationToken))
            {
                await NoteAsync(connection.TenantId, InstantNotificationService.ResumePendingKey(connection.Id), "WEBHOOK_RESUME_FAILED",
                    $"{connection.DisplayName}: {InstantNotificationTexts.NotResumed(platform, reason, null)}", cancellationToken);
                await ResolveAsync(connection.TenantId, InstantNotificationService.WritesOffPendingKey(connection.Id), cancellationToken);
            }
            else await NotRestoredAsync(connection.TenantId, connection.Id, platform, reason, cancellationToken);
        }
        // The database itself does not answer (DatabaseFaults): the caller has logged the first error, the next hour writes the note.
        catch (System.Data.Common.DbException) { db.ChangeTracker.Clear(); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); }
        catch (InvalidOperationException) { db.ChangeTracker.Clear(); }
    }
}
