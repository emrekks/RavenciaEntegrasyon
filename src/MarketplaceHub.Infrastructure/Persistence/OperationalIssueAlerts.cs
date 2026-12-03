using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Stage 5 (plan 2 Dec 2026): the bell rings for a problem only when it opens or opens again, once per problem and open
// (key: the issue's id and its OpenCount). A problem marked "Görüldü" never rings, and the nightly re-check of a problem
// already announced changes nothing (its OpenCount stays). It is the one channel for problems: the job alerts
// (JobFailureAlerts) and the failing-read notice of the notification center no longer raise them.
//
// The rows go to the bell's shared list under the job alerts' prefix (job-alert:issue:…), so the bell, its list and
// "Görüldü" handling read them as they read every job alert. Written by the worker right after the issue sync; it writes
// the notification row and the issue's NotifiedOpenCount, nothing else.
public static class OperationalIssueAlerts
{
    public const string KeyPrefix = JobFailureAlertPolicy.KeyPrefix + "issue:";
    public const string ProblemsHref = "/jobs?sekme=sorunlar";
    private const int MaximumPerPass = 500;
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public static string ClientKey(Guid issueId, int openCount) => $"{KeyPrefix}{issueId:N}:{openCount}";

    // The issue's own notices (every open of it), read when the owner marks it "Görüldü".
    public static string IssuePrefix(Guid issueId) => $"{KeyPrefix}{issueId:N}:";

    private sealed record Candidate(Guid Id, Guid TenantId, Guid? ConnectionId, string Kind, string? Subject, string Summary, int OpenCount, bool Reopened, Guid? LastJobId);

    private sealed record LastJob(Guid Id, string JobType, JobStatus Status, string? LastErrorCode, string? LastErrorSummary, DateTimeOffset? CompletedAt, DateTimeOffset CreatedAt, string JobDedupKey, string PayloadJson);

    // Returns how many notifications were written.
    public static async Task<int> RaiseAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var utcNow = now.ToUniversalTime();
        var kinds = OperationalProblems.Kinds;
        var candidates = await db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId != null && x.Kind != null && kinds.Contains(x.Kind) && x.Status != IssueStatus.Resolved && x.AcknowledgedAt == null && x.NotifiedOpenCount < x.OpenCount
                && (x.ConnectionId == null || db.PlatformConnections.Any(connection => connection.TenantId == x.TenantId && connection.Id == x.ConnectionId && connection.Status != "DELETED")))
            .OrderBy(x => x.LastSeenAt).ThenBy(x => x.Id)
            .Take(MaximumPerPass)
            .Select(x => new Candidate(x.Id, x.TenantId!.Value, x.ConnectionId, x.Kind!, x.Subject, x.Summary, x.OpenCount, x.ReopenedAt != null, x.LastJobId))
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0) return 0;
        var jobIds = candidates.Where(x => x.LastJobId is not null).Select(x => x.LastJobId!.Value).Distinct().ToArray();
        var jobs = jobIds.Length == 0 ? [] : await db.IntegrationJobs.AsNoTracking()
            .Where(x => jobIds.Contains(x.Id))
            .Select(x => new LastJob(x.Id, x.JobType, x.Status, x.LastErrorCode, x.LastErrorSummary, x.CompletedAt, x.CreatedAt, x.JobDedupKey, x.PayloadJson))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var connectionIds = candidates.Where(x => x.ConnectionId is not null).Select(x => x.ConnectionId!.Value).Distinct().ToArray();
        var connections = connectionIds.Length == 0 ? [] : await db.PlatformConnections.AsNoTracking()
            .Where(x => connectionIds.Contains(x.Id))
            .Select(x => new { x.Id, x.TenantId, x.PlatformCode, x.DisplayName })
            .ToDictionaryAsync(x => (x.TenantId, x.Id), cancellationToken);
        var written = 0;
        var announced = new List<Candidate>();
        foreach (var issue in candidates.Where(x => x.Kind != OperationalIssueKinds.ListingMissing))
        {
            var job = issue.LastJobId is { } jobId ? jobs.GetValueOrDefault(jobId) : null;
            switch (await DecideAsync(db, issue, job, utcNow, cancellationToken))
            {
                case Decision.Wait: continue;
                case Decision.Silent: announced.Add(issue); continue;
            }
            var connection = issue.ConnectionId is { } id && connections.TryGetValue((issue.TenantId, id), out var found) ? found : null;
            var platformCode = connection?.PlatformCode.ToUpperInvariant();
            var platformName = platformCode is null ? "Panel" : AttentionNoticePolicy.PlatformName(platformCode);
            var store = Clip(connection?.DisplayName, 160);
            string title, message, href, actionLabel, severity;
            if (issue.Kind == OperationalIssueKinds.SyncFailing)
            {
                title = AttentionNoticePolicy.FailingTitle;
                message = $"{store ?? platformName}: {issue.Summary}";
                href = ProblemsHref;
                actionLabel = "Sorunlara Git";
                severity = PanelNotificationSeverities.Error;
            }
            else
            {
                var kind = job?.Status == JobStatus.ManualReview || issue.Kind == OperationalIssueKinds.JobPartial ? JobFailureAlertPolicy.Kind.ManualReview
                    : job?.Status == JobStatus.Blocked ? JobFailureAlertPolicy.Kind.Blocked : JobFailureAlertPolicy.Kind.Dead;
                title = JobFailureAlertPolicy.Title(kind);
                message = JobFailureAlertPolicy.Message(kind, store, platformName, job?.JobType ?? issue.Subject ?? "", OperationalProblemText.JobReason(issue.Kind, job?.LastErrorCode, job?.LastErrorSummary), job?.JobDedupKey);
                href = issue.LastJobId is { } last ? JobFailureAlertPolicy.Href(last) : ProblemsHref;
                actionLabel = issue.LastJobId is null ? "Sorunlara Git" : JobFailureAlertPolicy.ActionLabel;
                severity = JobFailureAlertPolicy.Severity(kind);
            }
            if (issue.Reopened) title = $"{title} (Yeniden)";
            written += await InsertAsync(db, issue, title, message, href, actionLabel, severity, platformCode, store, job?.LastErrorCode, utcNow, cancellationToken);
            announced.Add(issue);
        }
        // Missing listings: one bell entry per connection and pass for the variants that broke together; every issue it
        // names is announced once (its own NotifiedOpenCount), the entry's key is its first issue's.
        foreach (var group in candidates.Where(x => x.Kind == OperationalIssueKinds.ListingMissing).GroupBy(x => (x.TenantId, x.ConnectionId)))
        {
            var first = group.OrderBy(x => x.Id).First();
            var connection = group.Key.ConnectionId is { } id && connections.TryGetValue((group.Key.TenantId, id), out var found) ? found : null;
            var platformCode = connection?.PlatformCode.ToUpperInvariant();
            var platformName = platformCode is null ? "Pazaryeri" : AttentionNoticePolicy.PlatformName(platformCode);
            var store = Clip(connection?.DisplayName, 160);
            var count = group.Count();
            var message = count == 1
                ? $"{store ?? platformName}: {first.Summary}"
                : $"{store ?? platformName}: {count} varyantın ilanı {platformName}'da bulunamıyor ya da kodu reddedildi. Ayrıntı ve Eşleştirmeyi Kaldır Sorunlar'da.";
            var title = group.All(x => x.Reopened) ? "İlan Bulunamadı (Yeniden)" : "İlan Bulunamadı";
            written += await InsertAsync(db, first, title, message, ProblemsHref, "Sorunlara Git", PanelNotificationSeverities.Warning, platformCode, store, null, utcNow, cancellationToken);
            announced.AddRange(group);
        }
        // Each announced issue's open is recorded on the issue itself: no later pass (or a retention of the bell's rows)
        // announces it again. A reopen in between raised OpenCount, so only the open announced here is recorded.
        foreach (var issue in announced)
            await db.OperationalIssues.Where(x => x.Id == issue.Id && x.OpenCount == issue.OpenCount && x.NotifiedOpenCount < issue.OpenCount)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.NotifiedOpenCount, issue.OpenCount), cancellationToken);
        return written;
    }

    private enum Decision { Ring, Silent, Wait }

    // A job kind keeps the job alerts' rules: a block rings only after a day (it often clears by itself), a stop with its
    // own notice (a brand list refused for shrinking) and an invoice job whose invoice already has an open invoice notice
    // never ring (that notice names the order and the reason).
    private static async Task<Decision> DecideAsync(AppDbContext db, Candidate issue, LastJob? job, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (issue.Kind is not (OperationalIssueKinds.JobFailed or OperationalIssueKinds.JobPartial) || job is null) return Decision.Ring;
        if (job.Status == JobStatus.Blocked && (job.CompletedAt ?? job.CreatedAt) > now - JobFailureAlertPolicy.BlockedFor) return Decision.Wait;
        if (job.LastErrorCode is { } code && JobFailureAlertPolicy.OwnNoticeCodes.Contains(code, StringComparer.Ordinal)) return Decision.Silent;
        string[] invoiceJobTypes = [InvoicingJobTypes.InvoiceSubmit, InvoicingJobTypes.InvoiceReconcile, InvoicingJobTypes.InvoiceDocumentFetch, InvoicingJobTypes.MarketplaceDelivery];
        if (!invoiceJobTypes.Contains(job.JobType, StringComparer.Ordinal) || InvoiceIdOf(job.PayloadJson) is not { } invoiceId) return Decision.Ring;
        var prefix = $"{InvoiceProblemNoticePolicy.KeyPrefix}{invoiceId:N}:";
        var severities = InvoiceProblemNoticePolicy.OpenSeverities.ToArray();
        var covered = await db.PanelNotifications.AsNoTracking().AnyAsync(x => x.TenantId == issue.TenantId && x.UserId == null && severities.Contains(x.Severity)
            && x.CreatedAt >= job.CreatedAt && x.ClientKey.StartsWith(prefix), cancellationToken);
        return covered ? Decision.Silent : Decision.Ring;
    }

    private static Guid? InvoiceIdOf(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("invoiceId", out var value)
                && value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id) ? id : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<int> InsertAsync(AppDbContext db, Candidate issue, string title, string message, string href, string actionLabel, string severity, string? platformCode,
        string? storeName, string? code, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = ClientKey(issue.Id, issue.OpenCount);
        message = message.Replace(" · ", ", ", StringComparison.Ordinal);
        if (message.Length > 600) message = message[..600];
        // The bell's card (shared/notifications.ts AppNotification), as the job alerts write it.
        string? payload = JsonSerializer.Serialize(new AlertCard(key, message, severity == PanelNotificationSeverities.Error ? "error" : "warning", now, false, title, "Sorunlar", href, actionLabel,
            platformCode, issue.ConnectionId?.ToString("D"), storeName, key, true, "Otomatik", code), PayloadJson);
        if (payload.Length > PanelNotificationPolicy.MaximumPayloadLength) payload = null;
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ops.panel_notifications ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
            VALUES ({Guid.CreateVersion7()}, {issue.TenantId}, NULL, {key}, {severity}, {JobFailureAlertPolicy.Category}, {title}, {message},
                {href}, {actionLabel}, {platformCode}, {storeName}, 1, {payload}, {now}, {now}, NULL, NULL)
            ON CONFLICT ("TenantId", "ClientKey") DO NOTHING
            """, cancellationToken);
    }

    private static string? Clip(string? value, int maximum)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > maximum ? text[..maximum] : text;
    }

    private sealed record AlertCard(string Id, string Message, string Kind, DateTimeOffset CreatedAt, bool Read, string Title, string Operation, string Href, string ActionLabel,
        string? PlatformCode, string? ConnectionId, string? StoreName, string GroupKey, bool Recorded, string Source, string? Code);
}
