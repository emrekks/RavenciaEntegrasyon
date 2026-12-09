using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-007 F2 (9 Dec 2026): "İşleme Al" on an order that holds no package yet reads that one order from the marketplace inside the
// request (the targeted ORDER_SYNC) and goes on with the picking. The read runs as a job of the connection (InlineJobRunner: added
// already leased, run, closed with the outcome), so İşlem Takibi shows it and it follows the queue's lease rules, while the caller
// is answered with the processor's own result as before. The picking itself (a marketplace write) is not part of it.
//
// The read stores the order, its lines and packages and moves stock for matched lines by the order's own keys, so running it a
// second time (a worker taking it over after the server died, a scheduled read of the same order) adds no row, movement or
// "created" event (InstantOrderRefreshEndpointPostgreSqlTests). The same lock group as every order job ("orders") holds: while the
// click runs, the store's scheduled order reads wait their turn instead of meeting the processor's lock. No job id goes to the
// processor on purpose: the answer of a busy store stays the one this call always gave (TARGETED_ORDER_SYNC_BUSY). The owner's own
// failed read is no problem record (OpenJobFailures leaves it out), as it never was.
public sealed class InstantOrderReadRunner(AppDbContext db, IJobLeaseService leases, IMarketplaceJobProcessor processor, TimeProvider timeProvider) : IInstantOrderReadRunner
{
    // The dedup key's prefix of these jobs (OpenJobFailures keeps jobs with it out of the problem counters).
    internal const string KeyPrefix = "user:instant-order-read:";

    public Task<JobExecutionResult> RunAsync(Guid tenantId, Guid connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken) =>
        new InlineJobRunner(db, leases, timeProvider).RunAsync(
            new IntegrationJobRequest(tenantId, connectionId, jobType, payloadJson, $"{KeyPrefix}{connectionId:N}:{Guid.NewGuid():N}", correlationId, timeProvider.GetUtcNow())
            {
                Priority = JobPriorityPolicy.ForUser(jobType)
            },
            leased => processor.ProcessAsync(leased.TenantId, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, cancellationToken),
            cancellationToken);
}
