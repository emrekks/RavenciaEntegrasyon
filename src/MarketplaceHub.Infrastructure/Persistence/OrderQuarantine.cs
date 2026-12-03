using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The order intake's side of the quarantine (OrderQuarantinePolicy). Its writes are single statements on the quarantine row
// and the bell's row, timed by the database (now()): they read no job clock (the job goldens replay every read of theirs)
// and an upsert never fails a page on a race between two reads of the same order.
internal static class OrderQuarantine
{
    private sealed class NoteRow
    {
        public Guid Id { get; set; }
        public bool Inserted { get; set; }
    }

    // A refused order the panel does not have: its row is opened (or opened again, when it was resolved), and a new row
    // raises one bell notice. An open row keeps its tries, state and "Görüldü"; only its last sighting and reason move.
    public static async Task NoteAsync(AppDbContext db, Guid tenantId, Guid connectionId, string? platformCode, string externalOrderId, string reasonCode, CancellationToken cancellationToken)
    {
        var orderId = externalOrderId.Trim();
        if (orderId.Length is 0 or > 256) return;
        var code = string.IsNullOrWhiteSpace(reasonCode) ? "ORDER_REFUSED" : reasonCode.Trim()[..Math.Min(96, reasonCode.Trim().Length)];
        var platform = (platformCode ?? "").ToUpperInvariant();
        var rows = await db.Database.SqlQuery<NoteRow>($"""
            INSERT INTO sales.order_quarantine AS q ("Id", "TenantId", "ConnectionId", "PlatformCode", "ExternalOrderId", "ReasonCode", "Status", "AttemptCount", "FirstSeenAt", "LastSeenAt")
            VALUES ({Guid.CreateVersion7()}, {tenantId}, {connectionId}, {platform}, {orderId}, {code}, {OrderQuarantinePolicy.InitialStatus(code)}, 0, now(), now())
            ON CONFLICT ("TenantId", "ConnectionId", "ExternalOrderId") DO UPDATE SET
                "LastSeenAt" = now(),
                "ReasonCode" = EXCLUDED."ReasonCode",
                "Status" = CASE WHEN q."Status" = {OrderQuarantinePolicy.Resolved} THEN EXCLUDED."Status" ELSE q."Status" END,
                "AttemptCount" = CASE WHEN q."Status" = {OrderQuarantinePolicy.Resolved} THEN 0 ELSE q."AttemptCount" END,
                "SeenAt" = CASE WHEN q."Status" = {OrderQuarantinePolicy.Resolved} THEN NULL ELSE q."SeenAt" END,
                "SeenByUserId" = CASE WHEN q."Status" = {OrderQuarantinePolicy.Resolved} THEN NULL ELSE q."SeenByUserId" END,
                "ResolvedAt" = NULL
            RETURNING "Id", (xmax = 0) AS "Inserted"
            """).ToListAsync(cancellationToken);
        if (rows.FirstOrDefault() is not { Inserted: true } row) return;
        var storeName = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.DisplayName).FirstOrDefaultAsync(cancellationToken);
        storeName = string.IsNullOrWhiteSpace(storeName) ? null : storeName.Trim()[..Math.Min(160, storeName.Trim().Length)];
        var key = OrderQuarantinePolicy.NoticeKey(row.Id);
        var message = OrderQuarantinePolicy.Message(storeName, platform.Length == 0 ? "Pazaryeri" : AttentionNoticePolicy.PlatformName(platform), orderId, code);
        var payload = JsonSerializer.Serialize(new { operation = OrderQuarantinePolicy.Operation, code, connectionId = connectionId.ToString("D") });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ops.panel_notifications ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
            VALUES ({Guid.CreateVersion7()}, {tenantId}, NULL, {key}, {PanelNotificationSeverities.Warning}, {"ORDER"}, {OrderQuarantinePolicy.Title}, {message},
                {OrderQuarantinePolicy.Href}, {OrderQuarantinePolicy.ActionLabel}, {platform}, {storeName}, 1, {payload}, now(), now(), NULL, NULL)
            ON CONFLICT ("TenantId", "ClientKey") DO NOTHING
            """, cancellationToken);
    }

    // The refusals of a page that name an order (AdapterPageIssue.RereadOrderId) whose order the panel still does not have
    // after the page was stored.
    public static async Task NoteRefusedIssuesAsync(AppDbContext db, Guid tenantId, Guid connectionId, string? platformCode, IReadOnlyList<AdapterPageIssue>? issues, CancellationToken cancellationToken)
    {
        var refused = (issues ?? []).Where(issue => !string.IsNullOrWhiteSpace(issue.RereadOrderId))
            .GroupBy(issue => issue.RereadOrderId!.Trim(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Code, StringComparer.Ordinal);
        if (refused.Count == 0) return;
        await NoteMissingAsync(db, tenantId, connectionId, platformCode, refused, cancellationToken);
    }

    // The orders of the map the panel does not have, each with its refusal code.
    public static async Task NoteMissingAsync(AppDbContext db, Guid tenantId, Guid connectionId, string? platformCode, IReadOnlyDictionary<string, string> reasons, CancellationToken cancellationToken)
    {
        var ids = reasons.Keys.ToArray();
        var stored = (await db.Orders.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.ExternalOrderId))
                .Select(x => x.ExternalOrderId)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var (orderId, code) in reasons)
            if (!stored.Contains(orderId)) await NoteAsync(db, tenantId, connectionId, platformCode, orderId, code, cancellationToken);
    }

    // A read of the order by its number that found it still refused (an automatic re-read): one more try; EXHAUSTED once the
    // automatic tries are used up, else WAITING (an owner's request is taken); a package number conflict stays NEEDS_REVIEW.
    public static Task<int> AfterRereadAsync(AppDbContext db, Guid tenantId, Guid connectionId, string externalOrderId, bool spent, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE sales.order_quarantine SET "AttemptCount" = "AttemptCount" + 1, "LastAttemptAt" = now(),
                "Status" = CASE WHEN "ReasonCode" = {OrderQuarantinePolicy.PackageIdConflict} THEN {OrderQuarantinePolicy.NeedsReview}
                    WHEN {spent} THEN {OrderQuarantinePolicy.Exhausted} ELSE {OrderQuarantinePolicy.Waiting} END
            WHERE "TenantId" = {tenantId} AND "ConnectionId" = {connectionId} AND "ExternalOrderId" = {externalOrderId} AND "Status" <> {OrderQuarantinePolicy.Resolved}
            """, cancellationToken);

    // The end of a read the owner asked for (a REREAD_REQUESTED row): stored orders are resolved; one still not stored
    // counts the try and waits again (EXHAUSTED once as many tries as the automatic re-reads make are used up); a package
    // number conflict goes back to NEEDS_REVIEW.
    public static async Task AfterRequestedReadAsync(AppDbContext db, Guid tenantId, Guid connectionId, string externalOrderId, CancellationToken cancellationToken)
    {
        await ResolveStoredAsync(db, tenantId, connectionId, cancellationToken);
        var tries = RejectedOrderRereadPolicy.Delays.Count;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE sales.order_quarantine SET "AttemptCount" = "AttemptCount" + 1, "LastAttemptAt" = now(),
                "Status" = CASE WHEN "ReasonCode" = {OrderQuarantinePolicy.PackageIdConflict} THEN {OrderQuarantinePolicy.NeedsReview}
                    WHEN "AttemptCount" + 1 >= {tries} THEN {OrderQuarantinePolicy.Exhausted} ELSE {OrderQuarantinePolicy.Waiting} END
            WHERE "TenantId" = {tenantId} AND "ConnectionId" = {connectionId} AND "ExternalOrderId" = {externalOrderId} AND "Status" = {OrderQuarantinePolicy.RereadRequested}
            """, cancellationToken);
    }

    // Every open row of the connection whose order the panel now has (stored by any path) is resolved.
    public static Task<int> ResolveStoredAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE sales.order_quarantine q SET "Status" = {OrderQuarantinePolicy.Resolved}, "ResolvedAt" = now()
            WHERE q."TenantId" = {tenantId} AND q."ConnectionId" = {connectionId} AND q."Status" <> {OrderQuarantinePolicy.Resolved}
              AND EXISTS (SELECT 1 FROM sales.orders o WHERE o."TenantId" = q."TenantId" AND o."ConnectionId" = q."ConnectionId" AND o."ExternalOrderId" = q."ExternalOrderId")
            """, cancellationToken);

    // The orders the owner asked to read again that could not be read at once: read first by the next order read.
    public static Task<List<string>> RereadRequestedAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.OrderQuarantine.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == OrderQuarantinePolicy.RereadRequested)
            .OrderBy(x => x.RereadRequestedAt)
            .Select(x => x.ExternalOrderId)
            .Take(RejectedOrderRereadPolicy.MaxPerRun)
            .ToListAsync(cancellationToken);

    // The open rows a list or a count shows: the connection still exists, the order is still not stored, and an exhausted
    // row is not retired yet (the owner marked it seen, or nothing happened to it for OrderQuarantinePolicy.RetireAfter).
    public static IQueryable<OrderQuarantineEntry> Open(AppDbContext db, Guid tenantId, DateTimeOffset now)
    {
        var open = OrderQuarantinePolicy.OpenStatuses.ToArray();
        var quietSince = now.ToUniversalTime() - OrderQuarantinePolicy.RetireAfter;
        return db.OrderQuarantine.AsNoTracking()
            .Where(x => x.TenantId == tenantId && open.Contains(x.Status))
            .Where(x => !(x.Status == OrderQuarantinePolicy.Exhausted && (x.SeenAt != null || x.LastSeenAt < quietSince && (x.LastAttemptAt == null || x.LastAttemptAt < quietSince))))
            .Where(x => db.PlatformConnections.Any(c => c.TenantId == x.TenantId && c.Id == x.ConnectionId && c.Status != ConnectionLeftovers.DeletedStatus))
            .Where(x => !db.Orders.Any(o => o.TenantId == x.TenantId && o.ConnectionId == x.ConnectionId && o.ExternalOrderId == x.ExternalOrderId));
    }

    // The problem count: open rows nobody marked "Görüldü".
    public static IQueryable<OrderQuarantineEntry> Unseen(AppDbContext db, Guid tenantId, DateTimeOffset now) => Open(db, tenantId, now).Where(x => x.SeenAt == null);

    // Orders refused before the quarantine existed (their open ORDER_NOT_IMPORTED notices) get their rows in one statement,
    // without a bell notice each: at most one summary notice per store says how many were listed.
    public static async Task<int> NoteEarlierRefusalsAsync(AppDbContext db, Guid tenantId, Guid connectionId, string? platformCode, IReadOnlyCollection<string> externalOrderIds, CancellationToken cancellationToken)
    {
        var ids = externalOrderIds.Select(id => id.Trim()).Where(id => id.Length is > 0 and <= 256).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return 0;
        var rowIds = ids.Select(_ => Guid.CreateVersion7()).ToArray();
        var platform = (platformCode ?? "").ToUpperInvariant();
        const string code = OperationalIssueRetentionService.OrderNotImportedCode;
        var added = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO sales.order_quarantine ("Id", "TenantId", "ConnectionId", "PlatformCode", "ExternalOrderId", "ReasonCode", "Status", "AttemptCount", "FirstSeenAt", "LastSeenAt")
            SELECT row_id, {tenantId}, {connectionId}, {platform}, order_id, {code}, {OrderQuarantinePolicy.Waiting}, 0, now(), now()
            FROM unnest({rowIds}::uuid[], {ids}::text[]) AS earlier(row_id, order_id)
            WHERE NOT EXISTS (SELECT 1 FROM sales.orders o WHERE o."TenantId" = {tenantId} AND o."ConnectionId" = {connectionId} AND o."ExternalOrderId" = earlier.order_id)
            ON CONFLICT ("TenantId", "ConnectionId", "ExternalOrderId") DO NOTHING
            """, cancellationToken);
        if (added == 0) return 0;
        var storeName = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.DisplayName).FirstOrDefaultAsync(cancellationToken);
        storeName = string.IsNullOrWhiteSpace(storeName) ? null : storeName.Trim()[..Math.Min(160, storeName.Trim().Length)];
        var store = storeName ?? (platform.Length == 0 ? "Pazaryeri" : AttentionNoticePolicy.PlatformName(platform));
        var message = $"{store}: daha önce içeri alınamayan {added} sipariş Okunamayan Siparişler'de listelendi; panel bunları numarasıyla yeniden okuyor.";
        var payload = JsonSerializer.Serialize(new { operation = OrderQuarantinePolicy.Operation, code, connectionId = connectionId.ToString("D") });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ops.panel_notifications ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
            VALUES ({Guid.CreateVersion7()}, {tenantId}, NULL, {OrderQuarantinePolicy.EarlierNoticeKey(connectionId)}, {PanelNotificationSeverities.Warning}, {"ORDER"}, {OrderQuarantinePolicy.Title}, {message},
                {OrderQuarantinePolicy.Href}, {OrderQuarantinePolicy.ActionLabel}, {platform}, {storeName}, {added}, {payload}, now(), now(), NULL, NULL)
            ON CONFLICT ("TenantId", "ClientKey") DO NOTHING
            """, cancellationToken);
        return added;
    }
}
