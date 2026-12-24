using System.Text;
using System.Text.Json;
using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A double click or a resend that overtakes its first attempt (write-flow review, 20 Dec 2026): two requests with the same
// Idempotency-Key reach the API at the same moment. Both find no record for the key, both try to hold it, and the unique
// index lets one in; the other is answered "still running" (409 IDEMPOTENCY_IN_PROGRESS), so the action runs once. The
// middleware's golden (IdempotencyMiddlewareGoldenPostgreSqlTests) leaves this race out; here both requests are held after
// their read until both are about to insert, so the insert race happens on every run, on the real index.
[Collection("postgres-integration")]
public sealed class IdempotencyMiddlewareRacePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Path = "/api/v1/variants/bulk-writes";
    private const string Body = "{\"reason\":\"race\",\"rows\":[]}";
    private static readonly TokenHasher Hasher = new(Enumerable.Repeat((byte)5, 32).ToArray());
    private static readonly Guid UserId = Guid.Parse("0e7d0000-0000-7000-8000-0000000000bb");

    [PostgreSqlFact]
    public async Task TwoRequestsWithTheSameKeyAtOnce_RunTheActionOnce_AndTheOtherIsAnsweredStillRunning()
    {
        var tenant = NewTenant();
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            await seed.SaveChangesAsync();
        }
        try
        {
            var meeting = new BothReserveAtOnce(parties: 2);
            var runs = 0;
            var answers = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
            {
                await using var db = fixture.CreateContextWith(meeting);
                var middleware = new IdempotencyMiddleware(async http =>
                {
                    Interlocked.Increment(ref runs);
                    http.Response.StatusCode = StatusCodes.Status200OK;
                    await http.Response.WriteAsJsonAsync(new { rows = Array.Empty<object>() });
                });
                var context = NewContext("race-key");
                await middleware.InvokeAsync(context, db, new TenantAccessor(tenant.Id), TimeProvider.System, Hasher, IdempotencyAnswerMask.None);
                return (context.Response.StatusCode, Code: ProblemCode(context));
            })));

            Assert.True(meeting.Met, "Both requests read the key before either held it.");
            Assert.Equal(1, runs);
            Assert.Equal(new[] { (200, (string?)null), (409, (string?)"IDEMPOTENCY_IN_PROGRESS") }, answers.OrderBy(answer => answer.StatusCode).ToArray());
            await using var check = fixture.CreateContext();
            var record = await check.ApiIdempotencyRecords.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Assert.Equal(("COMPLETED", (int?)200), (record.State, record.ResponseStatus));

            // A third attempt under the key after both answered replays the first answer and runs nothing.
            await using var again = fixture.CreateContext();
            var replay = NewContext("race-key");
            await new IdempotencyMiddleware(_ => { Interlocked.Increment(ref runs); return Task.CompletedTask; })
                .InvokeAsync(replay, again, new TenantAccessor(tenant.Id), TimeProvider.System, Hasher, IdempotencyAnswerMask.None);
            Assert.Equal((200, 1), (replay.Response.StatusCode, runs));
        }
        finally
        {
            await using var clean = fixture.CreateContext();
            await clean.ApiIdempotencyRecords.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    // VKC-1: the invoice confirmation clears the change tracker while it runs. Its answer is stored all the same (and an unknown outcome
    // when it throws), so the same key replays it instead of being answered "still running".
    [PostgreSqlTheory]
    [InlineData(false, "COMPLETED")]
    [InlineData(true, "UNKNOWN")]
    public async Task AnActionThatClearsTheChangeTracker_LeavesItsRecordSettled(bool throws, string state)
    {
        var tenant = NewTenant();
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var middleware = new IdempotencyMiddleware(async http =>
            {
                db.ChangeTracker.Clear();
                if (throws) throw new InvalidOperationException("action");
                await http.Response.WriteAsJsonAsync(new { queued = 1 });
            });
            var run = () => middleware.InvokeAsync(NewContext("cleared-key"), db, new TenantAccessor(tenant.Id), TimeProvider.System, Hasher, IdempotencyAnswerMask.None);
            if (throws) await Assert.ThrowsAsync<InvalidOperationException>(run);
            else await run();
            await using var check = fixture.CreateContext();
            Assert.Equal(state, (await check.ApiIdempotencyRecords.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).State);
        }
        finally
        {
            await using var clean = fixture.CreateContext();
            await clean.ApiIdempotencyRecords.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    // Holds every save that inserts an idempotency record until `parties` of them are waiting: each request has read the
    // key (and found nothing) by then, so their inserts meet on the unique index.
    private sealed class BothReserveAtOnce(int parties) : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrived;

        public bool Met => all.Task.IsCompletedSuccessfully;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<ApiIdempotencyRecord>().Any(entry => entry.State == EntityState.Added))
            {
                if (Interlocked.Increment(ref arrived) == parties) all.TrySetResult();
                await all.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            return result;
        }
    }

    private static string? ProblemCode(HttpContext context)
    {
        var stream = context.Response.Body;
        stream.Position = 0;
        var text = new StreamReader(stream, Encoding.UTF8).ReadToEnd();
        if (context.Response.StatusCode < 400 || text.Length == 0) return null;
        using var document = JsonDocument.Parse(text);
        return document.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private static DefaultHttpContext NewContext(string key)
    {
        var context = new DefaultHttpContext { TraceIdentifier = "race-trace" };
        context.Request.Method = "POST";
        context.Request.Path = Path;
        context.Request.ContentType = "application/json";
        context.Request.Headers["Idempotency-Key"] = key;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(Body));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static Tenant NewTenant() => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"idem-race-{Guid.NewGuid():N}",
        DisplayName = "idempotency race",
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Version = 1
    };

    private sealed class TenantAccessor(Guid tenantId) : ITenantContextAccessor
    {
        public TenantContext? Current { get; } = new(UserId, tenantId, "ADMIN");
    }
}
