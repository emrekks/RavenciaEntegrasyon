using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// An order whose total Shopify sends without an amount the panel can read: the page goes on without it and names it for the
// re-read list, and a read by its number is a contract error. It is never stored with 0. The real ShopifyHttpClient runs
// against answers kept here; nothing leaves the test.
[Collection("postgres-integration")]
public sealed class ShopifyUnreadableAmountPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task AnOrderWithoutAReadableTotalIsRefusedByNameAndTheOthersAreRead()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"amount-{Guid.NewGuid():N}", DisplayName = "amount", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = ShopifyOrderCsvSeed.Connection(tenant.Id);
        var protection = new EphemeralDataProtectionProvider();
        await using var db = fixture.CreateContext();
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
        await db.SaveChangesAsync();
        var clients = new Answers();
        var authentication = new ShopifyAuthenticationHandler(db, protection, clients, NullLogger<ShopifyAuthenticationHandler>.Instance, new ShopifyTokenCache(TimeProvider.System));
        var shopify = new ShopifyHttpClient(clients, authentication, Options.Create(new ShopifyOptions()), TimeProvider.System, NullLogger<ShopifyHttpClient>.Instance, db, new ConfigurationBuilder().Build());
        var context = new AdapterContext(tenant.Id, connection.Id, "corr", "read", now.AddMinutes(1));

        var page = await shopify.PollAsync(context, new OrderPollWindow(now.AddDays(-1), now), new AdapterPageRequest(null, 10), CancellationToken.None);
        Assert.Equal(("2", 0m), (Assert.Single(page.Value!.Items).ExternalOrderId, page.Value.Items[0].NetAmount));
        var issue = Assert.Single(page.Value.Issues!);
        Assert.Equal(("ORDER_PACKAGE_INVALID", "1"), (issue.Code, issue.RereadOrderId));
        Assert.Contains("#1", issue.Message);

        var single = await shopify.GetAsync(context, "1", CancellationToken.None);
        Assert.Equal((AdapterErrorClass.ContractViolation, "SHOPIFY_ORDER_CONTRACT_INVALID"), (single.Error!.Class, single.Error.Code));
    }

    private sealed class Answers : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!["query"]!.GetValue<string>();
            // #1 has no amount; #2 is a free order, a real 0.
            var data = query.Contains("orders(first:", StringComparison.Ordinal)
                ? """{"orders":{"edges":[{"cursor":"a","node":""" + Order(1, "null") + """},{"cursor":"b","node":""" + Order(2, "\"0.00\"") + """}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}"""
                : """{"order":""" + Order(1, "null") + "}";
            return new(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent("{\"data\":" + data + "}", Encoding.UTF8, "application/json") };
        }

        private static string Order(int id, string total) => $$$"""
            {"id":"gid://shopify/Order/{{{id}}}","name":"#{{{id}}}","createdAt":"2026-12-20T10:00:00Z","updatedAt":"2026-12-20T12:00:00Z","cancelledAt":null,
             "displayFinancialStatus":"PAID","email":null,"phone":null,
             "currentTotalPriceSet":{"shopMoney":{"amount":{{{total}}},"currencyCode":"TRY"}},
             "totalDiscountsSet":{"shopMoney":{"amount":"0.00","currencyCode":"TRY"}},"currentTotalDiscountsSet":{"shopMoney":{"amount":"0.00","currencyCode":"TRY"}},
             "lineItems":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}},"fulfillments":[],"refunds":[]}
            """;
    }
}
