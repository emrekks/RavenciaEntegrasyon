using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A new store's order webhook opens with the store, where the panel registers it itself (PlatformProfile.OpensWebhookWithStore). The open resume
// note is the request: InstantNotificationService works it off with the activation and hourly, and the note keeps the reason when the marketplace
// refuses. Pasife Al closes that note, so every activation asks until the store has had a webhook. One that ever had one, a test store, or a
// store of the installation's own workspace connected before 31 Dec 2026 gets none unasked; another firm's is asked by ConnectedStoreCatchUp.
internal static class NewStoreWebhook
{
    // The caller saves it with its own change, so a store that opened never lacks its request.
    public static async Task AskAsync(AppDbContext db, PlatformConnection connection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (connection.Environment != "PRODUCTION" || PlatformProfile.TryOf(connection.PlatformCode) is not { OpensWebhookWithStore: true }
            || !ConnectionSettings.ExternalWritesEnabled(connection.SettingsJson) || await HadOneAsync(db, connection, cancellationToken)) return;
        await WebhookPendingNotes.StageAsync(db, connection.TenantId, InstantNotificationService.ResumePendingKey(connection.Id), "WEBHOOK_RESUME_PENDING",
            $"{connection.DisplayName}: {InstantNotificationTexts.Opening(MarketplaceDisplayNames.Of(connection.PlatformCode, "Pazaryeri"))}", now, cancellationToken);
    }

    // Whether the store still waits for its first webhook.
    public static async Task<bool> WaitsAsync(AppDbContext db, PlatformConnection connection, CancellationToken cancellationToken) =>
        PlatformProfile.TryOf(connection.PlatformCode) is { OpensWebhookWithStore: true }
        && await OpenNotes(db, connection).AnyAsync(cancellationToken)
        && !await HadOneAsync(db, connection, cancellationToken);

    // What the Webhook card says of a webhook that waits for its first opening; null: nothing waits.
    public static async Task<string?> ReasonAsync(AppDbContext db, PlatformConnection connection, CancellationToken cancellationToken)
    {
        if (!await WaitsAsync(db, connection, cancellationToken)) return null;
        var summary = await OpenNotes(db, connection).Select(x => x.Summary).FirstOrDefaultAsync(cancellationToken);
        var name = $"{connection.DisplayName}: ";
        return summary?.StartsWith(name, StringComparison.Ordinal) == true ? summary[name.Length..] : summary;
    }

    private static Task<bool> HadOneAsync(AppDbContext db, PlatformConnection connection, CancellationToken cancellationToken) =>
        db.WebhookSubscriptions.AnyAsync(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && x.ExternalSubscriptionId != null, cancellationToken);

    private static IQueryable<OperationalIssue> OpenNotes(AppDbContext db, PlatformConnection connection)
    {
        var key = InstantNotificationService.ResumePendingKey(connection.Id);
        return db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == connection.TenantId && x.DedupeKey == key && x.Status != IssueStatus.Resolved);
    }
}
