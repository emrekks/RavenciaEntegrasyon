using System.Runtime.CompilerServices;
using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-020: the one door through which the bell's rows are written (ops.panel_notifications). Before (scan 6 Dec 2026) every
// producer wrote its own INSERT … ON CONFLICT (or added a tracked row) with its own copy of the payload cap, the store name
// clip, the dedupe key rule and the "unread again" reset; a new notice kind copied one of them. Now a producer says what its
// notice is (Notice) and what a repeat of the same key does, and the rules live here:
// - dedupe: one row per (tenant, key); the key is the producer's, a repeat never adds a second row;
// - a shared row only: a server notice never touches a key that belongs to a person's own row (UserId set);
// - the payload is dropped (null) when it is empty or longer than PanelNotificationPolicy.MaximumPayloadLength (WholePayload: a
//   payload that is the producer's own memory, the job alerts' summary key list, is kept whole as before), the store name is
//   trimmed and cut to 160 characters;
// - "unread again": a repeat that reopens the notice clears the row's read mark and every person's own marks
//   (PanelNotificationService.ResetSharedMarksAsync, B14B-I04 review);
// - read: Read marks the named keys read for the whole tenant (a problem seen or closed reads its notice).
// What a repeat does is the producer's choice among the shapes here:
// - WriteAsync with a Repeat: the server's notices of one key (job and problem alerts, orders, re-activations, quarantine,
//   stock reconcile, PTT AVM partial sends, a background run's end);
// - RaiseNumberedAsync / SettleNumberedAsync: a numbered notice (the invoice problems, InvoiceProblemNoticePolicy): one open
//   notice per stem, a problem that comes back is the next number (n+1), the open one closes when stored data proves it settled;
// - MergeAsync: the notices a browser raised (PanelNotificationService.SaveAsync), a person's own or shared, with the bell's
//   merge rule (the count never shrinks, a grown burst is unread again).
// The bell's and İşlem Takibi's screens and texts are the producers' and do not change here. ServerNoticeDoorArchitectureTests
// keeps every other INSERT into ops.panel_notifications and every tracked Add of a notice out of the code.
internal static class ServerNotices
{
    internal const int StoreNameLength = 160;

    // A notice. At null: the database's transaction time (now()). WholePayload: never drop the payload for its length.
    internal sealed record Notice(Guid TenantId, string Key, string Severity, string Category, string Title, string Message,
        string? Href = null, string? ActionLabel = null, string? PlatformCode = null, string? StoreName = null, int Count = 1, string? Payload = null,
        DateTimeOffset? At = null, bool WholePayload = false);

    // What a write of a key that already has a row does.
    internal enum Repeat
    {
        // Nothing: the first write stands (an alert raised once, a background run's end).
        Keep,
        // Message, count, payload and time change; read marks stay (a day's summary of the job alerts).
        Grow,
        // The same, and the row is unread again for everyone (a day's summary of the problems).
        GrowUnread,
        // Message, link, action, store name, payload and time change; read marks stay (a run's new-order notice).
        Refresh,
        // Everything it says changes and the row is new again: unread and not dismissed for everyone (a re-activation's
        // final notice).
        Reopen,
        // Reopen for a notice whose every write is an event of its own (the end of a product pull): the row takes the write's time as
        // its own, so it stands among the newest, lives its full seven days again and a browser where it was cleared shows it anew.
        Renew,
        // Severity, title, message, link, action, platform, count, payload and time change; read marks stay (a background
        // run's end notice telling an outcome that settled later: the browser shows it new by its time).
        Restate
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

    private const string RenewSql = """
        DO UPDATE SET
            "Severity" = EXCLUDED."Severity", "Title" = EXCLUDED."Title", "Message" = EXCLUDED."Message", "Href" = EXCLUDED."Href",
            "ActionLabel" = EXCLUDED."ActionLabel", "StoreName" = EXCLUDED."StoreName", "Count" = EXCLUDED."Count", "Payload" = EXCLUDED."Payload",
            "CreatedAt" = EXCLUDED."CreatedAt", "UpdatedAt" = EXCLUDED."UpdatedAt", "ReadAt" = NULL, "DismissedAt" = NULL
        WHERE current."UserId" IS NULL
        """;

    private const string RestateSql = """
        DO UPDATE SET
            "Severity" = EXCLUDED."Severity", "Title" = EXCLUDED."Title", "Message" = EXCLUDED."Message", "Href" = EXCLUDED."Href",
            "ActionLabel" = EXCLUDED."ActionLabel", "PlatformCode" = EXCLUDED."PlatformCode", "Count" = EXCLUDED."Count",
            "Payload" = EXCLUDED."Payload", "UpdatedAt" = EXCLUDED."UpdatedAt"
        WHERE current."UserId" IS NULL
        """;

    // Writes the notice; returns the rows the statement wrote (1 for a new row or a changed one, 0 when nothing changed).
    internal static async Task<int> WriteAsync(AppDbContext db, Notice notice, Repeat repeat, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(notice);
        var payload = Kept(notice.Payload, notice.WholePayload);
        var storeName = Clip(notice.StoreName, StoreNameLength);
        var at = notice.At?.ToUniversalTime();
        if (!Enum.IsDefined(repeat)) throw new ArgumentOutOfRangeException(nameof(repeat), repeat, null);
        // Constant texts only (RawSqlArchitectureTests follows ternaries of constants, not a switch).
        var conflict = repeat == Repeat.Keep ? KeepSql
            : repeat == Repeat.Grow ? GrowSql
            : repeat == Repeat.GrowUnread ? GrowUnreadSql
            : repeat == Repeat.Refresh ? RefreshSql
            : repeat == Repeat.Reopen ? ReopenSql
            : repeat == Repeat.Renew ? RenewSql
            : RestateSql;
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
        if (written > 0 && repeat is Repeat.GrowUnread or Repeat.Reopen or Repeat.Renew)
            await PanelNotificationService.ResetSharedMarksAsync(db, notice.TenantId, notice.Key, dismissed: repeat != Repeat.GrowUnread, cancellationToken);
        return written;
    }

    // A numbered notice: notice.Key is its stem ("…:" ending in a colon) and a row's key is the stem and a number. One notice of
    // the stem is open at a time (its severity one of openSeverities): none is added while one is, and the next takes the
    // stem's highest number plus one (a problem that comes back is a new notice, never the closed one again). Two writers
    // racing for the same number meet on the key (the first stands). Returns 1 when a notice was added.
    internal static Task<int> RaiseNumberedAsync(AppDbContext db, Notice notice, IReadOnlyCollection<string> openSeverities, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(notice);
        ArgumentNullException.ThrowIfNull(openSeverities);
        if (!notice.Key.EndsWith(':')) throw new ArgumentException("A numbered notice's key is its stem and ends with a colon.", nameof(notice));
        var payload = Kept(notice.Payload, notice.WholePayload);
        var storeName = Clip(notice.StoreName, StoreNameLength);
        var at = notice.At?.ToUniversalTime();
        var time = at is null ? "now()" : "{16}";
        // The number is the part of a key right after the stem (up to a colon), when it is a number of fewer than nine digits.
        var sql = $$"""
            INSERT INTO ops.panel_notifications ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
            SELECT {0}, {1}, NULL,
                {2} || (coalesce(max(CASE WHEN split_part(substr(n."ClientKey", {13}), ':', 1) ~ '^[0-9]+$' AND length(split_part(substr(n."ClientKey", {13}), ':', 1)) < 9
                    THEN split_part(substr(n."ClientKey", {13}), ':', 1)::int END), 0) + 1)::text,
                {3}, {4}, {5}, {6}, {7}, {8}, {9}, {10}, {11}, {12}, {{time}}, {{time}}, NULL, NULL
            FROM ops.panel_notifications n
            WHERE n."TenantId" = {1} AND n."UserId" IS NULL AND left(n."ClientKey", {14}) = {2}
            HAVING NOT coalesce(bool_or(n."Severity" = ANY({15})), false)
            ON CONFLICT ("TenantId", "ClientKey") DO NOTHING
            """;
        object?[] args =
        [
            Guid.CreateVersion7(), notice.TenantId, notice.Key, notice.Severity, notice.Category, notice.Title, notice.Message,
            notice.Href, notice.ActionLabel, notice.PlatformCode, storeName, notice.Count, payload,
            notice.Key.Length + 1, notice.Key.Length, openSeverities.ToArray()
        ];
        if (at is { } stamp) args = [.. args, stamp];
        return db.Database.ExecuteSqlInterpolatedAsync(FormattableStringFactory.Create(sql, args), cancellationToken);
    }

    // The open notices of a numbered stem close (the problem settled, or the owner marked it handled): severity, title, message,
    // payload and time say the close; the row keeps its key, link and read marks. Returns the rows closed.
    internal static Task<int> SettleNumberedAsync(AppDbContext db, Guid tenantId, string stem, IReadOnlyCollection<string> openSeverities, string severity, string title,
        string message, string? payload, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(openSeverities);
        var kept = Kept(payload);
        var utc = at.ToUniversalTime();
        var open = openSeverities.ToArray();
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ops.panel_notifications
            SET "Severity" = {severity}, "Title" = {title}, "Message" = {message},
                "Payload" = {kept}, "UpdatedAt" = {utc}
            WHERE "TenantId" = {tenantId} AND "UserId" IS NULL AND left("ClientKey", {stem.Length}) = {stem}
              AND "Severity" = ANY({open})
            """, cancellationToken);
    }

    // A notice a browser raised (PanelNotificationService.SaveAsync; its fields already checked there): userId null for a
    // shared one. One row per (tenant, key): a repeat send or a grown burst updates it in place, keeping when it was first
    // raised (raisedAt of the first send) and whether it was dismissed; the count never shrinks and a payload not sent keeps
    // the stored one; a grown burst is unread again unless this send shows it read (read), and a shared one for every person
    // who read it too. Only a row of the same owner (the same person, or shared) is touched. notice.At is the send's time.
    internal static async Task<int> MergeAsync(AppDbContext db, Notice notice, Guid? userId, DateTimeOffset raisedAt, bool read, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(notice);
        var now = (notice.At ?? throw new ArgumentException("A browser's notice carries the time of its send.", nameof(notice))).ToUniversalTime();
        var payload = Kept(notice.Payload, notice.WholePayload);
        var storeName = Clip(notice.StoreName, StoreNameLength);
        var createdAt = raisedAt.ToUniversalTime();
        DateTimeOffset? readAt = read ? now : null;
        // A shared notice that grows is unread again for every person who read it, as its own mark below is.
        if (userId is null && !read
            && await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == notice.TenantId && x.ClientKey == notice.Key && x.UserId == null).Select(x => (int?)x.Count).SingleOrDefaultAsync(cancellationToken) is { } countBefore
            && notice.Count > countBefore)
            await PanelNotificationService.ResetSharedMarksAsync(db, notice.TenantId, notice.Key, dismissed: false, cancellationToken);
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ops.panel_notifications AS current ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
            VALUES ({Guid.CreateVersion7()}, {notice.TenantId}, {userId}, {notice.Key}, {notice.Severity}, {notice.Category}, {notice.Title}, {notice.Message},
                {notice.Href}, {notice.ActionLabel}, {notice.PlatformCode}, {storeName}, {notice.Count}, {payload},
                {createdAt}, {now}, {readAt}, NULL)
            ON CONFLICT ("TenantId", "ClientKey") DO UPDATE SET
                "Severity" = EXCLUDED."Severity", "Category" = EXCLUDED."Category", "Title" = EXCLUDED."Title", "Message" = EXCLUDED."Message",
                "Href" = EXCLUDED."Href", "ActionLabel" = EXCLUDED."ActionLabel", "PlatformCode" = EXCLUDED."PlatformCode", "StoreName" = EXCLUDED."StoreName",
                "Count" = GREATEST(current."Count", EXCLUDED."Count"), "Payload" = coalesce(EXCLUDED."Payload", current."Payload"), "UpdatedAt" = EXCLUDED."UpdatedAt",
                "ReadAt" = CASE WHEN EXCLUDED."ReadAt" IS NOT NULL THEN coalesce(current."ReadAt", EXCLUDED."ReadAt")
                                WHEN EXCLUDED."Count" > current."Count" THEN NULL ELSE current."ReadAt" END
            WHERE current."UserId" IS NOT DISTINCT FROM EXCLUDED."UserId"
            """, cancellationToken);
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

    // The payload as stored: none when empty, or longer than the bell keeps unless the producer keeps it whole.
    private static string? Kept(string? payload, bool whole = false) =>
        payload is not { Length: > 0 } ? null
        : !whole && payload.Length > PanelNotificationPolicy.MaximumPayloadLength ? null
        : payload;

    internal static string? Clip(string? value, int maximum)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > maximum ? text[..maximum] : text;
    }
}
