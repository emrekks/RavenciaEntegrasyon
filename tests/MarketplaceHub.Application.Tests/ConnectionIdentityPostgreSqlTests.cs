using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What a new connection is to its marketplace: the software's own identity (Trendyol's User-Agent, Hepsiburada's integrator user) is
// written by the server and never by the tenant, a new Shopify app is known by its Client ID and Client Secret, and no connection
// starts with invoices or outside writes on.
[Collection("postgres-integration")]
public sealed class ConnectionIdentityPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private readonly EphemeralDataProtectionProvider _dataProtection = new();

    [PostgreSqlFact]
    public async Task ANewTrendyolConnectionCarriesItsOwnSellerIdInTheUserAgent_AndARenameKeepsTheStoredOne()
    {
        await WithTenantAsync(async tenantId =>
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);
            foreach (var notANumber in new[] { "Ravencia Mağaza", "12 34", "١٢٣٤٥٦" })
            {
                var refused = await service.CreateAsync(tenantId, new CreateConnectionCommand("Trendyol", "STAGE", notANumber, "V2", "TRENDYOL"), CancellationToken.None);
                Assert.Equal("VALIDATION_FAILED", refused.Error!.Code);
                Assert.Contains("yalnız rakam", refused.Error.Message, StringComparison.Ordinal);
            }
            Assert.Equal(0, await db.PlatformConnections.CountAsync(x => x.TenantId == tenantId));

            var store = $"{Random.Shared.Next(100000, 999999)}";
            var saved = await service.CreateAsync(tenantId, new CreateConnectionCommand("Trendyol", "STAGE", store, "V2", "TRENDYOL"), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
            Assert.Equal($"{store} - Ravencia", Setting(await SettingsAsync(tenantId, "TRENDYOL"), "UserAgentIdentity").GetString());

            // A connection opened before keeps the identity it was opened with.
            await db.PlatformConnections.Where(x => x.TenantId == tenantId)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.SettingsJson, $$"""{"UserAgentIdentity":"{{store}} - EskiAd","ExternalWritesEnabled":false}"""));
            db.ChangeTracker.Clear();
            var renamed = await service.UpdateAsync(tenantId, saved.Value!.Id, saved.Value.Version, new UpdateConnectionCommand("Trendyol Yeni"), CancellationToken.None);
            Assert.True(renamed.Succeeded, renamed.Error?.Message);
            Assert.Equal($"{store} - EskiAd", Setting(await SettingsAsync(tenantId, "TRENDYOL"), "UserAgentIdentity").GetString());
        });
    }

    [PostgreSqlFact]
    public async Task AHepsiburadaConnectionIsAlwaysThePanelsIntegratorUser()
    {
        await WithTenantAsync(async tenantId =>
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);
            var withoutKey = await service.CreateAsync(tenantId, new CreateConnectionCommand("Hepsiburada", "STAGE", $"hb-{Guid.NewGuid():N}", "V1.0", "HEPSIBURADA"), CancellationToken.None);
            Assert.Equal("VALIDATION_FAILED", withoutKey.Error!.Code);

            var saved = await service.CreateAsync(tenantId, new CreateConnectionCommand("Hepsiburada", "STAGE", $"hb-{Guid.NewGuid():N}", "V1.0", "HEPSIBURADA", HepsiburadaServiceKey: "servis"), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
            using var payload = await PayloadAsync(tenantId, saved.Value!.Id);
            Assert.Equal(("ravencia_dev", "servis"), (payload.RootElement.GetProperty("ApiKey").GetString(), payload.RootElement.GetProperty("ApiSecret").GetString()));
        });
    }

    [PostgreSqlFact]
    public async Task ANewShopifyAppIsSavedByItsClientIdAndSecret_AndAnOlderOneByItsToken()
    {
        await WithTenantAsync(async tenantId =>
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);
            foreach (var half in new[] { Shopify(id: "kimlik"), Shopify(secret: "gizli-deger"), Shopify() })
                Assert.Equal("VALIDATION_FAILED", (await service.CreateAsync(tenantId, half, CancellationToken.None)).Error!.Code);

            var app = await service.CreateAsync(tenantId, Shopify(id: " kimlik-1234 ", secret: " gizli-deger "), CancellationToken.None);
            Assert.True(app.Succeeded, app.Error?.Message);
            using (var payload = await PayloadAsync(tenantId, app.Value!.Id))
            {
                Assert.Equal(("kimlik-1234", "gizli-deger"), (payload.RootElement.GetProperty("ClientId").GetString(), payload.RootElement.GetProperty("ClientSecret").GetString()));
                Assert.False(payload.RootElement.TryGetProperty("AccessToken", out _));
            }
            var key = await db.PlatformCredentials.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ConnectionId == app.Value.Id);
            Assert.Equal("SHOPIFY_CLIENT_CREDENTIALS", key.CredentialType);
            Assert.DoesNotContain("gizli", key.MaskedHint, StringComparison.Ordinal);

            var token = await service.CreateAsync(tenantId, Shopify(token: "shpat_eski"), CancellationToken.None);
            Assert.True(token.Succeeded, token.Error?.Message);
            using var older = await PayloadAsync(tenantId, token.Value!.Id);
            Assert.Equal("shpat_eski", older.RootElement.GetProperty("AccessToken").GetString());
        });
    }

    [PostgreSqlFact]
    public async Task NoNewConnectionStartsWithInvoicesOrOutsideWritesOn()
    {
        await WithTenantAsync(async tenantId =>
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);
            foreach (var command in new[]
            {
                new CreateConnectionCommand("Trendyol", "STAGE", $"{Random.Shared.Next(100000, 999999)}", "V2", "TRENDYOL"),
                new CreateConnectionCommand("Hepsiburada", "STAGE", $"hb-{Guid.NewGuid():N}", "V1.0", "HEPSIBURADA", HepsiburadaServiceKey: "servis"),
                Shopify(token: "shpat_x"),
                new CreateConnectionCommand("N11", "PRODUCTION", $"n11-{Guid.NewGuid():N}", "V1", "N11", N11AppKey: "anahtar", N11AppSecret: "gizli"),
                new CreateConnectionCommand("Pazarama", "PRODUCTION", $"pz-{Guid.NewGuid():N}", "V1", "PAZARAMA", PazaramaClientId: "kimlik", PazaramaClientSecret: "gizli"),
                new CreateConnectionCommand("PTT AVM", "PRODUCTION", $"{Random.Shared.Next(100000, 999999)}", "V1", "PTTAVM", PttAvmUsername: "kullanici", PttAvmPassword: "parola")
            })
            {
                var saved = await service.CreateAsync(tenantId, command, CancellationToken.None);
                Assert.True(saved.Succeeded, $"{command.PlatformCode}: {saved.Error?.Message}");
                Assert.False(saved.Value!.InvoiceCreationEnabled, command.PlatformCode);
                Assert.False(saved.Value.ExternalWritesEnabled, command.PlatformCode);
                Assert.False(MarketplaceInvoiceCreationPolicy.IsEnabled(command.PlatformCode!, await SettingsAsync(tenantId, command.PlatformCode!)), command.PlatformCode);
            }
        });
    }

    private static CreateConnectionCommand Shopify(string? token = null, string? id = null, string? secret = null) =>
        new("Shopify", "PRODUCTION", $"magaza-{Guid.NewGuid():N}", "2026-10", "SHOPIFY", ShopifyAccessToken: token, ShopifyClientId: id, ShopifyClientSecret: secret);

    private MarketplaceConnectionService Service(AppDbContext db) =>
        new(db, new CursorCodec(_dataProtection, fixture.TimeProvider), _dataProtection, fixture.TokenHasher, fixture.TimeProvider, new ConfigurationBuilder().Build());

    private async Task<string> SettingsAsync(Guid tenantId, string platformCode)
    {
        await using var db = fixture.CreateContext();
        return await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.PlatformCode == platformCode).Select(x => x.SettingsJson).SingleAsync();
    }

    private static JsonElement Setting(string settingsJson, string name)
    {
        using var document = JsonDocument.Parse(settingsJson);
        return document.RootElement.GetProperty(name).Clone();
    }

    private async Task<JsonDocument> PayloadAsync(Guid tenantId, Guid connectionId)
    {
        await using var db = fixture.CreateContext();
        var stored = await db.PlatformCredentials.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId);
        return JsonDocument.Parse(BoundSecret.UnprotectForConnection(_dataProtection.CreateProtector(BoundSecret.CredentialPurpose), tenantId, connectionId, stored.ProtectedPayload));
    }

    private async Task WithTenantAsync(Func<Guid, Task> run)
    {
        var tenant = new Tenant
        {
            Id = Guid.CreateVersion7(),
            Code = $"connection-identity-{Guid.NewGuid():N}",
            DisplayName = "connection-identity",
            Status = RecordStatus.Active,
            Timezone = "Europe/Istanbul",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = 1
        };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            await seed.SaveChangesAsync();
        }
        try
        {
            await run(tenant.Id);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.PlatformCapabilities.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.PlatformCredentials.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.PlatformConnections.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.AuditLogs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }
}
