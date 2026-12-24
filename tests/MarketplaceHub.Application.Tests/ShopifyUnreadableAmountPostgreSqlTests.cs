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
    [PostgreSqlTheory]
    [InlineData("currentTotalPriceSet", "ORDER_TOTAL_UNREADABLE", "toplam tutarı okunamadı")]
    [InlineData("currentTotalDiscountsSet", "ORDER_DISCOUNT_UNREADABLE", "indirim tutarı okunamadı")]
    [InlineData("totalRefundedSet", "ORDER_REFUND_UNREADABLE", "iadenin tutarı okunamadı")]
    [InlineData("createdAt", "ORDER_PACKAGE_INVALID", "beklenen bir alan eksik veya okunamadı")]
    public async Task AnOrderWithoutAReadableAmountIsRefusedByNameWithTheAmountNamedAndTheOthersAreRead(string field, string code, string said)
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
        var clients = new Answers(field);
        var authentication = new ShopifyAuthenticationHandler(db, protection, clients, NullLogger<ShopifyAuthenticationHandler>.Instance, new ShopifyTokenCache(TimeProvider.System));
        var shopify = new ShopifyHttpClient(clients, authentication, Options.Create(new ShopifyOptions()), TimeProvider.System, NullLogger<ShopifyHttpClient>.Instance, db, new ConfigurationBuilder().Build());
        var context = new AdapterContext(tenant.Id, connection.Id, "corr", "read", now.AddMinutes(1));

        var page = await shopify.PollAsync(context, new OrderPollWindow(now.AddDays(-1), now), new AdapterPageRequest(null, 10), CancellationToken.None);
        Assert.Equal(("2", 0m), (Assert.Single(page.Value!.Items).ExternalOrderId, page.Value.Items[0].NetAmount));
        var issue = Assert.Single(page.Value.Issues!);
        Assert.Equal((code, "1"), (issue.Code, issue.RereadOrderId));
        Assert.Contains("#1", issue.Message);
        Assert.Contains(said, issue.Message);
        // What Okunamayan Siparişler shows for the code names the same amount; the general text lists the amount among its examples.
        Assert.Contains(code == "ORDER_PACKAGE_INVALID" ? "para birimi, tutar, paket" : said, OrderQuarantinePolicy.Reason(code));

        var single = await shopify.GetAsync(context, "1", CancellationToken.None);
        Assert.Equal((AdapterErrorClass.ContractViolation, "SHOPIFY_ORDER_CONTRACT_INVALID"), (single.Error!.Class, single.Error.Code));
        Assert.Contains(said, single.Error.SafeMessage);
    }

    private sealed class Answers(string unreadable) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!["query"]!.GetValue<string>();
            // One field of #1 is unreadable; #2 is a free order, a real 0.
            var data = query.Contains("orders(first:", StringComparison.Ordinal)
                ? """{"orders":{"edges":[{"cursor":"a","node":""" + Order(1) + """},{"cursor":"b","node":""" + Order(2) + """}],"pageInfo":{"hasNextPage":false,"endCursor":null}}}"""
                : """{"order":""" + Order(1) + "}";
            return new(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent("{\"data\":" + data + "}", Encoding.UTF8, "application/json") };
        }

        private string Order(int id) => $$$"""
            {"id":"gid://shopify/Order/{{{id}}}","name":"#{{{id}}}","createdAt":{{{(id == 1 && unreadable == "createdAt" ? "null" : "\"2026-12-20T10:00:00Z\"")}}},"updatedAt":"2026-12-20T12:00:00Z","cancelledAt":null,
             "displayFinancialStatus":"PAID","email":null,"phone":null,
             "currentTotalPriceSet":{{{Money(id, "currentTotalPriceSet")}}},
             "totalDiscountsSet":{"shopMoney":{"amount":"0.00","currencyCode":"TRY"}},"currentTotalDiscountsSet":{{{Money(id, "currentTotalDiscountsSet")}}},
             "lineItems":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}},"fulfillments":[],"refunds":[{"id":"gid://shopify/Refund/9","createdAt":"2026-12-20T11:00:00Z","totalRefundedSet":{{{Money(id, "totalRefundedSet")}}},"refundLineItems":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null} } }]}
            """;

        private string Money(int id, string field) =>
            "{\"shopMoney\":{\"amount\":" + (id == 1 && unreadable == field ? "null" : "\"0.00\"") + ",\"currencyCode\":\"TRY\"}}";
    }
}
