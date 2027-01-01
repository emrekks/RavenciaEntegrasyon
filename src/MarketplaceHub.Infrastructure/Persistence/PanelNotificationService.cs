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
            Guid? owner = item.Shared ? null : userId;
            var count = Math.Clamp(item.Count ?? 1, 1, 9_999);
            // The bell's merge rule (one row per tenant and key, a grown burst unread again, a shared one for every person
            // too, another user's row left alone) is the door's: ServerNotices.MergeAsync. The payload and store name rules too.
            saved += await ServerNotices.MergeAsync(db, new ServerNotices.Notice(tenantId, key, severity, category, title, message,
                PanelNotificationPolicy.InternalHref(item.Href), Clip(item.ActionLabel, 80), Clip(item.PlatformCode?.ToUpperInvariant(), 32), item.StoreName, count, item.Payload, now),
                owner, createdAt, item.Read, cancellationToken);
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
        MarkAsync(tenantId, userId, selection, dismiss: false, admin: false, cancellationToken);

    public Task<int> DismissAsync(Guid tenantId, Guid userId, PanelNotificationSelection selection, CancellationToken cancellationToken) =>
        MarkAsync(tenantId, userId, selection, dismiss: true, admin: false, cancellationToken);

    public Task<int> MarkUnreadAsync(Guid tenantId, Guid userId, PanelNotificationSelection selection, CancellationToken cancellationToken) =>
        UnmarkAsync(tenantId, userId, selection, admin: false, cancellationToken);

    public Task<int> MarkAdminNoticesAsync(Guid tenantId, Guid userId, PanelNotificationSelection selection, AdminNoticeMark mark, CancellationToken cancellationToken) =>
        mark == AdminNoticeMark.Unread ? UnmarkAsync(tenantId, userId, selection, admin: true, cancellationToken)
            : MarkAsync(tenantId, userId, selection, dismiss: mark == AdminNoticeMark.Dismiss, admin: true, cancellationToken);

    // The person's own row, or their mark on a shared notice; the notice's own ReadAt is the whole tenant's and stays.
    private async Task<int> UnmarkAsync(Guid tenantId, Guid userId, PanelNotificationSelection selection, bool admin, CancellationToken cancellationToken)
    {
        if (Selected(tenantId, userId, selection, admin) is null) return 0;
        var picked = Picked(Visible(db, tenantId, userId, timeProvider.GetUtcNow(), admin), selection);
        var shared = picked.Where(x => x.UserId == null).Select(x => x.Id);
        return await picked.Where(x => x.UserId == userId && x.ReadAt != null)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadAt, (DateTimeOffset?)null), cancellationToken)
            + await db.PanelNotificationUserStates
                .Where(mark => mark.TenantId == tenantId && mark.UserId == userId && mark.ReadAt != null && shared.Contains(mark.NotificationId))
                .ExecuteUpdateAsync(set => set.SetProperty(mark => mark.ReadAt, (DateTimeOffset?)null), cancellationToken);
    }

    private async Task<int> MarkAsync(Guid tenantId, Guid userId, PanelNotificationSelection selection, bool dismiss, bool admin, CancellationToken cancellationToken)
    {
        if (Selected(tenantId, userId, selection, admin) is not { } selected) return 0;
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var own = Picked(Visible(db, tenantId, userId, timeProvider.GetUtcNow(), admin).Where(x => x.UserId == userId), selection);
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
        // The platform administrator looking at the firm's panel (SupportView) sees them as its administrator does.
        var canAct = SupportView.IsOpen || await db.TenantMemberships.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.UserId == userId && x.Status == RecordStatus.Active
            && (x.Role == MembershipRole.Owner || x.Role == MembershipRole.Administrator), cancellationToken);
        var quarantined = !canAct ? [] : await Shared(tenantId, userId, $"{CatalogText.EscapeLike(OrderQuarantinePolicy.KeyPrefix)}%", OrderQuarantinePolicy.ListLimit, cancellationToken);
        // The end of a background run ("background-run:", BackgroundRunPolicy): one per bulk return decision, with a limit of its own.
        var runs = await Shared(tenantId, userId, $"{CatalogText.EscapeLike(BackgroundRunPolicy.NoticeKeyPrefix)}%", BackgroundRunPolicy.NoticeListLimit, cancellationToken);
        // The result of a person's send no browser told ("send-result:", RunningSendNoticePolicy), with a limit of its own.
        var sends = await Shared(tenantId, userId, $"{CatalogText.EscapeLike(RunningSendNoticePolicy.KeyPrefix)}%", RunningSendNoticePolicy.NoticeListLimit, cancellationToken);
        // The hourly stock check's morning report ("stock-check-digest:", ReconcileDigestPolicy): one a day.
        var digests = await Shared(tenantId, userId, $"{CatalogText.EscapeLike(ReconcileDigestPolicy.KeyPrefix)}%", PanelNotificationPolicy.Retention.Days, cancellationToken);
        // "N11: 12 Ürün Eşleşmedi" ("unmatched-listings:", UnmatchedListingNoticePolicy): one per store.
        var unmatched = await Shared(tenantId, userId, $"{CatalogText.EscapeLike(UnmatchedListingNoticePolicy.KeyPrefix)}%", NewOrderNoticePolicy.ListLimit, cancellationToken);
        // The person's own account notices (PanelNotificationPolicy.SecurityKeyPrefix) and what the platform administrator asks of the workspace, each with a limit of its own: no browser wrote them, so the bell learns of them here.
        var security = await Own(tenantId, userId, PanelNotificationPolicy.SecurityKeyPrefix, cancellationToken);
        var requests = await Own(tenantId, userId, PanelNotificationPolicy.AdminRequestKeyPrefix, cancellationToken);
        return [.. orders.Concat(alerts).Concat(invoiceAlerts).Concat(cancelled).Concat(catchUps).Concat(invoices).Concat(quarantined).Concat(runs).Concat(sends).Concat(digests).Concat(unmatched).Concat(security).Concat(requests)
            .OrderByDescending(x => x.Row.CreatedAt).ThenByDescending(x => x.Row.Id).Select(View)];
    }

    private Task<List<SeenNotification>> Own(Guid tenantId, Guid userId, string prefix, CancellationToken cancellationToken) =>
        Seen(tenantId, userId).Where(x => x.Row.UserId == userId && x.Row.ClientKey.StartsWith(prefix))
            .OrderByDescending(x => x.Row.CreatedAt).ThenByDescending(x => x.Row.Id).Take(NewOrderNoticePolicy.ListLimit).ToListAsync(cancellationToken);

    private Task<List<SeenNotification>> Shared(Guid tenantId, Guid userId, string pattern, int limit, CancellationToken cancellationToken, string? except = null) =>
        Seen(tenantId, userId)
            .Where(x => x.Row.UserId == null && EF.Functions.Like(x.Row.ClientKey, pattern, LikeEscape) && (except == null || !EF.Functions.Like(x.Row.ClientKey, except, LikeEscape)))
            .OrderByDescending(x => x.Row.CreatedAt).ThenByDescending(x => x.Row.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);

    public Task<IReadOnlyList<AdminNoticeView>> AdminNoticesAsync(Guid tenantId, Guid userId, CancellationToken cancellationToken) => AdminNoticesAsync(db, tenantId, userId, timeProvider.GetUtcNow(), cancellationToken);

    private static async Task<IReadOnlyList<AdminNoticeView>> AdminNoticesAsync(AppDbContext db, Guid tenantId, Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rows = await Seen(db, tenantId, userId, now, admin: true).OrderByDescending(x => x.Row.CreatedAt).ThenByDescending(x => x.Row.Id).Take(AdminNoticePolicy.ListLimit).ToListAsync(cancellationToken);
        if (rows.Count == 0) return [];
        // A notice of the backup stands while its cause does (AttentionNoticeService); the others are told once and stay until they are read.
        bool Attention(SeenNotification seen) => seen.Row.ClientKey.StartsWith(AdminNoticePolicy.BackupAttentionPrefix, StringComparison.Ordinal);
        var standing = !rows.Any(Attention) ? []
            : (await new AttentionNoticeService(db).OffsiteBackupAsync(tenantId, cancellationToken)).Select(notice => AttentionNoticePolicy.CenterInput(notice).ClientKey).ToHashSet(StringComparer.Ordinal);
        return [.. rows.Select(seen =>
        {
            var (row, over) = (seen.Row, Attention(seen) && !standing.Contains(seen.Row.ClientKey));
            // The stores of the own panel say nothing about a block that every firm meets; the message tells what to do.
            var href = AdminNoticePolicy.IsSharedBlock(row.ClientKey) ? null : row.Href;
            return new AdminNoticeView(row.ClientKey, AdminNoticePolicy.GroupOf(row.ClientKey), row.Severity, row.Title, row.Message, href, href is null ? null : row.ActionLabel, row.PlatformCode,
                InstallationRoomPolicy.FirmOf(row.Href), InstallationRoomPolicy.IsFirmKey(row.ClientKey) ? row.StoreName : null, row.CreatedAt, seen.ReadAt, InBell: seen.DismissedAt is null && !over, over);
        })];
    }

    // The number on the phone's app icon: what this person has neither read nor removed from the bell. As in the bell, the notices
    // of unreadable orders count only for the roles that see them there (elevated: the owner and administrators). The Admin Paneli's are
    // counted as the red shield of the own panel counts them: the errors alone.
    internal static async Task<int> UnreadInBellAsync(AppDbContext db, Guid tenantId, Guid userId, bool elevated, DateTimeOffset now, CancellationToken cancellationToken) =>
        await Seen(db, tenantId, userId, now).CountAsync(x => x.ReadAt == null && x.DismissedAt == null && (elevated || !x.Row.ClientKey.StartsWith(OrderQuarantinePolicy.KeyPrefix)), cancellationToken)
        + (await AdminNoticesAsync(db, tenantId, userId, now, cancellationToken)).Count(notice => notice is { InBell: true, ReadAt: null, Severity: PanelNotificationSeverities.Error });

    // The people who have an Admin Paneli: it does not open without an authenticator (ElevatedRoleMfaMiddleware).
    internal static IQueryable<Guid> AdministratorsWithPanel(AppDbContext db) => db.PlatformAdministrators.Where(administrator => administrator.RevokedAt == null
        && db.UserSecurities.Any(security => security.UserId == administrator.UserId && security.TotpState == TotpState.Enabled)).Select(administrator => administrator.UserId);

    // admin: the Admin Paneli's notices, for the person who has one alone; else the own panel's (AdminNoticePolicy).
    private static IQueryable<PanelNotification> Visible(AppDbContext db, Guid tenantId, Guid userId, DateTimeOffset now, bool admin)
    {
        var oldest = now.ToUniversalTime() - PanelNotificationPolicy.Retention;
        var managers = AdministratorsWithPanel(db);
        // OfAdmin is AdminNoticePolicy.IsAdmin, as the database asks it.
        var rows = db.PanelNotifications.Where(x => x.TenantId == tenantId && (x.UserId == null || x.UserId == userId) && x.CreatedAt >= oldest).Select(x => new
        {
            Row = x,
            OfAdmin = x.UserId == null && (x.ClientKey.StartsWith(InstallationRoomPolicy.KeyPrefix) || x.ClientKey.StartsWith(AdminNoticePolicy.BackupAttentionPrefix) || x.ClientKey.StartsWith(AdminNoticePolicy.BackupPrefix)
                || x.ClientKey.StartsWith(PlatformBlockPolicy.KeyPrefix) && x.ClientKey.EndsWith(AdminNoticePolicy.SharedBlockSuffix)),
            Manages = managers.Contains(userId)
        });
        return (admin ? rows.Where(x => x.OfAdmin && x.Manages) : rows.Where(x => !x.Row.ClientKey.StartsWith(InstallationRoomPolicy.KeyPrefix) && !(x.OfAdmin && x.Manages))).Select(x => x.Row);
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
    private IQueryable<SeenNotification> Seen(Guid tenantId, Guid userId) => Seen(db, tenantId, userId, timeProvider.GetUtcNow());

    private static IQueryable<SeenNotification> Seen(AppDbContext db, Guid tenantId, Guid userId, DateTimeOffset now, bool admin = false) =>
        from row in Visible(db, tenantId, userId, now, admin).AsNoTracking()
        join mark in db.PanelNotificationUserStates.AsNoTracking().Where(mark => mark.TenantId == tenantId && mark.UserId == userId) on row.Id equals mark.NotificationId into marks
        from mark in marks.DefaultIfEmpty()
        select new SeenNotification
        {
            Row = row,
            ReadAt = row.ReadAt ?? (row.UserId == null && mark != null ? mark.ReadAt : null),
            DismissedAt = row.DismissedAt ?? (row.UserId == null && mark != null ? mark.DismissedAt : null)
        };

    // Null when the selection names nothing.
    private IQueryable<SeenNotification>? Selected(Guid tenantId, Guid userId, PanelNotificationSelection selection, bool admin)
    {
        var (ids, keys) = Named(selection);
        var seen = Seen(db, tenantId, userId, timeProvider.GetUtcNow(), admin);
        if (selection.All) return seen;
        if (ids.Length == 0 && keys.Length == 0) return null;
        return seen.Where(x => ids.Contains(x.Row.Id) || keys.Contains(x.Row.ClientKey));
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
        return new(row.Id, row.ClientKey, row.Severity, row.Category, CurrentNames(row.Title), CurrentNames(row.Message), row.Href, row.ActionLabel,
            row.PlatformCode, row.StoreName, row.Count, CurrentNames(row.Payload), row.UserId is null, row.CreatedAt, row.UpdatedAt, seen.ReadAt, seen.DismissedAt);
    }

    // A notice stored while İşlem Takibi was still written "İş Takibi" is read with today's name; a card's JSON may hold it escaped.
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    private static string? CurrentNames(string? text) =>
        text?.Replace("İş Takib", "İşlem Takib", StringComparison.Ordinal).Replace(@"\u0130\u015F Takib", @"\u0130\u015Flem Takib", StringComparison.Ordinal);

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
