using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// İşlem Takibi › "Görüldü Olarak İşaretle" and "Geri Al" for the API (ARC-004): the owner's mark of a failed job
// (JobAcknowledgements), on the request's context and at the request's time. Both only touch the given tenant's jobs.
public sealed class JobAcknowledgementService(AppDbContext db, TimeProvider timeProvider)
{
    public Task<ServiceResult<JobAcknowledgeResult>> MarkAsync(Guid tenantId, Guid userId, JobAcknowledgeCommand command, string correlationId, CancellationToken cancellationToken) =>
        JobAcknowledgements.MarkAsync(db, tenantId, userId, command, timeProvider.GetUtcNow(), correlationId, cancellationToken);

    public Task<ServiceResult<JobAcknowledgeMatchingResult>> MarkMatchingAsync(Guid tenantId, Guid userId, JobListQuery query, string correlationId, CancellationToken cancellationToken) =>
        JobAcknowledgements.MarkMatchingAsync(db, tenantId, userId, query, timeProvider.GetUtcNow(), correlationId, cancellationToken);

    public Task<ServiceResult<JobAcknowledgeClearResult>> ClearAsync(Guid tenantId, Guid userId, JobAcknowledgeCommand command, string correlationId, CancellationToken cancellationToken) =>
        JobAcknowledgements.ClearAsync(db, tenantId, userId, command, timeProvider.GetUtcNow(), correlationId, cancellationToken);
}
