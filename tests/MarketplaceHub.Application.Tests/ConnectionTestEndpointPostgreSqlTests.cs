using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-007 F0/F1 (9 Dec 2026): POST /connections/{id}/test-jobs through the real API pipeline on PostgreSQL, against a
// scripted marketplace (and e-invoice provider). F0 pinned today's answer (status, body, what the test leaves on the
// connection, no job row); F1 keeps every answer and adds the job row: the test is queued as a job of the connection,
// leased by the request (the worker cannot take it a second time) and closed with the test's own outcome.
[Collection("postgres-integration")]
public sealed class ConnectionTestEndpointPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    public enum Outcome { Pass, Refuse, Timeout, Remote5xx, RefuseQuoting, TimeoutQuoting }

    private const string SavedKey = "kayitli-anahtar-77ZQ";
    private const string SavedSecret = "kayitli-sifre-77ZQ-XY";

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

    private static AppDbContext NewContext() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).Options);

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
        await db.StoreClaims.Where(x => x.ConnectionId == connectionId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.Id == connectionId).ExecuteDeleteAsync();
    }

    private sealed record Snapshot(HttpStatusCode Status, JsonElement Body, PlatformConnection Connection, int Capabilities, List<IntegrationJob> Jobs, int Issues, List<JobAttempt> Attempts);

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
        var attempts = await db.JobAttempts.AsNoTracking().Where(x => jobs.Select(job => job.Id).Contains(x.JobId)).ToListAsync();
        return new(status, body, connection, capabilities, jobs, issues, attempts);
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
            await AssertJobAsync(answer, "TRENDYOL_CONNECTION_TEST", JobStatus.Succeeded, null);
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
            await AssertJobAsync(answer, "TRENDYOL_CONNECTION_TEST", JobStatus.Blocked, "TRENDYOL_CREDENTIALS_REJECTED");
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
            await AssertJobAsync(answer, "TRENDYOL_CONNECTION_TEST", JobStatus.Dead, code);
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
            await AssertJobAsync(answer, "EFATURAM_CONNECTION_TEST", kind == JobCompletionKind.Succeeded ? JobStatus.Succeeded : JobStatus.Blocked, code);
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
            // Every request queues its own job (the key carries a new Guid), so two clicks are two tests, as before.
            Assert.Equal([JobStatus.Succeeded, JobStatus.Succeeded], jobs.Select(x => x.Status));
            Assert.Equal(2, jobs.Select(x => x.JobDedupKey).Distinct().Count());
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
                Assert.Equal("Bu bağlantıda aynı türde başka bir işlem sürüyor; test çalıştırılmadı. Süren işlem bitince yeniden deneyin.", body.GetProperty("errorSummary").GetString());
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
            // The running test's job succeeded; the refused one was queued, never leased and cancelled with the busy answer.
            Assert.Equal([JobStatus.Succeeded, JobStatus.Cancelled], jobs.Select(x => x.Status));
            Assert.Equal(("CONNECTION_OPERATION_BUSY", 0), (jobs[1].LastErrorCode, jobs[1].AttemptCount));
            Assert.Equal(0, await db.JobAttempts.CountAsync(x => x.JobId == jobs[1].Id));
        }
        finally { await DeleteConnectionAsync(id); }
    }

    // Owner decision (9 Dec 2026): the owner's own failed test is shown on screen and on the connection's last test, and is no
    // problem record (OpenJobFailures feeds the Sorun counter, the problem list and the bell); the job stays in İşlem Takibi. The
    // worker's automatic retest that fails counts as before.
    [PostgreSqlFact]
    public async Task A_failed_manual_test_is_no_open_job_failure_but_a_failed_automatic_retest_is()
    {
        var calls = new Calls();
        var id = await SeedConnectionAsync("TRENDYOL", lastErrorCode: null);
        try
        {
            using var host = Host(Outcome.Refuse, calls);
            var answer = await SendAsync(host, id);
            var manual = Assert.Single(answer.Jobs);
            Assert.Equal(JobStatus.Blocked, manual.Status);

            await using var db = NewContext();
            Assert.Empty(await OpenJobFailures.Query(db, fixture.TenantId, includeAcknowledged: true).Where(x => x.ConnectionId == id).ToListAsync());

            var retest = IntegrationJobFactory.New(new IntegrationJobRequest(fixture.TenantId, id, "TRENDYOL_CONNECTION_TEST", "{}", $"scheduled:connection-retest:{id:N}:1", "retest", DateTimeOffset.UtcNow)
            { TriggerType = "scheduled", MaxAttempts = 1 });
            retest.Status = JobStatus.Dead;
            retest.CompletedAt = DateTimeOffset.UtcNow;
            retest.LastErrorCode = "TRENDYOL_CREDENTIALS_REJECTED";
            db.IntegrationJobs.Add(retest);
            await db.SaveChangesAsync();
            var open = await OpenJobFailures.Query(db, fixture.TenantId, includeAcknowledged: true).Where(x => x.ConnectionId == id).ToListAsync();
            Assert.Equal([retest.Id], open.Select(x => x.Id));
        }
        finally { await DeleteConnectionAsync(id); }
    }

    // The worker's own retest holds the connection's lock (the processor's guard): the click is leased, the processor answers
    // busy as it always did, the marketplace is not asked, and the queued job is closed instead of waiting for a second run.
    [PostgreSqlFact]
    public async Task A_test_that_meets_the_processors_lock_answers_busy_and_its_job_is_cancelled_not_queued_again()
    {
        var calls = new Calls();
        var id = await SeedConnectionAsync("TRENDYOL", lastErrorCode: null);
        try
        {
            await using var holder = NewContext();
            await using var held = await MarketplaceSyncExecutionLock.TryAcquireAsync(holder, id, "TRENDYOL_CONNECTION_TEST", CancellationToken.None);
            Assert.NotNull(held);
            using var host = Host(Outcome.Pass, calls);
            var answer = await SendAsync(host, id);

            Assert.Equal(HttpStatusCode.OK, answer.Status);
            AssertBody(answer.Body, JobCompletionKind.Retry, "CONNECTION_OPERATION_BUSY", refundAttempt: true);
            Assert.Equal("Bu bağlantıda aynı türde başka bir işlem sürüyor; test çalıştırılmadı. Süren işlem bitince yeniden deneyin.", answer.Body.GetProperty("errorSummary").GetString());
            Assert.Equal(0, calls.Tests);
            var job = Assert.Single(answer.Jobs);
            Assert.Equal((JobStatus.Cancelled, "CONNECTION_OPERATION_BUSY", 0), (job.Status, job.LastErrorCode, job.AttemptCount));
            // İşlem Takibi's line of the cancelled job promises no later run either.
            Assert.Equal(ConnectionTestInlineRunner.BusySummary, job.LastErrorSummary);
            Assert.Empty(answer.Attempts);
        }
        finally { await DeleteConnectionAsync(id); }
    }

    // The request's budget runs out or the server shuts down mid-test: the caller gets the budget's own answer (the exception
    // goes on), the test goes back to the queue for the worker, which is what that answer tells the caller to look for.
    [PostgreSqlFact]
    public async Task A_test_cut_short_by_the_server_returns_to_the_queue_and_an_unexpected_failure_is_still_raised()
    {
        var id = await SeedConnectionAsync("TRENDYOL", lastErrorCode: null);
        try
        {
            foreach (var (failure, code, attempts) in new (Exception, string, int)[] { (new OperationCanceledException(), "INLINE_BUDGET_EXHAUSTED", 0), (new InvalidOperationException("boom"), "INLINE_EXECUTION_FAILED", 1) })
            {
                await using var apiDb = NewContext();
                var runner = new ConnectionTestInlineRunner(apiDb, Leases(apiDb), new FailingProcessor(failure), null!, TimeProvider.System, new EphemeralDataProtectionProvider(), NullLogger<ConnectionTestInlineRunner>.Instance);
                await Assert.ThrowsAsync(failure.GetType(), () => runner.RunAsync(fixture.TenantId, id, "TRENDYOL_CONNECTION_TEST", true, "cut-short-test", CancellationToken.None));

                await using var db = NewContext();
                var job = await db.IntegrationJobs.AsNoTracking().OrderByDescending(x => x.CreatedAt).FirstAsync(x => x.ConnectionId == id);
                // The worker runs it and the job says why it waits: a cut-off test gets its try back, an unexpected failure uses
                // one of the two (the second is the only retry).
                Assert.Equal((JobStatus.RetryScheduled, code, attempts), (job.Status, job.LastErrorCode, job.AttemptCount));
                if (code == InlineJobRunner.FaultCode) Assert.Equal("Geçici bir sunucu hatası oluştu.", job.LastErrorSummary);
            }
        }
        finally { await DeleteConnectionAsync(id); }
    }

    // The owner's click is not held back by the queue's quota backoff: a refused test records none, and one a failed retest of
    // the worker left (group "connection") does not refuse it, as neither ever did.
    [PostgreSqlFact]
    public async Task A_refused_test_records_no_backoff_and_a_backoff_of_the_workers_retests_does_not_refuse_the_click()
    {
        var calls = new Calls();
        var id = await SeedConnectionAsync("TRENDYOL", lastErrorCode: null);
        try
        {
            await using (var seed = NewContext())
                await seed.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO integration.connection_backoffs (\"ConnectionId\", \"LockGroup\", \"Until\", \"Reason\") VALUES ({id}, 'connection', {DateTimeOffset.UtcNow.AddMinutes(10)}, 'TRENDYOL_CREDENTIALS_REJECTED')");
            using var host = Host(Outcome.Refuse, calls);
            var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
            using (client)
            {
                foreach (var click in new[] { 1, 2 })
                {
                    using var response = await client.SendAsync(TestRequest(id, csrf));
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    AssertBody(await response.Content.ReadFromJsonAsync<JsonElement>(), JobCompletionKind.Blocked, "TRENDYOL_CREDENTIALS_REJECTED", backOffConnection: true);
                }
            }

            Assert.Equal(2, calls.Tests);
            await using var db = NewContext();
            var groups = await db.Database.SqlQuery<string>($"SELECT \"LockGroup\" AS \"Value\" FROM integration.connection_backoffs WHERE \"ConnectionId\" = {id}").ToListAsync();
            Assert.Equal(["connection"], groups);
        }
        finally { await DeleteConnectionAsync(id); }
    }

    // The worker and the request never run one test twice: of several leases of a queued test one wins, and once it is closed
    // no lease finds it again.
    [PostgreSqlFact]
    public async Task Of_several_leases_of_a_queued_test_one_wins_and_a_closed_one_is_never_leased_again()
    {
        var id = await SeedConnectionAsync("TRENDYOL", lastErrorCode: null);
        try
        {
            Guid jobId;
            await using (var seed = NewContext())
            {
                var job = JobEnqueuer.Add(seed, new IntegrationJobRequest(fixture.TenantId, id, "TRENDYOL_CONNECTION_TEST", "{}", $"race:{Guid.NewGuid():N}", "race", DateTimeOffset.UtcNow.AddSeconds(-1))
                { TriggerType = "user", MaxAttempts = ConnectionTestInlineRunner.MaximumAttempts });
                await seed.SaveChangesAsync();
                jobId = job.Id;
            }

            async Task<LeasedJob?> Lease()
            {
                await using var db = NewContext();
                return await Leases(db).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, null, jobId);
            }

            var winners = (await Task.WhenAll(Lease(), Lease(), Lease(), Lease())).Where(leased => leased is not null).ToList();
            var winner = Assert.Single(winners)!;
            await using var closing = NewContext();
            Assert.True(await Leases(closing).CompleteAsync(winner.Id, winner.LeaseToken, JobExecutionResult.Success(), CancellationToken.None));
            Assert.Null(await Lease());
        }
        finally { await DeleteConnectionAsync(id); }
    }

    // A worker polling for connection tests the whole time never gets the owner's test: every click is answered with its own
    // result (not a false "busy"), the marketplace is asked once per click, and no lease of the worker's ever happens.
    [PostgreSqlFact]
    public async Task A_worker_polling_while_the_owner_tests_never_takes_the_test_from_the_request()
    {
        var calls = new Calls();
        var id = await SeedConnectionAsync("TRENDYOL", lastErrorCode: null);
        try
        {
            using var polling = new CancellationTokenSource();
            var stolen = 0;
            var worker = Task.Run(async () =>
            {
                while (!polling.IsCancellationRequested)
                {
                    await using var workerDb = NewContext();
                    if (await Leases(workerDb).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, "TRENDYOL_CONNECTION_TEST") is { } taken && taken.ConnectionId == id) Interlocked.Increment(ref stolen);
                }
            });
            using var host = Host(Outcome.Pass, calls);
            var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
            using (client)
            {
                for (var click = 0; click < 12; click++)
                {
                    using var response = await client.SendAsync(TestRequest(id, csrf));
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    AssertBody(await response.Content.ReadFromJsonAsync<JsonElement>(), JobCompletionKind.Succeeded, null);
                }
            }

            polling.Cancel();
            await worker;
            Assert.Equal((12, 0), (calls.Tests, stolen));
            await using var db = NewContext();
            Assert.Equal(12, await db.IntegrationJobs.CountAsync(x => x.ConnectionId == id && x.Status == JobStatus.Succeeded && x.AttemptCount == 1));
        }
        finally { await DeleteConnectionAsync(id); }
    }

    // A server that dies mid-test (here: a request that never returns, its lease then expired) leaves the job to the reaper;
    // the worker runs the test again. The test only reads and records its outcome on the connection, so the second run is safe.
    [PostgreSqlFact]
    public async Task A_server_that_dies_mid_test_leaves_the_test_to_the_worker_which_runs_it_again_safely()
    {
        var calls = new Calls();
        var id = await SeedConnectionAsync("TRENDYOL", lastErrorCode: null);
        try
        {
            var hanging = new HangingProcessor();
            using var shutdown = new CancellationTokenSource();
            await using var apiDb = NewContext();
            var runner = new ConnectionTestInlineRunner(apiDb, Leases(apiDb), hanging, null!, TimeProvider.System, new EphemeralDataProtectionProvider(), NullLogger<ConnectionTestInlineRunner>.Instance);
            var request = runner.RunAsync(fixture.TenantId, id, "TRENDYOL_CONNECTION_TEST", true, "crash-test", shutdown.Token);
            await hanging.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

            await using var db = NewContext();
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.ConnectionId == id);
            Assert.Equal((JobStatus.Leased, 1), (job.Status, job.AttemptCount));
            Assert.Equal((1, "user"), (await db.JobAttempts.CountAsync(x => x.JobId == job.Id), job.TriggerType));

            // The job was born leased to the request (never queued and runnable): the worker's general lease, with no job id,
            // cannot take it, so the test cannot run where the caller does not see its result.
            await using (var workerDb = NewContext())
            {
                var general = await Leases(workerDb).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, "TRENDYOL_CONNECTION_TEST");
                Assert.True(general is null || general.Id != job.Id);
            }

            // The server is gone: the lease runs out, the reaper hands the test back, the worker leases and runs it.
            await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.LeaseExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
            var worker = Leases(db);
            Assert.True(await worker.ReapExpiredAsync(CancellationToken.None) >= 1);
            var reaped = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id);
            Assert.Equal((JobStatus.RetryScheduled, "LEASE_EXPIRED"), (reaped.Status, reaped.LastErrorCode));
            await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.AvailableAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
            db.ChangeTracker.Clear();
            var leased = await worker.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, null, job.Id);
            Assert.NotNull(leased);
            var processor = new MarketplaceJobProcessor(db, new ScriptedMarketplace(Outcome.Pass, calls), null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), TimeProvider.System);
            var result = await processor.ProcessAsync(leased.TenantId, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, CancellationToken.None, leased.Id);
            Assert.True(result.Succeeded);
            Assert.True(await worker.CompleteAsync(leased.Id, leased.LeaseToken, result, CancellationToken.None));

            db.ChangeTracker.Clear();
            var done = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id);
            Assert.Equal((JobStatus.Succeeded, 2), (done.Status, done.AttemptCount));
            Assert.Equal("VERIFIED", (await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == id)).Status);
            Assert.Equal((1, 1), (calls.Tests, calls.Discoveries));

            // The dead server's late completion is fenced: the finished job stays as the worker left it.
            shutdown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            Assert.Equal(JobStatus.Succeeded, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id)).Status);
        }
        finally { await DeleteConnectionAsync(id); }
    }

    // A marketplace's refusal can quote the keys it was sent: the answer keeps the text as it came, the job, its attempt and every
    // event keep it with the connection's saved keys masked.
    [PostgreSqlTheory]
    [InlineData(Outcome.RefuseQuoting)]
    [InlineData(Outcome.TimeoutQuoting)]
    public async Task The_saved_keys_are_masked_in_the_queue_when_the_marketplace_quotes_them_and_not_in_the_answer(Outcome outcome)
    {
        var calls = new Calls();
        var id = await SeedConnectionAsync("TRENDYOL", lastErrorCode: null);
        try
        {
            using var host = Host(outcome, calls);
            var protector = host.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("MarketplaceHub.PlatformCredential.v1");
            await using (var seed = NewContext())
            {
                seed.PlatformCredentials.Add(new PlatformCredential
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = fixture.TenantId,
                    ConnectionId = id,
                    CredentialType = "BASIC",
                    ProtectedPayload = BoundSecret.ProtectForConnection(protector, fixture.TenantId, id, JsonSerializer.Serialize(new { apiKey = SavedKey, apiSecret = SavedSecret, supplierId = "12" })),
                    MaskedHint = "***"
                });
                await seed.SaveChangesAsync();
            }

            var answer = await SendAsync(host, id);

            Assert.Contains(SavedSecret, answer.Body.GetProperty("errorSummary").GetString(), StringComparison.Ordinal);
            var job = Assert.Single(answer.Jobs);
            Assert.Contains(InlineRunSecrets.Mask, job.LastErrorSummary, StringComparison.Ordinal);
            await using var db = NewContext();
            var texts = new List<string> { JsonSerializer.Serialize(job) };
            texts.AddRange(answer.Attempts.Select(attempt => JsonSerializer.Serialize(attempt)));
            texts.AddRange((await db.IntegrationOutboxEvents.AsNoTracking().Where(x => x.TenantId == fixture.TenantId).ToListAsync()).Select(item => JsonSerializer.Serialize(item)));
            texts.AddRange((await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == fixture.TenantId).ToListAsync()).Select(item => JsonSerializer.Serialize(item)));
            Assert.All(texts, text =>
            {
                Assert.DoesNotContain(SavedKey, text, StringComparison.Ordinal);
                Assert.DoesNotContain(SavedSecret, text, StringComparison.Ordinal);
            });
        }
        finally
        {
            await using var db = NewContext();
            await db.PlatformCredentials.Where(x => x.ConnectionId == id).ExecuteDeleteAsync();
            await DeleteConnectionAsync(id);
        }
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

    private static readonly TokenHasher Hasher = new(Encoding.UTF8.GetBytes("connection-test-lease-key-32-bytes!!"));

    private static JobLeaseService Leases(AppDbContext db) => JobLeases.For(db, Hasher, TimeProvider.System);

    // ARC-007 F1: a test is one job of the connection (it was none before), leased by the request for one attempt and closed
    // with the test's own outcome; once closed, nothing can lease it again, the worker included.
    private static async Task AssertJobAsync(Snapshot answer, string jobType, JobStatus status, string? errorCode)
    {
        var job = Assert.Single(answer.Jobs);
        Assert.Equal((jobType, status, errorCode), (job.JobType, job.Status, job.LastErrorCode));
        Assert.Equal("user", job.TriggerType);
        Assert.Equal(1, job.AttemptCount);
        Assert.Equal(ConnectionTestInlineRunner.MaximumAttempts, job.MaxAttempts);
        Assert.NotNull(job.CompletedAt);
        Assert.Null(job.LeaseTokenHash);
        Assert.Null(job.LockGroup);
        var attempt = Assert.Single(answer.Attempts);
        Assert.Equal((status == JobStatus.Succeeded, true), (attempt.Succeeded, attempt.CompletedAt is not null));
        await using var db = NewContext();
        Assert.Null(await Leases(db).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, null, job.Id));
    }

    private static AdapterResult<ConnectionIdentity> Identity(AdapterContext context) =>
        AdapterResult<ConnectionIdentity>.Success(new("TRENDYOL", "PRODUCTION", "store", "V2", "scope"));

    private static AdapterError Error(Outcome outcome, string prefix) => outcome switch
    {
        Outcome.Refuse => new(AdapterErrorClass.Authentication, $"{prefix}_CREDENTIALS_REJECTED", "API anahtarı hatalı.", 401, null, null),
        Outcome.RefuseQuoting => new(AdapterErrorClass.Authentication, $"{prefix}_CREDENTIALS_REJECTED", $"Anahtar {SavedKey} ve şifre {SavedSecret} kabul edilmedi.", 401, null, null),
        Outcome.TimeoutQuoting => new(AdapterErrorClass.TransientNetwork, $"{prefix}_TIMEOUT", $"Zaman aşımı: {SavedKey} / {SavedSecret} isteği yanıtsız kaldı.", null, null, null),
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

    private sealed class FailingProcessor(Exception failure) : IMarketplaceJobProcessor
    {
        public Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken, Guid? jobId = null) => throw failure;
    }

    private sealed class HangingProcessor : IMarketplaceJobProcessor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken, Guid? jobId = null)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return JobExecutionResult.Success();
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
