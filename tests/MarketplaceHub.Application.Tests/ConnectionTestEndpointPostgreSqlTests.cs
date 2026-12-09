using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-007 F0/F1 (9 Dec 2026): POST /connections/{id}/test-jobs through the real API pipeline on PostgreSQL, against a
// scripted marketplace (and e-invoice provider). F0 pinned today's answer (status, body, what the test leaves on the
// connection, no job row); F1 keeps every answer and adds the job row: the test is queued as a job of the connection,
// leased by the request (the worker cannot take it a second time) and closed with the test's own outcome.
[Collection("postgres-integration")]
public sealed class ConnectionTestEndpointPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    public enum Outcome { Pass, Refuse, Timeout, Remote5xx }

    private sealed class Calls
    {
        public int Tests;
        public int Discoveries;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Gate;
    }

    private WebApplicationFactory<SessionAuthMiddleware> Host(Outcome outcome, Calls calls) => fixture.Host!.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
    {
        services.RemoveAll<IConnectionPort>();
        services.AddScoped<IConnectionPort>(_ => new ScriptedMarketplace(outcome, calls));
        services.RemoveAll<IInvoiceProviderPort>();
        services.AddScoped<IInvoiceProviderPort>(_ => new ScriptedProvider(outcome, calls));
    }));

    private async Task<(HttpClient Client, string Csrf)> SignInAsync(WebApplicationFactory<SessionAuthMiddleware> host, MembershipRole role)
    {
        var client = host.CreateClient();
        var csrf = await fixture.Host!.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(role), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf);
    }

    private static HttpRequestMessage TestRequest(Guid connectionId, string csrf, bool key = true)
    {
        var request = ApiTestHost.Json(HttpMethod.Post, $"/api/v1/connections/{connectionId:D}/test-jobs", csrf, rawBody: "{}");
        if (key) request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    private async Task<Guid> SeedConnectionAsync(string platformCode, string status = "DRAFT", string? lastErrorCode = "OLD_ERROR")
    {
        var now = DateTimeOffset.UtcNow;
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platformCode,
            Environment = "PRODUCTION",
            DisplayName = $"{platformCode} bağlantı testi",
            ExternalStoreId = $"ct{Guid.NewGuid():N}"[..16],
            Status = status,
            ApiVersion = "V2",
            SettingsJson = "{}",
            LastTestedAt = now.AddDays(-2),
            LastErrorCode = lastErrorCode,
            LastErrorClass = lastErrorCode is null ? null : "Authentication",
            Version = 1
        };
        await using var db = NewContext();
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        return connection.Id;
    }

    private static AppDbContext NewContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).Options);

    private async Task DeleteConnectionAsync(Guid connectionId)
    {
        await using var db = NewContext();
        await db.JobAttempts.Where(x => db.IntegrationJobs.Any(job => job.Id == x.JobId && job.ConnectionId == connectionId)).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == fixture.TenantId && db.IntegrationJobs.Any(job => job.ConnectionId == connectionId && x.AggregateId == job.Id)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => x.ConnectionId == connectionId).ExecuteDeleteAsync();
        await db.PlatformCapabilities.Where(x => x.ConnectionId == connectionId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(x => x.ConnectionId == connectionId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(x => x.ConnectionId == connectionId).ExecuteDeleteAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.connection_backoffs WHERE \"ConnectionId\" = {connectionId}");
        await db.PlatformConnections.Where(x => x.Id == connectionId).ExecuteDeleteAsync();
    }

    private sealed record Snapshot(HttpStatusCode Status, JsonElement Body, PlatformConnection Connection, int Capabilities, List<IntegrationJob> Jobs, int Issues);

    private async Task<Snapshot> SendAsync(WebApplicationFactory<SessionAuthMiddleware> host, Guid connectionId)
    {
        var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
        using (client)
        {
            using var response = await client.SendAsync(TestRequest(connectionId, csrf));
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return await ReadAsync(response.StatusCode, body, connectionId);
        }
    }

    private async Task<Snapshot> ReadAsync(HttpStatusCode status, JsonElement body, Guid connectionId)
    {
        await using var db = NewContext();
        var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == connectionId);
        var capabilities = await db.PlatformCapabilities.AsNoTracking().CountAsync(x => x.ConnectionId == connectionId);
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.ConnectionId == connectionId).OrderBy(x => x.CreatedAt).ToListAsync();
        var issues = await db.OperationalIssues.AsNoTracking().CountAsync(x => x.ConnectionId == connectionId);
        return new(status, body, connection, capabilities, jobs, issues);
    }

    // The answer a test gives, whatever the platform: the job result as JSON, as the panel reads it (kind is the enum's number).
    private static void AssertBody(JsonElement body, JobCompletionKind kind, string? errorCode, bool refundAttempt = false, bool backOffConnection = false)
    {
        Assert.Equal((int)kind, body.GetProperty("kind").GetInt32());
        Assert.Equal(errorCode, body.TryGetProperty("errorCode", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() : null);
        Assert.Equal(refundAttempt, body.GetProperty("refundAttempt").GetBoolean());
        Assert.Equal(backOffConnection, body.GetProperty("backOffConnection").GetBoolean());
    }

    [PostgreSqlFact]
    public async Task A_passing_test_answers_succeeded_and_verifies_a_draft_connection()
    {
        var calls = new Calls();
        var id = await SeedConnectionAsync("TRENDYOL");
        try
        {
            using var host = Host(Outcome.Pass, calls);
            var answer = await SendAsync(host, id);

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            AssertBody(answer.Body, JobCompletionKind.Succeeded, null);
            Assert.Equal("VERIFIED", answer.Connection.Status);
            Assert.Null(answer.Connection.LastErrorCode);
            Assert.Null(answer.Connection.LastErrorClass);
            Assert.NotNull(answer.Connection.LastSuccessAt);
            Assert.True(answer.Connection.LastTestedAt > DateTimeOffset.UtcNow.AddMinutes(-2));
            Assert.Equal(3, answer.Capabilities);
            Assert.Equal(0, answer.Issues);
            Assert.Equal((1, 1), (calls.Tests, calls.Discoveries));
            AssertJobs(answer.Jobs, "TRENDYOL_CONNECTION_TEST", JobStatus.Succeeded, null);
        }
        finally { await DeleteConnectionAsync(id); }
    }

    [PostgreSqlFact]
    public async Task Refused_credentials_answer_blocked_with_the_marketplace_code_and_mark_the_connection()
    {
        var calls = new Calls();
        var id = await SeedConnectionAsync("TRENDYOL", lastErrorCode: null);
        try
        {
            using var host = Host(Outcome.Refuse, calls);
            var answer = await SendAsync(host, id);

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            AssertBody(answer.Body, JobCompletionKind.Blocked, "TRENDYOL_CREDENTIALS_REJECTED", backOffConnection: true);
            Assert.Equal("DRAFT", answer.Connection.Status);
            Assert.Equal("TRENDYOL_CREDENTIALS_REJECTED", answer.Connection.LastErrorCode);
            Assert.Equal("Authentication", answer.Connection.LastErrorClass);
            Assert.Null(answer.Connection.LastSuccessAt);
            Assert.Equal(0, answer.Capabilities);
            Assert.Equal(0, answer.Issues);
            Assert.Equal((1, 0), (calls.Tests, calls.Discoveries));
            AssertJobs(answer.Jobs, "TRENDYOL_CONNECTION_TEST", JobStatus.Blocked, "TRENDYOL_CREDENTIALS_REJECTED");
        }
        finally { await DeleteConnectionAsync(id); }
    }

    [PostgreSqlTheory]
    [InlineData(Outcome.Timeout, "TRENDYOL_TIMEOUT", "TransientNetwork")]
    [InlineData(Outcome.Remote5xx, "TRENDYOL_REMOTE_ERROR", "Remote5xx")]
    public async Task A_marketplace_fault_or_timeout_answers_retry_and_is_tried_once(Outcome outcome, string code, string errorClass)
    {
        var calls = new Calls();
        var id = await SeedConnectionAsync("TRENDYOL", lastErrorCode: null);
        try
        {
            using var host = Host(outcome, calls);
            var answer = await SendAsync(host, id);

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            AssertBody(answer.Body, JobCompletionKind.Retry, code);
            Assert.Equal("DRAFT", answer.Connection.Status);
            Assert.Equal(code, answer.Connection.LastErrorCode);
            Assert.Equal(errorClass, answer.Connection.LastErrorClass);
            Assert.Equal(0, answer.Issues);
            // One attempt per request: the answer says "retry", but nothing re-runs the test behind the caller's back.
            Assert.Equal((1, 0), (calls.Tests, calls.Discoveries));
            AssertJobs(answer.Jobs, "TRENDYOL_CONNECTION_TEST", JobStatus.Dead, code);
        }
        finally { await DeleteConnectionAsync(id); }
    }

    [PostgreSqlTheory]
    [InlineData(Outcome.Pass, JobCompletionKind.Succeeded, null, "ACTIVE")]
    [InlineData(Outcome.Refuse, JobCompletionKind.Blocked, "EFATURAM_CREDENTIALS_REJECTED", "DRAFT")]
    public async Task The_e_invoice_provider_test_answers_the_same_way(Outcome outcome, JobCompletionKind kind, string? code, string status)
    {
        var calls = new Calls();
        var id = await SeedConnectionAsync("TRENDYOL_EFATURAM", lastErrorCode: null);
        try
        {
            using var host = Host(outcome, calls);
            var answer = await SendAsync(host, id);

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            AssertBody(answer.Body, kind, code, backOffConnection: outcome == Outcome.Refuse);
            Assert.Equal(status, answer.Connection.Status);
            Assert.Equal(code, answer.Connection.LastErrorCode);
            Assert.Equal(0, answer.Issues);
            Assert.Equal((1, 0), (calls.Tests, calls.Discoveries));
            AssertJobs(answer.Jobs, "EFATURAM_CONNECTION_TEST", kind == JobCompletionKind.Succeeded ? JobStatus.Succeeded : JobStatus.Blocked, code);
        }
        finally { await DeleteConnectionAsync(id); }
    }

    [PostgreSqlFact]
    public async Task Two_tests_in_a_row_each_ask_the_marketplace_once()
    {
        var calls = new Calls();
        var id = await SeedConnectionAsync("TRENDYOL", lastErrorCode: null);
        try
        {
            using var host = Host(Outcome.Pass, calls);
            var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
            using (client)
            {
                using var first = await client.SendAsync(TestRequest(id, csrf));
                using var second = await client.SendAsync(TestRequest(id, csrf));
                Assert.Equal(HttpStatusCode.OK, first.StatusCode);
                Assert.Equal(HttpStatusCode.OK, second.StatusCode);
                AssertBody(await first.Content.ReadFromJsonAsync<JsonElement>(), JobCompletionKind.Succeeded, null);
                AssertBody(await second.Content.ReadFromJsonAsync<JsonElement>(), JobCompletionKind.Succeeded, null);
            }

            Assert.Equal((2, 2), (calls.Tests, calls.Discoveries));
            await using var db = NewContext();
            var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.ConnectionId == id).ToListAsync();
            Assert.Equal(ExpectedJobs(2), jobs.Count);
            Assert.Equal(jobs.Count, jobs.Select(x => x.JobDedupKey).Distinct().Count());
        }
        finally { await DeleteConnectionAsync(id); }
    }

    // A test already running on the connection: the second one is answered as busy and asks the marketplace nothing.
    [PostgreSqlFact]
    public async Task A_second_test_while_one_runs_is_answered_busy_and_makes_no_call()
    {
        var calls = new Calls { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var id = await SeedConnectionAsync("TRENDYOL", lastErrorCode: null);
        try
        {
            using var host = Host(Outcome.Pass, calls);
            var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
            using (client)
            {
                var running = client.SendAsync(TestRequest(id, csrf));
                await calls.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

                using var busy = await client.SendAsync(TestRequest(id, csrf));
                Assert.Equal(HttpStatusCode.OK, busy.StatusCode);
                var body = await busy.Content.ReadFromJsonAsync<JsonElement>();
                AssertBody(body, JobCompletionKind.Retry, "CONNECTION_OPERATION_BUSY", refundAttempt: true);
                Assert.Equal("Bu bağlantıda aynı türde başka bir işlem sürüyor; işlem tamamlanınca otomatik çalıştırılacak.", body.GetProperty("errorSummary").GetString());
                Assert.Equal(1, calls.Tests);

                calls.Gate.SetResult();
                using var first = await running;
                Assert.Equal(HttpStatusCode.OK, first.StatusCode);
                AssertBody(await first.Content.ReadFromJsonAsync<JsonElement>(), JobCompletionKind.Succeeded, null);
            }

            // Nothing runs the busy request's test afterwards: one call in all.
            await Task.Delay(300);
            Assert.Equal(1, calls.Tests);
            await using var db = NewContext();
            var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.ConnectionId == id).OrderBy(x => x.CreatedAt).ToListAsync();
            AssertBusyJobs(jobs);
        }
        finally { await DeleteConnectionAsync(id); }
    }

    [PostgreSqlFact]
    public async Task An_unknown_connection_is_a_404_and_a_test_needs_its_idempotency_key_and_an_operations_role()
    {
        var calls = new Calls();
        using var host = Host(Outcome.Pass, calls);
        var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
        using (client)
        {
            using var missing = await client.SendAsync(TestRequest(Guid.NewGuid(), csrf));
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal("RESOURCE_NOT_FOUND", (await ApiTestHost.ProblemAsync(missing)).GetProperty("code").GetString());

            using var keyless = await client.SendAsync(TestRequest(Guid.NewGuid(), csrf, key: false));
            Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await ApiTestHost.ProblemAsync(keyless)).GetProperty("code").GetString());
        }
        var (readOnly, readOnlyCsrf) = await SignInAsync(host, MembershipRole.ReadOnly);
        using (readOnly)
        {
            using var refused = await readOnly.SendAsync(TestRequest(Guid.NewGuid(), readOnlyCsrf));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
        }
        Assert.Equal(0, calls.Tests);
    }

    // What the test leaves in the queue. F0: nothing (the API ran the processor without a job row). F1 replaces this.
    private static int ExpectedJobs(int tests) => 0;

    private static void AssertJobs(List<IntegrationJob> jobs, string jobType, JobStatus status, string? errorCode) => Assert.Empty(jobs);

    private static void AssertBusyJobs(List<IntegrationJob> jobs) => Assert.Empty(jobs);

    private static AdapterResult<ConnectionIdentity> Identity(AdapterContext context) =>
        AdapterResult<ConnectionIdentity>.Success(new("TRENDYOL", "PRODUCTION", "store", "V2", "scope"));

    private static AdapterError Error(Outcome outcome, string prefix) => outcome switch
    {
        Outcome.Refuse => new(AdapterErrorClass.Authentication, $"{prefix}_CREDENTIALS_REJECTED", "API anahtarı hatalı.", 401, null, null),
        Outcome.Remote5xx => new(AdapterErrorClass.Remote5xx, $"{prefix}_REMOTE_ERROR", "Pazaryeri hata verdi.", 502, null, null),
        _ => new(AdapterErrorClass.TransientNetwork, $"{prefix}_TIMEOUT", "Pazaryeri zamanında yanıt vermedi.", null, null, null)
    };

    private sealed class ScriptedMarketplace(Outcome outcome, Calls calls) : IConnectionPort
    {
        public async Task<AdapterResult<ConnectionIdentity>> TestAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls.Tests);
            calls.Entered.TrySetResult();
            if (calls.Gate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            return outcome == Outcome.Pass ? Identity(context) : AdapterResult<ConnectionIdentity>.Failure(Error(outcome, "TRENDYOL"));
        }

        public Task<AdapterResult<IReadOnlyList<CapabilityEvidence>>> DiscoverCapabilitiesAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls.Discoveries);
            IReadOnlyList<CapabilityEvidence> evidence = new[] { MarketplaceCapabilities.ConnectionTest, MarketplaceCapabilities.ProductRead, MarketplaceCapabilities.OrderRead }
                .Select(code => new CapabilityEvidence(code, "SUPPORTED", "V2", "PRODUCTION", "store", "https://example.test", "test", null, null, "Sahte pazaryeri kanıtı.", null, DateTimeOffset.UtcNow))
                .ToList();
            return Task.FromResult(AdapterResult<IReadOnlyList<CapabilityEvidence>>.Success(evidence));
        }
    }

    private sealed class ScriptedProvider(Outcome outcome, Calls calls) : IInvoiceProviderPort
    {
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls.Tests);
            return Task.FromResult(outcome == Outcome.Pass ? Identity(context) : AdapterResult<ConnectionIdentity>.Failure(Error(outcome, "EFATURAM")));
        }

        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
