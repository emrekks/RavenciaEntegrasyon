using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The tenants the API's read warm-up runs for (ReadPathWarmup): those with an operational store, the first few by id.
public sealed class ReadWarmupTenants(AppDbContext db)
{
    public async Task<IReadOnlyList<Guid>> ListAsync(int maximum, CancellationToken cancellationToken) =>
        await db.PlatformConnections.AcrossTenants("PlatformConnection@ReadWarmupTenants.ListAsync").AsNoTracking()
            .Where(connection => connection.Status == ConnectionStatus.Active || connection.Status == ConnectionStatus.Verified)
            .Select(connection => connection.TenantId).Distinct().OrderBy(id => id).Take(maximum)
            .ToListAsync(cancellationToken);
}
