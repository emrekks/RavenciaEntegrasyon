using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-010 D4: a test's reference lists moved into the shared reference store, as live holds them once the store is full and the
// connections' own rows of shared lists are gone (D7). The tenant's lists are copied with the fill (SharedReferenceBackfill), then
// the tenant's own rows of every list the store now holds are deleted, so a reader that still read reference_items would find
// nothing. Shopify's lists (never shared) keep their rows. Run it inside the test's transaction and roll it back: the tests'
// snapshots carry made-up ContentHash values, which must never reach a store another test could read.
internal static class SharedReferencePass
{
    public static async Task MoveToSharedStoreAsync(AppDbContext db, Guid tenantId)
    {
        Assert.NotNull(db.Database.CurrentTransaction);
        var summary = await SharedReferenceBackfill.RunAsync(db, TimeProvider.System, null, SchedulerTimingSettings.From(new ConfigurationBuilder().Build()), CancellationToken.None,
            tenantId, wait: (_, _) => Task.CompletedTask);
        Assert.Equal(0, summary.Failed);
        Assert.Empty(await SharedReferenceBackfill.CandidatesAsync(db, CancellationToken.None, tenantId));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM integration.reference_items r
            USING integration.reference_snapshots s, integration.platform_connections c, integration.shared_reference_lists l
            WHERE r."TenantId" = {tenantId} AND s."TenantId" = r."TenantId" AND s."Id" = r."SnapshotId" AND c."TenantId" = s."TenantId" AND c."Id" = s."ConnectionId"
              AND l."PlatformCode" = c."PlatformCode" AND l."Environment" = c."Environment" AND l."Region" = '' AND l."ResourceType" = s."ResourceType"
              AND l."ScopeExternalId" = s."ScopeExternalId" AND l."ContentHash" = s."ContentHash" AND l."ItemCount" = s."ItemCount"
            """);
        db.ChangeTracker.Clear();
    }
}
