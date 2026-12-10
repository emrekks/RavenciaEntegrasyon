using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The worker's own jobs (the scheduled read, the automatic connection test, the sends) close through JobLeaseService.CompleteAsync, like
// the inline runs do; the error text an adapter returns can quote the keys it was sent. The completion masks the connection's saved keys
// (InlineRunSecrets) in the job's, the attempt's and the alert's text, and reads the saved credential only when there is an error text.
// Invented keys only.
[Collection("postgres-integration")]
public sealed class JobLeaseServiceSecretMaskPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Key = "kayitli-anahtar-7QW";
    private const string Secret = "kayitli/sifre+4ZK";

    // Counts the protectors the service asks for: the saved credential is read through one.
    private sealed class CountingProtection(IDataProtectionProvider inner) : IDataProtectionProvider
    {
        public int Reads { get; private set; }
        public void Reset() => Reads = 0;
        public IDataProtector CreateProtector(string purpose) { Reads++; return inner.CreateProtector(purpose); }
    }

    private sealed record Seed(Tenant Tenant, PlatformConnection Connection, IntegrationJob Job);

    private async Task<Seed> SeedAsync(IDataProtectionProvider protection, string jobType = MarketplaceJobTypes.ProductCreate, bool withCredential = true, bool withConnection = true)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"jls-{Guid.NewGuid():N}", DisplayName = "jls", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Worker sır maskesi", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var suffix = Guid.NewGuid().ToString("N");
        var job = new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = withConnection ? connection.Id : null,
            JobType = jobType,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "jls-hash",
            JobDedupKey = $"jls-{suffix}",
            EffectIdempotencyKey = $"jls-{suffix}",
            Priority = 1,
            Status = JobStatus.Pending,
            AvailableAt = now.AddMinutes(-1),
            MaxAttempts = 1,
            CorrelationId = $"jls-{suffix}",
            CreatedAt = now,
            Version = 1
        };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.IntegrationJobs.Add(job);
        if (withCredential)
            db.PlatformCredentials.Add(new PlatformCredential
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                CredentialType = "API_KEY_SECRET",
                MaskedHint = "***",
                CreatedAt = now,
                ProtectedPayload = BoundSecret.ProtectForConnection(protection.CreateProtector(BoundSecret.CredentialPurpose), tenant.Id, connection.Id, JsonSerializer.Serialize(new { ApiKey = Key, ApiSecret = Secret }))
            });
        await db.SaveChangesAsync();
        return new Seed(tenant, connection, job);
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.PanelNotifications.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.JobAttempts.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformCredentials.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }

    // The service as the worker gets it: from the container, whose registration supplies the data protection and the logger.
    private ServiceProvider Container(IDataProtectionProvider protection, AppDbContext db) => new ServiceCollection()
        .AddLogging()
        .AddSingleton(protection)
        .AddSingleton(fixture.TokenHasher)
        .AddSingleton(fixture.TimeProvider)
        .AddSingleton(db)
        .AddScoped<IJobLeaseService, JobLeaseService>()
        .BuildServiceProvider();

    private static async Task<LeasedJob> LeaseAsync(IJobLeaseService leases, Guid jobId) =>
        await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: jobId) ?? throw new InvalidOperationException("The job was not leased.");

    // What an adapter's SafeMessage can do: quote the key, its encoded forms and the Basic pair it sent.
    private static string Refusal() =>
        $"401: kimlik reddedildi (key={Key}; secret={Secret}; url={Uri.EscapeDataString(Secret)}; basic={Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Key}:{Secret}"))})";

    private static void AssertClean(string? text)
    {
        Assert.NotNull(text);
        Assert.DoesNotContain(Key, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Uri.EscapeDataString(Secret), text, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Key}:{Secret}")), text, StringComparison.Ordinal);
        Assert.Contains(InlineRunSecrets.Mask, text, StringComparison.Ordinal);
        Assert.Contains("kimlik reddedildi", text, StringComparison.Ordinal);
    }

    [PostgreSqlFact]
    public async Task A_worker_run_that_ends_in_an_error_quoting_the_keys_leaves_no_key_in_the_job_the_attempt_the_event_or_the_alert()
    {
        var protection = new CountingProtection(new EphemeralDataProtectionProvider());
        var seed = await SeedAsync(protection);
        protection.Reset();
        try
        {
            await using var db = fixture.CreateContext();
            await using var container = Container(protection, db);
            var leases = container.GetRequiredService<IJobLeaseService>();
            var leased = await LeaseAsync(leases, seed.Job.Id);

            // MaxAttempts is 1, so the retry the adapter asks for ends the job DEAD (the alert's own case).
            Assert.True(await leases.CompleteAsync(leased.Id, leased.LeaseToken, JobExecutionResult.Retry("ADAPTER_REFUSED", Refusal()), CancellationToken.None));

            await using var verify = fixture.CreateContext();
            var job = await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.Job.Id);
            Assert.Equal(JobStatus.Dead, job.Status);
            Assert.Equal("ADAPTER_REFUSED", job.LastErrorCode);
            AssertClean(job.LastErrorSummary);
            AssertClean((await verify.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == seed.Job.Id)).ErrorSummary);
            foreach (var item in await verify.IntegrationOutboxEvents.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id).ToListAsync())
            {
                Assert.DoesNotContain(Key, item.PayloadJson, StringComparison.Ordinal);
                Assert.DoesNotContain(Secret, item.PayloadJson, StringComparison.Ordinal);
            }

            // The bell's alert is written from the stored text.
            await using var alerts = fixture.CreateContext();
            await JobFailureAlerts.RaiseAsync(alerts, DateTimeOffset.UtcNow, TimeSpan.FromDays(1), CancellationToken.None);
            var notices = await verify.PanelNotifications.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id).ToListAsync();
            Assert.NotEmpty(notices);
            foreach (var notice in notices)
            {
                Assert.DoesNotContain(Key, notice.Message, StringComparison.Ordinal);
                Assert.Contains(InlineRunSecrets.Mask, notice.Message, StringComparison.Ordinal);
                Assert.DoesNotContain(Secret, notice.Message, StringComparison.Ordinal);
                Assert.DoesNotContain(Key, notice.Payload ?? "", StringComparison.Ordinal);
                Assert.DoesNotContain(Secret, notice.Payload ?? "", StringComparison.Ordinal);
            }
            Assert.Equal(1, protection.Reads);
        }
        finally { await CleanupAsync(seed.Tenant.Id); }
    }

    [PostgreSqlFact]
    public async Task A_deferred_or_blocked_worker_run_is_masked_too()
    {
        var protection = new EphemeralDataProtectionProvider();
        var seed = await SeedAsync(protection);
        try
        {
            await using var db = fixture.CreateContext();
            await using var container = Container(protection, db);
            var leases = container.GetRequiredService<IJobLeaseService>();
            var leased = await LeaseAsync(leases, seed.Job.Id);

            Assert.True(await leases.CompleteAsync(leased.Id, leased.LeaseToken, JobExecutionResult.Blocked("INVALID_CREDENTIALS", Refusal()), CancellationToken.None));

            await using var verify = fixture.CreateContext();
            var job = await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.Job.Id);
            Assert.Equal(JobStatus.Blocked, job.Status);
            AssertClean(job.LastErrorSummary);
            AssertClean((await verify.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == seed.Job.Id)).ErrorSummary);
        }
        finally { await CleanupAsync(seed.Tenant.Id); }
    }

    [PostgreSqlFact]
    public async Task A_run_that_succeeded_reads_no_credential()
    {
        var protection = new CountingProtection(new EphemeralDataProtectionProvider());
        var seed = await SeedAsync(protection);
        protection.Reset();
        try
        {
            await using var db = fixture.CreateContext();
            await using var container = Container(protection, db);
            var leases = container.GetRequiredService<IJobLeaseService>();
            var leased = await LeaseAsync(leases, seed.Job.Id);

            Assert.True(await leases.CompleteAsync(leased.Id, leased.LeaseToken, JobExecutionResult.Success(), CancellationToken.None));

            Assert.Equal(0, protection.Reads);
            await using var verify = fixture.CreateContext();
            Assert.Equal(JobStatus.Succeeded, (await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.Job.Id)).Status);
        }
        finally { await CleanupAsync(seed.Tenant.Id); }
    }

    [PostgreSqlFact]
    public async Task A_job_without_a_connection_is_not_masked_and_reads_no_credential()
    {
        var protection = new CountingProtection(new EphemeralDataProtectionProvider());
        var seed = await SeedAsync(protection, withConnection: false);
        protection.Reset();
        try
        {
            await using var db = fixture.CreateContext();
            await using var container = Container(protection, db);
            var leases = container.GetRequiredService<IJobLeaseService>();
            var leased = await LeaseAsync(leases, seed.Job.Id);

            Assert.True(await leases.CompleteAsync(leased.Id, leased.LeaseToken, JobExecutionResult.Blocked("SOME_STOP", "Satır reddedildi: kayitli-anahtar-7QW"), CancellationToken.None));

            Assert.Equal(0, protection.Reads);
            await using var verify = fixture.CreateContext();
            Assert.Equal("Satır reddedildi: kayitli-anahtar-7QW", (await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.Job.Id)).LastErrorSummary);
        }
        finally { await CleanupAsync(seed.Tenant.Id); }
    }

    [PostgreSqlFact]
    public async Task An_unreadable_saved_credential_warns_once_without_a_key_and_the_job_still_completes()
    {
        var protection = new EphemeralDataProtectionProvider();
        var seed = await SeedAsync(protection);
        try
        {
            await using (var corrupt = fixture.CreateContext())
                await corrupt.PlatformCredentials.Where(x => x.TenantId == seed.Tenant.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ProtectedPayload, "not-a-protected-payload-8XK"));
            var logger = new ListLogger<JobLeaseService>();
            await using var db = fixture.CreateContext();
            var leases = new JobLeaseService(db, fixture.TokenHasher, fixture.TimeProvider, protection, logger);
            var leased = await LeaseAsync(leases, seed.Job.Id);

            Assert.True(await leases.CompleteAsync(leased.Id, leased.LeaseToken, JobExecutionResult.Blocked("INVALID_CREDENTIALS", "Reddedildi"), CancellationToken.None));

            var warning = Assert.Single(logger.Lines);
            Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, warning.Level);
            Assert.Contains(seed.Connection.Id.ToString(), warning.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("not-a-protected-payload-8XK", warning.Message, StringComparison.Ordinal);
            await using var verify = fixture.CreateContext();
            var job = await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.Job.Id);
            Assert.Equal(JobStatus.Blocked, job.Status);
            Assert.Equal("Reddedildi", job.LastErrorSummary);
        }
        finally { await CleanupAsync(seed.Tenant.Id); }
    }

    private sealed class ListLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
    }
}
