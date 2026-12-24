using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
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
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"efr-{Guid.NewGuid():N}", DisplayName = "efr", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.TrendyolEFaturam, Environment = "PRODUCTION", DisplayName = "E-Faturam", ExternalStoreId = $"vkn-{Guid.NewGuid():N}", Status = status, ApiVersion = "V1", SettingsJson = "{}" };
        connection.LastErrorCode = "EFATURAM_TIMEOUT";
        connection.LastErrorClass = errorClass;
        connection.LastTestedAt = now.AddMinutes(-20);
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.PlatformCredentials.Add(new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, CredentialType = "EFATURAM", ProtectedPayload = "protected", MaskedHint = "test", CreatedAt = now.AddDays(-3), Version = 1 });
        await db.SaveChangesAsync();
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
}
