using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Removes old finished jobs (their attempts cascade), old webhook inbox rows, retired quota counters and
// old settled marketplace-action records.
// - "scheduled:" jobs and the short-lived reads ("effect-reconcile:", "manual:") go after the succeeded retention
//   (14 days) when they succeeded or were cancelled, after the failed retention (30 days) otherwise. Their dedup keys
//   carry a time bucket or an event id, and their work is idempotent.
// - A webhook ingest job ("webhook:") goes after the failed retention (30 days), as long as its inbox row is kept
//   (Worker:JobRetention:InboxDays, 30): a delivery repeated while the inbox row stays finds its job and queues nothing
//   (WebhookInboxWriter re-queues a job only when it is missing). Scan 25 Nov 2026, E-5.
// - Every other finished job goes after the failed retention (30 days), unless its job type guards a
//   marketplace or invoice effect (product create, price/stock writes, shipment and return actions, invoice
//   submit/delivery/cancellation ...): its dedup key is what stops the effect from running twice, so it is
//   kept. Product/catalog syncs and imports are kept because import sessions refer to them, and activation
//   bootstrap jobs because a connection's first import is known by them.
// - A guard is not needed forever when its key can never come back: stock dispatches and price/stock writes
//   carry versions (or one click's or run's id) in their keys (VersionedGuardKeys), so they go after the guard retention (90 days).
//   A guard job that never sent anything (cancelled before its first run, or blocked before the send because
//   the connection was off or writes were disabled) guards nothing and goes after the failed retention, and so
//   does a failed price/stock write that gave up its key ("...:retired:{id}") when the same values were queued again.
// - Never, whatever the rules above say: a failed job the problem counters still count (OpenJobFailures). It goes by the
//   rules above once the owner marked it as seen or a later success of its target recovered from it. The proof of that
//   recovery stays as long as the job: the newest success of each flow stream is kept, and the send log keeps the lines
//   of a price/stock job still kept (PurgePriceStockSendLogAsync).
public sealed class JobRetentionService(AppDbContext db, TimeProvider timeProvider)
{
    public const int BatchSize = 2_000;
    public static readonly TimeSpan DefaultGuardRetention = TimeSpan.FromDays(90);
    // Queue phase 0 (27 Nov 2026): 30 days instead of 2, so a later phase can compare weeks. Live: ~5,100 per-minute rows a
    // day over 30 keys (10,188 rows, 3 MB in 48 h), so about 150,000 rows and 45 MB at 30 days; the rows already are one per
    // bucket and minute, nothing to aggregate. take_rate_token's own clean-up keeps the same 30 days (migration
    // QueueVisibilityPhase0).
    public static readonly TimeSpan RateLimitUsageRetention = TimeSpan.FromDays(30);

    private static readonly string[] KeptJobTypes =
    [
        MarketplaceJobTypes.ProductSync, MarketplaceJobTypes.ShopifyProductSync,
        MarketplaceJobTypes.HepsiburadaProductSync, MarketplaceJobTypes.CatalogStructureImport
    ];

    // Every job type that writes to a marketplace or the invoice provider (one list, JobTypeRegistry.WritingJobTypes),
    // plus the approval check, kept for its own reason.
    internal static readonly string[] EffectGuardJobTypes =
    [
        .. MarketplaceHub.Infrastructure.Jobs.JobTypeRegistry.WritingJobTypes,
        MarketplaceJobTypes.ProductApprovalReconcile
    ];

    // Guard job types whose dedup key carries a version that only moves forward, so the key never recurs.
    internal static readonly string[] VersionedGuardJobTypes = [MarketplaceJobTypes.StockProjectionDispatch, MarketplaceJobTypes.PriceInventorySync];

    // The keys those jobs are queued under (LIKE patterns), each naming something that never comes back: a stock projection's or a
    // price's version, the polled job a correction answers, the values' versions, one gathered send, one resend click, one full check's batch
    // (StockProjectionOutboxPolicy, PriceInventoryOutboxPolicy, StockResendPolicy, FullStockReconcilePolicy). Any other key is kept.
    internal static readonly string[] VersionedGuardKeys =
    [
        "stock-projection:%:v%", "price-change:%:p%", "stock-superseded:%:j%",
        "price-inventory:%:revision:%", "price-inventory:%:gathered:%", "stock-resend:%", "full-stock-reconcile:%:batch:%"
    ];

    // Blocks that happen before anything is sent to the marketplace, or after which the job's key guards nothing.
    internal static readonly string[] PreSendBlockCodes =
    [
        "CONNECTION_REQUIRED", "CONNECTION_OUT_OF_SCOPE", "CONNECTION_INACTIVE", "CONNECTION_NOT_FOUND",
        "EXTERNAL_WRITES_DISABLED", "N11_EXTERNAL_WRITES_DISABLED", "PAZARAMA_EXTERNAL_WRITES_DISABLED", "PTTAVM_EXTERNAL_WRITES_DISABLED",
        "STOCK_PROJECTION_PAYLOAD_INVALID",
        // A product update, archive or approval check stopped because a newer job of the same product carries a newer
        // payload: that newer job is the product's guard, the stopped one's key (the old payload hash) guards nothing
        // (scan 23 Nov 2026: seven such PRODUCT_UPDATE jobs of 14 Nov were kept for ever).
        "PRODUCT_UPDATE_SUPERSEDED", "PRODUCT_ARCHIVE_SUPERSEDED", "PRODUCT_APPROVAL_SUPERSEDED"
    ];

    public Task<int> PurgeAsync(TimeSpan succeededRetention, TimeSpan failedRetention, int maximumBatches, CancellationToken cancellationToken) =>
        PurgeAsync(succeededRetention, failedRetention, DefaultGuardRetention, maximumBatches, cancellationToken);

    public async Task<int> PurgeAsync(TimeSpan succeededRetention, TimeSpan failedRetention, TimeSpan guardRetention, int maximumBatches, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var succeededCutoff = now - succeededRetention;
        var failedCutoff = now - failedRetention;
        var guardCutoff = now - (guardRetention < failedRetention ? failedRetention : guardRetention);
        // WA-1 (scan 2 Dec 2026): a failure the problem counters still count (OpenJobFailures: unseen and not recovered
        // from; a review until the owner marks it) is kept whatever its age, so it never drops off the counters by itself.
        // Read once, from the one rule, before the batches: a job the batches delete is never open.
        var open = await OpenJobFailures.QueryAllTenants(db)
            .Where(x => (x.CompletedAt ?? x.CreatedAt) < failedCutoff)
            .Select(x => x.Id)
            .ToArrayAsync(cancellationToken);
        // The newest success of each flow stream (connection and read type) stays: it is what recovers that stream's older
        // failures (OpenJobFailures, Flow), and on a stopped flow (a passive connection) no later success replaces it, so
        // its going would open those failures again. One row per stream.
        var flow = OpenJobFailures.FlowJobTypes;
        var coalesced = MarketplaceSyncExecutionLock.CoalescedCode;
        var lastFlowSuccesses = await db.Database.SqlQuery<Guid>($"""
            SELECT DISTINCT ON ("TenantId", "ConnectionId", "JobType") "Id" AS "Value"
            FROM integration.jobs
            WHERE "Status" = 'SUCCEEDED' AND "JobType" = ANY({flow}) AND ("LastErrorCode" IS NULL OR "LastErrorCode" <> {coalesced})
            ORDER BY "TenantId", "ConnectionId", "JobType", "CompletedAt" DESC NULLS LAST, "Id" DESC
            """).ToArrayAsync(cancellationToken);
        Guid[] kept = [.. open, .. lastFlowSuccesses];
        var deleted = 0;
        for (var batch = 0; batch < maximumBatches; batch++)
        {
            var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH doomed AS (
                    SELECT "Id" FROM integration.jobs
                    WHERE "Status" IN ('SUCCEEDED', 'CANCELLED', 'DEAD', 'MANUAL_REVIEW', 'BLOCKED')
                      AND NOT ("Id" = ANY({kept}))
                      AND NOT ("JobType" = ANY({KeptJobTypes}::text[]))
                      AND (
                        (("JobDedupKey" LIKE 'scheduled:%'
                            OR (NOT ("JobType" = ANY({EffectGuardJobTypes}::text[]))
                                AND ("JobDedupKey" LIKE 'effect-reconcile:%' OR "JobDedupKey" LIKE 'manual:%')))
                          AND (("Status" IN ('SUCCEEDED', 'CANCELLED') AND coalesce("CompletedAt", "CreatedAt") < {succeededCutoff})
                            OR ("Status" IN ('DEAD', 'MANUAL_REVIEW', 'BLOCKED') AND coalesce("CompletedAt", "CreatedAt") < {failedCutoff})))
                        OR (NOT ("JobType" = ANY({EffectGuardJobTypes}::text[]))
                          AND "JobDedupKey" NOT LIKE 'activation-bootstrap:%'
                          AND coalesce("CompletedAt", "CreatedAt") < {failedCutoff})
                        OR ("JobType" = ANY({VersionedGuardJobTypes}::text[])
                          AND "JobDedupKey" LIKE ANY({VersionedGuardKeys}::text[])
                          AND coalesce("CompletedAt", "CreatedAt") < {guardCutoff})
                        OR ("JobType" = ANY({VersionedGuardJobTypes}::text[])
                          AND "JobDedupKey" LIKE 'price-inventory:%:retired:%'
                          AND coalesce("CompletedAt", "CreatedAt") < {failedCutoff})
                        OR ("JobType" = ANY({EffectGuardJobTypes}::text[])
                          AND (("Status" = 'CANCELLED' AND "AttemptCount" = 0)
                            OR ("Status" = 'BLOCKED' AND "LastErrorCode" = ANY({PreSendBlockCodes}::text[])))
                          AND coalesce("CompletedAt", "CreatedAt") < {failedCutoff}))
                    ORDER BY "CreatedAt"
                    LIMIT {BatchSize})
                DELETE FROM integration.jobs job USING doomed WHERE job."Id" = doomed."Id"
                """, cancellationToken);
            deleted += count;
            if (count < BatchSize) break;
        }
        var expiredBackoffCutoff = now - TimeSpan.FromDays(1);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.connection_backoffs WHERE \"Until\" < {expiredBackoffCutoff}", cancellationToken);
        // Queue phase 4: shared circuit rows untouched for a week (closed, or a break long over) are only history.
        var idleCircuitCutoff = now - TimeSpan.FromDays(7);
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.marketplace_circuits WHERE \"UpdatedAt\" < {idleCircuitCutoff} AND (\"OpenUntil\" IS NULL OR \"OpenUntil\" < {idleCircuitCutoff})", cancellationToken);
        // Second worker A3: a quota park that ended a day ago is only history. The next park deletes ended ones anyway; this
        // catches the rows left when the copies go back from two to one (nothing parks into the table then).
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.job_quota_parks WHERE \"ParkedUntil\" < {now - TimeSpan.FromDays(1)}", cancellationToken);
        // Second worker G3: a full bucket's record that ran out a day ago (a copy that died, or rows left after going back to one copy).
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.quota_full_buckets WHERE \"ExpiresAt\" < {now - TimeSpan.FromDays(1)}", cancellationToken);
        return deleted;
    }

    // Every webhook delivery leaves an inbox row; once processed and older than the retention it only takes room.
    // Processed rows go after the processed retention. A row whose ingest job ended blocked or dead is never
    // marked processed; every row goes once it was received longer ago than the receipt retention (90 days).
    public async Task<int> PurgeInboxAsync(TimeSpan processedRetention, TimeSpan receivedRetention, int maximumBatches, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var processedCutoff = now - processedRetention;
        var receivedCutoff = now - (receivedRetention < processedRetention ? processedRetention : receivedRetention);
        var deleted = 0;
        for (var batch = 0; batch < maximumBatches; batch++)
        {
            var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH doomed AS (
                    SELECT "Id" FROM integration.inbox_messages
                    WHERE "ProcessedAt" < {processedCutoff} OR "ReceivedAt" < {receivedCutoff}
                    LIMIT {BatchSize})
                DELETE FROM integration.inbox_messages inbox USING doomed WHERE inbox."Id" = doomed."Id"
                """, cancellationToken);
            deleted += count;
            if (count < BatchSize) break;
        }
        return deleted;
    }

    // The quota counters clean up only their own key when a request is counted, so a key no longer used (a
    // changed host or seller id, a removed connection) kept its rows forever. The panel reads the last hour.
    // A marketplace list (brands, categories, attributes) is kept as a snapshot; a refresh with new content makes a new
    // current one and leaves the old one behind. Old Trendyol brand lists (~800,000 rows each) piled up to 12 million
    // rows (26 Oct 2026), and a connection reset that deletes brands then ran for minutes. A snapshot that is not current,
    // was fetched more than a day ago (a refresh builds its staging snapshot as not current) and no mapping points at
    // goes, its items in batches first.
    public static readonly TimeSpan StaleReferenceSnapshotAge = TimeSpan.FromDays(1);
    public const int ReferenceItemBatchSize = 20_000;

    public async Task<int> PurgeStaleReferenceSnapshotsAsync(int maximumBatches, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow() - StaleReferenceSnapshotAge;
        var deleted = 0;
        // One stale snapshot at a time, its items read through the (TenantId, SnapshotId, ...) index: a join over all
        // stale snapshots scans the whole 13-million-row table on every batch.
        for (var batch = 0; batch < maximumBatches; batch++)
        {
            var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH target AS (
                    SELECT s."TenantId", s."Id" FROM integration.reference_snapshots s
                    WHERE NOT s."IsCurrent" AND s."FetchedAt" < {cutoff}
                      AND EXISTS (SELECT 1 FROM integration.reference_items i WHERE i."TenantId" = s."TenantId" AND i."SnapshotId" = s."Id")
                      AND NOT EXISTS (SELECT 1 FROM catalog.category_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
                      AND NOT EXISTS (SELECT 1 FROM catalog.brand_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
                      AND NOT EXISTS (SELECT 1 FROM catalog.attribute_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
                      AND NOT EXISTS (SELECT 1 FROM catalog.attribute_value_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
                    ORDER BY s."FetchedAt"
                    LIMIT 1),
                doomed AS (
                    SELECT i."Id" FROM integration.reference_items i
                    WHERE i."TenantId" = (SELECT "TenantId" FROM target) AND i."SnapshotId" = (SELECT "Id" FROM target)
                    LIMIT {ReferenceItemBatchSize})
                DELETE FROM integration.reference_items item USING doomed WHERE item."Id" = doomed."Id"
                """, cancellationToken);
            deleted += count;
            if (count == 0) break;
        }
        // Snapshots left without items go too; one still holding items waits for the next pass.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM integration.reference_snapshots s
            WHERE NOT s."IsCurrent" AND s."FetchedAt" < {cutoff}
              AND NOT EXISTS (SELECT 1 FROM integration.reference_items i WHERE i."TenantId" = s."TenantId" AND i."SnapshotId" = s."Id")
              AND NOT EXISTS (SELECT 1 FROM catalog.category_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
              AND NOT EXISTS (SELECT 1 FROM catalog.brand_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
              AND NOT EXISTS (SELECT 1 FROM catalog.attribute_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
              AND NOT EXISTS (SELECT 1 FROM catalog.attribute_value_mappings m WHERE m."TenantId" = s."TenantId" AND m."SnapshotId" = s."Id")
            """, cancellationToken);
        return deleted;
    }

    public async Task<int> PurgeRateLimitUsageAsync(int maximumBatches, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow() - RateLimitUsageRetention;
        var deleted = 0;
        for (var batch = 0; batch < maximumBatches; batch++)
        {
            var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH doomed AS (
                    SELECT "Key", "Minute" FROM integration.rate_limit_usage
                    WHERE "Minute" < {cutoff}
                    LIMIT {BatchSize})
                DELETE FROM integration.rate_limit_usage usage USING doomed
                WHERE usage."Key" = doomed."Key" AND usage."Minute" = doomed."Minute"
                """, cancellationToken);
            deleted += count;
            if (count < BatchSize) break;
        }
        // Which connection uses which bucket (the quota card's tenant scope): a pair not seen for the same period goes.
        for (var batch = 0; batch < maximumBatches; batch++)
        {
            var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH doomed AS (
                    SELECT "Key", "ConnectionId" FROM integration.rate_limit_bucket_connections
                    WHERE "LastSeenAt" < {cutoff}
                    LIMIT {BatchSize})
                DELETE FROM integration.rate_limit_bucket_connections owner USING doomed
                WHERE owner."Key" = doomed."Key" AND owner."ConnectionId" = doomed."ConnectionId"
                """, cancellationToken);
            deleted += count;
            if (count < BatchSize) break;
        }
        return deleted;
    }

    // The price/stock send log keeps 90 days. Each tenant's oldest rows are read through its (TenantId, CreatedAt) index,
    // so a batch never scans the table. A row whose job is still kept stays: the lines are what tell that a failed send
    // was recovered from (OpenJobFailures, Variants); they go on the pass after their job went.
    public async Task<int> PurgePriceStockSendLogAsync(TimeSpan retention, int maximumBatches, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow() - retention;
        var deleted = 0;
        for (var batch = 0; batch < maximumBatches; batch++)
        {
            var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH doomed AS (
                    SELECT old."Id" FROM iam.tenants tenant
                    CROSS JOIN LATERAL (
                        SELECT log."Id" FROM integration.price_stock_send_log log
                        WHERE log."TenantId" = tenant."Id" AND log."CreatedAt" < {cutoff}
                          AND NOT EXISTS (SELECT 1 FROM integration.jobs job WHERE job."Id" = log."JobId")
                        ORDER BY log."CreatedAt", log."Id"
                        LIMIT {BatchSize}) old
                    LIMIT {BatchSize})
                DELETE FROM integration.price_stock_send_log log USING doomed WHERE log."Id" = doomed."Id"
                """, cancellationToken);
            deleted += count;
            if (count < BatchSize) break;
        }
        return deleted;
    }

    // What a reconciliation added (integration.reconciliation_catches) keeps ReconciliationCatchPolicy.Retention (180 days):
    // enough to compare months, never an ever-growing log.
    public async Task<int> PurgeReconciliationCatchesAsync(TimeSpan retention, int maximumBatches, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().ToUniversalTime() - retention;
        var deleted = 0;
        for (var batch = 0; batch < maximumBatches; batch++)
        {
            var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH doomed AS (
                    SELECT caught."Id" FROM integration.reconciliation_catches caught
                    WHERE caught."InsertedAt" < {cutoff}
                    ORDER BY caught."InsertedAt"
                    LIMIT {BatchSize})
                DELETE FROM integration.reconciliation_catches caught USING doomed WHERE caught."Id" = doomed."Id"
                """, cancellationToken);
            deleted += count;
            if (count < BatchSize) break;
        }
        return deleted;
    }

    // Published realtime outbox events older than OperationsRealtimeOutboxRetention.RetentionPeriod (3 days), one batch of
    // 1,000 per transaction, at most maximumBatches a pass. Unpublished or failed events stay until delivered.
    public async Task<int> PurgePublishedOutboxEventsAsync(int maximumBatches, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var deleted = 0;
        for (var batch = 0; batch < maximumBatches; batch++)
        {
            var count = await OperationsRealtimeOutboxRetention.DeleteExpiredPublishedBatchAsync(db, now, cancellationToken);
            deleted += count;
            if (count < OperationsRealtimeOutboxRetention.BatchSize) break;
        }
        return deleted;
    }

    // Settles the send log rows still "Gönderildi · Yanıt Bekleniyor" whose job is over (PriceStockSendLogRepair): only what
    // stored data proves, otherwise UNKNOWN. Writes nothing but those rows; at most maximumBatches x 200 open rows per pass.
    // Returns the rows settled per result.
    public async Task<IReadOnlyDictionary<string, int>> SettleUnfinishedPriceStockSendLogsAsync(int maximumBatches, CancellationToken cancellationToken)
    {
        // A failed save leaves its rows tracked; the next steps of the pass share this context, so they are let go either way.
        try { return await PriceStockSendLogRepair.RunAsync(db, timeProvider.GetUtcNow(), maximumBatches, cancellationToken); }
        finally { db.ChangeTracker.Clear(); }
    }

    // İade karantinası (ReturnQuarantinePolicy): a resolved row is kept for ResolvedRetention after it resolved, then removed;
    // an open row stays.
    public async Task<int> PurgeResolvedReturnQuarantineAsync(TimeSpan retention, int maximumBatches, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().ToUniversalTime() - retention;
        var deleted = 0;
        for (var batch = 0; batch < maximumBatches; batch++)
        {
            var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH doomed AS (
                    SELECT q."Id" FROM sales.return_quarantine q
                    WHERE q."Status" = {ReturnQuarantinePolicy.Resolved} AND q."ResolvedAt" < {cutoff}
                    ORDER BY q."ResolvedAt"
                    LIMIT {BatchSize})
                DELETE FROM sales.return_quarantine q USING doomed WHERE q."Id" = doomed."Id"
                """, cancellationToken);
            deleted += count;
            if (count < BatchSize) break;
        }
        return deleted;
    }

    // The phones that receive push notifications: gone when the app did not register for PushDeviceStore.Retention.
    public Task<int> PurgePushDevicesAsync(CancellationToken cancellationToken) => PushDeviceStore.PurgeAsync(db, timeProvider.GetUtcNow(), cancellationToken);

    // The notification center keeps a notification for a week after it was raised (PanelNotificationPolicy.Retention),
    // dismissed from the bell or not; then it is removed for good.
    public async Task<int> PurgePanelNotificationsAsync(TimeSpan retention, int maximumBatches, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().ToUniversalTime() - retention;
        var deleted = 0;
        for (var batch = 0; batch < maximumBatches; batch++)
        {
            var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH doomed AS (
                    SELECT notification."Id" FROM ops.panel_notifications notification
                    WHERE notification."CreatedAt" < {cutoff}
                    ORDER BY notification."CreatedAt"
                    LIMIT {BatchSize})
                DELETE FROM ops.panel_notifications notification USING doomed WHERE notification."Id" = doomed."Id"
                """, cancellationToken);
            deleted += count;
            if (count < BatchSize) break;
        }
        return deleted;
    }

    // History tables (VERITABANI-DAGITIM-13, docs/SAKLAMA-SURELERI.md). Each one has a default period (HistoryRetentionPolicy:
    // AI usage 365 days, price history and product changes 730; the audit log and order status history are kept forever)
    // that Worker:HistoryRetention:*Days overrides; the worker calls these only for a table that has a period.
    // Login and question-report checks read audit rows of the last days; the AI spend limit reads the last 24 hours.
    public Task<int> PurgeAuditLogsAsync(TimeSpan retention, int maximumBatches, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().ToUniversalTime() - retention;
        return PurgeInBatchesAsync(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH doomed AS (
                SELECT "Id" FROM ops.audit_logs WHERE "CreatedAt" < {cutoff} ORDER BY "Id" LIMIT {BatchSize})
            DELETE FROM ops.audit_logs log USING doomed WHERE log."Id" = doomed."Id"
            """, cancellationToken), maximumBatches);
    }

    public Task<int> PurgeAiUsageLogsAsync(TimeSpan retention, int maximumBatches, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().ToUniversalTime() - retention;
        return PurgeInBatchesAsync(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH doomed AS (
                SELECT "Id" FROM ops.ai_usage_logs WHERE "CreatedAt" < {cutoff} ORDER BY "CreatedAt" LIMIT {BatchSize})
            DELETE FROM ops.ai_usage_logs log USING doomed WHERE log."Id" = doomed."Id"
            """, cancellationToken), maximumBatches);
    }

    // A price version older than the period goes only while the offer keeps at least KeptPriceVersions newer ones, so
    // every offer keeps its current price and its recent changes however old they are.
    public const int KeptPriceVersions = 50;

    public Task<int> PurgeChannelPriceHistoryAsync(TimeSpan retention, int maximumBatches, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().ToUniversalTime() - retention;
        return PurgeInBatchesAsync(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH doomed AS (
                SELECT history."Id" FROM inventory.channel_price_history history
                WHERE history."EffectiveAt" < {cutoff}
                  AND (SELECT count(*) FROM inventory.channel_price_history newer
                       WHERE newer."TenantId" = history."TenantId" AND newer."OfferId" = history."OfferId"
                         AND newer."PriceVersion" > history."PriceVersion") >= {KeptPriceVersions}
                ORDER BY history."EffectiveAt" LIMIT {BatchSize})
            DELETE FROM inventory.channel_price_history history USING doomed WHERE history."Id" = doomed."Id"
            """, cancellationToken), maximumBatches);
    }

    public Task<int> PurgeProductChangeEntriesAsync(TimeSpan retention, int maximumBatches, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().ToUniversalTime() - retention;
        return PurgeInBatchesAsync(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH doomed AS (
                SELECT "Id" FROM catalog.product_change_entries WHERE "OccurredAt" < {cutoff} ORDER BY "OccurredAt" LIMIT {BatchSize})
            DELETE FROM catalog.product_change_entries entry USING doomed WHERE entry."Id" = doomed."Id"
            """, cancellationToken), maximumBatches);
    }

    // Rows the code reads stay whatever their age: the newest row of every order; SHIPPED and DELIVERED (shipping and
    // delivery times in reports and the order list); the collection request (OrderIngestion's picked-at time); the manual
    // Shopify statuses (OrderIngestion, Shipments, OrderQueries); and every row with a SourceEventId, which order ingestion
    // and the manual-status replay check use to recognise an event they already stored (a deleted one would be stored
    // again). Live 16 Nov 2026 every row carries a SourceEventId, so in practice nothing goes: keep this table off.
    public Task<int> PurgeOrderStatusHistoryAsync(TimeSpan retention, int maximumBatches, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().ToUniversalTime() - retention;
        return PurgeInBatchesAsync(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH doomed AS (
                SELECT history."Id" FROM sales.order_status_history history
                WHERE history."RecordedAt" < {cutoff}
                  AND history."SourceEventId" = ''
                  AND history."CanonicalStatus" NOT IN ('SHIPPED', 'DELIVERED')
                  AND history."RawStatus" <> {PackageIngestionSafety.InstantPickingRawStatus}
                  AND history."RawStatus" NOT LIKE {ShopifyManualStatusPolicy.RawStatusPrefix + "%"}
                  AND EXISTS (SELECT 1 FROM sales.order_status_history newer
                              WHERE newer."TenantId" = history."TenantId" AND newer."OrderId" = history."OrderId"
                                AND (newer."OccurredAt", newer."Id") > (history."OccurredAt", history."Id"))
                ORDER BY history."RecordedAt" LIMIT {BatchSize})
            DELETE FROM sales.order_status_history history USING doomed WHERE history."Id" = doomed."Id"
            """, cancellationToken), maximumBatches);
    }

    private static async Task<int> PurgeInBatchesAsync(Func<Task<int>> batch, int maximumBatches)
    {
        var deleted = 0;
        for (var round = 0; round < maximumBatches; round++)
        {
            var count = await batch();
            deleted += count;
            if (count < BatchSize) break;
        }
        return deleted;
    }

    // A settled marketplace-action record (applied or closed unresolved) is history once its retention passed.
    // Open records are never removed: they still block a second send of the same action.
    public async Task<int> PurgeCompletedEffectRecordsAsync(TimeSpan retention, int maximumBatches, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow() - retention;
        var deleted = 0;
        for (var batch = 0; batch < maximumBatches; batch++)
        {
            var count = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH doomed AS (
                    SELECT "Id" FROM integration.external_effect_records
                    WHERE "CompletedAt" IS NOT NULL AND "CompletedAt" < {cutoff}
                    LIMIT {BatchSize})
                DELETE FROM integration.external_effect_records effect USING doomed WHERE effect."Id" = doomed."Id"
                """, cancellationToken);
            deleted += count;
            if (count < BatchSize) break;
        }
        return deleted;
    }
}
