using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-007 (9 Dec 2026): the jobs the API runs inside the request of the owner's own click (InlineJobRunner) are İşlem Takibi's
// record of that click, not a run of the store's flow. The readers that judge a flow's health from its jobs (the open job failures,
// Entegrasyon Durumu's cells, the scheduler's "a read is already queued" check) leave them out through the one rule here, so that a
// click neither refreshes a cell's "last success" over a stalled scheduled read, nor makes a cell fail, nor holds the scheduler
// back, as before they were jobs. The readers that look at the sync cursors (the order freshness gate, the stall alarm, the
// stream lag) never saw them and are untouched.
internal static class InlineJobKeys
{
    // The dedup key prefix of the panel's own connection test and of the instant order refresh ("İşleme Al").
    public const string ConnectionTest = "user:connection-test:";
    public const string InstantOrderRead = "user:instant-order-read:";

    public static IQueryable<IntegrationJob> ExcludingInlineRuns(this IQueryable<IntegrationJob> jobs) =>
        jobs.Where(x => !x.JobDedupKey.StartsWith(ConnectionTest) && !x.JobDedupKey.StartsWith(InstantOrderRead));
}
