using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The problem records an unclear or unread marketplace action leaves (L26-3, L04-6) close with the effect sweep once the
// panel's own data shows their reason gone, and stay open while it does not.
[Collection("postgres-integration")]
public sealed class ExternalEffectIssuesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

    [PostgreSqlTheory]
    [InlineData("PICKING", null, ShipmentPackageStatus.New, "ARAS", false)]
    [InlineData("PICKING", null, ShipmentPackageStatus.OnHold, "ARAS", false)]
    [InlineData("PICKING", null, ShipmentPackageStatus.Processing, "ARAS", true)]
    [InlineData("CHANGE_CARGO_PROVIDER", "YURTICI", ShipmentPackageStatus.Processing, "ARAS", false)]
    [InlineData("CHANGE_CARGO_PROVIDER", "YURTICI", ShipmentPackageStatus.Processing, "YURTICI", true)]
    [InlineData("CHANGE_CARGO_PROVIDER", "YURTICI", ShipmentPackageStatus.Shipped, "ARAS", true)]
    public async Task AnEffectsRecord_ClosesOnceThePackageShowsIt(string action, string? expected, ShipmentPackageStatus status, string cargo, bool closes)
    {
        var seed = await SeedAsync(status, cargo);
        try
        {
            var effect = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, EffectType = "SHIPMENT_ACTION", IdempotencyKey = "k", CreatedAt = Now.AddHours(-2), ConnectionId = seed.ConnectionId, TargetId = seed.PackageId, Action = action, ExpectedValue = expected };
            await using (var db = fixture.CreateContext())
            {
                await ExternalEffectIssues.RecordAsync(db, new IssueRecorder(db), effect, "EXTERNAL_EFFECT_NOT_APPLIED", "Uygulanmamış görünüyor.", Now.AddHours(-1), CancellationToken.None);
                await db.SaveChangesAsync();
            }
            Assert.Equal(closes ? IssueStatus.Resolved : IssueStatus.Open, await StatusAfterSweepAsync(seed));
        }
        finally { await CleanupAsync(seed.TenantId); }
    }

    // An accepted action the panel could not read back: a picking closes with the package, any other action once an order
    // read that started after it has finished.
    [PostgreSqlTheory]
    [InlineData("PICKING", ShipmentPackageStatus.New, 5, false)]
    [InlineData("PICKING", ShipmentPackageStatus.Processing, null, true)]
    [InlineData("SPLIT", ShipmentPackageStatus.New, null, false)]
    [InlineData("SPLIT", ShipmentPackageStatus.New, -5, false)]
    [InlineData("SPLIT", ShipmentPackageStatus.New, 5, true)]
    public async Task AReadBackRecord_ClosesOnceTheOrderIsRead(string action, ShipmentPackageStatus status, int? readStartedMinutesAfter, bool closes)
    {
        var seed = await SeedAsync(status, "ARAS");
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await new IssueRecorder(db).RecordAsync(seed.TenantId, $"shipment-readback:{seed.ConnectionId}:P:1:{action}", ExternalEffectIssues.ShipmentReadbackCode, "Okunamadı.", Now.AddHours(-1), CancellationToken.None);
                if (readStartedMinutesAfter is { } minutes)
                    db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, ResourceType = OrderFreshnessGatePolicy.OrderReadCursor, LastAttemptAt = Now.AddHours(-1).AddMinutes(minutes), LastSuccessAt = Now.AddHours(-1).AddMinutes(minutes + 6) });
                await db.SaveChangesAsync();
            }
            Assert.Equal(closes ? IssueStatus.Resolved : IssueStatus.Open, await StatusAfterSweepAsync(seed));
        }
        finally { await CleanupAsync(seed.TenantId); }
    }

    [PostgreSqlTheory]
    [InlineData(ReturnClaimStatus.ActionRequired, false)]
    [InlineData(ReturnClaimStatus.Approved, true)]
    public async Task AReturnsRecords_CloseOnceTheReturnIsDecided(ReturnClaimStatus status, bool closes)
    {
        var seed = await SeedAsync(ShipmentPackageStatus.Delivered, "ARAS");
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, OrderId = seed.OrderId, ExternalClaimId = "C-1", Status = status, RawStatus = "x", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
                db.ReturnClaims.Add(claim);
                var effect = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, EffectType = "RETURN_ACTION", IdempotencyKey = "k", CreatedAt = Now, ConnectionId = seed.ConnectionId, TargetId = claim.Id, Action = "RETURN_APPROVE" };
                await ExternalEffectIssues.RecordAsync(db, new IssueRecorder(db), effect, "EXTERNAL_EFFECT_UNRESOLVED", "Kesinleşmedi.", Now, CancellationToken.None);
                await new IssueRecorder(db).RecordAsync(seed.TenantId, $"return-readback:{seed.ConnectionId}:C-1:APPROVE", ExternalEffectIssues.ReturnReadbackCode, "Okunamadı.", Now, CancellationToken.None);
                await db.SaveChangesAsync();
                await new ExternalEffectSweep(db, new FrozenClock(Now)).SweepAsync(CancellationToken.None);
            }
            await using var check = fixture.CreateContext();
            var statuses = await check.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.TenantId).Select(x => x.Status).ToListAsync();
            Assert.Equal(2, statuses.Count);
            Assert.All(statuses, found => Assert.Equal(closes ? IssueStatus.Resolved : IssueStatus.Open, found));
        }
        finally { await CleanupAsync(seed.TenantId); }
    }

    // VD7-2: the check that finds an action not applied ends well, so the bell is rung by the action itself, once; a bulk
    // run's decision is told by the run's own notice.
    [PostgreSqlTheory]
    [InlineData("panel-key", 1)]
    [InlineData("return-bulk:0123:a0", 0)]
    public async Task ANotAppliedAction_RingsTheBellOnce(string idempotencyKey, int rings)
    {
        var seed = await SeedAsync(ShipmentPackageStatus.New, "ARAS");
        try
        {
            var effect = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, EffectType = "SHIPMENT_ACTION", IdempotencyKey = idempotencyKey, CreatedAt = Now, ConnectionId = seed.ConnectionId, TargetId = seed.PackageId, Action = "PICKING" };
            await using var db = fixture.CreateContext();
            await ExternalEffectNotAppliedNotice.RaiseAsync(db, effect, Now, CancellationToken.None);
            await ExternalEffectNotAppliedNotice.RaiseAsync(db, effect, Now.AddMinutes(1), CancellationToken.None);
            var rows = await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync();
            Assert.Equal(rings, rows.Count);
            Assert.All(rows, row => Assert.Equal((PanelNotificationSeverities.Warning, ExternalEffectNotAppliedNotice.Title, "TRENDYOL"), (row.Severity, row.Title, row.PlatformCode)));
        }
        finally { await CleanupAsync(seed.TenantId); }
    }

    private async Task<IssueStatus> StatusAfterSweepAsync(Seed seed)
    {
        await using (var db = fixture.CreateContext())
            await new ExternalEffectSweep(db, new FrozenClock(Now)).SweepAsync(CancellationToken.None);
        await using var check = fixture.CreateContext();
        return (await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).Status;
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid OrderId, Guid PackageId);

    private async Task<Seed> SeedAsync(ShipmentPackageStatus status, string cargo)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ei-{Guid.NewGuid():N}"[..20], DisplayName = "ei", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = "ei", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = "O-1", OrderNumber = "O-1", Currency = "TRY", GrossAmount = 1m, NetAmount = 1m, OrderedAt = Now, LastRemoteModifiedAt = Now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = Now, UpdatedAt = Now, Version = 1 }.Derived();
        // The marketplace's package number may hold a colon.
        var package = new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = "P:1", Status = status, RawStatus = status.ToString(), CargoProviderExternalId = cargo, StatusOccurredAt = Now, CreatedAt = Now, UpdatedAt = Now };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant); db.PlatformConnections.Add(connection); db.Orders.Add(order); db.ShipmentPackages.Add(package);
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, order.Id, package.Id);
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.PanelNotifications.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }
}
