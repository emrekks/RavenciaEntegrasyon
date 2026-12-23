using System.Net;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// n11's sale open/close is a product update of the status alone (ArchiveAsync): with the server-wide or the store's write
// switch off it is refused before any request. With both on, the same call sends one request.
[Collection("postgres-integration")]
public sealed class SaleStatusN11WriteSwitchPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 1)]
    public async Task N11SendsNoStatusTaskWhileAWriteSwitchIsOff(bool globalWrites, bool storeWrites, int requests)
    {
        var now = DateTimeOffset.UtcNow;
        var protection = new EphemeralDataProtectionProvider();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"n11-switch-{Guid.NewGuid():N}", DisplayName = "n11-switch", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            PublicId = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PlatformCode = PlatformCodes.N11,
            Environment = "PRODUCTION",
            Status = "ACTIVE",
            DisplayName = "n11",
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            ApiVersion = "V1",
            SettingsJson = storeWrites ? """{"ExternalWritesEnabled":true}""" : """{"ExternalWritesEnabled":false}""",
            Version = 1
        };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.PlatformCredentials.Add(new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            CredentialType = "BASIC",
            MaskedHint = "***",
            CreatedAt = now,
            ProtectedPayload = BoundSecret.ProtectForConnection(protection.CreateProtector(BoundSecret.CredentialPurpose), tenant.Id, connection.Id, """{"ApiKey":"made-up-key","ApiSecret":"made-up-secret"}""")
        });
        await db.SaveChangesAsync();

        var handler = new Answers();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = globalWrites ? "true" : "false" }).Build();
        var client = new N11HttpClient(new Factory(handler), new N11AuthenticationHandler(db, protection, NullLogger<N11AuthenticationHandler>.Instance),
            Options.Create(new N11Options()), TimeProvider.System, NullLogger<N11HttpClient>.Instance, configuration);
        var context = new AdapterContext(tenant.Id, connection.Id, "corr", "key", now.AddMinutes(2));

        var result = await client.ArchiveAsync(context, SaleStatusPlatforms.Request(SaleStatusPlatforms.Of(PlatformCodes.N11)!, ["MZ036-SM"], close: true), CancellationToken.None);

        Assert.Equal(requests, handler.Requests);
        if (requests == 0) Assert.Equal("N11_EXTERNAL_WRITES_DISABLED", result.Error!.Code);
        else Assert.True(result.IsSuccess, result.Error?.Code);
    }

    private sealed class Answers : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":1,"status":"IN_QUEUE"}""", Encoding.UTF8, "application/json"), RequestMessage = request });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
