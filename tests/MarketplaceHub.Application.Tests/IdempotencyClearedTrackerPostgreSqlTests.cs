using System.Text;
using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// IDEM-1: an endpoint that drops everything its context tracks (ChangeTracker.Clear: the credential save, the jobs and invoices a request
// runs itself) dropped the idempotency record too. Its outcome was never written: the key stayed IN_PROGRESS, then turned UNKNOWN.
[Collection("postgres-integration")]
public sealed class IdempotencyClearedTrackerPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Path = "/api/v1/variants/bulk-writes";
    private static readonly TokenHasher Hasher = new(Enumerable.Repeat((byte)6, 32).ToArray());

    [PostgreSqlTheory]
    [InlineData(StatusCodes.Status200OK)]
    [InlineData(StatusCodes.Status422UnprocessableEntity)]
    public async Task TheAnswerIsKept_AndARepeatOfTheKeyGetsItWithoutRunningTheActionAgain(int status)
    {
        await WithTenantAsync(async tenantId =>
        {
            var runs = 0;
            async Task Endpoint(HttpContext http, AppDbContext db)
            {
                runs++;
                db.ChangeTracker.Clear();
                http.Response.StatusCode = status;
                http.Response.Headers.ETag = "\"v7\"";
                http.Response.Headers.Location = "/api/v1/variants/7";
                await http.Response.WriteAsJsonAsync(new { run = runs });
            }
            var first = await SendAsync(tenantId, Endpoint);
            var record = Assert.Single(await RecordsAsync(tenantId));
            var again = await SendAsync(tenantId, Endpoint);

            Assert.Equal(1, runs);
            Assert.Equal((status, "{\"run\":1}"), (first.Status, first.Body));
            Assert.Equal((first.Status, first.Body, "\"v7\"", "/api/v1/variants/7"), (again.Status, again.Body, again.ETag, again.Location));
            Assert.Equal(("COMPLETED", (int?)status, first.Body, "\"v7\"", "/api/v1/variants/7"),
                (record.State, record.ResponseStatus, record.ResponseBody, record.ResponseETag, record.ResponseLocation));
            Assert.StartsWith("application/json", record.ResponseContentType, StringComparison.Ordinal);
            // The full replay window, not the ten-minute lease of a running request.
            Assert.True(record.ExpiresAt > DateTimeOffset.UtcNow.AddHours(23));
        });
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedRequestIsMarkedUnknownAtOnce(bool throws)
    {
        await WithTenantAsync(async tenantId =>
        {
            Task Endpoint(HttpContext http, AppDbContext db)
            {
                db.ChangeTracker.Clear();
                if (throws) throw new TimeoutException("endpoint");
                http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return Task.CompletedTask;
            }
            if (throws) await Assert.ThrowsAsync<TimeoutException>(() => SendAsync(tenantId, Endpoint));
            else Assert.Equal(StatusCodes.Status503ServiceUnavailable, (await SendAsync(tenantId, Endpoint)).Status);

            var record = Assert.Single(await RecordsAsync(tenantId));
            Assert.Equal(("UNKNOWN", (int?)null, (string?)null), (record.State, record.ResponseStatus, record.ResponseBody));
            Assert.True(record.ExpiresAt > DateTimeOffset.UtcNow.AddDays(6));
        });
    }

    // A panel reset deletes these rows, the running request's own among them: the request still succeeds and no row comes back.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecordDeletedDuringTheRequestDoesNotFailIt(bool clears)
    {
        await WithTenantAsync(async tenantId =>
        {
            var (status, body, _, _) = await SendAsync(tenantId, async (http, db) =>
            {
                Assert.Equal(1, await db.ApiIdempotencyRecords.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync());
                if (clears) db.ChangeTracker.Clear();
                await http.Response.WriteAsJsonAsync(new { reset = true });
            });

            Assert.Equal((StatusCodes.Status200OK, "{\"reset\":true}"), (status, body));
            Assert.Empty(await RecordsAsync(tenantId));
        });
    }

    private async Task<(int Status, string Body, string ETag, string Location)> SendAsync(Guid tenantId, Func<HttpContext, AppDbContext, Task> endpoint)
    {
        await using var db = fixture.CreateContext();
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = Path;
        context.Request.ContentType = "application/json";
        context.Request.Headers["Idempotency-Key"] = "cleared-key";
        context.Request.Body = new MemoryStream("{}"u8.ToArray());
        using var answer = new MemoryStream();
        context.Response.Body = answer;
        await new IdempotencyMiddleware(http => endpoint(http, db)).InvokeAsync(context, db, new Accessor(tenantId), TimeProvider.System, Hasher, IdempotencyAnswerMask.None);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(answer.ToArray()), context.Response.Headers.ETag.ToString(), context.Response.Headers.Location.ToString());
    }

    private async Task<List<ApiIdempotencyRecord>> RecordsAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await db.ApiIdempotencyRecords.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
    }

    private async Task WithTenantAsync(Func<Guid, Task> test)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ict-{Guid.NewGuid():N}", DisplayName = "ict", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            await seed.SaveChangesAsync();
        }
        try { await test(tenant.Id); }
        finally
        {
            await using var clean = fixture.CreateContext();
            await clean.ApiIdempotencyRecords.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    private sealed class Accessor(Guid tenantId) : ITenantContextAccessor
    {
        public TenantContext? Current { get; } = new(Guid.Empty, tenantId, "OWNER");
    }
}
