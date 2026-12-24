using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// E-Faturam is tested again by the marketplaces' own rules (ConnectionAutoRecoveryPolicy, ConnectionRetestPolicy) after a failed test.
[Collection("postgres-integration")]
public sealed class EfaturamRetestPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData("ACTIVE", "TransientNetwork", true)]
    [InlineData("DRAFT", "Remote5xx", true)]
    [InlineData("DISABLED", "TransientNetwork", false)]
    public async Task AFailedEfaturamTestIsRepeatedOnItsOwnOnlyWhileTheConnectionIsInUse(string status, string errorClass, bool repeated)
    {
        var now = fixture.Now;
        var (tenant, connection) = NewConnection(status, errorClass);
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await SeedAsync(db, tenant, connection);
        var producer = new ScheduledJobProducer(db, fixture.TimeProvider, new ConfigurationBuilder().Build());

        for (var pass = 0; pass < 2; pass++)
        {
            await producer.RetestTransientDraftsAsync(now, CancellationToken.None);
            await producer.RetestFailedOperationalConnectionsAsync(now, CancellationToken.None);
        }

        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
        Assert.Equal(repeated ? [InvoicingJobTypes.ConnectionTest] : [], jobs.Select(x => x.JobType));
        await transaction.RollbackAsync();
    }

    // VLU-1: a draft's own retest times out and waits for its next try; meanwhile the owner's test passes and the connection is in use.
    // The waiting retest then asks nothing, so a refusal it would have met cannot take the connection back to DRAFT and stop the invoices.
    [PostgreSqlFact]
    public async Task ADraftsWaitingRetestLeavesAConnectionTheOwnerHasMeanwhileActivatedAlone()
    {
        var (tenant, connection) = NewConnection("DRAFT", "TransientNetwork");
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await SeedAsync(db, tenant, connection);
        await new ScheduledJobProducer(db, fixture.TimeProvider, new ConfigurationBuilder().Build()).RetestTransientDraftsAsync(fixture.Now, CancellationToken.None);
        var retest = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).PayloadJson;
        var provider = new TestOnlyProvider();

        // Still a draft: the retest asks E-Faturam and records what it met.
        provider.Error = new(AdapterErrorClass.TransientNetwork, "EFATURAM_TIMEOUT", "Zaman aşımı.", null, null, null);
        Assert.Equal((JobCompletionKind.Retry, "DRAFT", 1), await RunAsync(retest));
        // The owner's own test (Bağlantıyı Test Et) passes.
        provider.Error = null;
        Assert.Equal((JobCompletionKind.Succeeded, "ACTIVE", 2), await RunAsync("{}"));
        // The waiting retest comes due while E-Faturam refuses sign-ins for a moment.
        provider.Error = new(AdapterErrorClass.Authentication, "EFATURAM_CREDENTIALS_REJECTED", "Kimlik reddedildi.", 401, null, null);
        Assert.Equal((JobCompletionKind.Succeeded, "ACTIVE", 2), await RunAsync(retest));
        Assert.Null((await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == connection.Id)).LastErrorCode);
        // A test by hand still takes a connection whose keys are refused out of use.
        Assert.Equal((JobCompletionKind.Blocked, "DRAFT", 3), await RunAsync("{}"));
        await transaction.RollbackAsync();

        async Task<(JobCompletionKind Kind, string Status, int Calls)> RunAsync(string payload)
        {
            db.ChangeTracker.Clear();
            var result = await InvoicingJobProcessorGraph.Create(db, provider, null!, null!, fixture.TimeProvider, new ConfigurationBuilder().Build(), new EphemeralDataProtectionProvider())
                .ProcessAsync(tenant.Id, connection.Id, InvoicingJobTypes.ConnectionTest, payload, "efr-test", CancellationToken.None);
            return (result.Kind, await db.PlatformConnections.AsNoTracking().Where(x => x.Id == connection.Id).Select(x => x.Status).SingleAsync(), provider.Calls);
        }
    }

    private (Tenant Tenant, PlatformConnection Connection) NewConnection(string status, string errorClass)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"efr-{Guid.NewGuid():N}", DisplayName = "efr", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.TrendyolEFaturam, Environment = "PRODUCTION", DisplayName = "E-Faturam", ExternalStoreId = $"vkn-{Guid.NewGuid():N}", Status = status, ApiVersion = "V1", SettingsJson = "{}" };
        connection.LastErrorCode = "EFATURAM_TIMEOUT";
        connection.LastErrorClass = errorClass;
        connection.LastTestedAt = now.AddMinutes(-20);
        return (tenant, connection);
    }

    private async Task SeedAsync(AppDbContext db, Tenant tenant, PlatformConnection connection)
    {
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.PlatformCredentials.Add(new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, CredentialType = "EFATURAM", ProtectedPayload = "protected", MaskedHint = "test", CreatedAt = fixture.Now.AddDays(-3), Version = 1 });
        await db.SaveChangesAsync();
    }

    // Answers the connection test only: with Error, or as accepted when there is none.
    private sealed class TestOnlyProvider : IInvoiceProviderPort
    {
        public AdapterError? Error { get; set; }
        public int Calls { get; private set; }

        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Error is { } error
                ? AdapterResult<ConnectionIdentity>.Failure(error)
                : AdapterResult<ConnectionIdentity>.Success(new(PlatformCodes.TrendyolEFaturam, "PRODUCTION", "vkn", "1.0.0", "company")));
        }

        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
