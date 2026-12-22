using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 5 Dec 2026: saving new keys is one step. The save checks them with the real connection test (here against a
// fake marketplace) in one transaction: an active store stays active, a working one is never broken by keys the
// marketplace refuses or could not check, a switched-off store stays off, and no write or flow switch moves.
[Collection("postgres-integration")]
public sealed class ConnectionCredentialSavePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string SettingsJson = """{"ExternalWritesEnabled":true,"InvoiceCreationEnabled":true}""";

    [PostgreSqlTheory]
    [InlineData("PTTAVM")]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public async Task ActiveConnection_ValidNewKeys_StaysActiveInOneCall(string platformCode)
    {
        var seeded = await SeedAsync(platformCode, "ACTIVE", working: true);
        try
        {
            var port = new FakeMarketplace(Outcome.Pass);
            var result = await SaveAsync(seeded, port);

            Assert.True(result.Succeeded, result.Error?.Message);
            Assert.Equal("ACTIVE", result.Value!.Status);
            await using var verify = fixture.CreateContext();
            var connection = await verify.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seeded.Connection.Id);
            Assert.Equal("ACTIVE", connection.Status);
            Assert.NotNull(connection.LastSuccessAt);
            Assert.Null(connection.LastErrorCode);
            var key = Assert.Single(await verify.PlatformCredentials.AsNoTracking().Where(x => x.ConnectionId == seeded.Connection.Id).ToListAsync());
            Assert.NotEqual(seeded.Credential.Id, key.Id);
            // The check ran against the new keys, not the replaced ones.
            Assert.Equal(key.Id, port.CheckedCredentialId);
            await AssertSwitchesUnchangedAsync(verify, seeded);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ActiveConnection_RefusedNewKeys_SavesNothingAndReturnsTheMarketplaceAnswer()
    {
        var seeded = await SeedAsync("PTTAVM", "ACTIVE", working: true);
        try
        {
            var result = await SaveAsync(seeded, new FakeMarketplace(Outcome.Refuse));

            Assert.False(result.Succeeded);
            Assert.Equal(ConnectionCredentialSave.CheckRefusedCode, result.Error!.Code);
            Assert.Contains("API kullanıcı adı veya şifresi hatalı", result.Error.Message, StringComparison.Ordinal);
            Assert.Contains("kaydedilmedi", result.Error.Message, StringComparison.Ordinal);
            await AssertUntouchedAsync(seeded);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    // A timeout is not a pass: unknown stays unknown, and a working store keeps its working keys.
    [PostgreSqlFact]
    public async Task ActiveConnection_CheckTimesOut_SavesNothing()
    {
        var seeded = await SeedAsync("PTTAVM", "ACTIVE", working: true);
        try
        {
            var result = await SaveAsync(seeded, new FakeMarketplace(Outcome.Timeout));

            Assert.False(result.Succeeded);
            Assert.Equal(ConnectionCredentialSave.CheckUnknownCode, result.Error!.Code);
            Assert.Contains("doğrulayamadı", result.Error.Message, StringComparison.Ordinal);
            Assert.Contains("zamanında yanıt vermedi", result.Error.Message, StringComparison.Ordinal);
            await AssertUntouchedAsync(seeded);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    // B12: another job holds the connection, so the marketplace is never asked: the answer names no marketplace answer and says what
    // became of the keys.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABusyConnection_SaysTheKeysWereNotChecked_AndWhatWasSaved(bool working)
    {
        var seeded = await SeedAsync("PTTAVM", "ACTIVE", working);
        try
        {
            await using var holder = fixture.CreateContext();
            await using var held = await MarketplaceSyncExecutionLock.TryAcquireAsync(holder, seeded.Connection.Id, "PTTAVM_CONNECTION_TEST", CancellationToken.None);
            Assert.NotNull(held);
            var port = new FakeMarketplace(Outcome.Pass);
            var result = await SaveAsync(seeded, port);

            Assert.Null(port.CheckedCredentialId);
            Assert.Equal(working ? ConnectionCredentialSave.CheckUnknownCode : ConnectionCredentialSave.SavedUnverifiedCode, result.Error!.Code);
            Assert.DoesNotContain("Pazaryerinin yanıtı", result.Error.Message, StringComparison.Ordinal);
            Assert.Contains("tarafına sorulmadı", result.Error.Message, StringComparison.Ordinal);
            if (working)
            {
                Assert.StartsWith("Yeni kimlik bilgileri kaydedilmedi", result.Error.Message, StringComparison.Ordinal);
                await AssertUntouchedAsync(seeded);
                return;
            }
            Assert.StartsWith("Kimlik bilgileri kaydedildi", result.Error.Message, StringComparison.Ordinal);
            await using var verify = fixture.CreateContext();
            Assert.Equal("DRAFT", (await verify.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seeded.Connection.Id)).Status);
            Assert.NotEqual(seeded.Credential.Id, (await verify.PlatformCredentials.AsNoTracking().SingleAsync(x => x.ConnectionId == seeded.Connection.Id)).Id);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task PassiveConnection_ValidNewKeys_StaysPassive()
    {
        var seeded = await SeedAsync("PTTAVM", "DISABLED", working: true);
        try
        {
            var result = await SaveAsync(seeded, new FakeMarketplace(Outcome.Pass));

            Assert.True(result.Succeeded, result.Error?.Message);
            Assert.Equal("DISABLED", result.Value!.Status);
            await using var verify = fixture.CreateContext();
            var connection = await verify.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seeded.Connection.Id);
            Assert.Equal("DISABLED", connection.Status);
            // The passing check counts for a later activation (it is newer than the switch-off).
            Assert.True(connection.LastSuccessAt > connection.DisabledAt);
            Assert.NotEqual(seeded.Credential.Id, (await verify.PlatformCredentials.AsNoTracking().SingleAsync(x => x.ConnectionId == seeded.Connection.Id)).Id);
            await AssertSwitchesUnchangedAsync(verify, seeded);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    // The owner's case: the marketplace refused the old keys, the new ones pass, the store is active again at once.
    [PostgreSqlFact]
    public async Task ActiveConnectionWithRefusedKeys_ValidNewKeys_IsActiveAgain()
    {
        var seeded = await SeedAsync("PTTAVM", "ACTIVE", working: false);
        try
        {
            var result = await SaveAsync(seeded, new FakeMarketplace(Outcome.Pass));

            Assert.True(result.Succeeded, result.Error?.Message);
            await using var verify = fixture.CreateContext();
            var connection = await verify.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seeded.Connection.Id);
            Assert.Equal("ACTIVE", connection.Status);
            Assert.Null(connection.LastErrorCode);
            await AssertSwitchesUnchangedAsync(verify, seeded);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    // Nothing worked before, so there is nothing to protect: the new keys are kept, the connection is not active and the
    // answer says so.
    [PostgreSqlFact]
    public async Task ActiveConnectionWithRefusedKeys_RefusedNewKeys_KeepsThemButNotActive()
    {
        var seeded = await SeedAsync("PTTAVM", "ACTIVE", working: false);
        try
        {
            var result = await SaveAsync(seeded, new FakeMarketplace(Outcome.Refuse));

            Assert.False(result.Succeeded);
            Assert.Equal(ConnectionCredentialSave.SavedUnverifiedCode, result.Error!.Code);
            Assert.Contains("aktif değil", result.Error.Message, StringComparison.Ordinal);
            await using var verify = fixture.CreateContext();
            var connection = await verify.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seeded.Connection.Id);
            Assert.Equal("DRAFT", connection.Status);
            Assert.Equal("PTTAVM_CREDENTIALS_REJECTED", connection.LastErrorCode);
            Assert.NotEqual(seeded.Credential.Id, (await verify.PlatformCredentials.AsNoTracking().SingleAsync(x => x.ConnectionId == seeded.Connection.Id)).Id);
            await AssertSwitchesUnchangedAsync(verify, seeded);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    // ARC-007 F3: a server that dies mid-save loses the keys it had not committed (they live in the transaction); the check's job,
    // written outside it, is left to the reaper, and the worker that takes it over tests the keys that are SAVED (the old ones),
    // which is the truth about the store; the check is a read, so running it again is safe.
    [PostgreSqlFact]
    public async Task AServerThatDiesMidSave_LeavesTheCheckToTheWorker_WhichTestsTheKeysThatAreSaved()
    {
        var seeded = await SeedAsync("PTTAVM", "ACTIVE", working: true);
        try
        {
            var hanging = new HangingProcessor();
            using var shutdown = new CancellationTokenSource();
            await using var db = fixture.CreateContext();
            var dataProtection = new EphemeralDataProtectionProvider();
            var configuration = new ConfigurationBuilder().Build();
            var connections = new MarketplaceConnectionService(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, fixture.TokenHasher, fixture.TimeProvider, configuration);
            var services = new ServiceCollection();
            services.AddSingleton(fixture.TimeProvider);
            services.AddSingleton<IDataProtectionProvider>(dataProtection);
            services.AddLogging();
            services.AddLogging();
            services.AddSingleton<IDataProtectionProvider>(dataProtection);
            services.AddLogging();
            services.AddLogging();
            services.AddScoped(_ => fixture.CreateContext());
            services.AddScoped<IJobLeaseService>(provider => JobLeases.For(provider.GetRequiredService<AppDbContext>(), fixture.TokenHasher, fixture.TimeProvider));
            await using var provider = services.BuildServiceProvider();
            var save = new ConnectionCredentialSave(db, connections, hanging, null!, provider.GetRequiredService<IServiceScopeFactory>());
            var request = save.SaveAsync(seeded.Tenant.Id, seeded.Connection.Id, seeded.Connection.Version, new CredentialCommand("yenikullanici1", "yenisifre1"), "mid-save-crash", shutdown.Token);
            await hanging.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // Seen from another connection: the job is there and leased; the keys are the old ones only (the new ones are uncommitted).
            await using var other = fixture.CreateContext();
            var job = await other.IntegrationJobs.AsNoTracking().SingleAsync(x => x.ConnectionId == seeded.Connection.Id);
            Assert.Equal((JobStatus.Leased, "{}"), (job.Status, job.PayloadJson));
            Assert.Equal([seeded.Credential.Id], await other.PlatformCredentials.AsNoTracking().Where(x => x.ConnectionId == seeded.Connection.Id && x.RevokedAt == null).Select(x => x.Id).ToListAsync());

            // The server is gone: its database connection drops (the uncommitted keys and the row lock go with it), the lease runs out,
            // the reaper hands the job back, the worker runs the check again.
            await other.Database.ExecuteSqlRawAsync("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state = 'idle in transaction'");
            await other.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.LeaseExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
            var worker = JobLeases.For(other, fixture.TokenHasher, fixture.TimeProvider);
            Assert.True(await worker.ReapExpiredAsync(CancellationToken.None) >= 1);
            await other.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.AvailableAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
            other.ChangeTracker.Clear();
            var leased = await worker.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, null, job.Id);
            Assert.NotNull(leased);
            var port = new FakeMarketplace(Outcome.Pass) { Db = other };
            var processor = new MarketplaceJobProcessor(other, port, null!, null!, null!, null!, null!, null!, null!, null!, null!, configuration, fixture.TimeProvider);
            var result = await processor.ProcessAsync(leased.TenantId, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, CancellationToken.None, leased.Id);
            Assert.True(result.Succeeded, result.ErrorSummary);
            Assert.True(await worker.CompleteAsync(leased.Id, leased.LeaseToken, result, CancellationToken.None));
            Assert.Equal(seeded.Credential.Id, port.CheckedCredentialId);

            // The dead request's transaction never commits: its keys are gone, the saved ones stay.
            shutdown.Cancel();
            await Assert.ThrowsAnyAsync<Exception>(() => request);
            await using var verify = fixture.CreateContext();
            Assert.Equal([seeded.Credential.Id], await verify.PlatformCredentials.AsNoTracking().Where(x => x.ConnectionId == seeded.Connection.Id).Select(x => x.Id).ToListAsync());
            Assert.Equal((JobStatus.Succeeded, 2), (await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id)) is var done ? (done.Status, done.AttemptCount) : default);
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
    }

    // ARC-007 F3, the lock the check's job must not meet: the job row has a foreign key to the connection row, and a second
    // connection adding it takes only a key-share lock on that row, which a transaction that UPDATEs the row's ordinary columns
    // (version, status, last test and error, a new credential beside it: what the save and the check do) does not hold off. So
    // the job is written without waiting while the credential transaction is open. A change of the row's KEY columns inside that
    // transaction would make the job insert wait for its end (up to the command timeout, 120 s): nothing in the save or the check
    // does that today, and nothing may; if one ever must, the job is added first.
    [PostgreSqlFact]
    public async Task AJobRowIsAddedFromASecondConnectionWithoutWaiting_WhileTheCredentialTransactionUpdatesTheConnectionRow()
    {
        var seeded = await SeedAsync("PTTAVM", "ACTIVE", working: true);
        try
        {
            await using var keys = fixture.CreateContext();
            await using var transaction = await keys.Database.BeginTransactionAsync();
            var connection = await keys.PlatformConnections.SingleAsync(x => x.Id == seeded.Connection.Id);
            connection.LastTestedAt = DateTimeOffset.UtcNow;
            connection.LastErrorCode = "PTTAVM_CREDENTIALS_REJECTED";
            connection.LastErrorClass = nameof(AdapterErrorClass.Authentication);
            connection.Status = "DRAFT";
            connection.BumpVersion();
            keys.PlatformCredentials.Add(new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant.Id, ConnectionId = connection.Id, CredentialType = "BASIC", ProtectedPayload = "protected", MaskedHint = "***", CreatedAt = DateTimeOffset.UtcNow });
            await keys.SaveChangesAsync();

            await using var second = fixture.CreateContext();
            var leased = JobLeases.For(second, fixture.TokenHasher, fixture.TimeProvider).AddLeased(
                new IntegrationJobRequest(seeded.Tenant.Id, connection.Id, "PTTAVM_CONNECTION_TEST", "{}", $"{InlineJobKeys.ConnectionTest}{connection.Id:N}:{Guid.NewGuid():N}", "fk-lock", DateTimeOffset.UtcNow) { TriggerType = "user" },
                JobRetryPolicy.DefaultLeaseDuration);
            await second.SaveChangesAsync().WaitAsync(TimeSpan.FromSeconds(10));

            await using var verify = fixture.CreateContext();
            Assert.Equal(JobStatus.Leased, (await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == leased.Id)).Status);
            await transaction.RollbackAsync();
        }
        finally
        {
            await DeleteTenantAsync(seeded.Tenant.Id);
        }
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

    private async Task<ServiceResult<ConnectionView>> SaveAsync(Seeded seeded, FakeMarketplace port)
    {
        await using var db = fixture.CreateContext();
        port.Db = db;
        var dataProtection = new EphemeralDataProtectionProvider();
        var configuration = new ConfigurationBuilder().Build();
        var connections = new MarketplaceConnectionService(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, fixture.TokenHasher, fixture.TimeProvider, configuration);
        var processor = new MarketplaceJobProcessor(db, port, null!, null!, null!, null!, null!, null!, null!, null!, null!, configuration, fixture.TimeProvider);
        var services = new ServiceCollection();
        services.AddSingleton(fixture.TimeProvider);
        services.AddSingleton<IDataProtectionProvider>(dataProtection);
        services.AddLogging();
        services.AddScoped(_ => fixture.CreateContext());
        services.AddScoped<IJobLeaseService>(provider => JobLeases.For(provider.GetRequiredService<AppDbContext>(), fixture.TokenHasher, fixture.TimeProvider));
        await using var provider = services.BuildServiceProvider();
        var save = new ConnectionCredentialSave(db, connections, processor, null!, provider.GetRequiredService<IServiceScopeFactory>());
        return await save.SaveAsync(seeded.Tenant.Id, seeded.Connection.Id, seeded.Connection.Version, new CredentialCommand("yenikullanici1", "yenisifre1"), "credential-save-test", CancellationToken.None);
    }

    private async Task AssertUntouchedAsync(Seeded seeded)
    {
        await using var verify = fixture.CreateContext();
        var connection = await verify.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seeded.Connection.Id);
        Assert.Equal("ACTIVE", connection.Status);
        Assert.Equal(seeded.Connection.Version, connection.Version);
        Assert.Equal(seeded.Connection.LastSuccessAt!.Value.ToUnixTimeMilliseconds(), connection.LastSuccessAt!.Value.ToUnixTimeMilliseconds());
        Assert.Null(connection.LastErrorCode);
        var key = Assert.Single(await verify.PlatformCredentials.AsNoTracking().Where(x => x.ConnectionId == seeded.Connection.Id).ToListAsync());
        Assert.Equal(seeded.Credential.Id, key.Id);
        await AssertSwitchesUnchangedAsync(verify, seeded);
    }

    private static async Task AssertSwitchesUnchangedAsync(AppDbContext verify, Seeded seeded)
    {
        var settings = await verify.PlatformConnections.AsNoTracking().Where(x => x.Id == seeded.Connection.Id).Select(x => x.SettingsJson).SingleAsync();
        using var document = JsonDocument.Parse(settings);
        Assert.True(document.RootElement.GetProperty("ExternalWritesEnabled").GetBoolean());
        Assert.True(document.RootElement.GetProperty("InvoiceCreationEnabled").GetBoolean());
        var policies = await verify.ConnectionSyncPolicies.AsNoTracking().Where(x => x.ConnectionId == seeded.Connection.Id).OrderBy(x => x.ResourceType).Select(x => new { x.ResourceType, x.Enabled, x.IntervalSeconds, x.Version }).ToListAsync();
        Assert.Equal(
            [new { ResourceType = "ORDERS", Enabled = true, IntervalSeconds = 300, Version = 1L }, new { ResourceType = MarketplaceExternalWritePolicies.Price, Enabled = true, IntervalSeconds = 300, Version = 1L }, new { ResourceType = "RETURNS", Enabled = false, IntervalSeconds = 900, Version = 1L }],
            policies);
    }

    private sealed record Seeded(Tenant Tenant, PlatformConnection Connection, PlatformCredential Credential);

    private async Task<Seeded> SeedAsync(string platformCode, string status, bool working)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"cs-{Guid.NewGuid():N}", DisplayName = "cs", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platformCode,
            Environment = "PRODUCTION",
            DisplayName = $"{platformCode} kimlik testi",
            ExternalStoreId = $"cs{Guid.NewGuid():N}"[..16],
            Status = status,
            ApiVersion = platformCode == "TRENDYOL" ? "V2" : "V1",
            SettingsJson = SettingsJson,
            LastTestedAt = now.AddDays(-2),
            LastSuccessAt = now.AddDays(-3),
            LastErrorCode = working ? null : $"{platformCode}_CREDENTIALS_REJECTED",
            LastErrorClass = working ? null : "Authentication",
            DisabledAt = status == "DISABLED" ? now.AddDays(-1) : null,
            Version = 1
        };
        var credential = new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, CredentialType = "BASIC", ProtectedPayload = "protected", MaskedHint = "***", CreatedAt = now.AddDays(-5) };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.PlatformCredentials.Add(credential);
        db.ConnectionSyncPolicies.AddRange(
            Policy(tenant.Id, connection.Id, "ORDERS", 300, true),
            Policy(tenant.Id, connection.Id, "RETURNS", 900, false),
            Policy(tenant.Id, connection.Id, MarketplaceExternalWritePolicies.Price, 300, true));
        await db.SaveChangesAsync();
        return new(tenant, connection, credential);
    }

    private static ConnectionSyncPolicy Policy(Guid tenantId, Guid connectionId, string resourceType, int interval, bool enabled) =>
        new() { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = resourceType, IntervalSeconds = interval, OverlapSeconds = 0, JitterSeconds = 0, Enabled = enabled, Version = 1 };

    private async Task DeleteTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ConnectionSyncPolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformCapabilities.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformCredentials.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private enum Outcome { Pass, Refuse, Timeout }

    // The marketplace: answers the connection test as told and notes which stored key it was asked with.
    private sealed class FakeMarketplace(Outcome outcome) : IConnectionPort
    {
        public AppDbContext Db { get; set; } = null!;
        public Guid? CheckedCredentialId { get; private set; }

        public async Task<AdapterResult<ConnectionIdentity>> TestAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            CheckedCredentialId = await Db.PlatformCredentials.AsNoTracking().Where(x => x.ConnectionId == context.ConnectionId && x.RevokedAt == null).OrderByDescending(x => x.CreatedAt).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
            var connection = await Db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == context.ConnectionId, cancellationToken);
            return outcome switch
            {
                Outcome.Refuse => AdapterResult<ConnectionIdentity>.Failure(new(AdapterErrorClass.Authentication, $"{connection.PlatformCode}_CREDENTIALS_REJECTED", "API kullanıcı adı veya şifresi hatalı.", 401, null, null)),
                Outcome.Timeout => AdapterResult<ConnectionIdentity>.Failure(new(AdapterErrorClass.TransientNetwork, $"{connection.PlatformCode}_TIMEOUT", "Pazaryeri zamanında yanıt vermedi.", null, null, null)),
                _ => AdapterResult<ConnectionIdentity>.Success(new(connection.PlatformCode, connection.Environment, connection.ExternalStoreId, connection.ApiVersion, "scope"))
            };
        }

        public async Task<AdapterResult<IReadOnlyList<CapabilityEvidence>>> DiscoverCapabilitiesAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            var connection = await Db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == context.ConnectionId, cancellationToken);
            IReadOnlyList<CapabilityEvidence> evidence = new[] { MarketplaceCapabilities.ConnectionTest, MarketplaceCapabilities.ProductRead, MarketplaceCapabilities.OrderRead }
                .Select(code => new CapabilityEvidence(code, "SUPPORTED", connection.ApiVersion, connection.Environment, connection.ExternalStoreId, "https://example.test", "test", null, null, "Sahte pazaryeri kanıtı.", null, DateTimeOffset.UtcNow))
                .ToList();
            return AdapterResult<IReadOnlyList<CapabilityEvidence>>.Success(evidence);
        }
    }
}
