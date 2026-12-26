using System.Text;
using System.Text.Json.Nodes;
using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Every way IdempotencyMiddleware.InvokeAsync answers, pinned as a golden before the method is broken into stages (method
// split plan, 14 Dec 2026): the requests it lets through untouched, every refusal (status and problem body), the stored
// record's state, response and expiry, the replay of a finished answer, the expiry sweep of an old record, legacy raw-key
// records, the 4xx "only the record is saved" rule, 5xx and throwing endpoints. A fixed clock keeps the expiries readable
// as offsets from the request time. The unique-key race (two requests inserting at once) is not scripted here.
[Collection("postgres-integration")]
public sealed class IdempotencyMiddlewareGoldenPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Path = "/api/v1/catalog/products";
    private const string Body = "{\"title\":\"golden\"}";
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
    private static readonly TokenHasher Hasher = new(Enumerable.Repeat((byte)7, 32).ToArray());
    private static readonly Guid UserId = Guid.Parse("0e7d0000-0000-7000-8000-0000000000aa");

    private sealed record Call(string Method = "POST", string Path = Path, string? Body = Body, string? Key = "golden-key", string? XKey = null,
        string? IfMatch = null, bool NoTenant = false, Func<HttpContext, AppDbContext, Task>? Endpoint = null);

    private sealed record Seed(string Route, string Key, string State, TimeSpan ExpiresIn, bool RawKey = false, string? BodyForHash = Body,
        int? ResponseStatus = null, string? ResponseBody = null);

    private static Task Created(HttpContext http, AppDbContext _)
    {
        http.Response.StatusCode = StatusCodes.Status201Created;
        http.Response.Headers.ETag = "\"v3\"";
        http.Response.Headers.Location = "/api/v1/catalog/products/42";
        return http.Response.WriteAsJsonAsync(new { id = 42, title = "golden" });
    }

    private static IEnumerable<(string Name, Seed[] Seeds, Call[] Calls)> Scenarios()
    {
        yield return ("get-passes-through", [], [new Call(Method: "GET", Endpoint: Created)]);
        yield return ("auth-path-passes-through", [], [new Call(Path: "/api/v1/auth/login", Endpoint: Created)]);
        yield return ("outside-api-passes-through", [], [new Call(Path: "/health", Endpoint: Created)]);
        yield return ("no-tenant-passes-through", [], [new Call(NoTenant: true, Endpoint: Created)]);
        yield return ("no-key-passes-through", [], [new Call(Key: null, Endpoint: Created)]);
        yield return ("conflicting-keys", [], [new Call(XKey: "other-key", Endpoint: Created)]);
        yield return ("same-key-both-headers", [], [new Call(XKey: "golden-key", Endpoint: Created)]);
        yield return ("key-too-long", [], [new Call(Key: new string('k', 257), Endpoint: Created)]);
        yield return ("key-at-limit", [], [new Call(Key: new string('k', 256), Endpoint: Created)]);
        yield return ("body-too-large", [], [new Call(Body: new string('a', 10 * 1024 * 1024 + 1), Endpoint: Created)]);
        yield return ("created-then-replayed", [], [new Call(Endpoint: Created), new Call(Endpoint: Created)]);
        yield return ("created-then-other-body", [], [new Call(Endpoint: Created), new Call(Body: "{\"title\":\"other\"}", Endpoint: Created)]);
        yield return ("created-then-other-if-match", [], [new Call(Endpoint: Created), new Call(IfMatch: "\"v2\"", Endpoint: Created)]);
        yield return ("created-then-path-in-other-case", [], [new Call(Endpoint: Created), new Call(Path: "/API/v1/Catalog//Products/", Endpoint: Created)]);
        yield return ("created-then-same-path-with-slashes", [], [new Call(Endpoint: Created), new Call(Path: "/api/v1/catalog//products/", Endpoint: Created)]);
        yield return ("secret-route-withheld", [], [new Call(Path: "/api/v1/settings/users", Endpoint: Created), new Call(Path: "/api/v1/settings/users", Endpoint: Created)]);
        yield return ("secret-route-refusal-replayed", [], [
            new Call(Path: "/api/v1/settings/users", Endpoint: Refused), new Call(Path: "/api/v1/settings/users", Endpoint: Refused)]);
        yield return ("not-json-body-not-stored", [], [new Call(Endpoint: Pdf), new Call(Endpoint: Pdf)]);
        yield return ("refused-saves-only-the-record", [], [new Call(Endpoint: RefusedAfterTracking)]);
        yield return ("server-error-unknown", [], [new Call(Endpoint: ServerError), new Call(Endpoint: ServerError)]);
        yield return ("endpoint-throws-unknown", [], [new Call(Endpoint: Throws), new Call(Endpoint: Created)]);
        yield return ("bad-request-forgets-the-key", [], [new Call(Endpoint: BadRequest), new Call(Endpoint: Created)]);
        // A key belongs to the path it was issued for (B23): refused on another, free again once its record's day is over.
        yield return ("key-of-another-path-refused", [], [new Call(Endpoint: Created), new Call(Path: "/api/v1/catalog/brands", Endpoint: Created)]);
        yield return ("key-running-on-another-path-refused", [new Seed("/api/v1/catalog/brands", "golden-key", "IN_PROGRESS", TimeSpan.FromMinutes(5))], [new Call(Endpoint: Created)]);
        yield return ("key-of-another-path-expired", [new Seed("/api/v1/catalog/brands", "golden-key", "COMPLETED", TimeSpan.FromMinutes(-1), ResponseStatus: 201, ResponseBody: "{}")],
            [new Call(Endpoint: Created)]);
        yield return ("expired-completed-runs-again", [new Seed(Path, "golden-key", "COMPLETED", TimeSpan.FromMinutes(-1), ResponseStatus: 201, ResponseBody: "{}")],
            [new Call(Endpoint: Created)]);
        yield return ("expired-in-progress-becomes-unknown", [new Seed(Path, "golden-key", "IN_PROGRESS", TimeSpan.FromMinutes(-1))], [new Call(Endpoint: Created)]);
        yield return ("running-in-progress", [new Seed(Path, "golden-key", "IN_PROGRESS", TimeSpan.FromMinutes(5))], [new Call(Endpoint: Created)]);
        yield return ("unknown-record", [new Seed(Path, "golden-key", "UNKNOWN", TimeSpan.FromDays(3), ResponseStatus: 500)], [new Call(Endpoint: Created)]);
        yield return ("raw-route-other-case-reused", [new Seed("/api/v1/Catalog/Products/", "golden-key", "COMPLETED", TimeSpan.FromHours(5), ResponseStatus: 200, ResponseBody: "{\"old\":true}")],
            [new Call(Path: "/api/v1/Catalog/Products/", Endpoint: Created)]);
        yield return ("raw-route-completed-replayed", [new Seed("/api/v1/catalog/products/", "golden-key", "COMPLETED", TimeSpan.FromHours(5), ResponseStatus: 200, ResponseBody: "{\"old\":true}")],
            [new Call(Path: "/api/v1/catalog/products/", Endpoint: Created)]);
        yield return ("legacy-raw-key-running", [new Seed(Path, "golden-key", "IN_PROGRESS", TimeSpan.FromMinutes(5), RawKey: true, BodyForHash: "old digest")], [new Call(Endpoint: Created)]);
        yield return ("legacy-raw-key-lease-over", [new Seed(Path, "golden-key", "IN_PROGRESS", TimeSpan.FromMinutes(-5), RawKey: true)], [new Call(Endpoint: Created)]);
        yield return ("legacy-raw-key-unknown", [new Seed(Path, "golden-key", "UNKNOWN", TimeSpan.FromDays(2), RawKey: true, ResponseStatus: 502)], [new Call(Endpoint: Created)]);
        yield return ("legacy-raw-key-completed-ignored", [new Seed(Path, "golden-key", "COMPLETED", TimeSpan.FromHours(2), RawKey: true, ResponseStatus: 200, ResponseBody: "{}")],
            [new Call(Endpoint: Created)]);
    }

    private static Task Refused(HttpContext http, AppDbContext _)
    {
        http.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
        return http.Response.WriteAsJsonAsync(new { code = "VALIDATION" }, (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json");
    }

    private static Task Pdf(HttpContext http, AppDbContext _)
    {
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = "application/pdf";
        return http.Response.WriteAsync("%PDF-1.7");
    }

    private static Task RefusedAfterTracking(HttpContext http, AppDbContext db)
    {
        db.Tenants.Add(NewTenant("tracked-by-refused-endpoint"));
        http.Response.StatusCode = StatusCodes.Status409Conflict;
        return http.Response.WriteAsJsonAsync(new { code = "CONFLICT" });
    }

    private static Task ServerError(HttpContext http, AppDbContext _)
    {
        http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return http.Response.WriteAsJsonAsync(new { code = "DOWN" });
    }

    private static Task Throws(HttpContext http, AppDbContext db)
    {
        db.Tenants.Add(NewTenant("tracked-by-throwing-endpoint"));
        throw new InvalidOperationException("golden: endpoint failed");
    }

    private static Task BadRequest(HttpContext http, AppDbContext _) => throw new BadHttpRequestException("golden: unreadable body");

    [PostgreSqlFact]
    public async Task EveryAnswerOfTheMiddleware_MatchesTheGolden()
    {
        var results = new List<object>();
        foreach (var (name, seeds, calls) in Scenarios()) results.Add(await RunAsync(name, seeds, calls));
        ContractFixture.MatchesGolden("Idempotency/idempotency-middleware.golden.json", results);
    }

    private async Task<object> RunAsync(string name, Seed[] seeds, Call[] calls)
    {
        var tenant = NewTenant($"idem-{name}");
        var trackedCodes = new[] { "tracked-by-refused-endpoint", "tracked-by-throwing-endpoint" };
        try
        {
            await using (var seedDb = fixture.CreateContext())
            {
                seedDb.Tenants.Add(tenant);
                foreach (var seed in seeds)
                {
                    seedDb.ApiIdempotencyRecords.Add(new ApiIdempotencyRecord
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenant.Id,
                        RouteTemplate = seed.Route,
                        IdempotencyKey = seed.RawKey ? seed.Key : IdempotencyRequestDigest.StoredKey(UserId, seed.Key),
                        RequestHash = await IdempotencyRequestDigest.RequestHashAsync(Hasher, "POST", Path, string.Empty, string.Empty, "application/json",
                            Encoding.UTF8.GetBytes(seed.BodyForHash ?? string.Empty), CancellationToken.None),
                        State = seed.State,
                        ResponseStatus = seed.ResponseStatus,
                        ResponseBody = seed.ResponseBody,
                        ResponseContentType = seed.ResponseBody is null ? null : "application/json",
                        CreatedAt = Now.AddHours(-30),
                        ExpiresAt = Now.Add(seed.ExpiresIn)
                    });
                }
                await seedDb.SaveChangesAsync();
            }

            var answers = new List<object>();
            foreach (var call in calls)
            {
                await using var db = fixture.CreateContext();
                var endpointRuns = 0;
                var middleware = new IdempotencyMiddleware(http =>
                {
                    endpointRuns++;
                    return (call.Endpoint ?? Created)(http, db);
                });
                var context = NewContext(call);
                string? thrown = null;
                try
                {
                    await middleware.InvokeAsync(context, db, new TenantAccessor(call.NoTenant ? null : tenant.Id), new FixedClock(Now), Hasher, IdempotencyAnswerMask.None);
                }
                catch (Exception exception)
                {
                    thrown = exception.GetType().Name;
                }
                answers.Add(new
                {
                    EndpointRuns = endpointRuns,
                    Thrown = thrown,
                    context.Response.StatusCode,
                    context.Response.ContentType,
                    ETag = context.Response.Headers.ETag.ToString(),
                    Location = context.Response.Headers.Location.ToString(),
                    ResponseBody = ReadBody(context),
                    StillTracked = db.ChangeTracker.Entries().Select(entry => $"{entry.Entity.GetType().Name}:{entry.State}").Order(StringComparer.Ordinal).ToList()
                });
            }

            await using var check = fixture.CreateContext();
            var rows = (await check.ApiIdempotencyRecords.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync())
                .OrderBy(x => x.CreatedAt).ThenBy(x => x.RouteTemplate, StringComparer.Ordinal)
                .Select(x => new
                {
                    x.RouteTemplate,
                    Key = x.IdempotencyKey == "golden-key" ? "raw" : x.IdempotencyKey == IdempotencyRequestDigest.StoredKey(UserId, "golden-key") ? "user-scoped" : "other",
                    RequestHash = x.RequestHash.Length > 12 ? x.RequestHash[..12] : x.RequestHash,
                    x.State,
                    x.ResponseStatus,
                    x.ResponseBody,
                    x.ResponseContentType,
                    x.ResponseETag,
                    x.ResponseLocation,
                    x.ResourceId,
                    x.JobId,
                    CreatedAt = (x.CreatedAt - Now).ToString(),
                    ExpiresAt = (x.ExpiresAt - Now).ToString()
                }).ToList();
            var trackedTenantsSaved = await check.Tenants.CountAsync(x => trackedCodes.Contains(x.DisplayName) && x.CreatedAt == Now);
            return new { Name = name, Answers = answers, Records = rows, TrackedTenantsSaved = trackedTenantsSaved };
        }
        finally
        {
            await using var clean = fixture.CreateContext();
            await clean.ApiIdempotencyRecords.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await clean.Tenants.Where(x => x.Id == tenant.Id || (trackedCodes.Contains(x.DisplayName) && x.CreatedAt == Now)).ExecuteDeleteAsync();
        }
    }

    private static object? ReadBody(HttpContext context)
    {
        var stream = context.Response.Body;
        stream.Position = 0;
        var text = new StreamReader(stream, Encoding.UTF8).ReadToEnd();
        if (text.Length == 0) return null;
        try { return JsonNode.Parse(text); }
        catch (System.Text.Json.JsonException) { return text; }
    }

    private static DefaultHttpContext NewContext(Call call)
    {
        var context = new DefaultHttpContext { TraceIdentifier = "golden-trace" };
        context.Request.Method = call.Method;
        context.Request.Path = call.Path;
        context.Request.ContentType = "application/json";
        if (call.Key is not null) context.Request.Headers["Idempotency-Key"] = call.Key;
        if (call.XKey is not null) context.Request.Headers["X-Idempotency-Key"] = call.XKey;
        if (call.IfMatch is not null) context.Request.Headers.IfMatch = call.IfMatch;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(call.Body ?? string.Empty));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static Tenant NewTenant(string name) => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"idem-{Guid.NewGuid():N}",
        DisplayName = name,
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = Now,
        UpdatedAt = Now,
        Version = 1
    };

    private sealed class TenantAccessor(Guid? tenantId) : ITenantContextAccessor
    {
        public TenantContext? Current { get; } = tenantId is { } id ? new(UserId, id, "ADMIN") : null;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
