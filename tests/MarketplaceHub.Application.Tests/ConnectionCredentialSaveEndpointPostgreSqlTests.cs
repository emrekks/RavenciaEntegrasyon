using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-007 F3 (10 Dec 2026): PUT /connections/{id}/credential saves new keys and checks them with the connection test in one
// transaction (ConnectionCredentialSave). Through the real API pipeline on PostgreSQL against a scripted marketplace. F0 pinned
// today's answers (status, body), the moment the keys are saved (inside the transaction, so another connection still sees the old
// ones until the end), what a failed check leaves (rolled back or kept) and the missing job row; F3 keeps every answer and adds the
// job row of the check, written outside the credential transaction so a rollback does not take it away. Invented keys only.
[Collection("postgres-integration")]
public sealed class ConnectionCredentialSaveEndpointPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    public enum Outcome { Pass, Refuse, Timeout }

    // 22 characters: neither the name nor the name with its colon is a multiple of three bytes, so the Basic pair's Base64 is no concatenation of the parts' Base64.
    private const string NewUser = "kimlik-kullanici-9QXZW";
    // Characters that every escaped form changes (&, +, /, a non-ASCII letter, an apostrophe).
    private const string NewPassword = "kimlik-sifre&9Q+X/ğ'Z";

    // The forms a marketplace may quote what it was sent in: as typed, URL-escaped, Base64, JSON-escaped, and the Basic pair.
    private static readonly string[] Forms =
    [
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{NewUser}:{NewPassword}")), NewPassword, Uri.EscapeDataString(NewPassword), Convert.ToBase64String(Encoding.UTF8.GetBytes(NewPassword)), System.Text.Json.JsonEncodedText.Encode(NewPassword).ToString(),
        NewUser, Convert.ToBase64String(Encoding.UTF8.GetBytes(NewUser))
    ];

    // Every text column of a row: the check is on the stored text itself, not on an escaped JSON copy of it.
    private static IEnumerable<string> Texts(object row) => row.GetType().GetProperties().Where(x => x.PropertyType == typeof(string)).Select(x => x.GetValue(row) as string).OfType<string>();

    private sealed class Calls
    {
        public int Tests;
        public int Discoveries;
        public Guid? CheckedCredentialId;
        // The marketplace quotes the keys it was sent in its refusal text (some do).
        public bool Quote;
        public System.Collections.Concurrent.ConcurrentQueue<string> Logs { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Gate;
    }

    private WebApplicationFactory<SessionAuthMiddleware> Host(Outcome outcome, Calls calls) => fixture.Host!.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
    {
        // The API logs through Serilog; every ILogger of the request is sent to the capture instead, at every level.
        services.RemoveAll<ILoggerFactory>();
        services.AddSingleton<ILoggerFactory>(_ => new LoggerFactory([new CaptureProvider(calls.Logs)], new LoggerFilterOptions { MinLevel = LogLevel.Trace }));
        services.RemoveAll<IConnectionPort>();
        services.AddScoped<IConnectionPort>(provider => new ScriptedMarketplace(outcome, calls, provider.GetRequiredService<AppDbContext>()));
    }));

    private async Task<(HttpClient Client, string Csrf)> SignInAsync(WebApplicationFactory<SessionAuthMiddleware> host, MembershipRole role)
    {
        var client = host.CreateClient();
        var csrf = await fixture.Host!.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(role), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf);
    }

    private static HttpRequestMessage SaveRequest(Guid connectionId, string csrf, long? version, bool key = true)
    {
        var request = ApiTestHost.Json(HttpMethod.Put, $"/api/v1/connections/{connectionId:D}/credential", csrf, new { pttAvmUsername = NewUser, pttAvmPassword = NewPassword });
        if (key) request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (version is { } v) request.Headers.TryAddWithoutValidation("If-Match", $"\"v{v}\"");
        return request;
    }

    private static AppDbContext NewContext() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).Options);

    private sealed record Seed(Guid ConnectionId, Guid CredentialId);

    // A PttAVM store: working (a test accepted its keys, nothing refused since) or not (refused keys, DRAFT).
    private async Task<Seed> SeedAsync(bool working = true)
    {
        var now = DateTimeOffset.UtcNow;
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "PTTAVM",
            Environment = "PRODUCTION",
            DisplayName = "PttAVM kimlik kaydı testi",
            ExternalStoreId = $"cs{Guid.NewGuid():N}"[..16],
            Status = working ? "ACTIVE" : "DRAFT",
            ApiVersion = "V1",
            SettingsJson = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":true}""",
            LastTestedAt = now.AddDays(-2),
            LastSuccessAt = working ? now.AddDays(-3) : null,
            LastErrorCode = working ? null : "PTTAVM_CREDENTIALS_REJECTED",
            LastErrorClass = working ? null : "Authentication",
            Version = 1
        };
        var credential = new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connection.Id, CredentialType = "BASIC", ProtectedPayload = BoundSecret.ProtectForConnection(fixture.Host!.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>().CreateProtector(BoundSecret.CredentialPurpose), fixture.TenantId, connection.Id, """{"ApiKey":"eski-kullanici-1","ApiSecret":"eski-sifre-1"}"""), MaskedHint = "***", CreatedAt = now.AddDays(-5) };
        await using var db = NewContext();
        db.PlatformConnections.Add(connection);
        db.PlatformCredentials.Add(credential);
        await db.SaveChangesAsync();
        return new(connection.Id, credential.Id);
    }

    private async Task CleanupAsync(Seed seed)
    {
        await using var db = NewContext();
        await db.JobAttempts.Where(x => db.IntegrationJobs.Any(job => job.Id == x.JobId && job.ConnectionId == seed.ConnectionId)).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == fixture.TenantId && db.IntegrationJobs.Any(job => job.ConnectionId == seed.ConnectionId && x.AggregateId == job.Id)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.PlatformCapabilities.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.PlatformCredentials.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.connection_backoffs WHERE \"ConnectionId\" = {seed.ConnectionId}");
        await db.StoreClaims.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.Id == seed.ConnectionId).ExecuteDeleteAsync();
    }

    private sealed record State(PlatformConnection Connection, List<PlatformCredential> Credentials, List<IntegrationJob> Jobs, List<JobAttempt> Attempts);

    private static async Task<State> ReadAsync(Guid connectionId)
    {
        await using var db = NewContext();
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.ConnectionId == connectionId).OrderBy(x => x.CreatedAt).ToListAsync();
        return new(await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == connectionId),
            await db.PlatformCredentials.AsNoTracking().Where(x => x.ConnectionId == connectionId).OrderBy(x => x.CreatedAt).ToListAsync(),
            jobs,
            await db.JobAttempts.AsNoTracking().Where(x => jobs.Select(job => job.Id).Contains(x.JobId)).ToListAsync());
    }

    private static List<PlatformCredential> Active(State state) => state.Credentials.Where(x => x.RevokedAt is null).ToList();

    private async Task<(HttpStatusCode Status, JsonElement Body, string? ETag)> PutAsync(WebApplicationFactory<SessionAuthMiddleware> host, Seed seed, long version = 1)
    {
        var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
        using (client)
        {
            using var response = await client.SendAsync(SaveRequest(seed.ConnectionId, csrf, version));
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>(), response.Headers.ETag?.Tag);
        }
    }

    [PostgreSqlFact]
    public async Task Valid_new_keys_on_an_active_store_are_saved_and_the_store_stays_active()
    {
        var seed = await SeedAsync();
        var calls = new Calls();
        try
        {
            using var host = Host(Outcome.Pass, calls);
            var (status, body, etag) = await PutAsync(host, seed);

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal("ACTIVE", body.GetProperty("status").GetString());
            Assert.NotNull(etag);
            var state = await ReadAsync(seed.ConnectionId);
            var active = Assert.Single(Active(state));
            Assert.NotEqual(seed.CredentialId, active.Id);
            // The replaced key is gone, not kept revoked.
            Assert.Single(state.Credentials);
            Assert.Equal(("ACTIVE", null), (state.Connection.Status, state.Connection.LastErrorCode));
            Assert.True(state.Connection.LastSuccessAt > DateTimeOffset.UtcNow.AddMinutes(-2));
            // The check ran against the new keys, and asked the marketplace once.
            Assert.Equal(active.Id, calls.CheckedCredentialId);
            Assert.Equal((1, 1), (calls.Tests, calls.Discoveries));
            AssertJobs(state, JobStatus.Succeeded, null);
        }
        finally { await CleanupAsync(seed); }
    }

    // Keys the marketplace refuses, on a store whose current keys work: nothing is saved, the store runs on its working keys.
    [PostgreSqlFact]
    public async Task Refused_keys_on_a_working_store_are_rolled_back_whole()
    {
        var seed = await SeedAsync();
        var calls = new Calls();
        try
        {
            using var host = Host(Outcome.Refuse, calls);
            var (status, body, _) = await PutAsync(host, seed);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal(ConnectionCredentialSave.CheckRefusedCode, body.GetProperty("code").GetString());
            Assert.Contains("kaydedilmedi", body.GetProperty("title").GetString(), StringComparison.Ordinal);
            var state = await ReadAsync(seed.ConnectionId);
            Assert.Equal([seed.CredentialId], Active(state).Select(x => x.Id));
            Assert.Single(state.Credentials);
            Assert.Equal(("ACTIVE", 1L, null), (state.Connection.Status, state.Connection.Version, state.Connection.LastErrorCode));
            Assert.Equal((1, 0), (calls.Tests, calls.Discoveries));
            AssertJobs(state, JobStatus.Blocked, "PTTAVM_CREDENTIALS_REJECTED");
        }
        finally { await CleanupAsync(seed); }
    }

    // A check that could not tell (timeout) is no pass either: unknown stays unknown, nothing is saved.
    [PostgreSqlFact]
    public async Task A_timed_out_check_on_a_working_store_saves_nothing()
    {
        var seed = await SeedAsync();
        var calls = new Calls();
        try
        {
            using var host = Host(Outcome.Timeout, calls);
            var (status, body, _) = await PutAsync(host, seed);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal(ConnectionCredentialSave.CheckUnknownCode, body.GetProperty("code").GetString());
            var state = await ReadAsync(seed.ConnectionId);
            Assert.Equal([seed.CredentialId], Active(state).Select(x => x.Id));
            Assert.Equal(("ACTIVE", 1L, null), (state.Connection.Status, state.Connection.Version, state.Connection.LastErrorCode));
            Assert.Equal((1, 0), (calls.Tests, calls.Discoveries));
            AssertJobs(state, JobStatus.Dead, "PTTAVM_TIMEOUT");
        }
        finally { await CleanupAsync(seed); }
    }

    // Nothing worked before: there is nothing to protect, the refused keys are kept and the store is not active.
    [PostgreSqlFact]
    public async Task Refused_keys_on_a_store_without_working_keys_are_kept_but_not_active()
    {
        var seed = await SeedAsync(working: false);
        var calls = new Calls();
        try
        {
            using var host = Host(Outcome.Refuse, calls);
            var (status, body, _) = await PutAsync(host, seed);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal(ConnectionCredentialSave.SavedUnverifiedCode, body.GetProperty("code").GetString());
            var state = await ReadAsync(seed.ConnectionId);
            var active = Assert.Single(Active(state));
            Assert.NotEqual(seed.CredentialId, active.Id);
            Assert.Equal(("DRAFT", "PTTAVM_CREDENTIALS_REJECTED"), (state.Connection.Status, state.Connection.LastErrorCode));
            Assert.Equal((1, 0), (calls.Tests, calls.Discoveries));
            AssertJobs(state, JobStatus.Blocked, "PTTAVM_CREDENTIALS_REJECTED");
        }
        finally { await CleanupAsync(seed); }
    }

    // The keys are saved inside the transaction that also holds the check: until it ends another connection still sees the old
    // keys as the only active ones, while the check itself already reads the new ones.
    [PostgreSqlFact]
    public async Task The_new_keys_are_visible_to_the_check_but_not_to_others_until_the_transaction_ends()
    {
        var seed = await SeedAsync();
        var calls = new Calls { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        try
        {
            using var host = Host(Outcome.Pass, calls);
            var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
            using (client)
            {
                var save = client.SendAsync(SaveRequest(seed.ConnectionId, csrf, 1));
                await calls.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

                var during = await ReadAsync(seed.ConnectionId);
                Assert.Equal([seed.CredentialId], Active(during).Select(x => x.Id));
                Assert.Single(during.Credentials);
                AssertJobsDuringCheck(during);

                calls.Gate.SetResult();
                using var response = await save;
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            var after = await ReadAsync(seed.ConnectionId);
            Assert.Equal(calls.CheckedCredentialId, Assert.Single(Active(after)).Id);
            Assert.NotEqual(seed.CredentialId, calls.CheckedCredentialId);
        }
        finally { await CleanupAsync(seed); }
    }

    // A second save of the same version while the first still checks waits for the first (the connection row is locked) and is
    // then refused as a conflict (409): one set of keys is saved, the marketplace is asked once.
    [PostgreSqlFact]
    public async Task A_second_save_of_the_same_version_waits_and_is_refused_as_a_conflict()
    {
        var seed = await SeedAsync();
        var calls = new Calls { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        try
        {
            using var host = Host(Outcome.Pass, calls);
            var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
            using (client)
            {
                var first = client.SendAsync(SaveRequest(seed.ConnectionId, csrf, 1));
                await calls.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
                var second = client.SendAsync(SaveRequest(seed.ConnectionId, csrf, 1));
                await Task.Delay(500);
                Assert.False(second.IsCompleted);
                calls.Gate.SetResult();

                using var firstResponse = await first;
                using var secondResponse = await second;
                Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
                Assert.Equal(HttpStatusCode.Conflict, secondResponse.StatusCode);
                Assert.Equal("CONCURRENCY_CONFLICT", (await secondResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
            }

            Assert.Equal(1, calls.Tests);
            var state = await ReadAsync(seed.ConnectionId);
            Assert.Single(Active(state));
            // The replaced key is gone, not kept revoked.
            Assert.Single(state.Credentials);
        }
        finally { await CleanupAsync(seed); }
    }

    [PostgreSqlFact]
    public async Task An_unknown_connection_a_missing_version_or_key_and_a_lower_role_are_refused_before_any_check()
    {
        var calls = new Calls();
        using var host = Host(Outcome.Pass, calls);
        var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
        using (client)
        {
            using var missing = await client.SendAsync(SaveRequest(Guid.NewGuid(), csrf, 1));
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            using var noVersion = await client.SendAsync(SaveRequest(Guid.NewGuid(), csrf, null));
            Assert.Equal((HttpStatusCode)428, noVersion.StatusCode);
            using var noKey = await client.SendAsync(SaveRequest(Guid.NewGuid(), csrf, 1, key: false));
            Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await ApiTestHost.ProblemAsync(noKey)).GetProperty("code").GetString());
        }
        foreach (var role in new[] { MembershipRole.Operations, MembershipRole.ReadOnly })
        {
            var (lower, lowerCsrf) = await SignInAsync(host, role);
            using (lower)
            {
                using var refused = await lower.SendAsync(SaveRequest(Guid.NewGuid(), lowerCsrf, 1));
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
                Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
            }
        }
        Assert.Equal(0, calls.Tests);
    }

    // The keys never reach a queue row, an event, the audit trail or a log line in the clear, also when the marketplace's refusal
    // quotes them: the job keeps the text with the keys masked, the caller is answered with the text as it came (as before).
    [PostgreSqlTheory]
    [InlineData(Outcome.Pass)]
    [InlineData(Outcome.Refuse)]
    [InlineData(Outcome.Timeout)]
    public async Task The_keys_are_in_no_job_row_attempt_event_audit_line_or_log_even_when_the_marketplace_quotes_them(Outcome outcome)
    {
        var seed = await SeedAsync();
        var calls = new Calls { Quote = true };
        try
        {
            using var host = Host(outcome, calls);
            var (status, body, _) = await PutAsync(host, seed);

            // The answer is the marketplace's text as it came.
            if (outcome == Outcome.Pass) Assert.Equal(HttpStatusCode.OK, status);
            else
            {
                Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
                Assert.Contains(NewPassword, body.GetProperty("title").GetString(), StringComparison.Ordinal);
            }

            await using var db = NewContext();
            var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.ConnectionId == seed.ConnectionId).ToListAsync();
            var texts = new List<string>();
            texts.AddRange(jobs.SelectMany(job => Texts(job)));
            texts.AddRange((await db.JobAttempts.AsNoTracking().Where(x => jobs.Select(job => job.Id).Contains(x.JobId)).ToListAsync()).SelectMany(item => Texts(item)));
            texts.AddRange((await db.IntegrationOutboxEvents.AsNoTracking().Where(x => x.TenantId == fixture.TenantId).ToListAsync()).SelectMany(item => Texts(item)));
            texts.AddRange((await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == fixture.TenantId).ToListAsync()).SelectMany(item => Texts(item)));
            texts.AddRange(calls.Logs);
            Assert.All(texts, text =>
            {
                foreach (var form in Forms) Assert.DoesNotContain(form, text, StringComparison.Ordinal);
            });
            Assert.NotEmpty(texts);
            Assert.NotEmpty(calls.Logs);
            // The job's own text is there with the mask where the keys were.
            if (outcome != Outcome.Pass) Assert.Contains(InlineRunSecrets.Mask, Assert.Single(jobs).LastErrorSummary, StringComparison.Ordinal);
        }
        finally { await CleanupAsync(seed); }
    }

    // IDEM-1, 72-2: the save drops everything its context tracks, and its answer is kept all the same: a repeat of the key gets it without
    // a second check. The kept copy, unlike the first answer, holds none of the keys the marketplace quoted.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_repeated_save_gets_the_first_refusal_with_the_keys_masked_and_asks_the_marketplace_once(bool working)
    {
        var seed = await SeedAsync(working);
        var calls = new Calls { Quote = true };
        try
        {
            using var host = Host(Outcome.Refuse, calls);
            var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
            using (client)
            {
                var key = Guid.NewGuid().ToString();
                async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync()
                {
                    var request = SaveRequest(seed.ConnectionId, csrf, 1, key: false);
                    request.Headers.Add("Idempotency-Key", key);
                    using var response = await client.SendAsync(request);
                    return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
                }
                var first = await SendAsync();
                var again = await SendAsync();

                Assert.Equal((HttpStatusCode.UnprocessableEntity, HttpStatusCode.UnprocessableEntity, 1), (first.Status, again.Status, calls.Tests));
                Assert.Contains(NewPassword, first.Body.GetProperty("title").GetString(), StringComparison.Ordinal);
                Assert.Equal(working ? ConnectionCredentialSave.CheckRefusedCode : ConnectionCredentialSave.SavedUnverifiedCode, again.Body.GetProperty("code").GetString());
                Assert.Contains(InlineRunSecrets.Mask, again.Body.GetProperty("title").GetString(), StringComparison.Ordinal);
            }
            await using var db = NewContext();
            var id = seed.ConnectionId.ToString("D");
            var record = await db.ApiIdempotencyRecords.AsNoTracking().SingleAsync(x => x.TenantId == fixture.TenantId && x.RouteTemplate.Contains(id));
            Assert.Equal(("COMPLETED", (int?)422), (record.State, record.ResponseStatus));
            var title = JsonDocument.Parse(record.ResponseBody!).RootElement.GetProperty("title").GetString()!;
            foreach (var form in Forms)
            {
                Assert.DoesNotContain(form, record.ResponseBody!, StringComparison.Ordinal);
                Assert.DoesNotContain(form, title, StringComparison.Ordinal);
            }
        }
        finally { await CleanupAsync(seed); }
    }

    private async Task<List<(string Action, string Reason)>> AuditAsync(Guid connectionId)
    {
        await using var db = NewContext();
        var rows = await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == fixture.TenantId && x.TargetId == connectionId.ToString("D")).OrderBy(x => x.Id).ToListAsync();
        Assert.All(rows, row => Assert.Equal("PlatformConnection", row.TargetType));
        Assert.All(rows, row => Assert.NotNull(row.ActorUserId));
        return rows.Select(row => (row.Action, row.Reason)).ToList();
    }

    // L11-02: a key that was saved leaves an audit line, also when the marketplace did not accept it; one that was not saved leaves none.
    [PostgreSqlTheory]
    [InlineData(Outcome.Pass, true, "PTTAVM: API bilgileri değişti.")]
    [InlineData(Outcome.Refuse, false, "PTTAVM: API bilgileri değişti, doğrulanamadı.")]
    [InlineData(Outcome.Refuse, true, null)]
    public async Task A_saved_key_leaves_one_audit_line_and_a_refused_one_none(Outcome outcome, bool working, string? expected)
    {
        var seed = await SeedAsync(working);
        try
        {
            using var host = Host(outcome, new Calls());
            await PutAsync(host, seed);
            Assert.Equal(expected is null ? [] : [("CONNECTION_CREDENTIAL_CHANGED", expected)], await AuditAsync(seed.ConnectionId));
        }
        finally { await CleanupAsync(seed); }
    }

    // L11-02: the settings (old → new) and the on/off switch leave a line each; a save that changes nothing leaves none.
    [PostgreSqlFact]
    public async Task Changed_settings_and_the_on_off_switch_leave_audit_lines()
    {
        var seed = await SeedAsync();
        try
        {
            using var host = Host(Outcome.Pass, new Calls());
            var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
            using (client)
            {
                async Task SendAsync(HttpMethod method, string path, object body)
                {
                    await using var db = NewContext();
                    var version = await db.PlatformConnections.Where(x => x.Id == seed.ConnectionId).Select(x => x.Version).SingleAsync();
                    var request = ApiTestHost.Json(method, $"/api/v1/connections/{seed.ConnectionId:D}{path}", csrf, body);
                    request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                    request.Headers.TryAddWithoutValidation("If-Match", $"\"v{version}\"");
                    using var response = await client.SendAsync(request);
                    Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
                }
                const string name = "PttAVM kimlik kaydı testi";
                await SendAsync(HttpMethod.Patch, "", new { displayName = name });
                Assert.Empty(await AuditAsync(seed.ConnectionId));
                await SendAsync(HttpMethod.Patch, "", new { displayName = "Yeni Ad", invoiceCreationEnabled = false });
                await SendAsync(HttpMethod.Put, "/active", new { active = false });
                await SendAsync(HttpMethod.Put, "/active", new { active = false });
            }
            Assert.Equal(
            [
                ("CONNECTION_SETTINGS_CHANGED", "PTTAVM: fatura oluşturma açık → kapalı; ad PttAVM kimlik kaydı testi → Yeni Ad."),
                ("CONNECTION_DEACTIVATED", "PTTAVM: durum ACTIVE → DISABLED.")
            ], await AuditAsync(seed.ConnectionId));
        }
        finally { await CleanupAsync(seed); }
    }

    private sealed class CaptureProvider(System.Collections.Concurrent.ConcurrentQueue<string> lines) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Capture(lines);
        public void Dispose() { }

        private sealed class Capture(System.Collections.Concurrent.ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => lines.Enqueue(formatter(state, exception) + exception);
        }
    }

    private static readonly TokenHasher Hasher = new(Encoding.UTF8.GetBytes("credential-save-lease-key-32-bytes!!"));

    // ARC-007 F3: the check is one job of the connection (it was none before), added already leased to the request and closed with
    // the check's own outcome, whatever became of the keys: the row is written outside the credential transaction, so a rollback
    // keeps it. It carries no key (payload "{}"), counts one try, and no lease finds it once closed.
    private static void AssertJobs(State state, JobStatus status, string? errorCode)
    {
        var job = Assert.Single(state.Jobs);
        Assert.Equal(("PTTAVM_CONNECTION_TEST", status, errorCode), (job.JobType, job.Status, job.LastErrorCode));
        Assert.Equal(("user", 1, 2, "{}"), (job.TriggerType, job.AttemptCount, job.MaxAttempts, job.PayloadJson));
        Assert.StartsWith(InlineJobKeys.ConnectionTest, job.JobDedupKey, StringComparison.Ordinal);
        Assert.True(job.CompletedAt is not null && job.LeaseTokenHash is null);
        var attempt = Assert.Single(state.Attempts);
        Assert.Equal((status == JobStatus.Succeeded, true), (attempt.Succeeded, attempt.CompletedAt is not null));
        using var db = NewContext();
        // As the owner's own connection test: its failure is answered on screen, no problem record (InlineJobKeys).
        Assert.DoesNotContain(job.Id, OpenJobFailures.Query(db, job.TenantId, includeAcknowledged: true).Select(x => x.Id).ToList());
        Assert.Null(JobLeases.For(db, Hasher, TimeProvider.System).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, null, job.Id).GetAwaiter().GetResult());
    }

    // Seen from another connection while the check runs: the job is already there, leased, though the keys are not saved yet.
    private static void AssertJobsDuringCheck(State state)
    {
        var job = Assert.Single(state.Jobs);
        Assert.Equal((JobStatus.Leased, 1, "{}"), (job.Status, job.AttemptCount, job.PayloadJson));
    }

    private sealed class ScriptedMarketplace(Outcome outcome, Calls calls, AppDbContext db) : IConnectionPort
    {
        public async Task<AdapterResult<ConnectionIdentity>> TestAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls.Tests);
            calls.CheckedCredentialId = await db.PlatformCredentials.AsNoTracking().Where(x => x.ConnectionId == context.ConnectionId && x.RevokedAt == null).OrderByDescending(x => x.CreatedAt).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
            calls.Entered.TrySetResult();
            if (calls.Gate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == context.ConnectionId, cancellationToken);
            return outcome switch
            {
                Outcome.Refuse => AdapterResult<ConnectionIdentity>.Failure(new(AdapterErrorClass.Authentication, "PTTAVM_CREDENTIALS_REJECTED", (calls.Quote ? $"Kullanıcı {NewUser} ve şifre {NewPassword} ({string.Join(" / ", Forms)}) kabul edilmedi." : "API kullanıcı adı veya şifresi hatalı."), 401, null, null)),
                Outcome.Timeout => AdapterResult<ConnectionIdentity>.Failure(new(AdapterErrorClass.TransientNetwork, "PTTAVM_TIMEOUT", (calls.Quote ? $"Zaman aşımı: {NewUser} / {NewPassword} ({string.Join(" / ", Forms)}) isteği yanıtsız kaldı." : "Pazaryeri zamanında yanıt vermedi."), null, null, null)),
                _ => AdapterResult<ConnectionIdentity>.Success(new(connection.PlatformCode, connection.Environment, connection.ExternalStoreId, connection.ApiVersion, "scope"))
            };
        }

        public async Task<AdapterResult<IReadOnlyList<CapabilityEvidence>>> DiscoverCapabilitiesAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls.Discoveries);
            var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == context.ConnectionId, cancellationToken);
            IReadOnlyList<CapabilityEvidence> evidence = new[] { MarketplaceCapabilities.ConnectionTest, MarketplaceCapabilities.ProductRead, MarketplaceCapabilities.OrderRead }
                .Select(code => new CapabilityEvidence(code, "SUPPORTED", connection.ApiVersion, connection.Environment, connection.ExternalStoreId, "https://example.test", "test", null, null, "Sahte pazaryeri kanıtı.", null, DateTimeOffset.UtcNow))
                .ToList();
            return AdapterResult<IReadOnlyList<CapabilityEvidence>>.Success(evidence);
        }
    }
}
