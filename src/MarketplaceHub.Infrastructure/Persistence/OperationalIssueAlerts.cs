using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Stage 5 (plan 2 Dec 2026, reviews of 3 Dec): the bell for the problems no job alert covers: a read failing run after run
// (SYNC_FAILING), a listing the marketplace lost (LISTING_MISSING) and an offer the automatic send cannot take
// (OFFER_UNSENDABLE). A failed or review-waiting job keeps ringing through the job alerts (JobFailureAlerts: one per
// connection, job type, error code and Istanbul day, judged job by job, a block after a day, 30 a day plus a summary), so no
// job alert is lost and none rings twice. One problem kind, one writer.
//
// The bell rings once per problem and open (OpenCount grows when the problem opens again and when a new failure or a new
// state undoes an owner's "Görüldü", SeenMarks.UndoneByNewFailure). A problem marked "Görüldü" never rings, and the
// nightly re-check of a problem already announced changes nothing. Every entry lists each problem it announces as a token
// "{issue id}:{open}" (its key is the first one's), so the 24-hour quiet time, the dedupe and "Görüldü" work for each problem
// of a grouped entry. A problem that rang within the last 24 hours is announced silently (a flapping read); a tenant gets at
// most DailyCap entries an Istanbul day, the rest counted in one summary entry.
//
// What is written: the notification rows, and the issue's NotifiedOpenCount for the kinds only the issue sync and the owner
// write (reads, listings). An offer issue is never written here: the automatic send writes it in its own unit of work, and a
// change of its row (xmin) between the send's read and save would make the send retry. An offer is announced once per open
// by its token in the bell's rows, within OfferWindow of its open (the rows are kept for a week).
public static class OperationalIssueAlerts
{
    public const string KeyPrefix = JobFailureAlertPolicy.KeyPrefix + "issue:";
    public const string SummaryPrefix = JobFailureAlertPolicy.KeyPrefix + "issue-summary:";
    public const string ProblemsHref = "/jobs?sekme=sorunlar";
    public const int DailyCap = JobFailureAlertPolicy.DailyCap;
    public static readonly TimeSpan Cooldown = TimeSpan.FromHours(24);
    public static readonly TimeSpan OfferWindow = TimeSpan.FromDays(2);
    public static readonly string[] Kinds = [OperationalIssueKinds.SyncFailing, OperationalIssueKinds.ReadStalled, OperationalIssueKinds.ReconcileStalled, OperationalIssueKinds.ReconcileCapped,
        OperationalIssueKinds.ListingMissing, OperationalIssueKinds.OfferUnsendable, OperationalIssueKinds.InvoiceReadFailing,
        OperationalIssueKinds.ReconcileOpenDiff, OperationalIssueKinds.StockShortfall, OperationalIssueKinds.OrderLineUnmatched];
    private const int MaximumPerPass = 500;
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public static string Token(Guid issueId, int openCount) => $"{issueId:N}:{openCount}";

    public static string ClientKey(Guid issueId, int openCount) => $"{KeyPrefix}{Token(issueId, openCount)}";

    // Two summaries a day, as the job alerts have (JobFailureAlertPolicy.SummaryKey): the errors' one reaches the phone, the warnings' one does not.
    public static string SummaryKey(string day, bool waiting) => $"{SummaryPrefix}{day}{(waiting ? ":waiting" : "")}";

    private sealed record Candidate(Guid Id, Guid TenantId, Guid? ConnectionId, string Kind, string Summary, int OpenCount, bool Reopened)
    {
        public string Token => OperationalIssueAlerts.Token(Id, OpenCount);
    }

    private sealed record Entry(Guid TenantId, IReadOnlyList<Candidate> Issues, string Title, string Message, string Severity, string? PlatformCode, string? StoreName);

    private static IQueryable<Candidate> Candidates(IQueryable<OperationalIssue> issues) =>
        issues.Select(x => new Candidate(x.Id, x.TenantId!.Value, x.ConnectionId, x.Kind!, x.Summary, x.OpenCount, x.ReopenedAt != null));

    // Returns how many notification rows were written (summary rows included).
    public static async Task<int> RaiseAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var utcNow = now.ToUniversalTime();
        var offerSince = utcNow - OfferWindow;
        var offer = OperationalIssueKinds.OfferUnsendable;
        var waiting = db.OperationalIssues.AcrossTenants("OperationalIssue@OperationalIssueAlerts.RaiseAsync", "PlatformConnection@OperationalIssueAlerts.RaiseAsync").AsNoTracking().OfOpenTenants(db).Where(SeenMarks.IssueUnseen)
            .Where(x => x.TenantId != null && x.Kind != null && Kinds.Contains(x.Kind) && x.NotifiedOpenCount < x.OpenCount
                && (x.Kind != offer || (x.ReopenedAt ?? x.FirstSeenAt) > offerSince)
                && (x.ConnectionId == null || db.PlatformConnections.Any(connection => connection.TenantId == x.TenantId && connection.Id == x.ConnectionId && connection.Status != "DELETED")))
            .OrderBy(x => x.LastSeenAt).ThenBy(x => x.Id);
        var candidates = await Candidates(waiting.Where(x => x.Kind != offer).Take(MaximumPerPass)).ToListAsync(cancellationToken);
        // An announced offer writes no count and waits here until its two days are over, so the offers have their own limit, taken after the
        // announced ones are left out: 500 of them kept every other problem of every shop from being announced (scan 1 Jan 2027).
        var offers = await waiting.Where(x => x.Kind == offer).Select(x => new { x.Id, x.OpenCount }).ToListAsync(cancellationToken);
        if (candidates.Count == 0 && offers.Count == 0) return 0;
        // The problems the bell's rows of the last week announced, and those of the last day (the quiet time).
        var kept = utcNow - PanelNotificationPolicy.Retention;
        var rows = await db.PanelNotifications.AcrossTenants("PanelNotification@OperationalIssueAlerts.RaiseAsync").AsNoTracking()
            .Where(x => x.UserId == null && x.CreatedAt > kept && (x.ClientKey.StartsWith(KeyPrefix) || x.ClientKey.StartsWith(SummaryPrefix)))
            .Select(x => new { x.ClientKey, x.Payload, x.CreatedAt })
            .ToListAsync(cancellationToken);
        var announced = new HashSet<string>(StringComparer.Ordinal);
        var rangRecently = new HashSet<Guid>();
        foreach (var row in rows)
            foreach (var token in TokensOf(row.ClientKey, row.Payload))
            {
                announced.Add(token);
                if (row.CreatedAt > utcNow - Cooldown && Guid.TryParseExact(token.Split(':')[0], "N", out var id)) rangRecently.Add(id);
            }
        // An offer already announced for this open is left as it is (nothing is written for it).
        var newOffers = offers.Where(x => !announced.Contains(Token(x.Id, x.OpenCount))).Take(MaximumPerPass).Select(x => x.Id).ToArray();
        if (newOffers.Length > 0) candidates.AddRange(await Candidates(waiting.Where(x => newOffers.Contains(x.Id))).ToListAsync(cancellationToken));
        if (candidates.Count == 0) return 0;
        var silent = candidates.Where(x => rangRecently.Contains(x.Id)).ToList();
        var ringing = candidates.Where(x => !rangRecently.Contains(x.Id)).ToList();
        var connectionIds = ringing.Where(x => x.ConnectionId is not null).Select(x => x.ConnectionId!.Value).Distinct().ToArray();
        var connections = connectionIds.Length == 0 ? [] : await db.PlatformConnections.AcrossTenants("PlatformConnection@OperationalIssueAlerts.RaiseAsync").AsNoTracking()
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
            var issues = group.OrderBy(x => x.Id).ToList();
            if (group.Key.Kind == OperationalIssueKinds.SyncFailing)
            {
                foreach (var issue in issues)
                    entries.Add(new Entry(group.Key.TenantId, [issue], Title(AttentionNoticePolicy.FailingTitle, [issue]), NoticeTurkish.Capitalize(issue.Summary), PanelNotificationSeverities.Error, platformCode, store));
                continue;
            }
            // A stalled new-order read (OPS-010): one entry per connection, rung when it opens.
            if (group.Key.Kind == OperationalIssueKinds.ReadStalled)
            {
                foreach (var issue in issues)
                    entries.Add(new Entry(group.Key.TenantId, [issue], Title("Sipariş Okuması Durdu", [issue]), NoticeTurkish.Capitalize(issue.Summary), PanelNotificationSeverities.Error, platformCode, store));
                continue;
            }
            // A stock and price check that stopped coming: one entry per connection (a paused run rang through its own notice).
            if (group.Key.Kind == OperationalIssueKinds.ReconcileStalled)
            {
                foreach (var issue in issues)
                    entries.Add(new Entry(group.Key.TenantId, [issue], Title("Stok ve Fiyat Kontrolü Durdu", [issue]), NoticeTurkish.Capitalize(issue.Summary), PanelNotificationSeverities.Warning, platformCode, store));
                continue;
            }
            // An hourly check stopped at its difference cap: an error, so that it reaches the phone too (PushKinds.Qualifies).
            if (group.Key.Kind == OperationalIssueKinds.ReconcileCapped)
            {
                foreach (var issue in issues)
                    entries.Add(new Entry(group.Key.TenantId, [issue], Title("Saatlik Kontrol Fark Sınırında Durdu", [issue]), NoticeTurkish.Capitalize(issue.Summary), PanelNotificationSeverities.Error, platformCode, store));
                continue;
            }
            // The order invoice check's unreadable orders: one record per connection, rung when it opens and when an order
            // joins the set (the check counts a new failure as an open).
            if (group.Key.Kind == OperationalIssueKinds.InvoiceReadFailing)
            {
                foreach (var issue in issues)
                    entries.Add(new Entry(group.Key.TenantId, [issue], Title("Fatura Durumu Okunamıyor", [issue]), NoticeTurkish.Capitalize(issue.Summary), PanelNotificationSeverities.Warning, platformCode, store));
                continue;
            }
            // The nightly stock and price check's lines that did not close: one record per connection, rung when it opens and
            // when its count grows (the run counts that as an open).
            if (group.Key.Kind == OperationalIssueKinds.ReconcileOpenDiff)
            {
                foreach (var issue in issues)
                    entries.Add(new Entry(group.Key.TenantId, [issue], Title("Gece Kontrolünde Kapanmayan Fark", [issue]), NoticeTurkish.Capitalize(issue.Summary), PanelNotificationSeverities.Warning, platformCode, store));
                continue;
            }
            // A model whose stock could not give an order (owner, 25 Dec 2026): one entry per model, its own sentence and nothing else.
            if (group.Key.Kind == OperationalIssueKinds.StockShortfall)
            {
                foreach (var issue in issues)
                    entries.Add(new Entry(group.Key.TenantId, [issue], Title("Stoktan Düşülemedi", [issue]), issue.Summary, PanelNotificationSeverities.Warning, platformCode, store));
                continue;
            }
            // Sales whose code no panel variant answers: one entry per connection and pass (a first import may bring many codes at once).
            if (group.Key.Kind == OperationalIssueKinds.OrderLineUnmatched)
            {
                var text = issues.Count == 1 ? NoticeTurkish.Capitalize(issues[0].Summary)
                    : $"{platformName} siparişlerindeki {issues.Count} ürün kodu paneldeki tek bir varyanta eşlenemedi; bu satışlar stoktan düşülmedi. Ayrıntı Sorunlar'da.";
                entries.Add(new Entry(group.Key.TenantId, issues, Title("Satış Stoktan Düşülmedi", issues), text, PanelNotificationSeverities.Warning, platformCode, store));
                continue;
            }
            var listing = group.Key.Kind == OperationalIssueKinds.ListingMissing;
            var message = issues.Count == 1 ? NoticeTurkish.Capitalize(issues[0].Summary)
                : listing ? $"{issues.Count} varyantın ilanı {NoticeTurkish.Locative(platformName)} bulunamıyor ya da kodu reddedildi; ayrıntı ve Eşleştirmeyi Kaldır Sorunlar'da."
                : $"{issues.Count} teklif otomatik fiyat-stok gönderimine alınamıyor; ayrıntı ve Sorun Yok Sorunlar'da.";
            entries.Add(new Entry(group.Key.TenantId, issues, Title(listing ? "İlan Bulunamadı" : "Teklif Gönderilemiyor", issues), message, PanelNotificationSeverities.Warning, platformCode, store));
        }
        var written = 0;
        var day = utcNow.ToOffset(TurkeyClock.Offset).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        var dayStart = DayStart(day);
        foreach (var tenantEntries in entries.GroupBy(x => x.TenantId))
        {
            using var part = db.ServeTenant(tenantEntries.Key);
            var already = await db.PanelNotifications.AsNoTracking().CountAsync(x => x.TenantId == tenantEntries.Key && x.UserId == null && x.CreatedAt >= dayStart && x.ClientKey.StartsWith(KeyPrefix), cancellationToken);
            var room = Math.Max(0, DailyCap - already);
            foreach (var entry in tenantEntries.Take(room))
                written += await InsertAsync(db, entry, utcNow, cancellationToken);
            foreach (var overflow in tenantEntries.Skip(room).GroupBy(entry => entry.Severity != PanelNotificationSeverities.Error))
                written += await SummariseAsync(db, tenantEntries.Key, day, overflow.Key, [.. overflow], utcNow, cancellationToken);
        }
        // Each announced read's or listing's open is recorded on the issue itself: no later pass (nor a retention of the bell's
        // rows) announces it again. Written in SQL without a concurrency check: an owner's "Görüldü" saved meanwhile retries on
        // its own (OperationalIssueService). Offers are not written (see above).
        foreach (var issue in silent.Concat(ringing).Where(x => x.Kind != offer))
        {
            using var part = db.ServeTenant(issue.TenantId);
            await db.OperationalIssues.Where(x => x.Id == issue.Id && x.OpenCount == issue.OpenCount && x.NotifiedOpenCount < issue.OpenCount)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.NotifiedOpenCount, issue.OpenCount), cancellationToken);
        }
        // A problem marked "Görüldü" while this pass wrote its entry: the entry is read, as the mark reads its entries.
        var ids = candidates.Select(x => x.Id).ToArray();
        var acknowledged = await db.OperationalIssues.AcrossTenants("OperationalIssue@OperationalIssueAlerts.RaiseAsync").AsNoTracking()
            .Where(x => ids.Contains(x.Id) && x.AcknowledgedAt != null).Select(x => new { x.Id, x.TenantId }).ToListAsync(cancellationToken);
        foreach (var seen in acknowledged.GroupBy(x => x.TenantId!.Value))
            await ReadForAsync(db, seen.Key, seen.Select(x => x.Id).ToList(), utcNow, cancellationToken);
        return written;
    }

    // The bell entries of these problems are read (the owner saw, closed, marked "Sorun Yok" or unlinked them): every entry
    // that names one of them, and a day's summary once no problem entry of that day is unread.
    public static async Task ReadForAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> issueIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var part = db.ServeTenant(tenantId);
        if (issueIds.Count == 0) return;
        var utcNow = now.ToUniversalTime();
        var unread = await db.PanelNotifications
            .Where(x => x.TenantId == tenantId && x.UserId == null && x.ReadAt == null && x.ClientKey.StartsWith(KeyPrefix))
            .ToListAsync(cancellationToken);
        var names = issueIds.Select(id => id.ToString("N")).ToHashSet(StringComparer.Ordinal);
        foreach (var row in unread.Where(row => TokensOf(row.ClientKey, row.Payload).Any(token => names.Contains(token.Split(':')[0]))))
            row.ReadAt = utcNow;
        var summaries = await db.PanelNotifications.Where(x => x.TenantId == tenantId && x.UserId == null && x.ReadAt == null && x.ClientKey.StartsWith(SummaryPrefix)).ToListAsync(cancellationToken);
        foreach (var summary in summaries)
        {
            var start = DayStart(summary.ClientKey[SummaryPrefix.Length..].Split(':')[0]);
            if (!unread.Any(row => row.ReadAt == null && row.CreatedAt >= start && row.CreatedAt < start.AddDays(1))) summary.ReadAt = utcNow;
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    // The tokens an entry names: its payload's list, its key's own token for a row without one.
    private static IEnumerable<string> TokensOf(string clientKey, string? payload)
    {
        var own = clientKey.StartsWith(KeyPrefix, StringComparison.Ordinal) ? clientKey[KeyPrefix.Length..] : null;
        if (own is not null) yield return own;
        if (string.IsNullOrEmpty(payload)) yield break;
        List<string> listed = [];
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("issues", out var issues) && issues.ValueKind == JsonValueKind.Array)
                foreach (var item in issues.EnumerateArray()) if (item.GetString() is { } token && token != own) listed.Add(token);
        }
        catch (JsonException) { }
        foreach (var token in listed) yield return token;
    }

    private static DateTimeOffset DayStart(string day) =>
        DateTime.TryParseExact(day, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date)
            ? new DateTimeOffset(date, TurkeyClock.Offset).ToUniversalTime()
            : DateTimeOffset.MaxValue;

    private static string Title(string title, IReadOnlyList<Candidate> issues) => issues.All(x => x.Reopened) ? $"{title} (Yeniden)" : title;

    private static async Task<int> InsertAsync(AppDbContext db, Entry entry, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = KeyPrefix + entry.Issues[0].Token;
        var message = entry.Message.Replace(" · ", ", ", StringComparison.Ordinal);
        if (message.Length > 600) message = message[..600];
        // The bell's card (shared/notifications.ts AppNotification), as the job alerts write it, with every problem it names. Kept whole: the list
        // is this pass's memory, and one dropped for its length had the same offers ring again at every pass.
        var payload = JsonSerializer.Serialize(new AlertCard(key, message, entry.Severity == PanelNotificationSeverities.Error ? "error" : "warning", now, false, entry.Title, "Sorunlar", ProblemsHref, "Sorunlara Git",
            entry.PlatformCode, entry.Issues[0].ConnectionId?.ToString("D"), entry.StoreName, key, true, "Otomatik", [.. entry.Issues.Select(x => x.Token)]), PayloadJson);
        return await ServerNotices.WriteAsync(db, new ServerNotices.Notice(entry.TenantId, key, entry.Severity, JobFailureAlertPolicy.Category, entry.Title, message,
            ProblemsHref, "Sorunlara Git", entry.PlatformCode, entry.StoreName, entry.Issues.Count, payload, now, WholePayload: true), ServerNotices.Repeat.Keep, cancellationToken);
    }

    // One of the day's two summaries past the cap ("… ve N sorun daha"). It lists the problems it counts as tokens, so a pass that meets
    // the same problems again counts none twice (an offer is never written, its token is its record). Returns 1 when the row
    // was first written.
    private static async Task<int> SummariseAsync(AppDbContext db, Guid tenantId, string day, bool waiting, IReadOnlyList<Entry> overflow, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = SummaryKey(day, waiting);
        var existing = await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId && x.ClientKey == key).Select(x => new { x.Payload }).FirstOrDefaultAsync(cancellationToken);
        var tokens = (existing is null ? [] : TokensOf(key, existing.Payload)).ToHashSet(StringComparer.Ordinal);
        var before = tokens.Count;
        foreach (var token in overflow.SelectMany(entry => entry.Issues).Select(issue => issue.Token)) if (tokens.Count < JobFailureAlertPolicy.SummaryKeyLimit) tokens.Add(token);
        if (existing is not null && tokens.Count == before) return 0;
        var count = tokens.Count;
        var payload = JsonSerializer.Serialize(new { operation = "Sorunlar", issues = tokens.Order(StringComparer.Ordinal).ToArray() }, PayloadJson);
        var message = $"Bugün tek tek bildirilen {DailyCap} sorunun ardından {count} {(waiting ? "sorun daha açıldı" : "okuma ya da kontrol daha durdu")}; ayrıntılar İşlem Takibi › Sorunlar'da.";
        // The grown summary is unread again, for every person too (their own marks, B14B-I04 review).
        await ServerNotices.WriteAsync(db, new ServerNotices.Notice(tenantId, key, waiting ? PanelNotificationSeverities.Warning : PanelNotificationSeverities.Error, JobFailureAlertPolicy.Category,
            waiting ? "Başka Sorunlar da Açıldı" : "Başka Okuma ve Kontroller de Durdu", message,
            ProblemsHref, "Sorunlara Git", Count: count, Payload: payload, At: now, WholePayload: true), ServerNotices.Repeat.GrowUnread, cancellationToken);
        return existing is null ? 1 : 0;
    }

    private static string? Clip(string? value, int maximum)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > maximum ? text[..maximum] : text;
    }

    private sealed record AlertCard(string Id, string Message, string Kind, DateTimeOffset CreatedAt, bool Read, string Title, string Operation, string Href, string ActionLabel,
        string? PlatformCode, string? ConnectionId, string? StoreName, string GroupKey, bool Recorded, string Source, string[] Issues);
}
