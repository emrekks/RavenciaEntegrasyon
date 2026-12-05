using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 5 Dec 2026: saving new keys is one step. The save checks them with the real connection test (here against a
// fake marketplace) in one transaction: an active store stays active, a working one is never broken by keys the
// marketplace refuses or could not check, a switched-off store stays off, and no write or flow switch moves.
[Collection("postgres-integration")]
public sealed class ConnectionCredentialSavePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string SettingsJson = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":true}""";

    [PostgreSqlTheory]
    [InlineData("PTTAVM")]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public async Task ActiveConnection_ValidNewKeys_StaysActiveInOneCall(string platformCode)
    {
        var seeded = await SeedAsync(platformCode, "ACTIVE", working: true);
        try
        {
            var port = new FakeMarketplace(Outcome.Pass);
            var result = await SaveAsync(seeded, port);

            Assert.True(result.Succeeded, result.Error?.Message);
            Assert.Equal("ACTIVE", result.Value!.Status);
            await using var verify = fixture.CreateContext();
            var connection = await verify.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seeded.Connection.Id);
            Assert.Equal("ACTIVE", connection.Status);
            Assert.NotNull(connection.LastSuccessAt);
            Assert.Null(connection.LastErrorCode);
            var key = Assert.Single(await verify.PlatformCredentials.AsNoTracking().Where(x => x.ConnectionId == seeded.Connection.Id).ToListAsync());
            Assert.NotEqual(seeded.Credential.Id, key.Id);
            // The check ran against the new keys, not the replaced ones.
            Assert.Equal(key.Id, port.CheckedCredentialId);
            await AssertSwitchesUnchangedAsync(verify, seeded);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ActiveConnection_RefusedNewKeys_SavesNothingAndReturnsTheMarketplaceAnswer()
    {
        var seeded = await SeedAsync("PTTAVM", "ACTIVE", working: true);
        try
        {
            var result = await SaveAsync(seeded, new FakeMarketplace(Outcome.Refuse));

            Assert.False(result.Succeeded);
            Assert.Equal(ConnectionCredentialSave.CheckRefusedCode, result.Error!.Code);
            Assert.Contains("API kullanıcı adı veya şifresi hatalı", result.Error.Message, StringComparison.Ordinal);
            Assert.Contains("kaydedilmedi", result.Error.Message, StringComparison.Ordinal);
            await AssertUntouchedAsync(seeded);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    // A timeout is not a pass: unknown stays unknown, and a working store keeps its working keys.
    [PostgreSqlFact]
    public async Task ActiveConnection_CheckTimesOut_SavesNothing()
    {
        var seeded = await SeedAsync("PTTAVM", "ACTIVE", working: true);
        try
        {
            var result = await SaveAsync(seeded, new FakeMarketplace(Outcome.Timeout));

            Assert.False(result.Succeeded);
            Assert.Equal(ConnectionCredentialSave.CheckUnknownCode, result.Error!.Code);
            Assert.Contains("doğrulayamadı", result.Error.Message, StringComparison.Ordinal);
            Assert.Contains("zamanında yanıt vermedi", result.Error.Message, StringComparison.Ordinal);
            await AssertUntouchedAsync(seeded);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task PassiveConnection_ValidNewKeys_StaysPassive()
    {
        var seeded = await SeedAsync("PTTAVM", "DISABLED", working: true);
        try
        {
            var result = await SaveAsync(seeded, new FakeMarketplace(Outcome.Pass));

            Assert.True(result.Succeeded, result.Error?.Message);
            Assert.Equal("DISABLED", result.Value!.Status);
            await using var verify = fixture.CreateContext();
            var connection = await verify.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seeded.Connection.Id);
            Assert.Equal("DISABLED", connection.Status);
            // The passing check counts for a later activation (it is newer than the switch-off).
            Assert.True(connection.LastSuccessAt > connection.DisabledAt);
            Assert.NotEqual(seeded.Credential.Id, (await verify.PlatformCredentials.AsNoTracking().SingleAsync(x => x.ConnectionId == seeded.Connection.Id)).Id);
            await AssertSwitchesUnchangedAsync(verify, seeded);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    // The owner's case: the marketplace refused the old keys, the new ones pass, the store is active again at once.
    [PostgreSqlFact]
    public async Task ActiveConnectionWithRefusedKeys_ValidNewKeys_IsActiveAgain()
    {
        var seeded = await SeedAsync("PTTAVM", "ACTIVE", working: false);
        try
        {
            var result = await SaveAsync(seeded, new FakeMarketplace(Outcome.Pass));

            Assert.True(result.Succeeded, result.Error?.Message);
            await using var verify = fixture.CreateContext();
            var connection = await verify.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seeded.Connection.Id);
            Assert.Equal("ACTIVE", connection.Status);
            Assert.Null(connection.LastErrorCode);
            await AssertSwitchesUnchangedAsync(verify, seeded);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    // Nothing worked before, so there is nothing to protect: the new keys are kept, the connection is not active and the
    // answer says so.
    [PostgreSqlFact]
    public async Task ActiveConnectionWithRefusedKeys_RefusedNewKeys_KeepsThemButNotActive()
    {
        var seeded = await SeedAsync("PTTAVM", "ACTIVE", working: false);
        try
        {
            var result = await SaveAsync(seeded, new FakeMarketplace(Outcome.Refuse));

            Assert.False(result.Succeeded);
            Assert.Equal(ConnectionCredentialSave.SavedUnverifiedCode, result.Error!.Code);
            Assert.Contains("aktif değil", result.Error.Message, StringComparison.Ordinal);
            await using var verify = fixture.CreateContext();
            var connection = await verify.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seeded.Connection.Id);
            Assert.Equal("DRAFT", connection.Status);
            Assert.Equal("PTTAVM_CREDENTIALS_REJECTED", connection.LastErrorCode);
            Assert.NotEqual(seeded.Credential.Id, (await verify.PlatformCredentials.AsNoTracking().SingleAsync(x => x.ConnectionId == seeded.Connection.Id)).Id);
            await AssertSwitchesUnchangedAsync(verify, seeded);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    private async Task<ServiceResult<ConnectionView>> SaveAsync(Seeded seeded, FakeMarketplace port)
    {
        await using var db = fixture.CreateContext();
        port.Db = db;
        var dataProtection = new EphemeralDataProtectionProvider();
        var configuration = new ConfigurationBuilder().Build();
        var connections = new MarketplaceConnectionService(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, fixture.TokenHasher, fixture.TimeProvider, configuration);
        var processor = new MarketplaceJobProcessor(db, port, null!, null!, null!, null!, null!, null!, null!, null!, null!, configuration, fixture.TimeProvider);
        var save = new ConnectionCredentialSave(db, connections, processor, null!);
        return await save.SaveAsync(seeded.Tenant.Id, seeded.Connection.Id, seeded.Connection.Version, new CredentialCommand("yenikullanici1", "yenisifre1"), "credential-save-test", CancellationToken.None);
    }

    private async Task AssertUntouchedAsync(Seeded seeded)
    {
        await using var verify = fixture.CreateContext();
        var connection = await verify.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seeded.Connection.Id);
        Assert.Equal("ACTIVE", connection.Status);
        Assert.Equal(seeded.Connection.Version, connection.Version);
        Assert.Equal(seeded.Connection.LastSuccessAt!.Value.ToUnixTimeMilliseconds(), connection.LastSuccessAt!.Value.ToUnixTimeMilliseconds());
        Assert.Null(connection.LastErrorCode);
        var key = Assert.Single(await verify.PlatformCredentials.AsNoTracking().Where(x => x.ConnectionId == seeded.Connection.Id).ToListAsync());
        Assert.Equal(seeded.Credential.Id, key.Id);
        await AssertSwitchesUnchangedAsync(verify, seeded);
    }

    private static async Task AssertSwitchesUnchangedAsync(AppDbContext verify, Seeded seeded)
    {
        var settings = await verify.PlatformConnections.AsNoTracking().Where(x => x.Id == seeded.Connection.Id).Select(x => x.SettingsJson).SingleAsync();
        using var document = JsonDocument.Parse(settings);
        Assert.True(document.RootElement.GetProperty("ExternalWritesEnabled").GetBoolean());
        Assert.True(document.RootElement.GetProperty("InvoiceCreationEnabled").GetBoolean());
        var policies = await verify.ConnectionSyncPolicies.AsNoTracking().Where(x => x.ConnectionId == seeded.Connection.Id).OrderBy(x => x.ResourceType).Select(x => new { x.ResourceType, x.Enabled, x.IntervalSeconds, x.Version }).ToListAsync();
        Assert.Equal(
            [new { ResourceType = "ORDERS", Enabled = true, IntervalSeconds = 300, Version = 1L }, new { ResourceType = MarketplaceExternalWritePolicies.Price, Enabled = true, IntervalSeconds = 300, Version = 1L }, new { ResourceType = "RETURNS", Enabled = false, IntervalSeconds = 900, Version = 1L }],
            policies);
    }

    private sealed record Seeded(Tenant Tenant, PlatformConnection Connection, PlatformCredential Credential);

    private async Task<Seeded> SeedAsync(string platformCode, string status, bool working)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"cs-{Guid.NewGuid():N}", DisplayName = "cs", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platformCode,
            Environment = "PRODUCTION",
            DisplayName = $"{platformCode} kimlik testi",
            ExternalStoreId = $"cs{Guid.NewGuid():N}"[..16],
            Status = status,
            ApiVersion = platformCode == "TRENDYOL" ? "V2" : "V1",
            SettingsJson = SettingsJson,
            LastTestedAt = now.AddDays(-2),
            LastSuccessAt = now.AddDays(-3),
            LastErrorCode = working ? null : $"{platformCode}_CREDENTIALS_REJECTED",
            LastErrorClass = working ? null : "Authentication",
            DisabledAt = status == "DISABLED" ? now.AddDays(-1) : null,
            Version = 1
        };
        var credential = new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, CredentialType = "BASIC", ProtectedPayload = "protected", MaskedHint = "***", CreatedAt = now.AddDays(-5) };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.PlatformCredentials.Add(credential);
        db.ConnectionSyncPolicies.AddRange(
            Policy(tenant.Id, connection.Id, "ORDERS", 300, true),
            Policy(tenant.Id, connection.Id, "RETURNS", 900, false),
            Policy(tenant.Id, connection.Id, MarketplaceExternalWritePolicies.Price, 300, true));
        await db.SaveChangesAsync();
        return new(tenant, connection, credential);
    }

    private static ConnectionSyncPolicy Policy(Guid tenantId, Guid connectionId, string resourceType, int interval, bool enabled) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = resourceType, IntervalSeconds = interval, OverlapSeconds = 0, JitterSeconds = 0, Enabled = enabled, Version = 1 };

    private async Task DeleteTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ConnectionSyncPolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformCapabilities.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformCredentials.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private enum Outcome { Pass, Refuse, Timeout }

    // The marketplace: answers the connection test as told and notes which stored key it was asked with.
    private sealed class FakeMarketplace(Outcome outcome) : IConnectionPort
    {
        public AppDbContext Db { get; set; } = null!;
        public Guid? CheckedCredentialId { get; private set; }

        public async Task<AdapterResult<ConnectionIdentity>> TestAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            CheckedCredentialId = await Db.PlatformCredentials.AsNoTracking().Where(x => x.ConnectionId == context.ConnectionId && x.RevokedAt == null).OrderByDescending(x => x.CreatedAt).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
            var connection = await Db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == context.ConnectionId, cancellationToken);
            return outcome switch
            {
                Outcome.Refuse => AdapterResult<ConnectionIdentity>.Failure(new(AdapterErrorClass.Authentication, $"{connection.PlatformCode}_CREDENTIALS_REJECTED", "API kullanıcı adı veya şifresi hatalı.", 401, null, null)),
                Outcome.Timeout => AdapterResult<ConnectionIdentity>.Failure(new(AdapterErrorClass.TransientNetwork, $"{connection.PlatformCode}_TIMEOUT", "Pazaryeri zamanında yanıt vermedi.", null, null, null)),
                _ => AdapterResult<ConnectionIdentity>.Success(new(connection.PlatformCode, connection.Environment, connection.ExternalStoreId, connection.ApiVersion, "scope"))
            };
        }

        public async Task<AdapterResult<IReadOnlyList<CapabilityEvidence>>> DiscoverCapabilitiesAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            var connection = await Db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == context.ConnectionId, cancellationToken);
            IReadOnlyList<CapabilityEvidence> evidence = new[] { MarketplaceCapabilities.ConnectionTest, MarketplaceCapabilities.ProductRead, MarketplaceCapabilities.OrderRead }
                .Select(code => new CapabilityEvidence(code, "SUPPORTED", connection.ApiVersion, connection.Environment, connection.ExternalStoreId, "https://example.test", "test", null, null, "Sahte pazaryeri kanıtı.", null, DateTimeOffset.UtcNow))
                .ToList();
            return AdapterResult<IReadOnlyList<CapabilityEvidence>>.Success(evidence);
        }
    }
}
