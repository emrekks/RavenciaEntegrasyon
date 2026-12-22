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

    public async Task NoteAsync(Guid tenantId, string key, string code, string summary, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (summary.Length > 1000) summary = summary[..1000];
        var touched = await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.DedupeKey == key)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, IssueStatus.Open)
                .SetProperty(x => x.Code, code)
                .SetProperty(x => x.Summary, summary)
                .SetProperty(x => x.LastSeenAt, now)
                .SetProperty(x => x.ResolvedAt, (DateTimeOffset?)null)
                .SetProperty(x => x.OccurrenceCount, x => x.OccurrenceCount + 1), cancellationToken);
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
}
