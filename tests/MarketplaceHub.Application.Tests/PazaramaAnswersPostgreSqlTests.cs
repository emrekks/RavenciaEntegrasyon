using System.Net;
using System.Text;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The real Pazarama client over a handler that answers every request itself (nothing leaves the test).
[Collection("postgres-integration")]
public sealed class PazaramaAnswersPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string NotFound = """{"success":false,"userMessage":"Ürün bulunamadı."}""";

    // VKK-2: asked for one code, the approved list refuses with "Ürün bulunamadı"; the unapproved list is asked next.
    [PostgreSqlFact]
    public async Task ACodeTheApprovedListRefusesAsUnknown_IsLookedForAmongTheUnapproved()
    {
        await using var db = fixture.CreateContext();
        var (client, context) = await ClientAsync(db, new Handler(path => path.Contains("/approved", StringComparison.Ordinal) ? (200, NotFound)
            : (200, """{"data":[{"code":"B1","name":"Ürün","groupCode":"G1","status":"Onay Bekliyor"}],"pageIndex":1,"hasPreviousPage":false,"success":true}""")));

        var approved = await client.ListCatalogAsync(context, new AdapterPageRequest(null, 100), new ProductReadFilter(null, Barcode: "B1", IncludePendingApproval: true), CancellationToken.None);
        Assert.True(approved.IsSuccess, approved.Error?.SafeMessage);
        Assert.Equal((0, "U:1:"), (approved.Value!.Items.Count, approved.Value.NextCursor));

        var unapproved = await client.ListCatalogAsync(context, new AdapterPageRequest(approved.Value.NextCursor, 100), new ProductReadFilter(null, Barcode: "B1", IncludePendingApproval: true), CancellationToken.None);
        Assert.Equal("B1", Assert.Single(Assert.Single(unapproved.Value!.Items).Variants).Barcode);
    }

    [PostgreSqlFact]
    public async Task ACodeNeitherListHolds_IsAnEmptyAnswer_AndAWholeListReadStaysAFailure()
    {
        await using var db = fixture.CreateContext();
        var (client, context) = await ClientAsync(db, new Handler(_ => (200, NotFound)));

        foreach (var cursor in new[] { null, "U:1:" })
        {
            var one = await client.ListCatalogAsync(context, new AdapterPageRequest(cursor, 100), new ProductReadFilter(null, Barcode: "B1"), CancellationToken.None);
            Assert.True(one.IsSuccess, one.Error?.SafeMessage);
            Assert.Equal((0, (string?)null), (one.Value!.Items.Count, one.Value.NextCursor));
            Assert.False((await client.ListCatalogAsync(context, new AdapterPageRequest(cursor, 100), new ProductReadFilter(null), CancellationToken.None)).IsSuccess);
        }
    }

    private static async Task<(PazaramaHttpClient Client, AdapterContext Context)> ClientAsync(AppDbContext db, Handler handler)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"pzr-{Guid.NewGuid():N}", DisplayName = "pzr", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "PAZARAMA", Environment = "PRODUCTION", DisplayName = "Pazarama", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = """{"ExternalWritesEnabled":true}""", Version = 1 };
        var protection = new EphemeralDataProtectionProvider();
        db.AddRange(tenant, connection, new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            CredentialType = "PAZARAMA",
            ProtectedPayload = BoundSecret.ProtectForConnection(protection.CreateProtector(BoundSecret.CredentialPurpose), tenant.Id, connection.Id, """{"ApiKey":"test-key","ApiSecret":"test-secret"}"""),
            MaskedHint = "***",
            CreatedAt = now
        });
        await db.SaveChangesAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        return (new PazaramaHttpClient(handler, new PazaramaAuthenticationHandler(db, protection, NullLogger<PazaramaAuthenticationHandler>.Instance), new PazaramaTokenCache(TimeProvider.System), Options.Create(new PazaramaOptions()),
            TimeProvider.System, NullLogger<PazaramaHttpClient>.Instance, configuration), new AdapterContext(tenant.Id, connection.Id, "pzr", "pzr", now.AddMinutes(1), Operation: IntegrationOperation.Manual));
    }

    private sealed class Handler(Func<string, (int Status, string Body)> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsoluteUri;
            var (status, body) = path.Contains("connect/token", StringComparison.Ordinal) ? (200, """{"access_token":"t","expires_in":3600}""") : answer(path);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { RequestMessage = request, Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
