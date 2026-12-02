using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The one rule for which failed jobs still count as a problem (owner, 2 Dec 2026), read by Entegrasyon Durumu's Sorun
// column and its "Gönderim Sorunları" window (PriceStockMonitorService), API Sağlığı's Tamamlanamayan / Karar Bekleyen
// cards (DashboardReadService) and the bell (JobFailureAlerts, the same rule in SQL). A failed job counts while it is
// - failed (dead, blocked or awaiting review), and not a block a policy made on purpose (writes off, superseded, passive);
// - not marked as seen in İşlem Takibi (JobAcknowledgements.Holds; a job that failed again after its mark counts again);
// - not recovered from. Only a dead or blocked job can be recovered from, and only by a later success that covers the
//   same target (the "Hedef" table below). A job awaiting review (MANUAL_REVIEW) never closes by itself, however old
//   and whatever succeeds after it: only the owner's mark takes it off. When it cannot be told that a success covered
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
// |              |                                                    | line stays open                                       |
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
        MarketplaceJobTypes.OrderRecoverySync, MarketplaceJobTypes.ShopifyOrderRecoverySync, MarketplaceJobTypes.HepsiburadaOrderRecoverySync, MarketplaceJobTypes.N11OrderRecoverySync, MarketplaceJobTypes.PazaramaOrderRecoverySync, MarketplaceJobTypes.PttAvmOrderRecoverySync,
        MarketplaceJobTypes.OrderStatusSync, MarketplaceJobTypes.ShopifyOrderStatusSync, MarketplaceJobTypes.HepsiburadaOrderStatusSync, MarketplaceJobTypes.PazaramaOrderStatusSync, MarketplaceJobTypes.PttAvmOrderStatusSync,
        MarketplaceJobTypes.OrderReconciliation, MarketplaceJobTypes.ShopifyOrderReconciliation, MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation,
        MarketplaceJobTypes.OrderInvoiceReconciliation, MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation, MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation,
        MarketplaceJobTypes.ReturnSync, MarketplaceJobTypes.HepsiburadaReturnSync, MarketplaceJobTypes.ReturnStatusSync, MarketplaceJobTypes.ReturnReconciliation,
        MarketplaceJobTypes.ProductSync, MarketplaceJobTypes.ShopifyProductSync, MarketplaceJobTypes.HepsiburadaProductSync,
        MarketplaceJobTypes.StockReconciliation
    ];

    public const string VariantTargetJobType = MarketplaceJobTypes.PriceInventorySync;

    public static IQueryable<IntegrationJob> Query(AppDbContext db, Guid tenantId, IReadOnlyCollection<JobStatus>? statuses = null)
    {
        var wanted = (statuses ?? FailedStatuses).Intersect(FailedStatuses).ToArray();
        var policyCodes = DashboardIntegrationMatrix.PolicyBlockCodes;
        var flow = FlowJobTypes;
        var recoverable = RecoverableStatuses;
        var taken = TakenResults;
        // A scheduled read folded into one already running did nothing itself: no sign the flow works (as in the matrix).
        var coalesced = MarketplaceSyncExecutionLock.CoalescedCode;
        return db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && wanted.Contains(x.Status))
            .Where(x => !(x.Status == JobStatus.Blocked && x.LastErrorCode != null && (policyCodes.Contains(x.LastErrorCode) || x.LastErrorCode.EndsWith("_DISABLED"))))
            .Where(x => !db.IntegrationJobAcknowledgements.Any(mark => mark.JobId == x.Id && mark.AcknowledgedAt >= (x.CompletedAt ?? x.CreatedAt)))
            .Where(x => !(recoverable.Contains(x.Status) && (
                // Flow: the connection's stream ran successfully after the failure ended.
                flow.Contains(x.JobType) && db.IntegrationJobs.Any(success => success.TenantId == x.TenantId && success.ConnectionId == x.ConnectionId && success.JobType == x.JobType
                    && success.Status == JobStatus.Succeeded && success.CompletedAt > (x.CompletedAt ?? x.CreatedAt)
                    && (success.LastErrorCode == null || success.LastErrorCode != coalesced))
                // Variants: the job logged lines, and every line not taken was taken by a send logged after the job ended.
                || x.JobType == VariantTargetJobType
                    && db.PriceStockSendLogs.Any(line => line.TenantId == x.TenantId && line.JobId == x.Id)
                    && !db.PriceStockSendLogs.Any(line => line.TenantId == x.TenantId && line.JobId == x.Id && !taken.Contains(line.Result)
                        && !db.PriceStockSendLogs.Any(later => later.TenantId == x.TenantId && later.VariantId == line.VariantId && later.ConnectionId == line.ConnectionId
                            && later.JobId != x.Id && taken.Contains(later.Result) && later.CreatedAt > (x.CompletedAt ?? x.CreatedAt))))));
    }
}
