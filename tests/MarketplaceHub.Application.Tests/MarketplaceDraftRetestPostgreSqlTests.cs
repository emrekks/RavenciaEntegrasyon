using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// VLU-1: a marketplace draft's own retest that waited while the owner tested and activated the connection asks nothing any more, so a
// refusal it would have met does not write an error on a connection that works (E-Faturam's twin: EfaturamRetestPostgreSqlTests).
[Collection("postgres-integration")]
public sealed class MarketplaceDraftRetestPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Refused = "PAZARAMA_CREDENTIALS_REJECTED";

    [PostgreSqlTheory]
    [InlineData("DRAFT", true, 1)]
    [InlineData("ACTIVE", true, 0)]
    [InlineData("DISABLED", true, 0)]
    // A test by hand is run whatever the connection's state.
    [InlineData("ACTIVE", false, 1)]
    public async Task ADraftsWaitingRetestRunsOnlyWhileTheConnectionIsStillADraft(string statusWhenDue, bool ownRetest, int calls)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"mdr-{Guid.NewGuid():N}", DisplayName = "mdr", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.Pazarama, Environment = "PRODUCTION", DisplayName = "Pazarama", ExternalStoreId = $"mdr-{Guid.NewGuid():N}", Status = "DRAFT", ApiVersion = "V1", SettingsJson = "{}" };
        (connection.LastErrorCode, connection.LastErrorClass, connection.LastTestedAt) = ("PAZARAMA_GATEWAY_BLOCKED", "Remote5xx", now.AddMinutes(-20));
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.PlatformCredentials.Add(new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, CredentialType = "CLIENT_CREDENTIALS", ProtectedPayload = "protected", MaskedHint = "test", CreatedAt = now.AddDays(-3), Version = 1 });
        await db.SaveChangesAsync();
        // The payload is the one the scheduler queues for a draft.
        var configuration = new ConfigurationBuilder().Build();
        await new ScheduledJobProducer(db, fixture.TimeProvider, configuration).RetestTransientDraftsAsync(now, CancellationToken.None);
        var retest = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
        await db.PlatformConnections.Where(x => x.Id == connection.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, statusWhenDue).SetProperty(x => x.LastErrorCode, (string?)null));
        db.ChangeTracker.Clear();

        var port = new RefusingConnection();
        var result = await new MarketplaceJobProcessor(db, port, null!, null!, null!, null!, null!, null!, null!, null!, null!, configuration, fixture.TimeProvider)
            .ProcessAsync(tenant.Id, connection.Id, retest.JobType, ownRetest ? retest.PayloadJson : "{}", "mdr-test", CancellationToken.None);

        var after = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == connection.Id);
        Assert.Equal((calls, statusWhenDue, calls == 0 ? null : Refused), (port.Calls, after.Status, after.LastErrorCode));
        Assert.Equal(calls == 0, result.Kind == JobCompletionKind.Succeeded);
        await transaction.RollbackAsync();
    }

    private sealed class RefusingConnection : IConnectionPort
    {
        public int Calls { get; private set; }

        public Task<AdapterResult<ConnectionIdentity>> TestAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(AdapterResult<ConnectionIdentity>.Failure(new(AdapterErrorClass.Authentication, Refused, "Kimlik reddedildi.", 401, null, null)));
        }

        public Task<AdapterResult<IReadOnlyList<CapabilityEvidence>>> DiscoverCapabilitiesAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
