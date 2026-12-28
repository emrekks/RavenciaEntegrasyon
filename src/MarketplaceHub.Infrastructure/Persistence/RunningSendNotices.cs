using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The end notices of the sends a person started (RunningSendNoticePolicy), written by the worker's effect sweep pass. A send is
// one store's jobs of one correlation id doing one thing (Çalışanlar's row, RunningSendRows). It is told when every one of its
// jobs has ended, once the browser that started it can no longer tell it (RunningSendNoticePolicy: a minute after its end and
// 35 minutes after its last job was queued), and only when no browser's notice names one of its jobs as told. One shared
// notice a send, written once (Repeat.Keep: a person who read or removed it never gets it again). It writes the notice row
// alone; no job, product or marketplace state is touched.
//
// SQL: the person-started send jobs of the last two days of every tenant, grouped into sends (live EXPLAIN 20 Dec 2026: a
// sequential scan of integration.jobs, 26 ms, as the effect sweep runs every two minutes), then each due send's jobs by
// their ids.
public static class RunningSendNotices
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private const string SupersededCode = RunningSendNoticeText.SupersededCode;

    private sealed record Due(Guid TenantId, Guid ConnectionId, string CorrelationId, string JobType, Guid[] JobIds);

    // Returns how many notices were written.
    public static async Task<int> RaiseAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var utcNow = now.ToUniversalTime();
        var startedSince = utcNow - RunningSendNoticePolicy.StartedWithin;
        if (startedSince < RunningSendNoticePolicy.StartedFrom) startedSince = RunningSendNoticePolicy.StartedFrom.ToUniversalTime();
        // Read twice as far back: a send that started inside the window has every job inside the read.
        var readSince = startedSince - RunningSendNoticePolicy.StartedWithin;
        var types = RunningSendPolicy.JobTypes.ToArray();
        var open = RunningSendPolicy.OpenStatuses.Select(JobStateMachine.StatusText).ToArray();
        // A send whose every job a newer update replaced is told by that newer one (RunningSendNoticeText.Of).
        string[] replacedStatuses = ["BLOCKED", "DEAD", "CANCELLED"];
        var due = await db.Database.SqlQuery<Due>($"""
            SELECT s."TenantId", s."ConnectionId", s."CorrelationId", s."JobType", s."JobIds"
            FROM (
                SELECT j."TenantId", j."ConnectionId", j."CorrelationId", j."JobType",
                       min(j."CreatedAt") AS "StartedAt",
                       max(coalesce(j."CompletedAt", j."CreatedAt")) AS "EndedAt",
                       max(max(j."CreatedAt")) OVER (PARTITION BY j."TenantId", j."CorrelationId") AS "LastQueuedAt",
                       bool_or(j."Status" = ANY({open})) AS "Open",
                       bool_and(coalesce(j."LastErrorCode", '') = {SupersededCode} AND j."Status" = ANY({replacedStatuses})) AS "Replaced",
                       array_agg(j."Id" ORDER BY j."CreatedAt", j."Id") AS "JobIds"
                FROM integration.jobs j
                WHERE j."CreatedAt" >= {readSince} AND j."TriggerType" = {RunningSendPolicy.UserTrigger} AND j."JobType" = ANY({types}) AND j."ConnectionId" IS NOT NULL
                GROUP BY j."TenantId", j."ConnectionId", j."CorrelationId", j."JobType") s
            WHERE NOT s."Open" AND NOT s."Replaced" AND s."StartedAt" >= {startedSince}
              AND s."EndedAt" + {RunningSendNoticePolicy.EndedFor} <= {utcNow} AND s."LastQueuedAt" + {RunningSendNoticePolicy.BrowserFollowsFor} <= {utcNow}
              AND NOT EXISTS (SELECT 1 FROM ops.panel_notifications n WHERE n."TenantId" = s."TenantId"
                  AND n."ClientKey" = {RunningSendNoticePolicy.KeyPrefix} || replace(s."JobIds"[1]::text, '-', ''))
              AND NOT EXISTS (SELECT 1 FROM ops.panel_notifications n
                  CROSS JOIN LATERAL (SELECT CASE WHEN n."Payload" IS NOT NULL AND pg_input_is_valid(n."Payload", 'jsonb')
                      THEN n."Payload"::jsonb -> {RunningSendNoticePolicy.ToldJobsField} END AS value) AS told
                  WHERE n."TenantId" = s."TenantId" AND n."UserId" IS NOT NULL
                    AND jsonb_typeof(told.value) = 'array' AND told.value ?| s."JobIds"::text[])
            ORDER BY s."EndedAt", s."JobIds"[1]
            LIMIT {RunningSendNoticePolicy.MaximumPerPass}
            """).ToListAsync(cancellationToken);
        var written = 0;
        foreach (var tenant in due.GroupBy(send => send.TenantId))
        {
            using var part = db.ServeTenant(tenant.Key);
            var jobIds = tenant.SelectMany(send => send.JobIds).Distinct().ToArray();
            var rows = await RunningSendRows.Jobs(db, tenant.Key, jobIds).ToListAsync(cancellationToken);
            var refused = await RefusedAsync(db, tenant.Key, rows.Where(row => row.Status == "SUCCEEDED").Select(row => row.Id).ToArray(), cancellationToken);
            // Only the due sends' jobs were read; one that does two things (an update and a picture send) is told once for each.
            foreach (var send in await RunningSendRows.GroupAsync(db, tenant.Key, rows, cancellationToken))
                if (Notice(tenant.Key, send, refused) is { } notice)
                    written += await ServerNotices.WriteAsync(db, notice, ServerNotices.Repeat.Keep, cancellationToken);
        }
        return written;
    }

    // The variants each succeeded job had refused, and whether it sent any (its recorded answers, JobVariantResultPolicy).
    private static async Task<Dictionary<Guid, (int Refused, int Sent, string? Reason)>> RefusedAsync(AppDbContext db, Guid tenantId, Guid[] jobIds, CancellationToken cancellationToken)
    {
        if (jobIds.Length == 0) return [];
        var rows = await db.JobVariantResults.AsNoTracking().Where(x => x.TenantId == tenantId && jobIds.Contains(x.JobId))
            .Select(x => new { x.JobId, x.Status, x.StockCode, x.Barcode, x.Reason }).ToListAsync(cancellationToken);
        return rows.GroupBy(x => x.JobId).ToDictionary(group => group.Key, group =>
        {
            var refused = group.Where(x => x.Status == JobVariantResultPolicy.Rejected).ToList();
            var sent = group.Count(x => x.Status is JobVariantResultPolicy.Sent or JobVariantResultPolicy.Approved or JobVariantResultPolicy.Pending);
            var reason = refused.Count == 0 ? null
                : VariantIssueText.Listed(refused.Select(x => new VariantIssueText.Line((string.IsNullOrWhiteSpace(x.StockCode) ? x.Barcode : x.StockCode).Trim(), x.Reason)));
            return (refused.Count, sent, reason);
        });
    }

    internal static ServerNotices.Notice? Notice(Guid tenantId, RunningSendRows.Send send, IReadOnlyDictionary<Guid, (int Refused, int Sent, string? Reason)> refused)
    {
        var outcomes = send.Jobs.Select(job =>
        {
            var row = job.Row;
            var answers = refused.TryGetValue(row.Id, out var found) ? found : (Refused: 0, Sent: 0, Reason: null);
            var result = RunningSendNoticeText.Of(row.Status, row.LastErrorCode, row.LastErrorSummary, answers.Refused > 0, answers.Refused > 0 && answers.Sent == 0);
            var reason = result is RunningSendNoticeText.Result.Partial || row.Status == "SUCCEEDED" ? answers.Reason : row.LastErrorSummary;
            return (job, Outcome: new RunningSendNoticeText.JobOutcome(result, reason));
        }).ToList();
        var platform = PlatformProfile.TryOfIgnoreCase(send.PlatformCode)?.DisplayName ?? send.PlatformCode;
        var text = RunningSendNoticeText.For(send.Operation, platform, send.Subject, send.Products, send.ProductId, send.CorrelationId, [.. outcomes.Select(x => x.Outcome)]);
        if (text is null) return null;
        // The products the send was about, the ones not done first: the bell's Ayrıntı lists them with their result.
        var items = outcomes.Where(x => x.Outcome.Result != RunningSendNoticeText.Result.Replaced)
            .SelectMany(x => x.job.Cards.Select(card => (Card: card, x.Outcome)))
            .GroupBy(x => RunningSendRows.ModelOf(x.Card))
            .Select(group =>
            {
                var worst = group.Select(x => x.Outcome).OrderBy(outcome => Rank(outcome.Result)).First();
                var card = group.First().Card;
                return new
                {
                    kind = "product",
                    id = card.Id,
                    label = RunningSendRows.Subject(card),
                    href = $"/products/{card.Id}",
                    // A result nobody learnt is neither done nor an error: the row carries no result word.
                    result = worst.Result switch
                    {
                        RunningSendNoticeText.Result.Done => "success",
                        RunningSendNoticeText.Result.Cancelled => "skipped",
                        RunningSendNoticeText.Result.Unknown => null,
                        _ => "error"
                    },
                    reason = worst.Result is RunningSendNoticeText.Result.Done ? null : Clip(worst.Reason, 200),
                    rank = Rank(worst.Result)
                };
            })
            .OrderBy(item => item.rank).ThenBy(item => item.label, StringComparer.Ordinal)
            .Take(RunningSendNoticePolicy.NamedProducts)
            .Select(item => new { item.kind, item.id, item.label, item.href, item.result, item.reason })
            .ToList();
        var operation = RunningSendNoticeText.Operation(send.Operation);
        var payload = JsonSerializer.Serialize(new { operation, connectionId = send.ConnectionId, correlationId = send.CorrelationId, items }, Json);
        while (payload.Length > PanelNotificationPolicy.MaximumPayloadLength && items.Count > 0)
        {
            items.RemoveAt(items.Count - 1);
            payload = JsonSerializer.Serialize(new { operation, connectionId = send.ConnectionId, correlationId = send.CorrelationId, items }, Json);
        }
        return new ServerNotices.Notice(tenantId, RunningSendNoticePolicy.NoticeKey(send.Jobs[0].Row.Id), text.Severity, "PRODUCT", text.Title, text.Message,
            text.Href, text.ActionLabel, send.PlatformCode, send.StoreName, Count: send.Jobs.Count, Payload: payload);
    }

    // Not done first: refused, partly done, stopped, result unknown, done.
    private static int Rank(RunningSendNoticeText.Result result) => result switch
    {
        RunningSendNoticeText.Result.Failed or RunningSendNoticeText.Result.Reported => 0,
        RunningSendNoticeText.Result.Partial => 1,
        RunningSendNoticeText.Result.Cancelled => 2,
        RunningSendNoticeText.Result.Unknown => 3,
        _ => 4
    };

    private static string? Clip(string? text, int length) => text is null ? null : text.Length <= length ? text : text[..length];
}
