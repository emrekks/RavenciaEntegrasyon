using System.Text;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-007 F3 review (10 Dec 2026): the secret forms an inline run masks in the queue's error text (InlineRunSecrets), and what it does
// when the saved credential cannot be read. Invented keys only.
[Collection("postgres-integration")]
public sealed class InlineRunSecretsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception), exception));
    }

    private sealed class SucceedingProcessor : IMarketplaceJobProcessor
    {
        public Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken, Guid? jobId = null) => Task.FromResult(JobExecutionResult.Success());
    }

    private async Task<(Tenant Tenant, PlatformConnection Connection)> SeedAsync(string? protectedPayload)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"irs-{Guid.NewGuid():N}", DisplayName = "irs", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "N11", Environment = "PRODUCTION", DisplayName = "N11 sır biçimleri", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        if (protectedPayload is not null)
            db.PlatformCredentials.Add(new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, CredentialType = "APP_KEY_SECRET", ProtectedPayload = protectedPayload, MaskedHint = "***", CreatedAt = now });
        await db.SaveChangesAsync();
        return (tenant, connection);
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformCredentials.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }

    // The value the save stores and the marketplace gets is the normalised one (Rotate's own functions): a zero-width character the
    // user pasted is gone from it, and the marketplace quotes THAT. Both, with each escaped form, and the Basic pair of the normalised values.
    [PostgreSqlFact]
    public async Task The_typed_keys_are_masked_as_typed_as_normalised_escaped_encoded_and_as_the_basic_pair()
    {
        var (tenant, connection) = await SeedAsync(null);
        try
        {
            var typedKey = "AppKey​-7QZ&1";
            var normalisedKey = "AppKey-7QZ&1";
            var secret = "gizli+sifre/9ZQ‍'x";
            var normalisedSecret = "gizli+sifre/9ZQ'x";
            await using var db = fixture.CreateContext();
            var forms = await InlineRunSecrets.ForRunAsync(db, new EphemeralDataProtectionProvider(), new ListLogger<ConnectionTestInlineRunner>(), tenant.Id, connection.Id, new CredentialCommand(typedKey, secret), CancellationToken.None);

            string[] expected =
            [
                typedKey, normalisedKey, secret, normalisedSecret,
                Uri.EscapeDataString(normalisedKey), Uri.EscapeDataString(normalisedSecret),
                Convert.ToBase64String(Encoding.UTF8.GetBytes(normalisedKey)), Convert.ToBase64String(Encoding.UTF8.GetBytes(normalisedSecret)),
                JsonEncodedText.Encode(normalisedKey).ToString(), JsonEncodedText.Encode(normalisedSecret).ToString(),
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{normalisedKey}:{normalisedSecret}")),
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{typedKey}:{secret}")),
                // Hepsiburada tries the store id as the user name.
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{connection.ExternalStoreId}:{secret}"))
            ];
            Assert.All(expected, form => Assert.Contains(form, forms));
            // Nothing is left of any of them once masked: the text is only masks and separators.
            var quoted = string.Join(" / ", expected);
            Assert.Equal(string.Join(" / ", expected.Select(_ => InlineRunSecrets.Mask)), InlineRunSecrets.Masked(quoted, forms));
            // Values shorter than four characters are skipped.
            Assert.DoesNotContain(forms, form => form.Length < 4);
        }
        finally { await CleanupAsync(tenant.Id); }
    }

    // A saved credential that cannot be read does not stop the run, and says so once, without its text or the exception's message.
    [PostgreSqlFact]
    public async Task An_unreadable_saved_credential_warns_once_with_the_connection_and_the_exception_type_and_the_job_still_runs()
    {
        var (tenant, connection) = await SeedAsync("not-a-protected-payload-8XK");
        try
        {
            var logger = new ListLogger<ConnectionTestInlineRunner>();
            await using var db = fixture.CreateContext();
            var leases = new JobLeaseService(db, fixture.TokenHasher, fixture.TimeProvider);
            var runner = new ConnectionTestInlineRunner(db, leases, new SucceedingProcessor(), null!, fixture.TimeProvider, new EphemeralDataProtectionProvider(), logger);

            var result = await runner.RunAsync(tenant.Id, connection.Id, MarketplaceJobTypes.N11ConnectionTest, true, "unreadable-credential", CancellationToken.None);

            Assert.True(result.Succeeded);
            var warning = Assert.Single(logger.Lines);
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.Contains(connection.Id.ToString(), warning.Message, StringComparison.Ordinal);
            Assert.Contains("Exception", warning.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("not-a-protected-payload-8XK", warning.Message, StringComparison.Ordinal);
            // The exception object (and so its message) is not handed to the logger.
            Assert.Null(warning.Exception);
            await using var verify = fixture.CreateContext();
            Assert.Equal(JobStatus.Succeeded, (await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.ConnectionId == connection.Id)).Status);
        }
        finally { await CleanupAsync(tenant.Id); }
    }

    // A credential that is saved and readable gives its values and raises no warning.
    [PostgreSqlFact]
    public async Task A_readable_saved_credential_is_masked_and_raises_no_warning()
    {
        var protection = new EphemeralDataProtectionProvider();
        var seeded = await SeedWithAsync(protection);
        try
        {
            var logger = new ListLogger<ConnectionTestInlineRunner>();
            await using var db = fixture.CreateContext();
            var forms = await InlineRunSecrets.ForRunAsync(db, protection, logger, seeded.Tenant.Id, seeded.Connection.Id, null, CancellationToken.None);

            Assert.Contains("kayitli-anahtar-5ZK", forms);
            Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("kayitli-anahtar-5ZK:kayitli-sifre-5ZK")), forms);
            Assert.Empty(logger.Lines);
        }
        finally { await CleanupAsync(seeded.Tenant.Id); }
    }

    private async Task<(Tenant Tenant, PlatformConnection Connection)> SeedWithAsync(IDataProtectionProvider protection)
    {
        var seeded = await SeedAsync(null);
        await using var db = fixture.CreateContext();
        db.PlatformCredentials.Add(new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = seeded.Tenant.Id,
            ConnectionId = seeded.Connection.Id,
            CredentialType = "APP_KEY_SECRET",
            ProtectedPayload = BoundSecret.ProtectForConnection(protection.CreateProtector(BoundSecret.CredentialPurpose), seeded.Tenant.Id, seeded.Connection.Id, JsonSerializer.Serialize(new { ApiKey = "kayitli-anahtar-5ZK", ApiSecret = "kayitli-sifre-5ZK" })),
            MaskedHint = "***",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return seeded;
    }
}
