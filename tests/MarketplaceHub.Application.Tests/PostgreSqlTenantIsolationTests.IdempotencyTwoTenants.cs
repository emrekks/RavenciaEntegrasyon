using System.Text;
using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// IdempotencyMiddleware between two tenants. The requests are equal in everything but the tenant (the same person signed into two
// workspaces: user, key, path and body), with the global tenant filter off (the middleware's own conditions) and on (as live).
public sealed partial class PostgreSqlTenantIsolationTests
{
    private const string TwoTenantPath = "/api/v1/catalog/products";
    private const string TwoTenantKey = "two-tenants-one-key";

    // Sends the request for a tenant; its endpoint answers 201 with the tenant's own body. Returns the answer and whether the endpoint ran.
    private async Task<(int Status, string Body, bool Replayed, bool Ran)> SendIdempotentAsync(Guid tenantId, string answer, bool tenantFilter)
    {
        var ran = false;
        var http = NewIdempotencyHttpContext(TwoTenantPath, TwoTenantKey, "{}");
        var middleware = new IdempotencyMiddleware(context =>
        {
            ran = true;
            context.Response.StatusCode = StatusCodes.Status201Created;
            return context.Response.WriteAsJsonAsync(new { answer });
        });
        await using var db = ContextOf(tenantId, tenantFilter);
        await middleware.InvokeAsync(http, db, new FixedTenantContextAccessor(tenantId), fixture.TimeProvider, IdempotencyTestHasher, IdempotencyAnswerMask.None);
        http.Response.Body.Position = 0;
        using var reader = new StreamReader(http.Response.Body, Encoding.UTF8);
        return (http.Response.StatusCode, await reader.ReadToEndAsync(), http.Response.Headers["Idempotency-Replayed"] == "true", ran);
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdempotencyMiddleware_NeverReplaysAnotherTenantsAnswer(bool tenantFilter)
    {
        var tenant = NewTenant("idempotency-replay-a");
        var otherTenant = NewTenant("idempotency-replay-b");
        try
        {
            await using (var setup = fixture.CreateContext())
            {
                setup.Tenants.AddRange(tenant, otherTenant);
                await setup.SaveChangesAsync();
            }

            Assert.Equal((201, """{"answer":"a"}""", false, true), await SendIdempotentAsync(tenant.Id, "a", tenantFilter));
            // The other tenant's request is a request of its own: it runs and gets its own answer.
            Assert.Equal((201, """{"answer":"b"}""", false, true), await SendIdempotentAsync(otherTenant.Id, "b", tenantFilter));
            // Each tenant's repeat replays its own answer.
            Assert.Equal((201, """{"answer":"a"}""", true, false), await SendIdempotentAsync(tenant.Id, "a again", tenantFilter));
            Assert.Equal((201, """{"answer":"b"}""", true, false), await SendIdempotentAsync(otherTenant.Id, "b again", tenantFilter));
        }
        finally
        {
            await DeleteIdempotencyRecordsAndTenantsAsync(tenant.Id, otherTenant.Id);
        }
    }

    // A record under the raw key (written before keys were scoped to the user) stops a repeat in its own tenant only.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdempotencyMiddleware_AnotherTenantsUnfinishedRequestHoldsNothingBack(bool tenantFilter)
    {
        var tenant = NewTenant("idempotency-legacy-a");
        var otherTenant = NewTenant("idempotency-legacy-b");
        var unfinished = NewIdempotencyRecord(tenant.Id, TwoTenantPath, TwoTenantKey);
        try
        {
            await using (var setup = fixture.CreateContext())
            {
                setup.Tenants.AddRange(tenant, otherTenant);
                setup.ApiIdempotencyRecords.Add(unfinished);
                await setup.SaveChangesAsync();
            }

            Assert.Equal((201, """{"answer":"b"}""", false, true), await SendIdempotentAsync(otherTenant.Id, "b", tenantFilter));
            var held = await SendIdempotentAsync(tenant.Id, "a", tenantFilter);
            Assert.Equal((StatusCodes.Status409Conflict, false), (held.Status, held.Ran));
            Assert.Contains("IDEMPOTENCY_IN_PROGRESS", held.Body, StringComparison.Ordinal);

            await using var check = fixture.CreateContext();
            var records = await check.ApiIdempotencyRecords.AsNoTracking().Where(x => x.TenantId == tenant.Id || x.TenantId == otherTenant.Id)
                .Select(x => new { x.TenantId, x.State }).ToListAsync();
            Assert.Equal(new[] { (tenant.Id, "IN_PROGRESS"), (otherTenant.Id, "COMPLETED") }.Order(), records.Select(x => (x.TenantId, x.State)).Order());
        }
        finally
        {
            await DeleteIdempotencyRecordsAndTenantsAsync(tenant.Id, otherTenant.Id);
        }
    }
}
