using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A new store's order webhook opens with its first opening, where the panel registers it itself (PlatformProfile.OpensWebhookWithStore). The
// open resume note is the request: InstantNotificationService works it off with the activation and hourly, and the note keeps the reason when
// the marketplace refuses. A store that ever had a webhook, or was connected before 31 Dec 2026 (no ConnectedAt), gets none unasked.
internal static class NewStoreWebhook
{
    public static bool OpensWith(PlatformConnection connection) =>
        PlatformProfile.TryOf(connection.PlatformCode) is { OpensWebhookWithStore: true } && ConnectionSettings.ExternalWritesEnabled(connection.SettingsJson);

    public static Task AskAsync(AppDbContext db, TimeProvider timeProvider, PlatformConnection connection, CancellationToken cancellationToken) =>
        new WebhookPendingNotes(db, timeProvider).BeginAsync(connection.TenantId, InstantNotificationService.ResumePendingKey(connection.Id), "WEBHOOK_RESUME_PENDING",
            $"{connection.DisplayName}: {InstantNotificationTexts.Opening(MarketplaceDisplayNames.Of(connection.PlatformCode, "Pazaryeri"))}", cancellationToken);

    // Whether the store still waits for its first webhook.
    public static async Task<bool> WaitsAsync(AppDbContext db, PlatformConnection connection, CancellationToken cancellationToken) =>
        connection.ConnectedAt is not null
        && await OpenNotes(db, connection).AnyAsync(cancellationToken)
        && !await db.WebhookSubscriptions.AnyAsync(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && x.ExternalSubscriptionId != null, cancellationToken);

    // What the Webhook card says of a webhook that waits for its first opening; null: nothing waits.
    public static async Task<string?> ReasonAsync(AppDbContext db, PlatformConnection connection, CancellationToken cancellationToken)
    {
        if (!await WaitsAsync(db, connection, cancellationToken)) return null;
        var summary = await OpenNotes(db, connection).Select(x => x.Summary).FirstOrDefaultAsync(cancellationToken);
        var name = $"{connection.DisplayName}: ";
        return summary?.StartsWith(name, StringComparison.Ordinal) == true ? summary[name.Length..] : summary;
    }

    private static IQueryable<OperationalIssue> OpenNotes(AppDbContext db, PlatformConnection connection)
    {
        var key = InstantNotificationService.ResumePendingKey(connection.Id);
        return db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == connection.TenantId && x.DedupeKey == key && x.Status != IssueStatus.Resolved);
    }
}
