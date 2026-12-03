using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Stage 5 (plan 2 Dec 2026, review 3 Dec): the bell for the problems no job alert covers: a read failing run after run
// (SYNC_FAILING), a listing the marketplace lost (LISTING_MISSING) and an offer the automatic send cannot take
// (OFFER_UNSENDABLE). A failed or review-waiting job keeps ringing through the job alerts (JobFailureAlerts: one per
// connection, job type, error code and Istanbul day, judged job by job, a block after a day, 30 a day plus a summary), so no
// job alert is lost and none rings twice. One problem kind, one writer.
//
// Here the bell rings once per problem and open: while NotifiedOpenCount < OpenCount, where OpenCount grows when the problem
// opens again and when a new failure or a new state of its link undoes an owner's "Görüldü" (IssueRecorder). A problem marked
// "Görüldü" never rings, and the nightly re-check of a problem already announced changes nothing. A problem that rang within
// the last 24 hours is announced silently (a flapping read); a tenant gets at most DailyCap entries an Istanbul day, the rest
// counted in one summary entry. The rows go to the bell's shared list under the job alerts' prefix (job-alert:issue:…), so the
// bell reads them as it reads every job alert. It writes the notification rows and the issue's NotifiedOpenCount, nothing else.
public static class OperationalIssueAlerts
{
    public const string KeyPrefix = JobFailureAlertPolicy.KeyPrefix + "issue:";
    public const string SummaryPrefix = JobFailureAlertPolicy.KeyPrefix + "issue-summary:";
    public const string ProblemsHref = "/jobs?sekme=sorunlar";
    public const int DailyCap = JobFailureAlertPolicy.DailyCap;
    public static readonly TimeSpan Cooldown = TimeSpan.FromHours(24);
    public static readonly string[] Kinds = [OperationalIssueKinds.SyncFailing, OperationalIssueKinds.ListingMissing, OperationalIssueKinds.OfferUnsendable];
    private const int MaximumPerPass = 500;
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public static string ClientKey(Guid issueId, int openCount) => $"{KeyPrefix}{issueId:N}:{openCount}";

    // The issue's own notices (every open of it), read when the owner marks it "Görüldü".
    public static string IssuePrefix(Guid issueId) => $"{KeyPrefix}{issueId:N}:";

    public static string SummaryKey(string day) => $"{SummaryPrefix}{day}";

    private sealed record Candidate(Guid Id, Guid TenantId, Guid? ConnectionId, string Kind, string Summary, int OpenCount, bool Reopened);

    private sealed record Entry(Guid TenantId, Candidate First, IReadOnlyList<Candidate> Issues, string Title, string Message, string Severity, string? PlatformCode, string? StoreName);

    // Returns how many notification rows were written (summary rows included).
    public static async Task<int> RaiseAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var utcNow = now.ToUniversalTime();
        var candidates = await db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId != null && x.Kind != null && Kinds.Contains(x.Kind) && x.Status != IssueStatus.Resolved && x.AcknowledgedAt == null && x.NotifiedOpenCount < x.OpenCount
                && (x.ConnectionId == null || db.PlatformConnections.Any(connection => connection.TenantId == x.TenantId && connection.Id == x.ConnectionId && connection.Status != "DELETED")))
            .OrderBy(x => x.LastSeenAt).ThenBy(x => x.Id)
            .Take(MaximumPerPass)
            .Select(x => new Candidate(x.Id, x.TenantId!.Value, x.ConnectionId, x.Kind!, x.Summary, x.OpenCount, x.ReopenedAt != null))
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0) return 0;
        // A problem that rang within the cooldown is announced without a new entry.
        var since = utcNow - Cooldown;
        var ids = candidates.Select(x => x.Id).ToArray();
        var recentKeys = await db.PanelNotifications.AsNoTracking()
            .Where(x => x.UserId == null && x.CreatedAt > since && x.ClientKey.StartsWith(KeyPrefix))
            .Select(x => x.ClientKey)
            .ToListAsync(cancellationToken);
        var rangRecently = recentKeys.Select(key => key.Length >= KeyPrefix.Length + 32 && Guid.TryParseExact(key.Substring(KeyPrefix.Length, 32), "N", out var id) ? id : Guid.Empty).ToHashSet();
        var silent = candidates.Where(x => rangRecently.Contains(x.Id)).ToList();
        var ringing = candidates.Where(x => !rangRecently.Contains(x.Id)).ToList();
        var connectionIds = ringing.Where(x => x.ConnectionId is not null).Select(x => x.ConnectionId!.Value).Distinct().ToArray();
        var connections = connectionIds.Length == 0 ? [] : await db.PlatformConnections.AsNoTracking()
            .Where(x => connectionIds.Contains(x.Id))
            .Select(x => new { x.Id, x.TenantId, x.PlatformCode, x.DisplayName })
            .ToDictionaryAsync(x => (x.TenantId, x.Id), cancellationToken);
        var entries = new List<Entry>();
        // One entry per failing read; one per connection and pass for the listings (and the offers) that broke together.
        foreach (var group in ringing.GroupBy(x => (x.TenantId, x.ConnectionId, x.Kind)))
        {
            var connection = group.Key.ConnectionId is { } id && connections.TryGetValue((group.Key.TenantId, id), out var found) ? found : null;
            var platformCode = connection?.PlatformCode.ToUpperInvariant();
            var platformName = platformCode is null ? "Panel" : AttentionNoticePolicy.PlatformName(platformCode);
            var store = Clip(connection?.DisplayName, 160);
            var subject = store ?? platformName;
            var issues = group.OrderBy(x => x.Id).ToList();
            if (group.Key.Kind == OperationalIssueKinds.SyncFailing)
            {
                foreach (var issue in issues)
                    entries.Add(new Entry(group.Key.TenantId, issue, [issue], Title(AttentionNoticePolicy.FailingTitle, [issue]), $"{subject}: {issue.Summary}", PanelNotificationSeverities.Error, platformCode, store));
                continue;
            }
            var listing = group.Key.Kind == OperationalIssueKinds.ListingMissing;
            var message = issues.Count == 1 ? $"{subject}: {issues[0].Summary}"
                : listing ? $"{subject}: {issues.Count} varyantın ilanı {platformName}'da bulunamıyor ya da kodu reddedildi. Ayrıntı ve Eşleştirmeyi Kaldır Sorunlar'da."
                : $"{subject}: {issues.Count} teklif otomatik fiyat-stok gönderimine alınamıyor. Ayrıntı ve Sorun Yok Sorunlar'da.";
            entries.Add(new Entry(group.Key.TenantId, issues[0], issues, Title(listing ? "İlan Bulunamadı" : "Teklif Gönderilemiyor", issues), message, PanelNotificationSeverities.Warning, platformCode, store));
        }
        var written = 0;
        foreach (var tenantEntries in entries.GroupBy(x => x.TenantId))
        {
            var day = utcNow.ToOffset(TurkeyClock.Offset).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
            var dayStart = new DateTimeOffset(DateTime.ParseExact(day, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture), TurkeyClock.Offset).ToUniversalTime();
            var already = await db.PanelNotifications.AsNoTracking().CountAsync(x => x.TenantId == tenantEntries.Key && x.UserId == null && x.CreatedAt >= dayStart && x.ClientKey.StartsWith(KeyPrefix), cancellationToken);
            var room = Math.Max(0, DailyCap - already);
            foreach (var entry in tenantEntries.Take(room))
                written += await InsertAsync(db, entry, utcNow, cancellationToken);
            var overflow = tenantEntries.Skip(room).ToList();
            if (overflow.Count > 0) written += await SummariseAsync(db, tenantEntries.Key, day, overflow.Count, utcNow, cancellationToken);
        }
        // Each announced issue's open is recorded on the issue itself: no later pass (nor a retention of the bell's rows)
        // announces it again; a reopen in between raised OpenCount, so only the open announced here is recorded. Written in SQL
        // without a concurrency check: an owner's "Görüldü" saved meanwhile retries on its own (OperationalIssueService).
        foreach (var issue in silent.Concat(ringing))
            await db.OperationalIssues.Where(x => x.Id == issue.Id && x.OpenCount == issue.OpenCount && x.NotifiedOpenCount < issue.OpenCount)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.NotifiedOpenCount, issue.OpenCount), cancellationToken);
        // A problem marked "Görüldü" while this pass wrote its entry: the entry is read, as the mark reads its entries.
        var seenIds = await db.OperationalIssues.AsNoTracking().Where(x => ids.Contains(x.Id) && x.AcknowledgedAt != null).Select(x => x.Id).ToListAsync(cancellationToken);
        foreach (var id in seenIds)
        {
            var prefix = IssuePrefix(id);
            await db.PanelNotifications.Where(x => x.UserId == null && x.ReadAt == null && x.ClientKey.StartsWith(prefix))
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadAt, utcNow), cancellationToken);
        }
        return written;
    }

    private static string Title(string title, IReadOnlyList<Candidate> issues) => issues.All(x => x.Reopened) ? $"{title} (Yeniden)" : title;

    private static async Task<int> InsertAsync(AppDbContext db, Entry entry, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = ClientKey(entry.First.Id, entry.First.OpenCount);
        var message = entry.Message.Replace(" · ", ", ", StringComparison.Ordinal);
        if (message.Length > 600) message = message[..600];
        // The bell's card (shared/notifications.ts AppNotification), as the job alerts write it.
        string? payload = JsonSerializer.Serialize(new AlertCard(key, message, entry.Severity == PanelNotificationSeverities.Error ? "error" : "warning", now, false, entry.Title, "Sorunlar", ProblemsHref, "Sorunlara Git",
            entry.PlatformCode, entry.First.ConnectionId?.ToString("D"), entry.StoreName, key, true, "Otomatik"), PayloadJson);
        if (payload.Length > PanelNotificationPolicy.MaximumPayloadLength) payload = null;
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ops.panel_notifications ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
            VALUES ({Guid.CreateVersion7()}, {entry.TenantId}, NULL, {key}, {entry.Severity}, {JobFailureAlertPolicy.Category}, {entry.Title}, {message},
                {ProblemsHref}, {"Sorunlara Git"}, {entry.PlatformCode}, {entry.StoreName}, {entry.Issues.Count}, {payload}, {now}, {now}, NULL, NULL)
            ON CONFLICT ("TenantId", "ClientKey") DO NOTHING
            """, cancellationToken);
    }

    // The day's one summary past the cap ("… ve N sorun daha"): its count grows with every pass that overflows. Returns 1 when
    // the row was first written.
    private static async Task<int> SummariseAsync(AppDbContext db, Guid tenantId, string day, int more, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = SummaryKey(day);
        var existing = await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId && x.ClientKey == key).Select(x => (int?)x.Count).FirstOrDefaultAsync(cancellationToken);
        var count = (existing ?? 0) + more;
        var message = $"Bugün tek tek bildirilen {DailyCap} sorunun ardından {count} sorun daha açıldı. Ayrıntılar İşlem Takibi › Sorunlar'da.";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ops.panel_notifications AS current ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
            VALUES ({Guid.CreateVersion7()}, {tenantId}, NULL, {key}, {PanelNotificationSeverities.Warning}, {JobFailureAlertPolicy.Category}, {"Başka Sorunlar da Açıldı"}, {message},
                {ProblemsHref}, {"Sorunlara Git"}, NULL, NULL, {count}, NULL, {now}, {now}, NULL, NULL)
            ON CONFLICT ("TenantId", "ClientKey") DO UPDATE SET "Message" = EXCLUDED."Message", "Count" = EXCLUDED."Count", "UpdatedAt" = EXCLUDED."UpdatedAt", "ReadAt" = NULL
            WHERE current."UserId" IS NULL
            """, cancellationToken);
        return existing is null ? 1 : 0;
    }

    private static string? Clip(string? value, int maximum)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > maximum ? text[..maximum] : text;
    }

    private sealed record AlertCard(string Id, string Message, string Kind, DateTimeOffset CreatedAt, bool Read, string Title, string Operation, string Href, string ActionLabel,
        string? PlatformCode, string? ConnectionId, string? StoreName, string GroupKey, bool Recorded, string Source);
}
