using System.Data.Common;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The worker's own jobs (the scheduled read, the automatic connection test, the sends) close through JobLeaseService.CompleteAsync, like
// the inline runs do; the error text an adapter returns can quote the keys it was sent. The completion masks the connection's saved keys
// (JobErrorMask, InlineRunSecrets) in the job's, the attempt's and the alert's text, and reads the saved credential only when there is an
// error text. The worker completes through the lease-control pool (LeaseControlDatabase.Open), so the tests run that very path, built by
// the production registration (AddMarketplaceInfrastructure + AddLeaseControlDatabase). Invented keys only.
[Collection("postgres-integration")]
public sealed class JobLeaseServiceSecretMaskPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Key = "kayitli-anahtar-7QW";
    private const string Secret = "kayitli/sifre+4ZK";

    // Counts the protectors the mask asks for: the saved credential is read through one.
    private sealed class CountingProtection(IDataProtectionProvider inner) : IDataProtectionProvider
    {
        public int Reads { get; private set; }
        public void Reset() => Reads = 0;
        public IDataProtector CreateProtector(string purpose) { Reads++; return inner.CreateProtector(purpose); }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
    }

    // Refuses the lookup of the connection's store id, the first thing the mask reads.
    private sealed class RefuseConnectionLookup : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("\"ExternalStoreId\"", StringComparison.Ordinal) && !command.CommandText.Contains("\"JobType\"", StringComparison.Ordinal)
                ? throw new InvalidOperationException("the lookup failed")
                : base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    // The worker's container: the production registration, the lease-control pool on, the database of the test run. A counting data
    // protection provider replaces the production one when the test counts the credential reads.
    private sealed class Host : IDisposable
    {
        public ServiceProvider Services { get; }
        public IDataProtectionProvider Protection { get; }
        public CountingProtection? Counter { get; }

        public Host(bool counting)
        {
            var keys = Path.Combine(Path.GetTempPath(), $"jls-keys-{Guid.NewGuid():N}");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:AppDb"] = Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"),
                ["Security:CredentialKey"] = Convert.ToBase64String(new byte[32]),
                ["MARKETPLACEHUB_ENVIRONMENT"] = "PILOT_LOCAL",
                ["DataProtection:KeysRoot"] = keys,
                [QueueResilienceSettings.LeaseControlPoolKey] = "true"
            }).Build();
            var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(configuration).AddMarketplaceInfrastructure(configuration).AddLeaseControlDatabase(configuration);
            if (counting)
            {
                Counter = new CountingProtection(new EphemeralDataProtectionProvider());
                services.AddSingleton<IDataProtectionProvider>(Counter);
            }
            Services = services.BuildServiceProvider();
            Protection = Services.GetRequiredService<IDataProtectionProvider>();
        }

        public void Dispose() => Services.Dispose();
    }

    private sealed record Seed(Tenant Tenant, PlatformConnection Connection, IntegrationJob Job);

    private async Task<Seed> SeedAsync(IDataProtectionProvider protection, bool withConnection = true, bool withCredential = true)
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
            JobType = MarketplaceJobTypes.ProductCreate,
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
        }.Stamped();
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

    // The worker leases through the request-scoped service of its container and completes through the lease-control pool.
    private static async Task<LeasedJob> LeaseAsync(Host host, Guid jobId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var leases = scope.ServiceProvider.GetRequiredService<IJobLeaseService>();
        return await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: jobId) ?? throw new InvalidOperationException("The job was not leased.");
    }

    private static async Task<bool> CompleteLikeTheWorkerAsync(Host host, LeasedJob leased, JobExecutionResult result)
    {
        await using var control = host.Services.GetRequiredService<LeaseControlDatabase>().Open();
        return await control.Jobs.CompleteAsync(leased.Id, leased.LeaseToken, result, CancellationToken.None);
    }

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
    public async Task A_worker_run_completed_through_the_lease_control_pool_leaves_no_key_in_the_job_the_attempt_the_event_or_the_alert()
    {
        using var host = new Host(counting: false);
        var seed = await SeedAsync(host.Protection);
        try
        {
            var leased = await LeaseAsync(host, seed.Job.Id);

            // MaxAttempts is 1, so the retry the adapter asks for ends the job DEAD (the alert's own case).
            Assert.True(await CompleteLikeTheWorkerAsync(host, leased, JobExecutionResult.Retry("ADAPTER_REFUSED", Refusal())));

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
        }
        finally { await CleanupAsync(seed.Tenant.Id); }
    }

    [PostgreSqlFact]
    public async Task A_blocked_run_completed_through_the_containers_scoped_service_is_masked_too()
    {
        using var host = new Host(counting: false);
        var seed = await SeedAsync(host.Protection);
        try
        {
            var leased = await LeaseAsync(host, seed.Job.Id);
            await using (var scope = host.Services.CreateAsyncScope())
                Assert.True(await scope.ServiceProvider.GetRequiredService<IJobLeaseService>().CompleteAsync(leased.Id, leased.LeaseToken, JobExecutionResult.Blocked("INVALID_CREDENTIALS", Refusal()), CancellationToken.None));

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
        using var host = new Host(counting: true);
        var seed = await SeedAsync(host.Protection);
        try
        {
            var leased = await LeaseAsync(host, seed.Job.Id);
            host.Counter!.Reset();

            Assert.True(await CompleteLikeTheWorkerAsync(host, leased, JobExecutionResult.Success()));

            Assert.Equal(0, host.Counter.Reads);
            await using var verify = fixture.CreateContext();
            Assert.Equal(JobStatus.Succeeded, (await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.Job.Id)).Status);
        }
        finally { await CleanupAsync(seed.Tenant.Id); }
    }

    [PostgreSqlFact]
    public async Task A_job_without_a_connection_is_not_masked_and_reads_no_credential()
    {
        using var host = new Host(counting: true);
        var seed = await SeedAsync(host.Protection, withConnection: false);
        try
        {
            var leased = await LeaseAsync(host, seed.Job.Id);
            host.Counter!.Reset();

            Assert.True(await CompleteLikeTheWorkerAsync(host, leased, JobExecutionResult.Blocked("SOME_STOP", "Satır reddedildi: kayitli-anahtar-7QW")));

            Assert.Equal(0, host.Counter.Reads);
            await using var verify = fixture.CreateContext();
            Assert.Equal("Satır reddedildi: kayitli-anahtar-7QW", (await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.Job.Id)).LastErrorSummary);
        }
        finally { await CleanupAsync(seed.Tenant.Id); }
    }

    // A saved credential that exists but cannot be read: its keys are unknown, so the text is not written as it came (the code stays and the job completes); one warning per connection and minute, without its text.
    [PostgreSqlFact]
    public async Task An_unreadable_saved_credential_hides_the_error_text_and_warns_once_per_minute_and_the_job_still_completes()
    {
        var protection = new EphemeralDataProtectionProvider();
        var seed = await SeedAsync(protection);
        try
        {
            await using (var corrupt = fixture.CreateContext())
                await corrupt.PlatformCredentials.Where(x => x.TenantId == seed.Tenant.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ProtectedPayload, "not-a-protected-payload-8XK"));
            var logger = new ListLogger<JobErrorMask>();
            var mask = new JobErrorMask(protection, logger);
            await using var db = fixture.CreateContext();
            var leases = new JobLeaseService(db, fixture.TokenHasher, fixture.TimeProvider, mask);
            var leased = await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: seed.Job.Id) ?? throw new InvalidOperationException("The job was not leased.");

            Assert.True(await leases.CompleteAsync(leased.Id, leased.LeaseToken, JobExecutionResult.Blocked("INVALID_CREDENTIALS", "Reddedildi"), CancellationToken.None));
            // A failing connection's every job would warn; the second read in the same minute does not.
            await mask.MaskedAsync(db, seed.Tenant.Id, seed.Connection.Id, "Reddedildi", CancellationToken.None);

            var warning = Assert.Single(logger.Lines);
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.Contains(seed.Connection.Id.ToString(), warning.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("not-a-protected-payload-8XK", warning.Message, StringComparison.Ordinal);
            await using var verify = fixture.CreateContext();
            var job = await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.Job.Id);
            Assert.Equal(JobStatus.Blocked, job.Status);
            Assert.Equal(("INVALID_CREDENTIALS", JobErrorMask.Hidden), (job.LastErrorCode, job.LastErrorSummary));
            Assert.Equal(JobErrorMask.Hidden, (await verify.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == seed.Job.Id)).ErrorSummary);
        }
        finally { await CleanupAsync(seed.Tenant.Id); }
    }

    // A connection that has no saved credential (a draft) has nothing to mask: the text is written as it is.
    [PostgreSqlFact]
    public async Task A_connection_without_a_saved_credential_keeps_its_error_text_as_it_is()
    {
        var protection = new EphemeralDataProtectionProvider();
        var seed = await SeedAsync(protection, withCredential: false);
        try
        {
            var logger = new ListLogger<JobErrorMask>();
            await using var db = fixture.CreateContext();
            var leases = new JobLeaseService(db, fixture.TokenHasher, fixture.TimeProvider, new JobErrorMask(protection, logger));
            var leased = await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: seed.Job.Id) ?? throw new InvalidOperationException("The job was not leased.");

            Assert.True(await leases.CompleteAsync(leased.Id, leased.LeaseToken, JobExecutionResult.Blocked("INVALID_CREDENTIALS", "Kimlik yok: reddedildi"), CancellationToken.None));

            Assert.Empty(logger.Lines);
            await using var verify = fixture.CreateContext();
            Assert.Equal("Kimlik yok: reddedildi", (await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.Job.Id)).LastErrorSummary);
        }
        finally { await CleanupAsync(seed.Tenant.Id); }
    }

    // When the keys cannot be looked up at all the text is not written as it came: a fixed sentence takes its place, the error code stays,
    // the job does not stay leased, and one warning without the exception's message is logged.
    [PostgreSqlFact]
    public async Task A_failing_credential_lookup_hides_the_error_text_but_still_completes_the_job()
    {
        var protection = new EphemeralDataProtectionProvider();
        var seed = await SeedAsync(protection);
        try
        {
            var logger = new ListLogger<JobErrorMask>();
            await using var db = fixture.CreateContextWith(new RefuseConnectionLookup());
            var leases = new JobLeaseService(db, fixture.TokenHasher, fixture.TimeProvider, new JobErrorMask(protection, logger));
            var leased = await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: seed.Job.Id) ?? throw new InvalidOperationException("The job was not leased.");

            Assert.True(await leases.CompleteAsync(leased.Id, leased.LeaseToken, JobExecutionResult.Blocked("INVALID_CREDENTIALS", Refusal()), CancellationToken.None));

            await using var verify = fixture.CreateContext();
            var job = await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.Job.Id);
            Assert.Equal((JobStatus.Blocked, "INVALID_CREDENTIALS", JobErrorMask.Hidden), (job.Status, job.LastErrorCode, job.LastErrorSummary));
            Assert.Equal(JobErrorMask.Hidden, (await verify.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == seed.Job.Id)).ErrorSummary);
            var warning = Assert.Single(logger.Lines);
            Assert.DoesNotContain("the lookup failed", warning.Message, StringComparison.Ordinal);
        }
        finally { await CleanupAsync(seed.Tenant.Id); }
    }
}
