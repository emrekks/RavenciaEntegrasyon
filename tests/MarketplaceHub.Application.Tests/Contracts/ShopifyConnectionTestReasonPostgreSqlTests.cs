using System.Net;
using System.Text.Json;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The Shopify connection test names a missing permission only when Shopify refused one; a read that failed for another
// reason keeps the test's outcome (blocked, the same wait and error class) under its own code and words.
[Collection("postgres-integration")]
public sealed class ShopifyConnectionTestReasonPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Permissions = "Gerekli izinler: read_products, read_inventory, read_orders ve read_locations.";

    [PostgreSqlTheory]
    [InlineData("server-fault", "SHOPIFY_REQUIRED_READ_CAPABILITY")]
    [InlineData("quota", "SHOPIFY_REQUIRED_READ_CAPABILITY")]
    [InlineData("forbidden", "SHOPIFY_REQUIRED_READ_SCOPE")]
    [InlineData("missing-scope", "SHOPIFY_REQUIRED_READ_SCOPE")]
    public async Task A_failed_order_read_is_named_by_its_own_reason(string scenario, string code)
    {
        var run = new GoldenRun(fixture, "SHOPIFY", connectionStatus: "DRAFT");
        await run.SeedAsync();
        using var refused = JsonDocument.Parse("""{"errors":[{"message":"Access denied","path":["orders"],"extensions":{"code":"ACCESS_DENIED"}}]}""");
        var error = scenario switch
        {
            "server-fault" => ShopifyHttpClient.MapHttpError(HttpStatusCode.InternalServerError, ""),
            "quota" => ShopifyHttpClient.MapHttpError(HttpStatusCode.TooManyRequests, ""),
            "forbidden" => ShopifyHttpClient.MapHttpError(HttpStatusCode.Forbidden, ""),
            _ => ShopifyHttpClient.GraphQlError(refused.RootElement, 200, null)!
        };
        var note = $"GraphQL sipariş okuması doğrulanamadı: {error.SafeMessage}";
        CapabilityEvidence Evidence(string capability, string level, string text) =>
            new(capability, level, "2026-10", "PRODUCTION", "store", "https://shopify.dev", "1", null, null, text, null, JobGolden.Start);
        var port = new GoldenMarketplace();
        port.Answers["connection.Test"] = _ => AdapterResult<ConnectionIdentity>.Success(new("SHOPIFY", "PRODUCTION", "store", "2026-10", "scope"));
        port.Answers["connection.Discover"] = _ => AdapterResult<IReadOnlyList<CapabilityEvidence>>.Success(
            [Evidence(MarketplaceCapabilities.ProductRead, "SUPPORTED", "ok"), Evidence(MarketplaceCapabilities.OrderRead, "UNKNOWN", note)]);

        var result = await run.RunAsync("test", "SHOPIFY_CONNECTION_TEST", port, "{}", Guid.CreateVersion7());

        Assert.Equal((JobCompletionKind.Blocked, code, TimeSpan.FromMinutes(5), true), (result.Kind, result.ErrorCode, result.RetryAfter, result.BackOffConnection));
        Assert.StartsWith(note, result.ErrorSummary);
        Assert.Equal(code == "SHOPIFY_REQUIRED_READ_SCOPE", result.ErrorSummary!.Contains(Permissions, StringComparison.Ordinal));
        await using var db = fixture.CreateContext();
        var connection = await db.PlatformConnections.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == run.Connection.Id);
        Assert.Equal(("DRAFT", code, nameof(AdapterErrorClass.Authentication)), (connection.Status, connection.LastErrorCode, connection.LastErrorClass));
    }
}
