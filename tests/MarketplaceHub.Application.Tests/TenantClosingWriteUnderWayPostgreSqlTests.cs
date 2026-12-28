using System.Net;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A write that is under way when its tenant is closed (TenantGate.BeginWriteAsync), through a real client: Hepsiburada's invoice link reads
// the package, sends the link and reads the package back until it shows the invoice. The closing makes the store passive, which the client
// refuses; the write still ends with the marketplace's answer, never with "not sent" about a link the marketplace took.
[Collection("postgres-integration")]
public sealed class TenantClosingWriteUnderWayPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Package = "123456";

    public enum Closing { BeforeTheFirstRead, WhileTheLinkIsSent, StoreMadePassiveByHand }

    [PostgreSqlTheory]
    [InlineData(Closing.BeforeTheFirstRead, "INVOICED", 1)]
    [InlineData(Closing.WhileTheLinkIsSent, "INVOICED", 1)]
    [InlineData(Closing.StoreMadePassiveByHand, "HEPSIBURADA_CAPABILITY_NOT_ENABLED", 0)]
    public async Task A_link_under_way_ends_with_the_marketplaces_answer(Closing closing, string expected, int links)
    {
        var protection = new EphemeralDataProtectionProvider();
        var (tenantId, connectionId) = await SeedAsync(protection);
        await using var db = fixture.CreateContext();
        var store = new Store(() => closing == Closing.WhileTheLinkIsSent ? CloseAsync(tenantId) : Task.CompletedTask);
        var options = Options.Create(new HepsiburadaOptions { AuthenticationMode = "BASIC" });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        var client = new HepsiburadaHttpClient(new Factory(store), new HepsiburadaAuthenticationHandler(db, protection, options, NullLogger<HepsiburadaAuthenticationHandler>.Instance),
            options, TimeProvider.System, configuration, NullLogger<HepsiburadaHttpClient>.Instance);
        var context = new AdapterContext(tenantId, connectionId, "under-way", "under-way", DateTimeOffset.UtcNow.AddMinutes(2), Operation: IntegrationOperation.Manual, IsExplicitManualInvoiceDelivery: true);
        var command = new InvoiceDeliveryCommand(Package, "LINK", JsonSerializer.Serialize(new
        {
            shipmentPackageId = Package,
            orderNumber = "205412345678",
            invoiceNumber = "RVN2026000000001",
            invoiceLink = "https://panel.example.test/invoices/1/invoice.pdf",
            arrangementDate = "2026-12-01T12:00:00+03:00",
            contentType = "application/pdf"
        }), "hash");

        AdapterResult<InvoiceDeliveryResult> result;
        using (await TenantGate.BeginWriteAsync(db, tenantId, CancellationToken.None))
        {
            if (closing == Closing.BeforeTheFirstRead) await CloseAsync(tenantId);
            if (closing == Closing.StoreMadePassiveByHand)
            {
                await using var other = fixture.CreateContext();
                await other.PlatformConnections.Where(x => x.Id == connectionId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ConnectionStatus.Disabled));
            }
            result = await client.DeliverAsync(context, command, CancellationToken.None);
        }

        Assert.Equal((expected, links), (result.Value?.RawStatus ?? result.Error?.Code, store.Links));
        // The next one starts at the main lock again.
        if (closing != Closing.StoreMadePassiveByHand)
            await Assert.ThrowsAsync<TenantClosedException>(() => client.DeliverAsync(context, command, CancellationToken.None));
    }

    private async Task<(Guid TenantId, Guid ConnectionId)> SeedAsync(IDataProtectionProvider protection)
    {
        var tenant = ScheduledPolicyIsolationTests.NewTenant("tl-link");
        var connectionId = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(new PlatformConnection
        {
            Id = connectionId,
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = PlatformCodes.Hepsiburada,
            Environment = "PRODUCTION",
            DisplayName = "Hepsiburada test",
            ExternalStoreId = Guid.NewGuid().ToString("D"),
            Status = ConnectionStatus.Active,
            ApiVersion = "V1.0",
            SettingsJson = """{"ExternalWritesEnabled":true}"""
        });
        db.PlatformCredentials.Add(new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connectionId,
            CredentialType = "API_KEY",
            ProtectedPayload = BoundSecret.ProtectForConnection(protection.CreateProtector(BoundSecret.CredentialPurpose), tenant.Id, connectionId, """{"ApiKey":"test-key","ApiSecret":"test-secret"}"""),
            MaskedHint = "****",
            CreatedAt = fixture.Now
        });
        await db.SaveChangesAsync();
        return (tenant.Id, connectionId);
    }

    private async Task CloseAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        Assert.True(await new TenantLifecycleService(db, TimeProvider.System).CloseAsync(tenantId, Guid.CreateVersion7(), "test", "under-way", CancellationToken.None));
    }

    // Takes the link and shows the package as invoiced from then on.
    private sealed class Store(Func<Task> whileTheLinkIsSent) : HttpMessageHandler
    {
        public int Links { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put)
            {
                await whileTheLinkIsSent();
                Links++;
                return new(HttpStatusCode.NoContent) { RequestMessage = request };
            }
            var order = JsonSerializer.Serialize(new { packages = new[] { new { packageNumber = Package, hasInvoice = Links > 0 } } });
            return new(HttpStatusCode.OK) { Content = new StringContent(order, Encoding.UTF8, "application/json"), RequestMessage = request };
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
