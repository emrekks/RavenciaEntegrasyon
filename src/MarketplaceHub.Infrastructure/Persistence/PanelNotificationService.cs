using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The notification center's store (ops.panel_notifications). A caller sees the tenant's shared notices and its own
// notifications raised within the retention; reads and writes never reach another tenant's or another user's rows.
public sealed class PanelNotificationService(AppDbContext db, TimeProvider timeProvider) : IPanelNotificationService
{
    private const string LikeEscape = "\\";

    public async Task<ServiceResult<int>> SaveAsync(Guid tenantId, Guid userId, IReadOnlyList<PanelNotificationInput> items, CancellationToken cancellationToken)
    {
        if (items.Count > PanelNotificationPolicy.MaximumBatch)
            return ServiceResult<int>.Fail("NOTIFICATION_BATCH_TOO_LARGE", "Bir seferde en fazla 50 bildirim kaydedilebilir; kalanını ayrı gönderin.", 400);
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var oldest = now - PanelNotificationPolicy.Retention;
        var saved = 0;
        foreach (var item in items)
        {
            var key = item.ClientKey?.Trim() ?? string.Empty;
            var message = Clip(item.Message, PanelNotificationPolicy.MaximumMessageLength);
            if (key.Length == 0 || key.Length > PanelNotificationPolicy.MaximumClientKeyLength || message is null) continue;
            var raised = item.CreatedAt?.ToUniversalTime() ?? now;
            var createdAt = raised > now ? now : raised;
            if (createdAt < oldest) continue;
            var severity = Code(item.Severity, PanelNotificationSeverities.All) ?? PanelNotificationSeverities.Info;
            var category = Code(item.Category, PanelNotificationCategories.All) ?? PanelNotificationCategories.Other;
            var title = Clip(item.Title, PanelNotificationPolicy.MaximumTitleLength) ?? Clip(message, 80)!;
            var payload = item.Payload is { Length: > 0 and <= PanelNotificationPolicy.MaximumPayloadLength } ? item.Payload : null;
            Guid? owner = item.Shared ? null : userId;
            var count = Math.Clamp(item.Count ?? 1, 1, 9_999);
            DateTimeOffset? readAt = item.Read ? now : null;
            // A shared notice (the server's attention notices) that grows is unread again for every person who read it, as
            // its own mark below is.
            if (owner is null && !item.Read
                && await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId && x.ClientKey == key && x.UserId == null).Select(x => (int?)x.Count).SingleOrDefaultAsync(cancellationToken) is { } countBefore
                && count > countBefore)
                await ResetSharedMarksAsync(db, tenantId, key, dismissed: false, cancellationToken);
            // One row per (tenant, client key): a repeat send or a grown burst updates it in place, keeping when it was
            // first raised and whether it was dismissed; a grown burst is unread again unless the bell shows it read.
            // A key that belongs to another user's row is left alone.
            saved += await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO ops.panel_notifications AS existing ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                    "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
                VALUES ({Guid.CreateVersion7()}, {tenantId}, {owner}, {key}, {severity}, {category}, {title}, {message},
                    {PanelNotificationPolicy.InternalHref(item.Href)}, {Clip(item.ActionLabel, 80)}, {Clip(item.PlatformCode?.ToUpperInvariant(), 32)}, {Clip(item.StoreName, 160)}, {count}, {payload},
                    {createdAt}, {now}, {readAt}, NULL)
                ON CONFLICT ("TenantId", "ClientKey") DO UPDATE SET
                    "Severity" = EXCLUDED."Severity", "Category" = EXCLUDED."Category", "Title" = EXCLUDED."Title", "Message" = EXCLUDED."Message",
                    "Href" = EXCLUDED."Href", "ActionLabel" = EXCLUDED."ActionLabel", "PlatformCode" = EXCLUDED."PlatformCode", "StoreName" = EXCLUDED."StoreName",
                    "Count" = GREATEST(existing."Count", EXCLUDED."Count"), "Payload" = coalesce(EXCLUDED."Payload", existing."Payload"), "UpdatedAt" = EXCLUDED."UpdatedAt",
                    "ReadAt" = CASE WHEN EXCLUDED."ReadAt" IS NOT NULL THEN coalesce(existing."ReadAt", EXCLUDED."ReadAt")
                                    WHEN EXCLUDED."Count" > existing."Count" THEN NULL ELSE existing."ReadAt" END
                WHERE existing."UserId" IS NOT DISTINCT FROM EXCLUDED."UserId"
                """, cancellationToken);
        }
        return ServiceResult<int>.Ok(saved);
    }

    public async Task<ServiceResult<PageResult<PanelNotificationView>>> PageAsync(Guid tenantId, Guid userId, PanelNotificationQuery request, CancellationToken cancellationToken)
    {
        var query = Seen(tenantId, userId);
        var categories = Codes(request.Categories, PanelNotificationCategories.All);
        var severities = Codes(request.Severities, PanelNotificationSeverities.All);
        if (categories is { Length: 0 } || severities is { Length: 0 }) return ServiceResult<PageResult<PanelNotificationView>>.Ok(new([], null, false));
        if (categories is not null) query = query.Where(x => categories.Contains(x.Row.Category));
        if (severities is not null) query = query.Where(x => severities.Contains(x.Row.Severity));
        if (request.From is { } from) { var fromUtc = from.ToUniversalTime(); query = query.Where(x => x.Row.CreatedAt >= fromUtc); }
        if (request.To is { } to) { var toUtc = to.ToUniversalTime(); query = query.Where(x => x.Row.CreatedAt <= toUtc); }
        var state = request.State?.Trim().ToUpperInvariant();
        if (state == "UNREAD") query = query.Where(x => x.ReadAt == null);
        else if (state == "READ") query = query.Where(x => x.ReadAt != null);
        var term = request.Search?.Trim();
        if (!string.IsNullOrEmpty(term))
        {
            if (term.Length > PanelNotificationPolicy.MaximumSearchLength) term = term[..PanelNotificationPolicy.MaximumSearchLength];
            // Texts and store names ignore case the Turkish way (TurkishSearchText).
            var folded = TurkishSearchText.LikePattern(term);
            query = query.Where(x => EF.Functions.ILike(TurkishSearchText.Folded(x.Row.Title)!, folded, LikeEscape) || EF.Functions.ILike(TurkishSearchText.Folded(x.Row.Message)!, folded, LikeEscape)
                || (x.Row.StoreName != null && EF.Functions.ILike(TurkishSearchText.Folded(x.Row.StoreName)!, folded, LikeEscape)));
        }
        if (!string.IsNullOrWhiteSpace(request.After))
        {
            if (!JobListCursor.TryDecode(request.After, out var afterCreatedAt, out var afterId))
                return ServiceResult<PageResult<PanelNotificationView>>.Fail("NOTIFICATION_CURSOR_INVALID", "Listenin devamı okunamadı. Listeyi yenileyip tekrar deneyin.", 400);
            query = query.Where(x => x.Row.CreatedAt <= afterCreatedAt && (x.Row.CreatedAt < afterCreatedAt || x.Row.Id.CompareTo(afterId) < 0));
        }
        var limit = request.EffectiveLimit;
        var rows = await query.OrderByDescending(x => x.Row.CreatedAt).ThenByDescending(x => x.Row.Id).Take(limit + 1).ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        if (hasMore) rows = rows.Take(limit).ToList();
        var next = hasMore ? JobListCursor.Encode(rows[^1].Row.CreatedAt, rows[^1].Row.Id) : null;
        return ServiceResult<PageResult<PanelNotificationView>>.Ok(new(rows.Select(View).ToList(), next, hasMore));
    }

    public async Task<PanelNotificationSummary> SummaryAsync(Guid tenantId, Guid userId, CancellationToken cancellationToken)
    {
        var counts = await Seen(tenantId, userId)
            .GroupBy(_ => 1)
            .Select(group => new { group.Key, Total = group.Count(), Unread = group.Count(x => x.ReadAt == null), Errors = group.Count(x => x.Row.Severity == PanelNotificationSeverities.Error) })
            // One group at most; the order only keeps EF's FirstWithoutOrderBy warning out of the API log (live, 13 Nov 2026).
            .OrderBy(group => group.Key)
            .FirstOrDefaultAsync(cancellationToken);
        return counts is null ? new(0, 0, 0) : new(counts.Total, counts.Unread, counts.Errors);
    }

    // B14B-I04 review: every person marks his own view. A person's own notification carries its marks on its row; a shared
    // notice (UserId null: a job alert, a backup or quarantine warning, a new-order notice) gets them in a row of the
    // person's own (PanelNotificationUserState), so one person's "Okundu" or "Tümünü Okundu İşaretle" never clears another's
    // bell or counter. The notice's own marks stay the whole tenant's and are set by the server only.
    public Task<int> MarkReadAsync(Guid tenantId, Guid userId, PanelNotificationSelection selection, CancellationToken cancellationToken) =>
        MarkAsync(tenantId, userId, selection, dismiss: false, cancellationToken);

    public Task<int> DismissAsync(Guid tenantId, Guid userId, PanelNotificationSelection selection, CancellationToken cancellationToken) =>
        MarkAsync(tenantId, userId, selection, dismiss: true, cancellationToken);

    private async Task<int> MarkAsync(Guid tenantId, Guid userId, PanelNotificationSelection selection, bool dismiss, CancellationToken cancellationToken)
    {
        if (Selected(tenantId, userId, selection) is not { } selected) return 0;
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var own = Picked(Visible(tenantId, userId).Where(x => x.UserId == userId), selection);
        var updated = dismiss
            ? await own.Where(x => x.DismissedAt == null).ExecuteUpdateAsync(set => set.SetProperty(x => x.DismissedAt, now), cancellationToken)
            : await own.Where(x => x.ReadAt == null).ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadAt, now), cancellationToken);
        var shared = await (dismiss ? selected.Where(x => x.Row.UserId == null && x.DismissedAt == null) : selected.Where(x => x.Row.UserId == null && x.ReadAt == null))
            .Select(x => x.Row.Id).ToListAsync(cancellationToken);
        if (shared.Count == 0) return updated;
        // One upsert for the person's marks on these notices; a mark already there keeps its first moment. The rows come from
        // the notices themselves (this tenant's shared ones): a notice the retention or a reset removed since it was read is
        // left out instead of failing the mark on its foreign key.
        return updated + await MarkSharedAsync(db, tenantId, userId, [.. shared], dismiss ? null : now, dismiss ? now : null, cancellationToken);
    }

    // The person's marks on the given notices; only this tenant's shared notices that still exist get one. Answers how many.
    internal static Task<int> MarkSharedAsync(AppDbContext db, Guid tenantId, Guid userId, Guid[] ids, DateTimeOffset? readAt, DateTimeOffset? dismissedAt, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ops.panel_notification_user_states AS mark ("TenantId", "NotificationId", "UserId", "ReadAt", "DismissedAt")
            SELECT {tenantId}, notice."Id", {userId}, {readAt}, {dismissedAt}
            FROM unnest({ids}) AS id JOIN ops.panel_notifications notice ON notice."Id" = id AND notice."TenantId" = {tenantId} AND notice."UserId" IS NULL
            ON CONFLICT ("NotificationId", "UserId") DO UPDATE SET
                "ReadAt" = coalesce(mark."ReadAt", EXCLUDED."ReadAt"), "DismissedAt" = coalesce(mark."DismissedAt", EXCLUDED."DismissedAt")
            """, cancellationToken);

    // A shared notice whose content is new again (a grown burst, a new re-activation, a new summary): every person's read
    // mark (and, with dismissed, the bell's removal) goes, as the notice's own does. Called by its writers.
    internal static Task<int> ResetSharedMarksAsync(AppDbContext db, Guid tenantId, string clientKey, bool dismissed, CancellationToken cancellationToken)
    {
        var marks = db.PanelNotificationUserStates.Where(mark => mark.TenantId == tenantId
            && db.PanelNotifications.Any(notice => notice.Id == mark.NotificationId && notice.TenantId == tenantId && notice.ClientKey == clientKey && notice.UserId == null));
        return dismissed
            ? marks.ExecuteUpdateAsync(set => set.SetProperty(mark => mark.ReadAt, (DateTimeOffset?)null).SetProperty(mark => mark.DismissedAt, (DateTimeOffset?)null), cancellationToken)
            : marks.ExecuteUpdateAsync(set => set.SetProperty(mark => mark.ReadAt, (DateTimeOffset?)null), cancellationToken);
    }

    public async Task<IReadOnlyList<PanelNotificationView>> NewOrdersAsync(Guid tenantId, Guid userId, CancellationToken cancellationToken)
    {
        // Shared rows only: a browser can never write a "new-orders:", "job-alert:" or "cancelled-orders:" key (PanelNotificationPolicy.IsServerKey).
        // The bell's job alerts (JobFailureAlertPolicy, queue phase 1A) ride on the same list: one poll brings both. The read
        // and dismissed marks are this person's (Seen).
        var pattern = $"{CatalogText.EscapeLike(NewOrderNoticePolicy.KeyPrefix)}%";
        var alertPattern = $"{CatalogText.EscapeLike(JobFailureAlertPolicy.KeyPrefix)}%";
        // Each kind has its own limit (review D1): alerts of an outage never push the order notices out of the list.
        var orders = await Shared(tenantId, userId, pattern, NewOrderNoticePolicy.ListLimit, cancellationToken);
        // The alerts of stopped invoice jobs are one per invoice: a limit of their own, so they take no other job's place.
        var invoiceAlertPattern = $"{CatalogText.EscapeLike(JobFailureAlertPolicy.KeyPrefix)}________:{CatalogText.EscapeLike(JobFailureAlertPolicy.InvoiceKeyPart)}%";
        var alerts = await Shared(tenantId, userId, alertPattern, NewOrderNoticePolicy.ListLimit, cancellationToken, except: invoiceAlertPattern);
        var invoiceAlerts = await Shared(tenantId, userId, invoiceAlertPattern, JobFailureAlertPolicy.InvoiceDailyCap + 1, cancellationToken);
        // "Sipariş İptal Edildi" (CancelledOrderNoticePolicy, "cancelled-orders:") with a limit of its own too.
        var cancelled = await Shared(tenantId, userId, $"{CatalogText.EscapeLike(CancelledOrderNoticePolicy.KeyPrefix)}%", CancelledOrderNoticePolicy.ListLimit, cancellationToken);
        // "Pasif Dönem Okuması Tamamlandı" (ReactivationCatchUpPolicy, "connection-catchup:"): one per re-activation.
        var catchUps = await Shared(tenantId, userId, $"{CatalogText.EscapeLike(ReactivationCatchUpPolicy.KeyPrefix)}%", NewOrderNoticePolicy.ListLimit, cancellationToken);
        // The invoice problem notices (InvoiceProblemNoticePolicy, "invoice-problem:"), open or closed, with a limit of their own.
        var invoices = await Shared(tenantId, userId, $"{CatalogText.EscapeLike(InvoiceProblemNoticePolicy.KeyPrefix)}%", InvoiceProblemNoticePolicy.ListLimit, cancellationToken);
        // "Sipariş İçeri Alınamadı" (OrderQuarantinePolicy, "order-quarantine:"): one per quarantined order, with a limit of its
        // own, for the roles that can act on it ("Yeniden Oku" and "Görüldü": the owner and administrators).
        var canAct = await db.TenantMemberships.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.UserId == userId && x.Status == RecordStatus.Active
            && (x.Role == MembershipRole.Owner || x.Role == MembershipRole.Administrator), cancellationToken);
        var quarantined = !canAct ? [] : await Shared(tenantId, userId, $"{CatalogText.EscapeLike(OrderQuarantinePolicy.KeyPrefix)}%", OrderQuarantinePolicy.ListLimit, cancellationToken);
        // The end of a background run ("background-run:", BackgroundRunPolicy): one per bulk return decision, with a limit of its own.
        var runs = await Shared(tenantId, userId, $"{CatalogText.EscapeLike(BackgroundRunPolicy.NoticeKeyPrefix)}%", BackgroundRunPolicy.NoticeListLimit, cancellationToken);
        return [.. orders.Concat(alerts).Concat(invoiceAlerts).Concat(cancelled).Concat(catchUps).Concat(invoices).Concat(quarantined).Concat(runs).OrderByDescending(x => x.Row.CreatedAt).ThenByDescending(x => x.Row.Id).Select(View)];
    }

    private Task<List<SeenNotification>> Shared(Guid tenantId, Guid userId, string pattern, int limit, CancellationToken cancellationToken, string? except = null) =>
        Seen(tenantId, userId)
            .Where(x => x.Row.UserId == null && EF.Functions.Like(x.Row.ClientKey, pattern, LikeEscape) && (except == null || !EF.Functions.Like(x.Row.ClientKey, except, LikeEscape)))
            .OrderByDescending(x => x.Row.CreatedAt).ThenByDescending(x => x.Row.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);

    private IQueryable<PanelNotification> Visible(Guid tenantId, Guid userId)
    {
        var oldest = timeProvider.GetUtcNow().ToUniversalTime() - PanelNotificationPolicy.Retention;
        return db.PanelNotifications.Where(x => x.TenantId == tenantId && (x.UserId == null || x.UserId == userId) && x.CreatedAt >= oldest);
    }

    // Members set by an initializer, so EF can carry them into the queries composed on top.
    private sealed class SeenNotification
    {
        public required PanelNotification Row { get; init; }
        public DateTimeOffset? ReadAt { get; init; }
        public DateTimeOffset? DismissedAt { get; init; }
    }

    // The notices this person sees with the marks as this person sees them: the row's own (a person's own notification,
    // or the server's whole-tenant mark on a shared notice), else the person's mark on a shared notice.
    private IQueryable<SeenNotification> Seen(Guid tenantId, Guid userId) =>
        from row in Visible(tenantId, userId).AsNoTracking()
        join mark in db.PanelNotificationUserStates.AsNoTracking().Where(mark => mark.TenantId == tenantId && mark.UserId == userId) on row.Id equals mark.NotificationId into marks
        from mark in marks.DefaultIfEmpty()
        select new SeenNotification
        {
            Row = row,
            ReadAt = row.ReadAt ?? (row.UserId == null && mark != null ? mark.ReadAt : null),
            DismissedAt = row.DismissedAt ?? (row.UserId == null && mark != null ? mark.DismissedAt : null)
        };

    // Null when the selection names nothing.
    private IQueryable<SeenNotification>? Selected(Guid tenantId, Guid userId, PanelNotificationSelection selection)
    {
        var (ids, keys) = Named(selection);
        if (selection.All) return Seen(tenantId, userId);
        if (ids.Length == 0 && keys.Length == 0) return null;
        return Seen(tenantId, userId).Where(x => ids.Contains(x.Row.Id) || keys.Contains(x.Row.ClientKey));
    }

    private static IQueryable<PanelNotification> Picked(IQueryable<PanelNotification> rows, PanelNotificationSelection selection)
    {
        if (selection.All) return rows;
        var (ids, keys) = Named(selection);
        return rows.Where(x => ids.Contains(x.Id) || keys.Contains(x.ClientKey));
    }

    private static (Guid[] Ids, string[] Keys) Named(PanelNotificationSelection selection) =>
        ((selection.Ids ?? []).Distinct().Take(500).ToArray(),
         (selection.ClientKeys ?? []).Select(key => key.Trim()).Where(key => key.Length is > 0 and <= PanelNotificationPolicy.MaximumClientKeyLength).Distinct(StringComparer.Ordinal).Take(500).ToArray());

    private static PanelNotificationView View(SeenNotification seen)
    {
        var row = seen.Row;
        return new(row.Id, row.ClientKey, row.Severity, row.Category, row.Title, row.Message, row.Href, row.ActionLabel,
            row.PlatformCode, row.StoreName, row.Count, row.Payload, row.UserId is null, row.CreatedAt, row.UpdatedAt, seen.ReadAt, seen.DismissedAt);
    }

    private static string? Clip(string? value, int maximum)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > maximum ? text[..maximum] : text;
    }

    private static string? Code(string? value, IReadOnlyList<string> known)
    {
        var code = value?.Trim().ToUpperInvariant();
        return code is not null && known.Contains(code, StringComparer.Ordinal) ? code : null;
    }

    // Null: no filter. Empty: only unknown values, so nothing can match.
    private static string[]? Codes(IReadOnlyList<string>? values, IReadOnlyList<string> known)
    {
        var codes = (values ?? []).Select(code => code.Trim().ToUpperInvariant()).Where(code => code.Length > 0).Distinct(StringComparer.Ordinal).Take(20).ToArray();
        return codes.Length == 0 ? null : codes.Where(code => known.Contains(code, StringComparer.Ordinal)).ToArray();
    }
}
