using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// Genel Bakış › Entegrasyon Durumu for the API (ARC-004): the matrix of one tenant's connections (DashboardIntegrationMatrix),
// as of now. Every query of the matrix is filtered by the tenant id it is given.
public sealed class DashboardIntegrationMatrixReader(AppDbContext db, TimeProvider timeProvider)
{
    public Task<IReadOnlyList<DashboardIntegrationRowView>> QueryAsync(Guid tenantId, CancellationToken cancellationToken) =>
        DashboardIntegrationMatrix.QueryAsync(db, tenantId, timeProvider.GetUtcNow(), cancellationToken);
}
