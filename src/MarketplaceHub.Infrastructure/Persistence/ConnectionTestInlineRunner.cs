using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-007 F1 (9 Dec 2026): "Bağlantıyı Test Et" in the panel runs as a job of the connection (InlineJobRunner: added already
// leased, run, closed with the outcome), so İşlem Takibi shows it and it follows the queue's lease rules, while the caller is
// answered with the processor's own result as before.
//
// The test only reads (the marketplace's identity and capability answers) and records its outcome on the connection and its
// capabilities, so running it twice is harmless: a request whose server dies mid-test leaves the job to the reaper and the worker
// runs the test again. No job id goes to the processor on purpose: the answer of a busy connection stays the one this call
// always gave. The owner's own failed test is no problem record (OpenJobFailures leaves it out).
public sealed class ConnectionTestInlineRunner(AppDbContext db, IJobLeaseService leases, IMarketplaceJobProcessor marketplaceProcessor, IInvoicingJobProcessor invoicingProcessor, TimeProvider timeProvider) : IConnectionTestInlineRunner
{
    internal const int MaximumAttempts = InlineJobRunner.MaximumAttempts;

    public Task<JobExecutionResult> RunAsync(Guid tenantId, Guid connectionId, string jobType, bool marketplace, string correlationId, CancellationToken cancellationToken) =>
        new InlineJobRunner(db, leases, timeProvider).RunAsync(
            new IntegrationJobRequest(tenantId, connectionId, jobType, "{}", $"{InlineJobKeys.ConnectionTest}{connectionId:N}:{Guid.NewGuid():N}", correlationId, timeProvider.GetUtcNow())
            {
                Priority = JobPriorityPolicy.For(jobType, userInitiated: true)
            },
            leased => marketplace
                ? marketplaceProcessor.ProcessAsync(leased.TenantId, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, cancellationToken)
                : invoicingProcessor.ProcessAsync(leased.TenantId, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, cancellationToken),
            cancellationToken);
}
