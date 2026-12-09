using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-007 F1 (9 Dec 2026): "Bağlantıyı Test Et" in the panel runs as a job of the connection (InlineJobRunner: added already
// leased, run, closed with the outcome), so İşlem Takibi shows it and it follows the queue's lease rules, while the caller is
// answered with the processor's own result as before.
//
// The test only reads (the marketplace's identity and capability answers) and records its outcome on the connection and its
// capabilities, so running it twice is harmless: a request whose server dies mid-test leaves the job to the reaper and the worker
// runs the test again. No job id goes to the processor on purpose: the answer of a busy connection stays the one this call
// always gave. The owner's own failed test is no problem record (OpenJobFailures leaves it out). The keys saved for the connection
// (and, for the credential save, the ones just typed) are masked in the error text the job keeps (InlineRunSecrets).
public sealed class ConnectionTestInlineRunner(
    AppDbContext db, IJobLeaseService leases, IMarketplaceJobProcessor marketplaceProcessor, IInvoicingJobProcessor invoicingProcessor,
    TimeProvider timeProvider, IDataProtectionProvider protection, ILogger<ConnectionTestInlineRunner> logger) : IConnectionTestInlineRunner
{
    internal const int MaximumAttempts = InlineJobRunner.MaximumAttempts;

    public Task<JobExecutionResult> RunAsync(Guid tenantId, Guid connectionId, string jobType, bool marketplace, string correlationId, CancellationToken cancellationToken) =>
        RunAsync(tenantId, connectionId, jobType, marketplace, correlationId, null, cancellationToken);

    // typed: the credential form whose keys the test is run with (not saved yet), masked beside the saved ones.
    internal async Task<JobExecutionResult> RunAsync(Guid tenantId, Guid connectionId, string jobType, bool marketplace, string correlationId, CredentialCommand? typed, CancellationToken cancellationToken)
    {
        var secrets = await InlineRunSecrets.ForRunAsync(db, protection, logger, tenantId, connectionId, typed, cancellationToken);
        return await new InlineJobRunner(db, leases, timeProvider).RunAsync(
            new IntegrationJobRequest(tenantId, connectionId, jobType, "{}", $"{InlineJobKeys.ConnectionTest}{connectionId:N}:{Guid.NewGuid():N}", correlationId, timeProvider.GetUtcNow())
            {
                Priority = JobPriorityPolicy.For(jobType, userInitiated: true)
            },
            leased => marketplace
                ? marketplaceProcessor.ProcessAsync(leased.TenantId, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, cancellationToken)
                : invoicingProcessor.ProcessAsync(leased.TenantId, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, cancellationToken),
            cancellationToken, secrets);
    }
}
