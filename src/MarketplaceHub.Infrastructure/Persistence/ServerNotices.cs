using System.Runtime.CompilerServices;
using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-020: the one door through which the server writes the tenant's shared bell notices (ops.panel_notifications, UserId null).
// Before (scan 6 Dec 2026) every producer wrote its own INSERT … ON CONFLICT with its own copy of the payload cap, the store
// name clip, the dedupe key rule and the "unread again" reset; a new notice kind copied one of them. Now a producer says what
// its notice is (Notice) and what a repeat of the same key does (Repeat), and the rules live here:
// - dedupe: one row per (tenant, key); the key is the producer's, a repeat never adds a second row;
// - a shared row only: a key that belongs to a person's own row (UserId set) is never touched;
// - the payload is dropped (null) when it is longer than PanelNotificationPolicy.MaximumPayloadLength (WholePayload: a
//   payload that is the producer's own memory, the job alerts' summary key list, is kept whole as before), the store name is
//   trimmed and cut to 160 characters;
// - "unread again": a repeat that reopens the notice clears the row's read mark and every person's own marks
//   (PanelNotificationService.ResetSharedMarksAsync, B14B-I04 review);
// - read: Read marks the named keys read for the whole tenant (a problem seen or closed reads its notice).
// The bell's and İşlem Takibi's screens and texts are the producers' and do not change here.
// Not through this door yet: InvoiceProblemNotices' numbered raise (its key is "stem + highest number + 1" computed in SQL),
// BackgroundRuns' tracked row, and PanelNotificationService.SaveAsync (the browser's own notices, with the user's rules).
internal static class ServerNotices
{
    internal const int StoreNameLength = 160;

    // A shared notice. At null: the database's transaction time (now()). WholePayload: never drop the payload for its length.
    internal sealed record Notice(Guid TenantId, string Key, string Severity, string Category, string Title, string Message,
        string? Href = null, string? ActionLabel = null, string? PlatformCode = null, string? StoreName = null, int Count = 1, string? Payload = null,
        DateTimeOffset? At = null, bool WholePayload = false);

    // What a write of a key that already has a row does.
    internal enum Repeat
    {
        // Nothing: the first write stands (an alert raised once).
        Keep,
        // Message, count, payload and time change; read marks stay (a day's summary of the job alerts).
        Grow,
        // The same, and the row is unread again for everyone (a day's summary of the problems).
        GrowUnread,
        // Message, link, action, store name, payload and time change; read marks stay (a run's new-order notice).
        Refresh,
        // Everything it says changes and the row is new again: unread and not dismissed for everyone (a re-activation's
        // final notice).
        Reopen
    }

    private const string KeepSql = "DO NOTHING";

    private const string GrowSql = """
        DO UPDATE SET "Message" = EXCLUDED."Message", "Count" = EXCLUDED."Count", "Payload" = EXCLUDED."Payload", "UpdatedAt" = EXCLUDED."UpdatedAt"
        WHERE current."UserId" IS NULL
        """;

    private const string GrowUnreadSql = """
        DO UPDATE SET "Message" = EXCLUDED."Message", "Count" = EXCLUDED."Count", "Payload" = EXCLUDED."Payload", "UpdatedAt" = EXCLUDED."UpdatedAt", "ReadAt" = NULL
        WHERE current."UserId" IS NULL
        """;

    private const string RefreshSql = """
        DO UPDATE SET
            "Message" = EXCLUDED."Message", "Href" = EXCLUDED."Href", "ActionLabel" = EXCLUDED."ActionLabel",
            "StoreName" = EXCLUDED."StoreName", "Payload" = EXCLUDED."Payload", "UpdatedAt" = EXCLUDED."UpdatedAt"
        WHERE current."UserId" IS NULL
        """;

    private const string ReopenSql = """
        DO UPDATE SET
            "Severity" = EXCLUDED."Severity", "Title" = EXCLUDED."Title", "Message" = EXCLUDED."Message", "Href" = EXCLUDED."Href",
            "ActionLabel" = EXCLUDED."ActionLabel", "Count" = EXCLUDED."Count", "UpdatedAt" = EXCLUDED."UpdatedAt", "ReadAt" = NULL, "DismissedAt" = NULL
        WHERE current."UserId" IS NULL
        """;

    // Writes the notice; returns the rows the statement wrote (1 for a new row or a changed one, 0 when nothing changed).
    internal static async Task<int> WriteAsync(AppDbContext db, Notice notice, Repeat repeat, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(notice);
        var payload = !notice.WholePayload && notice.Payload is { Length: > PanelNotificationPolicy.MaximumPayloadLength } ? null : notice.Payload;
        var storeName = Clip(notice.StoreName, StoreNameLength);
        var at = notice.At?.ToUniversalTime();
        if (!Enum.IsDefined(repeat)) throw new ArgumentOutOfRangeException(nameof(repeat), repeat, null);
        // Constant texts only (RawSqlArchitectureTests follows ternaries of constants, not a switch).
        var conflict = repeat == Repeat.Keep ? KeepSql
            : repeat == Repeat.Grow ? GrowSql
            : repeat == Repeat.GrowUnread ? GrowUnreadSql
            : repeat == Repeat.Refresh ? RefreshSql
            : ReopenSql;
        var time = at is null ? "now()" : "{13}";
        var sql = $$"""
            INSERT INTO ops.panel_notifications AS current ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
            VALUES ({0}, {1}, NULL, {2}, {3}, {4}, {5}, {6},
                {7}, {8}, {9}, {10}, {11}, {12}, {{time}}, {{time}}, NULL, NULL)
            ON CONFLICT ("TenantId", "ClientKey") {{conflict}}
            """;
        object?[] args =
        [
            Guid.CreateVersion7(), notice.TenantId, notice.Key, notice.Severity, notice.Category, notice.Title, notice.Message,
            notice.Href, notice.ActionLabel, notice.PlatformCode, storeName, notice.Count, payload
        ];
        if (at is { } stamp) args = [.. args, stamp];
        var written = await db.Database.ExecuteSqlInterpolatedAsync(FormattableStringFactory.Create(sql, args), cancellationToken);
        // A grown or reopened notice is unread (and, reopened, undismissed) again for every person too.
        if (written > 0 && repeat is Repeat.GrowUnread or Repeat.Reopen)
            await PanelNotificationService.ResetSharedMarksAsync(db, notice.TenantId, notice.Key, dismissed: repeat == Repeat.Reopen, cancellationToken);
        return written;
    }

    // Reads the tenant's unread shared notices of these keys (the problem they stood for was seen or closed).
    internal static Task<int> ReadAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<string> keys, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count == 0) return Task.FromResult(0);
        var utcNow = now.ToUniversalTime();
        var list = keys.ToArray();
        return db.PanelNotifications.Where(x => x.TenantId == tenantId && x.UserId == null && x.ReadAt == null && list.Contains(x.ClientKey))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadAt, utcNow), cancellationToken);
    }

    internal static string? Clip(string? value, int maximum)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > maximum ? text[..maximum] : text;
    }
}
