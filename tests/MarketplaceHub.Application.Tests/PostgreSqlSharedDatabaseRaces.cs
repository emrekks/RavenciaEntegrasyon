using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Application.Tests;

// Several test processes can use one test database at once (parallel sessions on one computer). The scheduler's pass works on
// every tenant: it reads the operational connections, then writes sync policies and jobs for them. Across processes that
// failed in both directions (23 Dec 2026): the pass wrote a policy for a connection another process had just deleted (23503),
// and a committed pass left policies on another test's connection, whose cleanup could then not delete it (23001,
// FK_connection_sync_policies_platform_connections_TenantId_ConnectionId is RESTRICT).
internal static class PostgreSqlSharedDatabaseRaces
{
    // First statement of a transaction that runs a scheduler pass and is rolled back: until it ends no other process adds or
    // removes a tenant, a connection or a policy, and two such passes run one after the other. Readers and foreign key checks
    // go on. The mode is the weakest that conflicts with itself, so two passes cannot both hold it and wait for each other.
    public static Task HoldTenantsAndConnectionsAsync(AppDbContext db) =>
        db.Database.ExecuteSqlRawAsync("LOCK TABLE iam.tenants, integration.platform_connections, integration.connection_sync_policies IN SHARE ROW EXCLUSIVE MODE");

    // The end of a test's cleanup: the tenant's connections and the tenant, with the policies and jobs another process's pass
    // may have written for them meanwhile. The locked rows let no new policy or job in between the deletes. The table locks
    // come first and in the order above, so a pass that holds them is waited for and never deadlocks with this.
    public static async Task DeleteConnectionsAndTenantAsync(AppDbContext db, Guid tenantId)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE iam.tenants, integration.platform_connections, integration.connection_sync_policies IN ROW EXCLUSIVE MODE");
        await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM integration.platform_connections WHERE "TenantId" = {tenantId} ORDER BY "Id" FOR UPDATE""");
        await db.ConnectionSyncPolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM iam.tenants WHERE "Id" = {tenantId} FOR UPDATE""");
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
        await transaction.CommitAsync();
    }
}
