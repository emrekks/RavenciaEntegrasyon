using MarketplaceHub.Application;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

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
public sealed class InstantOrderReadRunner(AppDbContext db, IJobLeaseService leases, IMarketplaceJobProcessor processor, TimeProvider timeProvider, IDataProtectionProvider protection, ILogger<InstantOrderReadRunner> logger) : IInstantOrderReadRunner
{
    // The dedup key's prefix of these jobs (InlineJobKeys: the health readers leave jobs with it out).
    internal const string KeyPrefix = InlineJobKeys.InstantOrderRead;

    // What a busy store answers this click. The processor's own sentence says the read waits its turn, which is true of a queued job;
    // this one is cancelled (InlineJobRunner) and nothing runs it again.
    internal const string BusySummary = "Bu mağazada başka bir sipariş işlemi sürüyor; sipariş yenilenmedi ve işleme alınmadı. Süren işlem bitince yeniden deneyin.";

    public async Task<JobExecutionResult> RunAsync(Guid tenantId, Guid connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken) =>
        await new InlineJobRunner(db, leases, timeProvider).RunAsync(
            new IntegrationJobRequest(tenantId, connectionId, jobType, payloadJson, $"{KeyPrefix}{connectionId:N}:{Guid.NewGuid():N}", correlationId, timeProvider.GetUtcNow())
            {
                Priority = JobPriorityPolicy.ForUser(jobType)
            },
            async leased =>
            {
                var result = await processor.ProcessAsync(leased.TenantId, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, cancellationToken);
                return result is { ErrorCode: "TARGETED_ORDER_SYNC_BUSY", RefundAttempt: true } ? result with { ErrorSummary = BusySummary } : result;
            },
            cancellationToken,
            // The keys saved for the store are masked in the error text the job keeps (InlineRunSecrets).
            await InlineRunSecrets.ForRunAsync(db, protection, logger, tenantId, connectionId, null, cancellationToken));
}
