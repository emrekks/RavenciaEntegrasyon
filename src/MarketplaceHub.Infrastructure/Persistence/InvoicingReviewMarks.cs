using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService
{
    private InvoiceReviewMarkService? _reviewMarks;

    private InvoiceReviewMarkService ReviewMarks => _reviewMarks ??= new(db, timeProvider, ReviewCandidatesAsync);

    public Task<ServiceResult<InvoiceReviewMarkResult>> MarkReviewedAsync(Guid tenantId, Guid userId, InvoiceReviewMarkCommand command, string correlationId, CancellationToken cancellationToken) =>
        ReviewMarks.MarkReviewedAsync(tenantId, userId, command, correlationId, cancellationToken);

    public Task<ServiceResult<InvoiceReviewClearResult>> ClearReviewMarksAsync(Guid tenantId, Guid userId, InvoiceReviewClearCommand command, string correlationId, CancellationToken cancellationToken) =>
        ReviewMarks.ClearReviewMarksAsync(tenantId, userId, command, correlationId, cancellationToken);

    // The named packages read by the list's own rules (connections, exclusions), so a mark is made for what the list shows.
    private async Task<IReadOnlyList<WorkspaceCandidate>> ReviewCandidatesAsync(Guid tenantId, IReadOnlyCollection<Guid> packageIds, CancellationToken cancellationToken)
    {
        var connections = await ReadWorkspaceConnectionsAsync(tenantId, cancellationToken);
        if (connections.Count == 0) return [];
        return await ReadWorkspaceCandidateBatchAsync(tenantId, connections, null, timeProvider.GetUtcNow(), includeCustomerName: false, cancellationToken, packageIds);
    }
}
