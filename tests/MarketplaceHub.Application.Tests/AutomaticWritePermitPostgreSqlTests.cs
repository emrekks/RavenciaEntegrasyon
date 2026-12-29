using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A workspace switches its automatic price and stock sending on only with the platform administrator's permit (AutomaticWritePermit).
[Collection("postgres-integration")]
public sealed class AutomaticWritePermitPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // The permit as Admin Paneli leaves it, for a test whose tenant switches the sending on.
    internal static TenantSetting Of(Guid tenantId) => new() { TenantId = tenantId, Key = AutomaticWritePermit.SettingKey, ValueJson = "true", UpdatedAt = DateTimeOffset.UtcNow, Version = 1 };

    [PostgreSqlFact]
    public async Task WithoutThePermitTheSendingStaysOff_ByOneSwitchOrByBoth_AndTheOtherSwitchesDoNot()
    {
        var (tenantId, connectionId) = await SeedAsync();
        Assert.Equal((AutomaticWritePermit.MissingCode, 403), await SwitchAsync(tenantId, connectionId, MarketplaceExternalWritePolicies.Price, true));
        Assert.Equal((AutomaticWritePermit.MissingCode, 403), await SwitchAsync(tenantId, connectionId, MarketplaceExternalWritePolicies.Stock, true));
        Assert.Equal((AutomaticWritePermit.MissingCode, 403), await SwitchBothAsync(tenantId, connectionId));
        Assert.Null((await SwitchAsync(tenantId, connectionId, MarketplaceExternalWritePolicies.Shipment, true)).Code);
        // Off is always allowed.
        Assert.Null((await SwitchAsync(tenantId, connectionId, MarketplaceExternalWritePolicies.Stock, false)).Code);
        Assert.Equal([MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock], await LockedAsync(tenantId, connectionId));
        Assert.Equal([MarketplaceExternalWritePolicies.Shipment], await OpenAsync(connectionId));

        await using (var db = fixture.CreateContext())
        {
            db.TenantSettings.Add(Of(tenantId));
            await db.SaveChangesAsync();
        }
        Assert.Empty(await LockedAsync(tenantId, connectionId));
        Assert.Null((await SwitchBothAsync(tenantId, connectionId)).Code);
        Assert.Equal([MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Shipment, MarketplaceExternalWritePolicies.Stock], await OpenAsync(connectionId));
    }

    [PostgreSqlFact]
    public async Task TheInstallationsOwnWorkspaceNeedsNone()
    {
        var (tenantId, connectionId) = await SeedAsync();
        await using (var db = fixture.CreateContext()) await HostMarker.SetAsync(db, tenantId);
        Assert.Empty(await LockedAsync(tenantId, connectionId));
        Assert.Null((await SwitchBothAsync(tenantId, connectionId)).Code);
        await using var done = fixture.CreateContext();
        await HostMarker.ForgetAsync(done, tenantId);
    }

    // The switch read the permit before it was taken back and saves after: the permit's version token refuses that save, whichever of the two forms it has.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASwitchThatReadThePermitBeforeItWasTakenBackIsRefused(bool both)
    {
        var (tenantId, connectionId) = await SeedAsync();
        await PermitAsync(tenantId);
        await using var db = fixture.CreateContextWith(new BeforeSave(async () =>
        {
            await using var other = fixture.CreateContext();
            Assert.Equal(1, await other.TenantSettings.Where(row => row.TenantId == tenantId && row.Key == AutomaticWritePermit.SettingKey).ExecuteDeleteAsync());
        }));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => both ? GroupAsync(db, tenantId, connectionId) : UpsertAsync(db, tenantId, connectionId, MarketplaceExternalWritePolicies.Price, true));
        Assert.Empty(await OpenAsync(connectionId));
    }

    // The other order: the switch saved first, so the permit row read for the take-back is stale and its delete is refused (PlatformTenantService runs it again).
    [PostgreSqlFact]
    public async Task ATakeBackThatReadThePermitBeforeTheSwitchIsRefused()
    {
        var (tenantId, connectionId) = await SeedAsync();
        await PermitAsync(tenantId);
        await using var db = fixture.CreateContext();
        db.TenantSettings.Remove(await db.TenantSettings.SingleAsync(row => row.TenantId == tenantId && row.Key == AutomaticWritePermit.SettingKey));
        Assert.Null((await SwitchBothAsync(tenantId, connectionId)).Code);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
    }

    private async Task PermitAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        db.TenantSettings.Add(Of(tenantId));
        await db.SaveChangesAsync();
    }

    private sealed class BeforeSave(Func<Task> act) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await act();
            return result;
        }
    }

    private static ConnectionSyncPolicies Policies(AppDbContext db, TimeProvider time) =>
        new(db, time, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build());

    private async Task<(string? Code, int? Status)> SwitchAsync(Guid tenantId, Guid connectionId, string type, bool enabled)
    {
        await using var db = fixture.CreateContext();
        return await UpsertAsync(db, tenantId, connectionId, type, enabled);
    }

    private async Task<(string? Code, int? Status)> SwitchBothAsync(Guid tenantId, Guid connectionId)
    {
        await using var db = fixture.CreateContext();
        return await GroupAsync(db, tenantId, connectionId);
    }

    private async Task<(string? Code, int? Status)> UpsertAsync(AppDbContext db, Guid tenantId, Guid connectionId, string type, bool enabled)
    {
        var version = await db.ConnectionSyncPolicies.Where(x => x.ConnectionId == connectionId && x.ResourceType == type).Select(x => x.Version).SingleAsync();
        var saved = await Policies(db, fixture.TimeProvider).UpsertSyncPolicyAsync(tenantId, connectionId, type, version, new(0, 0, 0, enabled), CancellationToken.None);
        return (saved.Error?.Code, saved.Error?.Status);
    }

    private async Task<(string? Code, int? Status)> GroupAsync(AppDbContext db, Guid tenantId, Guid connectionId)
    {
        var items = await db.ConnectionSyncPolicies.Where(x => x.ConnectionId == connectionId && x.ResourceType != MarketplaceExternalWritePolicies.Shipment).Select(x => new ExternalWriteGroupPolicy(x.ResourceType, x.Version)).ToListAsync();
        var saved = await Policies(db, fixture.TimeProvider).UpdateExternalWriteGroupAsync(tenantId, connectionId, new(true, items), CancellationToken.None);
        return (saved.Error?.Code, saved.Error?.Status);
    }

    private async Task<string[]> LockedAsync(Guid tenantId, Guid connectionId)
    {
        await using var db = fixture.CreateContext();
        return [.. (await Policies(db, fixture.TimeProvider).SyncPoliciesAsync(tenantId, connectionId, CancellationToken.None)).Value!.Where(x => x.NeedsPermit).Select(x => x.ResourceType)];
    }

    private async Task<string[]> OpenAsync(Guid connectionId)
    {
        await using var db = fixture.CreateContext();
        return await db.ConnectionSyncPolicies.Where(x => x.ConnectionId == connectionId && x.Enabled).Select(x => x.ResourceType).OrderBy(x => x).ToArrayAsync();
    }

    private async Task<(Guid Tenant, Guid Connection)> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = fixture.CreateContext();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"permit-{Guid.NewGuid():N}", DisplayName = "permit", CreatedAt = now, UpdatedAt = now };
        var store = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "PRODUCTION",
            DisplayName = "Mağaza",
            ExternalStoreId = $"permit-{tenant.Id:N}",
            ApiVersion = "v2",
            Status = ConnectionStatus.Active,
            SettingsJson = """{"ExternalWritesEnabled":true}""",
            Version = 1
        };
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(store);
        foreach (var type in new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock, MarketplaceExternalWritePolicies.Shipment })
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, ResourceType = type, Version = 1 });
        await db.SaveChangesAsync();
        return (tenant.Id, store.Id);
    }
}
