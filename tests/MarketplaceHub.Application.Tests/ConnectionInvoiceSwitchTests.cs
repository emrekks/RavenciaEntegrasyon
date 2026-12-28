using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The settings window shows a Faturalama switch on every marketplace connection. Hepsiburada's used to be reported as
// off (and refused when turned on) while the invoicing flow treated it as on; the switch now says what the flow does.
public sealed class ConnectionInvoiceSwitchTests
{
    [Fact]
    public void TurningStoredWritesOffKeepsTheInvoiceSwitchAndTheOtherSettings()
    {
        var disabled = ScheduledJobProducer.DisableStoredWrites("""{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":false,"N11ShipmentTemplate":"Aras","N11PreparingDay":1}""");

        using var document = JsonDocument.Parse(disabled);
        Assert.False(document.RootElement.GetProperty("ExternalWritesEnabled").GetBoolean());
        Assert.False(document.RootElement.GetProperty("InvoiceCreationEnabled").GetBoolean());
        Assert.Equal("Aras", document.RootElement.GetProperty("N11ShipmentTemplate").GetString());
        Assert.Equal(1, document.RootElement.GetProperty("N11PreparingDay").GetInt32());
        Assert.False(MarketplaceInvoiceCreationPolicy.IsEnabled("N11", disabled));
    }

    [Fact]
    public void TurningStoredWritesOffKeepsTheTrendyolUserAgent()
    {
        var disabled = ScheduledJobProducer.DisableStoredWrites("""{"UserAgentIdentity":"1 - Firma","ExternalWritesEnabled":true,"InvoiceCreationEnabled":true}""");

        using var document = JsonDocument.Parse(disabled);
        Assert.Equal("1 - Firma", document.RootElement.GetProperty("UserAgentIdentity").GetString());
        Assert.False(document.RootElement.GetProperty("ExternalWritesEnabled").GetBoolean());
        Assert.True(document.RootElement.GetProperty("InvoiceCreationEnabled").GetBoolean());
    }
}

[Collection("postgres-integration")]
public sealed class PostgreSqlConnectionInvoiceSwitchTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task HepsiburadaInvoiceSwitchReadsAsTheFlowSeesItAndTurnsBothWays_ShopifyToo()
    {
        var tenant = new Tenant
        {
            Id = Guid.CreateVersion7(),
            Code = $"invoice-switch-{Guid.NewGuid():N}",
            DisplayName = "invoice-switch",
            Status = RecordStatus.Active,
            Timezone = "Europe/Istanbul",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = 1
        };
        // A Hepsiburada connection saved before the switch existed: no InvoiceCreationEnabled in its settings.
        var hepsiburada = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "HEPSIBURADA", Environment = "PRODUCTION", DisplayName = "Hepsiburada", ExternalStoreId = $"hb-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = """{"ExternalWritesEnabled":false}""", Version = 1 };
        var shopify = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "SHOPIFY", Environment = "PRODUCTION", DisplayName = "Shopify", ExternalStoreId = $"shop{Guid.NewGuid():N}"[..20], Status = "ACTIVE", ApiVersion = "2026-10", SettingsJson = """{"ExternalWritesEnabled":false,"InvoiceCreationEnabled":false}""", Version = 1 };
        var n11 = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "N11", Environment = "PRODUCTION", DisplayName = "N11", ExternalStoreId = $"n11-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = """{"ExternalWritesEnabled":false,"InvoiceCreationEnabled":false,"N11ShipmentTemplate":"Aras","N11PreparingDay":1}""", Version = 1 };
        var trendyol = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"{Random.Shared.Next(100000, 999999)}", Status = "ACTIVE", ApiVersion = "V2", SettingsJson = """{"UserAgentIdentity":"1 - Firma","ExternalWritesEnabled":false,"InvoiceCreationEnabled":true}""", Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.AddRange(hepsiburada, shopify, n11, trendyol);
            await seed.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var dataProtection = new EphemeralDataProtectionProvider();
            var service = new MarketplaceConnectionService(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, fixture.TokenHasher, fixture.TimeProvider, new ConfigurationBuilder().Build());

            var legacy = await service.GetAsync(tenant.Id, hepsiburada.Id, CancellationToken.None);
            Assert.True(legacy.Succeeded, legacy.Error?.Message);
            Assert.True(legacy.Value!.InvoiceCreationEnabled);

            var off = await service.UpdateAsync(tenant.Id, hepsiburada.Id, legacy.Value.Version, new UpdateConnectionCommand("Hepsiburada", InvoiceCreationEnabled: false), CancellationToken.None);
            Assert.True(off.Succeeded, off.Error?.Message);
            Assert.False(off.Value!.InvoiceCreationEnabled);
            var stored = await db.PlatformConnections.AsNoTracking().Where(x => x.Id == hepsiburada.Id).Select(x => x.SettingsJson).SingleAsync();
            Assert.False(MarketplaceInvoiceCreationPolicy.IsEnabled("HEPSIBURADA", stored));

            // An unrelated save (the store name) keeps the switch where the seller left it.
            var renamed = await service.UpdateAsync(tenant.Id, hepsiburada.Id, off.Value.Version, new UpdateConnectionCommand("Hepsiburada Mağaza"), CancellationToken.None);
            Assert.True(renamed.Succeeded, renamed.Error?.Message);
            Assert.False(renamed.Value!.InvoiceCreationEnabled);

            var on = await service.UpdateAsync(tenant.Id, hepsiburada.Id, renamed.Value.Version, new UpdateConnectionCommand("Hepsiburada Mağaza", InvoiceCreationEnabled: true), CancellationToken.None);
            Assert.True(on.Succeeded, on.Error?.Message);
            Assert.True(on.Value!.InvoiceCreationEnabled);

            var shopifyOn = await service.UpdateAsync(tenant.Id, shopify.Id, shopify.Version, new UpdateConnectionCommand("Shopify", InvoiceCreationEnabled: true), CancellationToken.None);
            Assert.True(shopifyOn.Succeeded, shopifyOn.Error?.Message);
            Assert.True(shopifyOn.Value!.InvoiceCreationEnabled);

            // N11 kept its stored value on every save, so the switch could be turned off but never on again.
            var n11On = await service.UpdateAsync(tenant.Id, n11.Id, n11.Version, new UpdateConnectionCommand("N11", InvoiceCreationEnabled: true), CancellationToken.None);
            Assert.True(n11On.Succeeded, n11On.Error?.Message);
            Assert.True(n11On.Value!.InvoiceCreationEnabled);
            var n11Stored = await db.PlatformConnections.AsNoTracking().Where(x => x.Id == n11.Id).Select(x => x.SettingsJson).SingleAsync();
            Assert.True(MarketplaceInvoiceCreationPolicy.IsEnabled("N11", n11Stored));
            using (var n11Document = JsonDocument.Parse(n11Stored))
            {
                Assert.Equal("Aras", n11Document.RootElement.GetProperty("N11ShipmentTemplate").GetString());
                Assert.False(n11Document.RootElement.GetProperty("ExternalWritesEnabled").GetBoolean());
            }
            var n11Renamed = await service.UpdateAsync(tenant.Id, n11.Id, n11On.Value.Version, new UpdateConnectionCommand("N11 Mağaza"), CancellationToken.None);
            Assert.True(n11Renamed.Succeeded, n11Renamed.Error?.Message);
            Assert.True(n11Renamed.Value!.InvoiceCreationEnabled);
            var n11Off = await service.UpdateAsync(tenant.Id, n11.Id, n11Renamed.Value.Version, new UpdateConnectionCommand("N11 Mağaza", InvoiceCreationEnabled: false), CancellationToken.None);
            Assert.True(n11Off.Succeeded, n11Off.Error?.Message);
            Assert.False(n11Off.Value!.InvoiceCreationEnabled);

            // Trendyol's own setting: off until it is set, kept by a save that does not name it, refused on any other marketplace.
            var trendyolView = (await service.GetAsync(tenant.Id, trendyol.Id, CancellationToken.None)).Value!;
            Assert.Equal((true, (bool?)false), (trendyolView.InvoiceCreationEnabled, trendyolView.PanelInvoices));
            var trendyolOn = await service.UpdateAsync(tenant.Id, trendyol.Id, trendyol.Version, new UpdateConnectionCommand("Trendyol", PanelInvoices: true), CancellationToken.None);
            Assert.True(trendyolOn.Value!.PanelInvoices);
            var trendyolRenamed = await service.UpdateAsync(tenant.Id, trendyol.Id, trendyolOn.Value.Version, new UpdateConnectionCommand("Trendyol Mağaza"), CancellationToken.None);
            Assert.Equal((true, (bool?)true), (trendyolRenamed.Value!.InvoiceCreationEnabled, trendyolRenamed.Value.PanelInvoices));
            Assert.Null(n11Off.Value.PanelInvoices);
            Assert.False((await service.UpdateAsync(tenant.Id, n11.Id, n11Off.Value.Version, new UpdateConnectionCommand("N11", PanelInvoices: true), CancellationToken.None)).Succeeded);
            Assert.Equal(403, (await service.UpdateAsync(tenant.Id, trendyol.Id, trendyolRenamed.Value.Version, new UpdateConnectionCommand("Trendyol", PanelInvoices: false), CancellationToken.None, elevated: false)).Error!.Status);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.PlatformCapabilities.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.PlatformConnections.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.AuditLogs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }
}
