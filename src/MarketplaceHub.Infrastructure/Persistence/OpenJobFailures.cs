using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The one rule for which failed jobs still count as a problem (owner, 2 Dec 2026), read by Entegrasyon Durumu's Sorun
// column and its "Gönderim Sorunları" window (PriceStockMonitorService), API Sağlığı's Tamamlanamayan / Karar Bekleyen
// cards (DashboardReadService), the bell (JobFailureAlerts picks its jobs from this query) and the job retention
// (JobRetentionService keeps every job this query still returns). A failed job counts while it is
// - failed (dead, blocked or awaiting review), and not a block the owner's settings or a newer job made on purpose
//   (SettingBlockCodes: writes off, a connection switched off, the Hepsiburada write evidence missing, invoice creation
//   off; ReplacedCodes: a newer payload that replaced it). A real block (the connection gone, out of scope or missing,
//   an invalid payload, a publish whose model family changed, a listing profile switched off) counts;
// - not marked as seen in İşlem Takibi (SeenMarks.JobMarkHolds; a job that failed again after its mark counts again);
// - not recovered from. Only a dead or blocked job can be recovered from, and only by a later success that covers the
//   same target (the "Hedef" table below). A job awaiting review (MANUAL_REVIEW) is never recovered here: only the
//   owner's mark takes it off, except a price/stock review the scheduler's sweep closes (CANCELLED) once later sends
//   confirmed every line it left open (PriceInventoryJobSupersession, 19 Dec 2026). When it cannot be told that a success covered
//   the failed job's target, the job stays open (unknown stays unknown).
//
// Hedef (what a later success must cover), per job type:
// | Class        | Job types                                          | Recovered by                                          |
// |--------------|----------------------------------------------------|-------------------------------------------------------|
// | Flow         | FlowJobTypes: the connection-wide reads (orders,   | a later success of the same connection and job type    |
// |              | order status/recovery/reconcile/cargo info, order  | (one stream per connection: no narrower target)        |
// |              | invoice reconcile, returns, product reads, stock   |                                                       |
// |              | reconcile scan)                                    |                                                       |
// | Variants     | PRICE_INVENTORY_SYNC                               | every variant the job's send-log lines name was taken |
// |              |                                                    | (APPLIED/UNCHANGED) by the job itself or by a send     |
// |              |                                                    | logged after the job ended; a job with no send-log     |
// |              |                                                    | line stays open; a retired send (its key given up for  |
// |              |                                                    | the same values queued again) also by a later success  |
// |              |                                                    | of the job that took its key                           |
// | Record       | everything else (product writes and approvals,     | nothing: the mark only (a later job of the same target |
// |              | stock dispatches, return actions, webhook events,  | is another job; the dedupe key is unique, so the same  |
// |              | invoices, questions, unknown types)                | job cannot succeed later)                              |
public static class OpenJobFailures
{
    public static readonly JobStatus[] FailedStatuses = [JobStatus.Dead, JobStatus.ManualReview, JobStatus.Blocked];

    // Statuses a later success may close; a review never closes by itself.
    public static readonly JobStatus[] RecoverableStatuses = [JobStatus.Dead, JobStatus.Blocked];

    // Send-log outcomes that say the marketplace holds the values the line carried.
    public static readonly string[] TakenResults = [PriceStockSendResults.Applied, PriceStockSendResults.Unchanged];

    public static readonly string[] FlowJobTypes =
    [
        MarketplaceJobTypes.OrderSync, MarketplaceJobTypes.ShopifyOrderSync, MarketplaceJobTypes.HepsiburadaOrderSync, MarketplaceJobTypes.N11OrderSync, MarketplaceJobTypes.PazaramaOrderSync, MarketplaceJobTypes.PttAvmOrderSync,
        MarketplaceJobTypes.OrderRecoverySync, MarketplaceJobTypes.ShopifyOrderRecoverySync, MarketplaceJobTypes.HepsiburadaOrderRecoverySync,
            MarketplaceJobTypes.N11OrderRecoverySync, MarketplaceJobTypes.PazaramaOrderRecoverySync, MarketplaceJobTypes.PttAvmOrderRecoverySync,
        MarketplaceJobTypes.OrderStatusSync, MarketplaceJobTypes.ShopifyOrderStatusSync, MarketplaceJobTypes.HepsiburadaOrderStatusSync, MarketplaceJobTypes.PazaramaOrderStatusSync, MarketplaceJobTypes.PttAvmOrderStatusSync,
        MarketplaceJobTypes.OrderReconciliation, MarketplaceJobTypes.ShopifyOrderReconciliation, MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation,
        MarketplaceJobTypes.OrderInvoiceReconciliation, MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation, MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation,
        MarketplaceJobTypes.ReturnSync, MarketplaceJobTypes.HepsiburadaReturnSync, MarketplaceJobTypes.ReturnStatusSync, MarketplaceJobTypes.ReturnReconciliation,
        MarketplaceJobTypes.ProductSync, MarketplaceJobTypes.ShopifyProductSync, MarketplaceJobTypes.HepsiburadaProductSync,
        MarketplaceJobTypes.StockReconciliation
    ];

    public const string VariantTargetJobType = MarketplaceJobTypes.PriceInventorySync;

    // No problem (WA-2, scan 2 Dec 2026): a block of the owner's settings or a release flag (SettingBlockCodes, an explicit
    // list: a new "..._DISABLED" code is a problem until it is added here on purpose, OpenJobFailuresSettingCodesTests),
    // and a job of any failed status a newer job of the same target replaced (ReplacedCodes: that newer job carries the
    // change). PRODUCT_PUBLICATION_SUPERSEDED is not replaced: the owner has to publish the card again.
    public static readonly string[] SettingBlockCodes =
    [
        "EXTERNAL_WRITES_DISABLED", "EXTERNAL_WRITE_POLICY_DISABLED",
        "N11_EXTERNAL_WRITES_DISABLED", "PAZARAMA_EXTERNAL_WRITES_DISABLED", "PTTAVM_EXTERNAL_WRITES_DISABLED",
        // A sale open/close stopped at the adapter by the store's write switch (HepsiburadaSaleStatus, ShopifySaleStatus).
        "HEPSIBURADA_EXTERNAL_WRITES_DISABLED", "SHOPIFY_EXTERNAL_WRITES_DISABLED",
        "HEPSIBURADA_WRITE_CAPABILITY_EVIDENCE_REQUIRED", "CONNECTION_INACTIVE",
        "INVOICE_CREATION_DISABLED", "HEPSIBURADA_EXCHANGE_INVOICE_DELIVERY_DISABLED"
    ];

    public static readonly string[] ReplacedCodes =
        ["PRICE_INVENTORY_SUPERSEDED", "PRODUCT_UPDATE_SUPERSEDED", "PRODUCT_ARCHIVE_SUPERSEDED", "PRODUCT_APPROVAL_SUPERSEDED"];

    public static IQueryable<IntegrationJob> Query(AppDbContext db, Guid tenantId, IReadOnlyCollection<JobStatus>? statuses = null, bool includeAcknowledged = false) =>
        Open(db, db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId), statuses, includeAcknowledged);

    // Every tenant's open failures: the bell's pass and the job retention run for all tenants at once (past the tenant filter, with
    // the acknowledgements it joins).
    internal static IQueryable<IntegrationJob> QueryAllTenants(AppDbContext db, IReadOnlyCollection<JobStatus>? statuses = null, bool includeAcknowledged = false) =>
        Open(db, db.IntegrationJobs.AcrossTenants("IntegrationJob@JobFailureAlerts.RaiseAsync", "IntegrationJobAcknowledgement@JobFailureAlerts.RaiseAsync",
            "IntegrationJob@JobRetentionService.PurgeAsync", "IntegrationJobAcknowledgement@JobRetentionService.PurgeAsync").AsNoTracking(), statuses, includeAcknowledged);

    // includeAcknowledged: the issue sync reads the failures the owner marked too (a mark takes a problem off the counters,
    // it does not close it).
    private static IQueryable<IntegrationJob> Open(AppDbContext db, IQueryable<IntegrationJob> jobs, IReadOnlyCollection<JobStatus>? statuses, bool includeAcknowledged = false)
    {
        var wanted = (statuses ?? FailedStatuses).Intersect(FailedStatuses).ToArray();
        var settingCodes = SettingBlockCodes;
        var replaced = ReplacedCodes;
        var flow = FlowJobTypes;
        var recoverable = RecoverableStatuses;
        var taken = TakenResults;
        // A scheduled read folded into one already running did nothing itself: no sign the flow works (as in the matrix).
        var coalesced = MarketplaceSyncExecutionLock.CoalescedCode;
        var retiredMarker = PriceInventoryOutboxPolicy.RetiredMarker;
        jobs = jobs
            .Where(x => wanted.Contains(x.Status))
            .Where(x => !(x.Status == JobStatus.Blocked && x.LastErrorCode != null && settingCodes.Contains(x.LastErrorCode)))
            .Where(x => x.LastErrorCode == null || !replaced.Contains(x.LastErrorCode))
            // The owner's own "Bağlantıyı Test Et" and "İşleme Al" order refresh (ARC-007: jobs, so İşlem Takibi shows them) are no
            // problem record: their failure is answered on screen (and kept on the connection's last test), as before they were jobs.
            // The worker's own retests (trigger "scheduled") and the manual "Siparişleri Yenile" read count as before.
            .ExcludingInlineRuns();
        if (!includeAcknowledged)
            jobs = jobs.Where(SeenMarks.JobUnseen(db));
        return jobs
            .Where(x => !(recoverable.Contains(x.Status) && (
                // Flow: the connection's stream ran successfully after the failure ended (the owner's own click is no run of the stream).
                flow.Contains(x.JobType) && db.IntegrationJobs.ExcludingInlineRuns().Any(success => success.TenantId == x.TenantId && success.ConnectionId == x.ConnectionId && success.JobType == x.JobType
                    && success.Status == JobStatus.Succeeded && success.CompletedAt > (x.CompletedAt ?? x.CreatedAt)
                    && (success.LastErrorCode == null || success.LastErrorCode != coalesced))
                // Variants: the job logged lines, and every line not taken was taken by a send logged after the job ended.
                || x.JobType == VariantTargetJobType
                    && db.PriceStockSendLogs.Any(line => line.TenantId == x.TenantId && line.JobId == x.Id)
                    && !db.PriceStockSendLogs.Any(line => line.TenantId == x.TenantId && line.JobId == x.Id && !taken.Contains(line.Result)
                        && !db.PriceStockSendLogs.Any(later => later.TenantId == x.TenantId && later.VariantId == line.VariantId && later.ConnectionId == line.ConnectionId
                            && later.JobId != x.Id && taken.Contains(later.Result) && later.CreatedAt > (x.CompletedAt ?? x.CreatedAt)))
                // A send that gave up its key for the same values queued again ("{key}:retired:{id}"): the job that took
                // the key (or a later one of it) succeeded after it. A failed replacement closes nothing.
                || x.JobType == VariantTargetJobType && x.JobDedupKey.Contains(retiredMarker)
                    && db.IntegrationJobs.Any(success => success.TenantId == x.TenantId && success.JobType == x.JobType && success.Status == JobStatus.Succeeded
                        && x.JobDedupKey.StartsWith(success.JobDedupKey + retiredMarker) && success.CompletedAt > (x.CompletedAt ?? x.CreatedAt)))));
    }
}
