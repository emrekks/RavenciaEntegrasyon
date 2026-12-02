using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The one rule for which failed jobs still count as a problem (owner, 2 Dec 2026), read by Entegrasyon Durumu's Sorun
// column and its "Gönderim Sorunları" window (PriceStockMonitorService), API Sağlığı's Tamamlanamayan / Karar Bekleyen
// cards (DashboardReadService) and, for blocked jobs, the bell (JobFailureAlerts, same rule in SQL). A failed job counts
// while it is
// - failed (dead, blocked or awaiting review), and not a block a policy made on purpose (writes off, superseded, passive);
// - not marked as seen in İşlem Takibi (JobAcknowledgements.Holds; a job that failed again after its mark counts again);
// - for a flow job (a read or the price/stock pipeline, where the connection and the job type are the subject): no older
//   than Window, and not followed by a success of the same connection and job type that finished after it. A one-off
//   failure the flow has recovered from is history (it stays in İşlem Takibi), not a problem.
// A job about one record (a product write, a return action, an invoice, a webhook event) is not closed by another
// record's success or by age: it counts until it is seen, retried or cancelled. Invoice reviews need the owner (5 Nov
// rule) and are never closed here.
public static class OpenJobFailures
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    public static readonly JobStatus[] FailedStatuses = [JobStatus.Dead, JobStatus.ManualReview, JobStatus.Blocked];

    // Jobs whose subject is one record, not the flow: a later success of the same type says nothing about them.
    public static readonly string[] RecordJobTypes =
    [
        MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductArchive, MarketplaceJobTypes.ProductApprovalReconcile,
        MarketplaceJobTypes.ReturnAction, MarketplaceJobTypes.WebhookIngest, MarketplaceJobTypes.ShopifyWebhookIngest, MarketplaceJobTypes.HepsiburadaWebhookIngest,
        InvoicingJobTypes.MarketplaceDelivery, InvoicingJobTypes.ManualOrderInvoiceDelivery
    ];

    // The flow jobs: the job types Entegrasyon Durumu measures, less the record jobs. Anything else (an unknown or a
    // tenant-wide job) is not closed by age or success: unknown stays unknown.
    public static readonly string[] FlowJobTypes = DashboardIntegrationMatrix.Kinds.SelectMany(kind => kind.JobTypes).Distinct().Except(RecordJobTypes).ToArray();

    public static bool IsFlow(string jobType) => FlowJobTypes.Contains(jobType, StringComparer.Ordinal);

    public static IQueryable<IntegrationJob> Query(AppDbContext db, Guid tenantId, DateTimeOffset now, IReadOnlyCollection<JobStatus>? statuses = null)
    {
        var wanted = (statuses ?? FailedStatuses).Intersect(FailedStatuses).ToArray();
        var since = (now - Window).ToUniversalTime();
        var policyCodes = DashboardIntegrationMatrix.PolicyBlockCodes;
        var flow = FlowJobTypes;
        // A scheduled read folded into one already running did nothing itself: no sign the flow works (as in the matrix).
        var coalesced = MarketplaceSyncExecutionLock.CoalescedCode;
        return db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && wanted.Contains(x.Status))
            .Where(x => !(x.Status == JobStatus.Blocked && x.LastErrorCode != null && (policyCodes.Contains(x.LastErrorCode) || x.LastErrorCode.EndsWith("_DISABLED"))))
            .Where(x => !db.IntegrationJobAcknowledgements.Any(mark => mark.JobId == x.Id && mark.AcknowledgedAt >= (x.CompletedAt ?? x.CreatedAt)))
            .Where(x => !flow.Contains(x.JobType)
                || (x.CompletedAt ?? x.CreatedAt) >= since
                && !db.IntegrationJobs.Any(success => success.TenantId == x.TenantId && success.ConnectionId == x.ConnectionId && success.JobType == x.JobType
                    && success.Status == JobStatus.Succeeded && success.CompletedAt > (x.CompletedAt ?? x.CreatedAt)
                    && (success.LastErrorCode == null || success.LastErrorCode != coalesced)));
    }
}
