using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The orders the lists leave out (HepsiburadaOrderVisibility), on real rows: only a Hepsiburada order without a live package,
// older than a month, whose status says it is still open. An order whose status is empty or waits for review says nothing of
// the kind: it stays listed, so the owner sees it.
[Collection("postgres-integration")]
public sealed class HepsiburadaOrderVisibilityPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData("HEPSIBURADA", "NEW", 90, null, false)]
    [InlineData("HEPSIBURADA", "ON_HOLD", 90, null, false)]
    [InlineData("HEPSIBURADA", "UNVERIFIED", 90, null, false)]
    [InlineData("HEPSIBURADA", "NEW", 90, ShipmentPackageStatus.Cancelled, false)]
    [InlineData("HEPSIBURADA", "", 90, null, true)]
    [InlineData("HEPSIBURADA", "MANUAL_REVIEW", 90, null, true)]
    [InlineData("HEPSIBURADA", "CANCELLED", 90, null, true)]
    [InlineData("HEPSIBURADA", "NEW", 5, null, true)]
    [InlineData("HEPSIBURADA", "NEW", 90, ShipmentPackageStatus.New, true)]
    [InlineData("TRENDYOL", "NEW", 90, null, true)]
    public async Task OnlyAnOldUnpackagedOrderThatStillLooksOpen_IsLeftOut(string platform, string status, int ageInDays, ShipmentPackageStatus? package, bool listed)
    {
        var now = fixture.Now;
        var at = now.AddDays(-ageInDays);
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"hbv-{Guid.NewGuid():N}"[..30], DisplayName = "hbv", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = "2000000001", OrderNumber = "2000000001", Currency = "TRY", OrderedAt = at, LastRemoteModifiedAt = at, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = status, CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Orders.Add(order);
        if (package is { } packageStatus)
            db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = "PKG-1", Status = packageStatus, RawStatus = packageStatus.ToString(), StatusOccurredAt = at, CreatedAt = now, UpdatedAt = now, Version = 1 });
        await db.SaveChangesAsync();

        var shown = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenant.Id).ExcludeStaleUnpackaged(db, tenant.Id, now).Select(x => x.Id).ToListAsync();

        Assert.Equal(listed ? [order.Id] : [], shown);
    }
}
