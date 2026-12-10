using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Live 2 Dec 2026: Pazarama › Genel Bakış showed "Akış Sağlığı 10 / 11" and "Açık Sipariş Yaşam Döngüsü — Güncelleme gecikti
// · son başarılı 19.11.2026". Its status scan follows open packages only (ScheduledJobProducer.LifecycleFollowsOpenPackagesOnly,
// 10 Nov 2026) and its last package was delivered on 18 Nov, so the scan is rightly not queued: the flow waits, it is not
// late. With a package open again the same silence is late.
[Collection("postgres-integration")]
public sealed class OpenOrderLifecycleHealthPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task An_open_order_scan_with_no_open_package_waits_and_with_one_is_late()
    {
        var now = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
        var tenantId = Guid.CreateVersion7();
        var pazarama = Connection(tenantId, "PAZARAMA");
        var trendyol = Connection(tenantId, "TRENDYOL");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Code = $"lifecycle-{Guid.NewGuid():N}", DisplayName = "lifecycle", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
            seed.PlatformConnections.AddRange(pazarama, trendyol);
            foreach (var connection in new[] { pazarama, trendyol })
            {
                seed.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, ResourceType = "ORDER_LIFECYCLE", IntervalSeconds = 180, JitterSeconds = 0, Enabled = true, Version = 1 });
                seed.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, ResourceType = "ORDER_LIFECYCLE", LastSuccessAt = now.AddDays(-13), LastAttemptAt = now.AddDays(-13) });
            }
            await seed.SaveChangesAsync();
        }

        Assert.Equal("PAUSED_NO_OPEN_PACKAGES", await LifecycleHealthAsync(tenantId, pazarama.Id, now));
        // Trendyol's scan is queued whatever is open: its silence stays late.
        Assert.Equal("OFFLINE", await LifecycleHealthAsync(tenantId, trendyol.Id, now));

        await using (var seed = fixture.CreateContext())
        {
            var order = new Order
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = pazarama.Id,
                ExternalOrderId = "pz-open",
                OrderNumber = "pz-open",
                Currency = "TRY",
                GrossAmount = 10m,
                NetAmount = 10m,
                OrderedAt = now.AddDays(-1),
                LastRemoteModifiedAt = now.AddDays(-1),
                CustomerSnapshotJson = "{}",
                ShipmentAddressSnapshotJson = "{}",
                InvoiceAddressSnapshotJson = "{}",
                DerivedStatus = "NEW",
                CreatedAt = now.AddDays(-1),
                UpdatedAt = now,
                Version = 1
            }.Derived();
            seed.Orders.Add(order);
            seed.ShipmentPackages.Add(new ShipmentPackage
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = pazarama.Id,
                OrderId = order.Id,
                ExternalPackageId = "pz-open",
                GrossAmount = 10m,
                NetAmount = 10m,
                Status = ShipmentPackageStatus.New,
                RawStatus = "new",
                StatusOccurredAt = now.AddDays(-1),
                MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown,
                CreatedAt = now.AddDays(-1),
                UpdatedAt = now,
                Version = 1
            });
            await seed.SaveChangesAsync();
        }
        Assert.Equal("OFFLINE", await LifecycleHealthAsync(tenantId, pazarama.Id, now));
    }

    private async Task<string> LifecycleHealthAsync(Guid tenantId, Guid connectionId, DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        var dataProtection = new EphemeralDataProtectionProvider();
        var service = new MarketplaceConnectionService(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, fixture.TokenHasher, new FixedTimeProvider(now), new ConfigurationBuilder().Build());
        var result = await service.SyncPoliciesAsync(tenantId, connectionId, CancellationToken.None);
        Assert.True(result.Succeeded);
        return result.Value!.Single(x => x.ResourceType == "ORDER_LIFECYCLE").HealthStatus;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static PlatformConnection Connection(Guid tenantId, string platform) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platform,
        Environment = "PRODUCTION",
        DisplayName = platform,
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{}",
        Version = 1
    };
}
