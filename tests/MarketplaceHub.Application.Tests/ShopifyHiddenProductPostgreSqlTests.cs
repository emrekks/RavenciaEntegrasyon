using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L05-5 (owner, 23 Dec 2026): a product the owner hid from the Online Store stays hidden when the panel sends it again or
// checks it; the send that creates a product publishes it, and so does the resend of one that stopped at its publication.
[Collection("postgres-integration")]
public sealed class ShopifyHiddenProductPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Payload = """
        {"handle":"ravencia-model-x","status":"ACTIVE","metafields":[{"namespace":"marketplacehub","key":"ravencia_family_key","value":"FAM"},{"namespace":"marketplacehub","key":"payload_hash","value":"NEW"}],
         "variants":[{"sku":"SKU-1","inventoryQuantity":3}]}
        """;

    [PostgreSqlTheory]
    [InlineData("new", true, true)]
    [InlineData("changed", true, false)]
    [InlineData("unchanged", false, false)]
    [InlineData("publish-only", false, true)]
    [InlineData("half-published", true, true)]
    public async Task OnlyTheSendThatCreatesTheProductPublishesIt(string scenario, bool writes, bool publishes)
    {
        var shop = new Shop { Exists = scenario != "new", StoredHash = scenario == "unchanged" ? "NEW" : "OLD" };
        await using var db = fixture.CreateContext();
        var (client, context) = await ClientAsync(db, shop);

        var result = await client.CreateAsync(context, new ProductPublication(Guid.NewGuid(), "NEW", scenario switch
        {
            "publish-only" => ShopifyHttpClient.MarkPublishOnly(Payload),
            "half-published" => ShopifyHttpClient.MarkPublishOnly(Payload, ShopifyHttpClient.FinishPublicationKey),
            _ => Payload
        }), CancellationToken.None);

        Assert.True(result.IsSuccess, $"{result.Error?.Code} {result.Error?.SafeMessage}");
        Assert.Equal((writes, publishes), (shop.Asked("productSet("), shop.Asked("publishablePublish(")));
    }

    // A send of the product (another colour card, or Güncelle) finishes the publication an earlier one left half done, until a
    // send was accepted or a check saw the product in the store: hidden after that, it was hidden by the owner.
    [PostgreSqlTheory]
    [InlineData("stopped", true)]
    [InlineData("never-stopped", false)]
    [InlineData("other-product", false)]
    [InlineData("finished-by-send", false)]
    [InlineData("seen-by-check", false)]
    [InlineData("hidden-by-check", true)]
    public async Task ALaterSendFinishesOnlyAPublicationLeftHalfDone(string story, bool finishes)
    {
        await using var db = fixture.CreateContext();
        var (tenantId, connectionId) = await StoreAsync(db);
        var profileId = Guid.NewGuid();
        var stoppedAt = DateTimeOffset.UtcNow.AddHours(-2);
        var stopped = Job(tenantId, connectionId, MarketplaceJobTypes.ProductCreate, stoppedAt, "product-create:x", Send(profileId, story == "other-product" ? Payload.Replace("model-x", "model-y", StringComparison.Ordinal) : Payload));
        stopped.Status = JobStatus.Blocked;
        db.IntegrationJobs.Add(stopped);
        if (story == "finished-by-send") db.IntegrationJobs.Add(Job(tenantId, connectionId, MarketplaceJobTypes.ProductCreate, stoppedAt.AddHours(1), "product-create:y", Send(Guid.NewGuid(), Payload, stoppedAt.AddHours(1))));
        if (story is "seen-by-check" or "hidden-by-check")
        {
            var check = Job(tenantId, connectionId, MarketplaceJobTypes.ProductApprovalReconcile, stoppedAt.AddHours(1), $"product-approval:{connectionId:N}:{profileId:N}:hash", "{}");
            check.LastErrorCode = story == "hidden-by-check" ? ProductApprovalReconciler.ShopifyHiddenCode : null;
            db.IntegrationJobs.Add(check);
        }
        await db.SaveChangesAsync();
        if (story != "never-stopped")
        {
            db.JobAttempts.Add(new JobAttempt { Id = Guid.NewGuid(), TenantId = tenantId, JobId = stopped.Id, AttemptNumber = 1, StartedAt = stoppedAt, CompletedAt = stoppedAt, ErrorCode = ShopifyHttpClient.PublishFailedCode, ErrorSummary = "Yayına alınamadı" });
            await db.SaveChangesAsync();
        }

        var sent = await ShopifyPublicationHistory.WithUnfinishedPublicationAsync(db, tenantId, connectionId, Payload, CancellationToken.None);

        Assert.Equal(finishes, sent.Contains(ShopifyHttpClient.FinishPublicationKey, StringComparison.Ordinal));
    }

    // Two workers: the check may run on the one that did not send, so what was sent lately is read from the jobs.
    [PostgreSqlTheory]
    [InlineData(-5, "SKU-1", true)]
    [InlineData(-15, "SKU-1", false)]
    [InlineData(-5, "SKU-2", false)]
    public async Task ACheckSoonAfterASendOfTheProductDoesNotCallItHidden(int minutes, string sku, bool lately)
    {
        await using var db = fixture.CreateContext();
        var (tenantId, connectionId) = await StoreAsync(db);
        var now = DateTimeOffset.UtcNow;
        db.IntegrationJobs.Add(Job(tenantId, connectionId, MarketplaceJobTypes.ProductCreate, now.AddMinutes(minutes), "product-create:x", Send(Guid.NewGuid(), Payload, now.AddMinutes(minutes))));
        await db.SaveChangesAsync();

        Assert.Equal(lately, await ShopifyPublicationHistory.SentLatelyAsync(db, tenantId, connectionId, [sku], now, CancellationToken.None));
    }

    private static async Task<(Guid TenantId, Guid ConnectionId)> StoreAsync(AppDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"hidden-{Guid.NewGuid():N}", DisplayName = "hidden", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = ShopifyOrderCsvSeed.Connection(tenant.Id);
        db.AddRange(tenant, connection);
        await db.SaveChangesAsync();
        return (tenant.Id, connection.Id);
    }

    private static string Send(Guid profileId, string payload, DateTimeOffset? acceptedAt = null) => JsonSerializer.Serialize(new ProductPublicationJobPayload(Guid.NewGuid(), Guid.NewGuid(), profileId,
        acceptedAt is null ? "SUBMIT" : "POLL", "HASH", payload, acceptedAt is null ? null : ShopifyHttpClient.EncodeCompletedOperation([new RemoteOperationLine("SKU-1", true, "1", null, false, "COMPLETED")]), acceptedAt));

    private static IntegrationJob Job(Guid tenantId, Guid connectionId, string type, DateTimeOffset at, string dedup, string payload) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        JobType = type,
        ResourceType = "product",
        OperationType = "publish",
        TriggerType = "user",
        PayloadJson = payload,
        PayloadVersion = 1,
        PayloadHash = "HASH",
        JobDedupKey = dedup,
        EffectIdempotencyKey = $"{dedup}:{Guid.NewGuid():N}",
        Status = JobStatus.Succeeded,
        CorrelationId = "corr",
        CreatedAt = at,
        AvailableAt = at,
        CompletedAt = at
    };

    [PostgreSqlFact]
    public async Task TheStatusCheckTellsAHiddenProductAndLeavesItHidden()
    {
        var shop = new Shop { Exists = true };
        await using var db = fixture.CreateContext();
        var (client, context) = await ClientAsync(db, shop);

        var result = await client.GetPublicationStatusAsync(context, "SKU-1", CancellationToken.None);

        Assert.Equal(("APPROVED", true), (result.Value!.Status, result.Value.Hidden));
        Assert.False(shop.Asked("publishablePublish("));
    }

    // Every write switch and permission is on: what is not published is left alone by the rule, not by a closed switch.
    private static async Task<(ShopifyHttpClient Client, AdapterContext Context)> ClientAsync(AppDbContext db, Shop shop)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"hidden-{Guid.NewGuid():N}", DisplayName = "hidden", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = ShopifyOrderCsvSeed.Connection(tenant.Id);
        connection.SettingsJson = """{"ExternalWritesEnabled":true}""";
        var protection = new EphemeralDataProtectionProvider();
        db.AddRange(tenant, connection, new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            CredentialType = "SHOPIFY",
            ProtectedPayload = BoundSecret.ProtectForConnection(protection.CreateProtector(BoundSecret.CredentialPurpose), tenant.Id, connection.Id, """{"AccessToken":"fake-access-token"}"""),
            MaskedHint = "***",
            CreatedAt = now
        });
        foreach (var code in new[] { MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite })
            db.PlatformCapabilities.Add(new PlatformCapability { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, Code = code, SupportLevel = CapabilitySupportLevel.Supported, ApiVersion = connection.ApiVersion, Environment = connection.Environment, StoreScope = connection.ExternalStoreId, SourceUrl = $"https://{CapabilityEvidencePolicy.OfficialDocumentationHost("SHOPIFY")}/docs", VerifiedAt = now });
        await db.SaveChangesAsync();
        var authentication = new ShopifyAuthenticationHandler(db, protection, shop, NullLogger<ShopifyAuthenticationHandler>.Instance, new ShopifyTokenCache(TimeProvider.System));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        return (new ShopifyHttpClient(shop, authentication, Options.Create(new ShopifyOptions()), TimeProvider.System, NullLogger<ShopifyHttpClient>.Instance, db, configuration),
            new AdapterContext(tenant.Id, connection.Id, "corr", "send", now.AddMinutes(1), Operation: IntegrationOperation.Manual));
    }

    // A store with one location, one Online Store and, when it Exists, the active product hidden from it.
    private sealed class Shop : HttpMessageHandler, IHttpClientFactory
    {
        private const string product = "gid://shopify/Product/9";
        private readonly List<string> queries = [];
        public bool Exists { get; init; }
        public string StoredHash { get; init; } = "OLD";
        public bool Asked(string field) => queries.Any(query => query.Contains(field, StringComparison.Ordinal));
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!["query"]!.GetValue<string>();
            queries.Add(query);
            const string variants = """ "variants":{"nodes":[{"id":"gid://shopify/ProductVariant/1","sku":"SKU-1"}],"pageInfo":{"hasNextPage":false}},"media":{"nodes":[]} """;
            var data = query.Contains("productByIdentifier", StringComparison.Ordinal)
                ? Exists ? $$$"""{"productByIdentifier":{"id":"{{{product}}}","status":"ACTIVE","owner":{"value":"FAM"},"payloadHash":{"value":"{{{StoredHash}}}"},{{{variants}}}}}""" : """{"productByIdentifier":null}"""
                : query.Contains("locations(", StringComparison.Ordinal) ? """{"locations":{"nodes":[{"id":"gid://shopify/Location/1","isActive":true}],"pageInfo":{"hasNextPage":false}}}"""
                : query.Contains("publications(", StringComparison.Ordinal) ? """{"publications":{"nodes":[{"id":"gid://shopify/Publication/1","channels":{"nodes":[{"name":"Online Store","handle":"online_store"}]}}],"pageInfo":{"hasNextPage":false}}}"""
                : query.Contains("productSet(", StringComparison.Ordinal) ? $$$"""{"productSet":{"product":{"id":"{{{product}}}","status":"ACTIVE",{{{variants}}}},"userErrors":[]}}"""
                : query.Contains("publishablePublish(", StringComparison.Ordinal) ? $$$"""{"publishablePublish":{"publishable":{"id":"{{{product}}}"},"userErrors":[]}}"""
                : $$$"""{"productVariants":{"nodes":[{"id":"gid://shopify/ProductVariant/1","sku":"SKU-1","product":{"id":"{{{product}}}","status":"ACTIVE","handle":"ravencia-model-x","publishedOnPublication":false}}]}}""";
            return new(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent("{\"data\":" + data + "}", Encoding.UTF8, "application/json") };
        }
    }
}
