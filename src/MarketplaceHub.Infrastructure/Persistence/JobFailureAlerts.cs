using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The bell's job alerts (JobFailureAlertPolicy), written by the worker's alert pass (Worker:JobFailureAlerts:*) into the
// notification center's shared rows, the same way NewOrderNotice writes "Yeni Sipariş". It looks at the jobs that ended
// DEAD or went to MANUAL_REVIEW within the lookback, and at the jobs whose BLOCKED state passed a day within the lookback,
// so every stopped job is looked at in a few passes and then never again. A key already written (same connection, job
// type, error code and day, and the invoice for a submission or a status read) is left as it is: one bell entry a day, whether the owner read or removed it. It writes the
// notification row alone; no job, order or marketplace state is touched.
public static class JobFailureAlerts
{
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private const int MaximumJobsPerPass = 500;

    // Returns how many new notifications were written.
    public static async Task<int> RaiseAsync(AppDbContext db, DateTimeOffset now, TimeSpan lookback, CancellationToken cancellationToken)
    {
        var utcNow = now.ToUniversalTime();
        var since = utcNow - lookback;
        var blockedBefore = utcNow - JobFailureAlertPolicy.BlockedFor;
        var blockedSince = blockedBefore - lookback;
        var blockedFor = JobFailureAlertPolicy.BlockedFor;
        // A stop that raises its own notice (a brand list refused for shrinking) is not alerted a second time.
        // A bulk return decision's job (RETURN_BULK_ACTION) is told by its run's one end notice (BackgroundRuns.TryCompleteAsync), never here.
        // The check of an unclear action that no read could settle rings through the action's own notice (ExternalEffectUnresolvedNotice), or, for
        // a decision of a bulk run, through the run's.
        var ownNotice = JobFailureAlertPolicy.OwnNoticeCodes.ToArray();
        // A stopped invoice job whose invoice has an OPEN bell notice raised since the job was created (InvoiceProblemNoticePolicy,
        // "invoice-problem:") is not alerted a second time: that notice names the order and the reason. A closed or older
        // notice covers nothing: the job is alerted as any other.
        var openSeverities = InvoiceProblemNoticePolicy.OpenSeverities.ToArray();
        // WA-2 (scan 2 Dec 2026): which stopped jobs are a problem is the counters' own rule (OpenJobFailures: not a block of
        // the owner's settings or replaced by a newer job, not marked as seen, not recovered from by a later success of the
        // same target), read from that query, not copied here: the bell and the Sorun / Tamamlanamayan / Karar Bekleyen
        // counts cannot drift apart again. Only the jobs of this pass's windows are read.
        var open = await OpenJobFailures.QueryAllTenants(db).OfOpenTenants(db)
            .Where(x => (x.Status != JobStatus.Blocked && x.CompletedAt > since)
                || (x.Status == JobStatus.Blocked && x.CompletedAt <= blockedBefore && x.CompletedAt > blockedSince))
            .Select(x => x.Id)
            .ToArrayAsync(cancellationToken);
        if (open.Length == 0) return 0;
        string[] invoiceJobTypes = [InvoicingJobTypes.InvoiceSubmit, InvoicingJobTypes.InvoiceReconcile, InvoicingJobTypes.InvoiceDocumentFetch, InvoicingJobTypes.MarketplaceDelivery];
        // Review of 27 Nov 2026 (O2): the filters and the one-per-key reduction run in the database, newest first, before the
        // limit; a bulk run of superseded or pre-send-blocked jobs can no longer fill the pass and hide a new failure. The invoices'
        // rows, one each, come after the others for the same reason.
        // One row per tenant, connection, job type, error code and Istanbul day of the alert (the key), the latest job naming it; a
        // submission or a status read of an invoice: one row per invoice too (JobFailureAlertPolicy.PerInvoiceJobTypes).
        var perInvoice = JobFailureAlertPolicy.PerInvoiceJobTypes.ToArray();
        var stopped = await db.Database.SqlQuery<StoppedRow>($"""
            SELECT * FROM (
                SELECT DISTINCT ON (job."TenantId", job."ConnectionId", job."JobType", coalesce(job."LastErrorCode", ''), raised.day, invoice.id)
                       job."Id", job."TenantId", job."ConnectionId", job."JobType", job."Status", job."LastErrorCode", job."LastErrorSummary", job."CompletedAt", job."JobDedupKey", invoice.id AS "InvoiceId",
                       (invoice.id IS NOT NULL AND EXISTS (SELECT 1 FROM ops.panel_notifications n WHERE n."TenantId" = job."TenantId" AND n."UserId" IS NULL AND n."CreatedAt" >= job."CreatedAt"
                           AND starts_with(n."ClientKey", {InvoiceProblemNoticePolicy.KeyPrefix} || replace(invoice.id, '-', '') || ':'))) AS "Announced"
                FROM integration.jobs job
                CROSS JOIN LATERAL (SELECT ((CASE WHEN job."Status" = 'BLOCKED' THEN job."CompletedAt" + {blockedFor} ELSE job."CompletedAt" END)
                    AT TIME ZONE 'Europe/Istanbul')::date AS day) raised
                CROSS JOIN LATERAL (SELECT CASE WHEN job."JobType" = ANY({perInvoice}) THEN job."PayloadJson"::jsonb ->> 'invoiceId' END AS id) invoice
                WHERE job."Id" = ANY({open}) AND job."JobType" <> {MarketplaceJobTypes.ReturnBulkAction}
                  AND (job."LastErrorCode" IS NULL OR NOT (job."LastErrorCode" = ANY({ownNotice})))
                  AND NOT (job."JobType" = {MarketplaceJobTypes.ExternalEffectReconcile} AND coalesce(job."LastErrorCode", '') = {ReturnPendingStockPolicy.UnresolvedCode})
                  AND NOT (job."JobType" = ANY({invoiceJobTypes}) AND EXISTS (SELECT 1 FROM ops.panel_notifications n
                      WHERE n."TenantId" = job."TenantId" AND n."UserId" IS NULL
                        AND n."Severity" = ANY({openSeverities}) AND n."CreatedAt" >= job."CreatedAt"
                        AND starts_with(n."ClientKey", {InvoiceProblemNoticePolicy.KeyPrefix} || replace(job."PayloadJson"::jsonb ->> 'invoiceId', '-', '') || ':')))
                ORDER BY job."TenantId", job."ConnectionId", job."JobType", coalesce(job."LastErrorCode", ''), raised.day, invoice.id, job."CompletedAt" DESC, job."Id" DESC) latest
            ORDER BY "InvoiceId" IS NOT NULL, "CompletedAt" DESC
            LIMIT {MaximumJobsPerPass}
            """).ToListAsync(cancellationToken);
        // An invoice job in review whose invoice has its answer by now asks nothing more (JobFailureAlertPolicy.ReviewStands): no alert. One
        // that rang before stays until the owner marks it, as every review does (OpenJobFailures); the job itself is not touched.
        var reviewed = stopped.Where(job => job.Status == "MANUAL_REVIEW" && InvoiceOf(job) is not null).ToList();
        var (reviewTenants, reviewInvoices) = (reviewed.Select(job => job.TenantId).Distinct().ToArray(), reviewed.Select(job => InvoiceOf(job)!.Value).Distinct().ToArray());
        var ofReviews = reviewed.Count == 0 ? [] : await db.Invoices.AcrossTenants("Invoice@JobFailureAlerts.RaiseAsync").AsNoTracking().Where(x => reviewTenants.Contains(x.TenantId) && reviewInvoices.Contains(x.Id))
            .Select(x => new
            {
                x.TenantId,
                x.Id,
                x.Status,
                x.LastErrorCode,
                x.ExternalReference,
                x.DeliveryRetryAttempts,
                x.DeliveryRetryNextAt,
                MayHaveIssued = db.InvoiceSubmissionAttempts.Where(InvoiceBillingRules.MayHaveIssued).Any(attempt => attempt.TenantId == x.TenantId && attempt.InvoiceId == x.Id)
            }).ToDictionaryAsync(x => (x.TenantId, x.Id), cancellationToken);
        var settled = reviewed.Where(job => ofReviews.TryGetValue((job.TenantId, InvoiceOf(job)!.Value), out var x) && !JobFailureAlertPolicy.ReviewStands(job.JobType, job.LastErrorCode, x.Status,
            job.Announced ? null : InvoiceProblemNotices.StateOf(x.Status, x.LastErrorCode, x.ExternalReference, x.DeliveryRetryAttempts, x.DeliveryRetryNextAt, x.MayHaveIssued))).ToHashSet();
        var candidates = stopped.Where(job => !settled.Contains(job))
            .Select(job =>
            {
                var kind = job.Status == "DEAD" ? JobFailureAlertPolicy.Kind.Dead : job.Status == "MANUAL_REVIEW" ? JobFailureAlertPolicy.Kind.ManualReview : JobFailureAlertPolicy.Kind.Blocked;
                var raisedAt = kind == JobFailureAlertPolicy.Kind.Blocked ? job.CompletedAt + blockedFor : job.CompletedAt;
                return (Job: job, Kind: kind, Key: JobFailureAlertPolicy.ClientKey(job.ConnectionId, job.JobType, job.LastErrorCode, raisedAt, InvoiceOf(job)));
            })
            .GroupBy(item => (item.Job.TenantId, item.Key))
            .Select(group => group.First())
            .ToList();
        if (candidates.Count == 0) return 0;

        var tenantIds = candidates.Select(item => item.Job.TenantId).Distinct().ToArray();
        var keys = candidates.Select(item => item.Key).Distinct().ToArray();
        var written = (await db.PanelNotifications.AcrossTenants("PanelNotification@JobFailureAlerts.RaiseAsync").AsNoTracking()
                .Where(x => tenantIds.Contains(x.TenantId) && keys.Contains(x.ClientKey))
                .Select(x => new { x.TenantId, x.ClientKey })
                .ToListAsync(cancellationToken))
            .Select(x => (x.TenantId, x.ClientKey)).ToHashSet();
        var fresh = candidates.Where(item => !written.Contains((item.Job.TenantId, item.Key))).ToList();
        if (fresh.Count == 0) return 0;

        var connectionIds = fresh.Where(item => item.Job.ConnectionId is not null).Select(item => item.Job.ConnectionId!.Value).Distinct().ToArray();
        var connections = await Connections(db, tenantIds, connectionIds)
            .Select(x => new { x.Id, x.TenantId, x.PlatformCode, x.DisplayName })
            .ToDictionaryAsync(x => (x.TenantId, x.Id), cancellationToken);
        var added = 0;
        // D1 of the review: at most DailyCap alerts per tenant and Istanbul day; the rest of the day's are counted in one summary. The
        // invoices' alerts are counted apart, against InvoiceDailyCap and into a summary of invoices (review of 17 Dec 2026).
        var toWrite = new List<(StoppedRow Job, JobFailureAlertPolicy.Kind Kind, string Key)>();
        foreach (var group in fresh.GroupBy(item => (item.Job.TenantId, Day: JobFailureAlertPolicy.DayOf(item.Key), Invoices: JobFailureAlertPolicy.IsInvoiceKey(item.Key))))
        {
            using var part = db.ServeTenant(group.Key.TenantId);
            var (tenantId, day, invoices) = group.Key;
            var dayPrefix = $"{CatalogText.EscapeLike(JobFailureAlertPolicy.KeyPrefix + day)}:%";
            var invoicePrefix = $"{CatalogText.EscapeLike($"{JobFailureAlertPolicy.KeyPrefix}{day}:{JobFailureAlertPolicy.InvoiceKeyPart}")}%";
            var already = await db.PanelNotifications.AsNoTracking()
                .CountAsync(x => x.TenantId == tenantId && x.UserId == null && EF.Functions.Like(x.ClientKey, dayPrefix, "\\") && EF.Functions.Like(x.ClientKey, invoicePrefix, "\\") == invoices
                    && !x.ClientKey.EndsWith(JobFailureAlertPolicy.SummarySuffix), cancellationToken);
            var room = Math.Max(0, (invoices ? JobFailureAlertPolicy.InvoiceDailyCap : JobFailureAlertPolicy.DailyCap) - already);
            toWrite.AddRange(group.Take(room));
            // An invoice counts once in its summary, whichever of its jobs stopped; one with a stopped job counts among the stopped.
            var overflow = group.Skip(room).GroupBy(item => invoices ? item.Job.InvoiceId! : item.Key, StringComparer.Ordinal)
                .ToLookup(item => !item.Any(x => JobFailureAlertPolicy.Severity(x.Kind) == PanelNotificationSeverities.Error), item => item.Key);
            foreach (var waiting in overflow) added += await SummariseAsync(db, tenantId, day, invoices, waiting.Key, [.. waiting], utcNow, cancellationToken);
        }
        foreach (var (job, kind, key) in toWrite)
        {
            using var part = db.ServeTenant(job.TenantId);
            var connection = job.ConnectionId is { } connectionId && connections.TryGetValue((job.TenantId, connectionId), out var found) ? found : null;
            var platformCode = connection?.PlatformCode.ToUpperInvariant();
            var storeName = Clip(connection?.DisplayName, 160);
            var message = JobFailureAlertPolicy.Message(kind, job.JobType, JobFailureAlertPolicy.Reason(job.LastErrorCode, job.LastErrorSummary), job.JobDedupKey);
            var title = JobFailureAlertPolicy.Title(kind);
            var href = JobFailureAlertPolicy.Href(job.Id);
            var severity = JobFailureAlertPolicy.Severity(kind);
            var jobName = JobFailureAlertPolicy.JobName(job.JobType, job.JobDedupKey);
            // The bell's card (shared/notifications.ts AppNotification), so the bell and the center show it alike.
            var payload = JsonSerializer.Serialize(new AlertCard(key, message, severity == PanelNotificationSeverities.Error ? "error" : "warning", utcNow, false, title, "İşlem Takibi", href,
                JobFailureAlertPolicy.ActionLabel, platformCode, job.ConnectionId?.ToString("D"), storeName, new AlertSubject("job", job.Id.ToString("D"), jobName, href), key, true, "Otomatik", job.LastErrorCode), PayloadJson);
            added += await ServerNotices.WriteAsync(db, new ServerNotices.Notice(job.TenantId, key, severity, JobFailureAlertPolicy.Category, title, message,
                href, JobFailureAlertPolicy.ActionLabel, platformCode, storeName, Payload: payload, At: utcNow), ServerNotices.Repeat.Keep, cancellationToken);
        }
        return added;
    }

    // One of the day's two summary alerts ("… ve N iş daha": the stopped jobs, the waiting ones): the keys it already counts are kept in its payload, so a pass that sees the
    // same stopped jobs again does not count them twice. Returns 1 when the summary row was first written.
    private static async Task<int> SummariseAsync(AppDbContext db, Guid tenantId, string day, bool invoices, bool waiting, IReadOnlyList<string> overflowKeys, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var summaryKey = invoices ? JobFailureAlertPolicy.InvoiceSummaryKey(day, waiting) : JobFailureAlertPolicy.SummaryKey(day, waiting);
        var existing = await db.PanelNotifications.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ClientKey == summaryKey)
            .Select(x => x.Payload)
            .FirstOrDefaultAsync(cancellationToken);
        var counted = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(existing))
        {
            try
            {
                using var document = JsonDocument.Parse(existing);
                if (document.RootElement.TryGetProperty("keys", out var keys) && keys.ValueKind == JsonValueKind.Array)
                    foreach (var item in keys.EnumerateArray()) if (item.GetString() is { } value) counted.Add(value);
            }
            catch (JsonException) { }
        }
        var before = counted.Count;
        foreach (var key in overflowKeys)
            if (counted.Count < JobFailureAlertPolicy.SummaryKeyLimit) counted.Add(key);
        if (counted.Count == before && existing is not null) return 0;
        var count = counted.Count;
        var message = invoices ? JobFailureAlertPolicy.InvoiceSummaryMessage(count, waiting) : JobFailureAlertPolicy.SummaryMessage(count, waiting);
        var title = (invoices, waiting) switch
        {
            (true, false) => JobFailureAlertPolicy.InvoiceSummaryTitle,
            (true, true) => JobFailureAlertPolicy.InvoiceWaitingSummaryTitle,
            (false, true) => JobFailureAlertPolicy.WaitingSummaryTitle,
            _ => JobFailureAlertPolicy.SummaryTitle
        };
        var payload = JsonSerializer.Serialize(new { operation = "İşlem Takibi", keys = counted.Order(StringComparer.Ordinal).ToArray() }, PayloadJson);
        return await ServerNotices.WriteAsync(db, new ServerNotices.Notice(tenantId, summaryKey, waiting ? PanelNotificationSeverities.Warning : PanelNotificationSeverities.Error, JobFailureAlertPolicy.Category, title, message,
            JobFailureAlertPolicy.SummaryHref, JobFailureAlertPolicy.SummaryActionLabel, Count: count, Payload: payload, At: now, WholePayload: true), ServerNotices.Repeat.Grow, cancellationToken) > 0 && existing is null ? 1 : 0;
    }

    // The stores the alerts name, read on the alerts' tenants as well as their ids (ARC-011: the live worker counted the id-only read as a
    // query without a tenant condition on 19 Dec 2026). The answer is the same: it is keyed by (TenantId, Id) and looked up by the job's own
    // tenant, and the tenants are those of the alerts.
    internal static IQueryable<PlatformConnection> Connections(AppDbContext db, Guid[] tenantIds, Guid[] connectionIds) =>
        db.PlatformConnections.AcrossTenants("PlatformConnection@JobFailureAlerts.Connections").AsNoTracking().Where(x => tenantIds.Contains(x.TenantId) && connectionIds.Contains(x.Id));

    // The invoice of a job that rings per invoice; null for every other job.
    private static Guid? InvoiceOf(StoppedRow job) => Guid.TryParse(job.InvoiceId, out var invoiceId) ? invoiceId : null;

    private sealed record StoppedRow(Guid Id, Guid TenantId, Guid? ConnectionId, string JobType, string Status, string? LastErrorCode, string? LastErrorSummary, DateTimeOffset CompletedAt, string JobDedupKey, string? InvoiceId, bool Announced);

    private static string? Clip(string? value, int maximum)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > maximum ? text[..maximum] : text;
    }

    private sealed record AlertSubject(string Kind, string Id, string Label, string Href);

    private sealed record AlertCard(string Id, string Message, string Kind, DateTimeOffset CreatedAt, bool Read, string Title, string Operation, string Href, string ActionLabel,
        string? PlatformCode, string? ConnectionId, string? StoreName, AlertSubject Subject, string GroupKey, bool Recorded, string Source, string? Code);
}
