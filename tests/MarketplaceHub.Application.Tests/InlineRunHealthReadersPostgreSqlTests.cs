using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-007 F2 review (9 Dec 2026): the owner's own click runs as a job (the connection test, the instant order refresh), but it is no
// run of the store's flow. The readers that judge a flow from its jobs leave it out (InlineJobKeys.ExcludingInlineRuns): a one-order
// read that succeeded does not refresh Entegrasyon Durumu's "last success" over a stalled scheduled read, its failure does not turn
// the cell bad, it does not recover an older scheduled failure, and it does not stand for the flow in the scheduler's queued-job
// check. The scheduled runs count as before.
[Collection("postgres-integration")]
public sealed class InlineRunHealthReadersPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string OrderSync = "PAZARAMA_ORDER_SYNC";

    private static IntegrationJob Job(Guid tenantId, PlatformConnection connection, string dedupKey, JobStatus status, DateTimeOffset at, string trigger = "scheduled", string jobType = OrderSync, string? errorCode = null)
    {
        var job = IntegrationJobFactory.New(new IntegrationJobRequest(tenantId, connection.Id, jobType, "{}", dedupKey, "health-readers", at) { TriggerType = trigger, CreatedAt = at });
        job.Status = status;
        job.CompletedAt = status is JobStatus.Succeeded or JobStatus.Dead or JobStatus.Blocked or JobStatus.Cancelled ? at : null;
        job.LastErrorCode = errorCode;
        return job;
    }

    private async Task<(Guid TenantId, PlatformConnection Connection)> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenantId, PublicId = Guid.CreateVersion7(), PlatformCode = "PAZARAMA", Environment = "PRODUCTION", DisplayName = "Pazarama sağlık okuyucuları", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(new Tenant { Id = tenantId, Code = $"health-{Guid.NewGuid():N}", DisplayName = "health", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        return (tenantId, connection);
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }

    private async Task<DashboardIntegrationCellView> OrdersCellAsync(Guid tenantId, Guid connectionId)
    {
        await using var db = fixture.CreateContext();
        var rows = await DashboardIntegrationMatrix.QueryAsync(db, tenantId, DateTimeOffset.UtcNow, CancellationToken.None);
        return rows.Single(x => x.ConnectionId == connectionId).Cells["orders"];
    }

    private static string Instant(Guid connectionId) => $"{InstantOrderReadRunner.KeyPrefix}{connectionId:N}:{Guid.NewGuid():N}";

    // A scheduled read that ran days ago and has stalled: a one-order read that succeeds now leaves the cell as it was.
    [PostgreSqlFact]
    public async Task A_succeeded_click_does_not_refresh_the_last_success_of_a_stalled_flow()
    {
        var (tenantId, connection) = await SeedAsync();
        try
        {
            var old = DateTimeOffset.UtcNow.AddDays(-2);
            await using (var db = fixture.CreateContext())
            {
                db.IntegrationJobs.Add(Job(tenantId, connection, $"scheduled:orders:{connection.Id:N}:1", JobStatus.Succeeded, old));
                await db.SaveChangesAsync();
            }
            var before = await OrdersCellAsync(tenantId, connection.Id);
            Assert.Equal("bad", before.State);

            await using (var db = fixture.CreateContext())
            {
                db.IntegrationJobs.Add(Job(tenantId, connection, Instant(connection.Id), JobStatus.Succeeded, DateTimeOffset.UtcNow.AddSeconds(-5), trigger: "user"));
                await db.SaveChangesAsync();
            }
            var after = await OrdersCellAsync(tenantId, connection.Id);

            Assert.Equal(("bad", before.LastSuccessAt), (after.State, after.LastSuccessAt));
            Assert.True(DateTimeOffset.UtcNow - after.LastSuccessAt > TimeSpan.FromDays(1));
        }
        finally { await CleanupAsync(tenantId); }
    }

    // The click's own failure is no problem of the flow; a scheduled failure still is.
    [PostgreSqlFact]
    public async Task A_failed_click_does_not_turn_the_cell_bad_but_a_failed_scheduled_read_does()
    {
        var (tenantId, connection) = await SeedAsync();
        try
        {
            var recent = DateTimeOffset.UtcNow.AddMinutes(-2);
            await using (var db = fixture.CreateContext())
            {
                db.IntegrationJobs.Add(Job(tenantId, connection, $"scheduled:orders:{connection.Id:N}:1", JobStatus.Succeeded, recent));
                db.IntegrationJobs.Add(Job(tenantId, connection, Instant(connection.Id), JobStatus.Dead, DateTimeOffset.UtcNow.AddSeconds(-5), trigger: "user", errorCode: "PAZARAMA_TIMEOUT"));
                await db.SaveChangesAsync();
            }
            var withClick = await OrdersCellAsync(tenantId, connection.Id);
            Assert.Equal(("ok", null), (withClick.State, withClick.LastProblemAt));

            await using (var db = fixture.CreateContext())
            {
                db.IntegrationJobs.Add(Job(tenantId, connection, $"scheduled:orders:{connection.Id:N}:2", JobStatus.Dead, DateTimeOffset.UtcNow.AddSeconds(-3), errorCode: "PAZARAMA_TIMEOUT"));
                await db.SaveChangesAsync();
            }
            var withScheduled = await OrdersCellAsync(tenantId, connection.Id);
            Assert.Equal("bad", withScheduled.State);
            Assert.NotNull(withScheduled.LastProblemAt);
        }
        finally { await CleanupAsync(tenantId); }
    }

    // An older scheduled failure stays open when only a click succeeded after it; a scheduled success closes it as before.
    [PostgreSqlFact]
    public async Task A_succeeded_click_does_not_recover_an_older_scheduled_failure()
    {
        var (tenantId, connection) = await SeedAsync();
        try
        {
            var failed = Job(tenantId, connection, $"scheduled:orders:{connection.Id:N}:1", JobStatus.Dead, DateTimeOffset.UtcNow.AddHours(-1), errorCode: "PAZARAMA_TIMEOUT");
            await using (var db = fixture.CreateContext())
            {
                db.IntegrationJobs.AddRange(failed, Job(tenantId, connection, Instant(connection.Id), JobStatus.Succeeded, DateTimeOffset.UtcNow.AddMinutes(-5), trigger: "user"));
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
                Assert.Equal([failed.Id], await OpenJobFailures.Query(db, tenantId).Select(x => x.Id).ToListAsync());

            await using (var db = fixture.CreateContext())
            {
                db.IntegrationJobs.Add(Job(tenantId, connection, $"scheduled:orders:{connection.Id:N}:2", JobStatus.Succeeded, DateTimeOffset.UtcNow.AddMinutes(-1)));
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
                Assert.Empty(await OpenJobFailures.Query(db, tenantId).ToListAsync());
        }
        finally { await CleanupAsync(tenantId); }
    }

    // The one rule the readers share (the scheduler's queued-job check reads through it too): only the two inline key prefixes go.
    [PostgreSqlFact]
    public async Task The_shared_rule_leaves_out_only_the_inline_runs()
    {
        var (tenantId, connection) = await SeedAsync();
        try
        {
            var keep = new[]
            {
                Job(tenantId, connection, $"scheduled:orders:{connection.Id:N}:1", JobStatus.Pending, DateTimeOffset.UtcNow),
                Job(tenantId, connection, $"pazarama_order_sync:{connection.Id}:manual", JobStatus.Leased, DateTimeOffset.UtcNow, trigger: "user"),
                Job(tenantId, connection, $"scheduled:connection-retest:{connection.Id:N}:1", JobStatus.Pending, DateTimeOffset.UtcNow, jobType: "PAZARAMA_CONNECTION_TEST")
            };
            var leave = new[]
            {
                Job(tenantId, connection, Instant(connection.Id), JobStatus.Leased, DateTimeOffset.UtcNow, trigger: "user"),
                Job(tenantId, connection, $"{InlineJobKeys.ConnectionTest}{connection.Id:N}:{Guid.NewGuid():N}", JobStatus.Leased, DateTimeOffset.UtcNow, trigger: "user", jobType: "PAZARAMA_CONNECTION_TEST")
            };
            await using (var db = fixture.CreateContext())
            {
                db.IntegrationJobs.AddRange(keep);
                db.IntegrationJobs.AddRange(leave);
                await db.SaveChangesAsync();
            }

            await using var verify = fixture.CreateContext();
            var seen = await verify.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).ExcludingInlineRuns().Select(x => x.Id).ToListAsync();
            Assert.Equal(keep.Select(x => x.Id).Order(), seen.Order());
        }
        finally { await CleanupAsync(tenantId); }
    }
}
