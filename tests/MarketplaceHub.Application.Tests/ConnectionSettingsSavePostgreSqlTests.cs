using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A save that does not name the store's external write switch leaves it as it is, with the global write switch off too
// (a maintenance); switching it off by name still works then, and switching it on is refused.
[Collection("postgres-integration")]
public sealed class ConnectionSettingsSavePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData(PlatformCodes.Trendyol)]
    [InlineData(PlatformCodes.N11)]
    [InlineData(PlatformCodes.Shopify)]
    public async Task ASaveDuringMaintenanceKeepsTheStoresWriteSwitch(string platform)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"css-{Guid.NewGuid():N}", DisplayName = "css", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = "Mağaza", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = """{"ExternalWritesEnabled":true}""", Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            await seed.SaveChangesAsync();
        }

        Assert.True((await SaveAsync(tenant.Id, connection.Id, new("Yeni Ad", null))).Succeeded);
        Assert.True(await SwitchAsync(connection.Id));

        Assert.Equal("EXTERNAL_WRITES_DISABLED", (await SaveAsync(tenant.Id, connection.Id, new("Yeni Ad", null, ExternalWritesEnabled: true))).Error!.Code);
        Assert.True((await SaveAsync(tenant.Id, connection.Id, new("Yeni Ad", null, ExternalWritesEnabled: false))).Succeeded);
        Assert.False(await SwitchAsync(connection.Id));
    }

    private async Task<ServiceResult<ConnectionView>> SaveAsync(Guid tenantId, Guid id, UpdateConnectionCommand command)
    {
        await using var db = fixture.CreateContext();
        var version = await db.PlatformConnections.Where(x => x.Id == id).Select(x => x.Version).SingleAsync();
        var protection = new EphemeralDataProtectionProvider();
        // No FeatureFlags:ExternalWrites: the global switch is off.
        var service = new MarketplaceConnectionService(db, new CursorCodec(protection, fixture.TimeProvider), protection, fixture.TokenHasher, fixture.TimeProvider, new ConfigurationBuilder().Build());
        return await service.UpdateAsync(tenantId, id, version, command, CancellationToken.None);
    }

    private async Task<bool> SwitchAsync(Guid id)
    {
        await using var db = fixture.CreateContext();
        var settings = await db.PlatformConnections.Where(x => x.Id == id).Select(x => x.SettingsJson).SingleAsync();
        return System.Text.Json.JsonDocument.Parse(settings).RootElement.GetProperty("ExternalWritesEnabled").GetBoolean();
    }
}
