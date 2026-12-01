using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 1 Dec 2026: "Okundu burada olmamalı; İşlem Takibi'nde olmalı — her varyant için, ya da toplu için ana kartta."
// A failed job is marked as seen in İşlem Takibi (one card, or every card of a model group at once). Genel Bakış's cell
// stays "Hata Var" while one failed job of the flow is unmarked; a new failed job, a mark taken back or a job that failed
// again after its mark shows red again. The jobs themselves never change and stay listed.
[Collection("postgres-integration")]
public sealed class JobAcknowledgementPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task The_cell_clears_only_when_every_failed_job_of_the_flow_is_seen_and_turns_red_again_on_a_new_failure()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var otherTenantId = Guid.CreateVersion7();
        var connection = Connection(tenantId, "HEPSIBURADA");
        var foreign = Connection(otherTenantId, "HEPSIBURADA");
        var userId = Guid.CreateVersion7();
        var red = Failed(connection, MarketplaceJobTypes.ProductUpdate, now.AddDays(-1));
        var blue = Failed(connection, MarketplaceJobTypes.ProductUpdate, now.AddDays(-1).AddMinutes(1));
        var foreignJob = Failed(foreign, MarketplaceJobTypes.ProductUpdate, now.AddDays(-1));
        var notice = new PanelNotification
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ClientKey = JobFailureAlertPolicy.ClientKey(connection.Id, red.JobType, red.LastErrorCode, now),
            Severity = PanelNotificationSeverities.Warning,
            Category = JobFailureAlertPolicy.Category,
            Title = "İş engellendi",
            Message = "m",
            Href = JobFailureAlertPolicy.Href(red.Id),
            CreatedAt = now,
            UpdatedAt = now
        };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.AddRange(Tenant(tenantId, now), Tenant(otherTenantId, now));
            seed.PlatformConnections.AddRange(connection, foreign);
            seed.IntegrationJobs.AddRange(red, blue, foreignJob);
            seed.PanelNotifications.Add(notice);
            await seed.SaveChangesAsync();
        }
        try
        {
            Assert.Equal("bad", (await CellAsync(tenantId, connection.Id, now)).State);

            // One card seen: the other still fails, the cell stays red.
            var one = await MarkAsync(tenantId, userId, now, red.Id);
            Assert.Equal(1, one.Marked);
            Assert.Equal("bad", (await CellAsync(tenantId, connection.Id, now)).State);
            await using (var check = fixture.CreateContext())
                Assert.NotNull((await check.PanelNotifications.AsNoTracking().SingleAsync(x => x.Id == notice.Id)).ReadAt);

            // The group's bulk mark: both cards (the first one unchanged); another tenant's job is not touched.
            var group = await MarkAsync(tenantId, userId, now, red.Id, blue.Id, foreignJob.Id);
            Assert.Equal((1, 1, 1), (group.Marked, group.Unchanged, group.Skipped));
            var cleared = await RowAsync(tenantId, connection.Id, now);
            Assert.NotEqual("bad", cleared.Cells["products"].State);
            Assert.Null(cleared.Issue);
            Assert.Equal("bad", (await CellAsync(otherTenantId, foreign.Id, now)).State);

            // The jobs stay as they were and stay listed; the unseen list leaves them out; the counts tell them apart.
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(JobStatus.Blocked, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == red.Id)).Status);
                var service = new JobOperationsService(db, TimeProvider.System);
                var all = (await service.PageAsync(tenantId, new JobListQuery(), CancellationToken.None)).Value!.Items;
                Assert.Equal(2, all.Count);
                Assert.All(all, job => Assert.NotNull(job.AcknowledgedAt));
                Assert.Empty((await service.PageAsync(tenantId, new JobListQuery(Unseen: true), CancellationToken.None)).Value!.Items);
                var counts = await service.CountAsync(tenantId, null, null, CancellationToken.None);
                Assert.Equal(2, counts.Where(x => x.Acknowledged && x.Status == "BLOCKED").Sum(x => x.Count));
                Assert.Equal(0, counts.Where(x => !x.Acknowledged && x.Status == "BLOCKED").Sum(x => x.Count));
            }

            // Taking a mark back shows the failure again.
            await using (var db = fixture.CreateContext())
                Assert.Equal(1, (await JobAcknowledgements.ClearAsync(db, tenantId, userId, new([blue.Id]), now, "test", CancellationToken.None)).Value!.Cleared);
            Assert.Equal("bad", (await CellAsync(tenantId, connection.Id, now)).State);
            await MarkAsync(tenantId, userId, now, blue.Id);
            Assert.NotEqual("bad", (await CellAsync(tenantId, connection.Id, now)).State);

            // A new failure is a new job: red by itself.
            var newer = Failed(connection, MarketplaceJobTypes.ProductUpdate, now.AddMinutes(-1));
            await using (var seed = fixture.CreateContext())
            {
                seed.IntegrationJobs.Add(newer);
                await seed.SaveChangesAsync();
            }
            Assert.Equal("bad", (await CellAsync(tenantId, connection.Id, now)).State);
            await MarkAsync(tenantId, userId, now, newer.Id);
            Assert.NotEqual("bad", (await CellAsync(tenantId, connection.Id, now)).State);

            // A marked job retried by hand that fails again is to be seen again.
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(x => x.Id == red.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.CompletedAt, now.AddMinutes(5)));
            Assert.Equal("bad", (await CellAsync(tenantId, connection.Id, now.AddMinutes(6))).State);
            await using (var db = fixture.CreateContext())
                Assert.Equal(2, await db.AuditLogs.CountAsync(x => x.TenantId == tenantId && x.Action == JobAcknowledgements.MarkedAction && x.TargetId == blue.Id.ToString("D")));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            Guid[] tenants = [tenantId, otherTenantId];
            await cleanup.PanelNotifications.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task Only_a_failed_job_is_marked_and_a_mark_goes_with_its_job()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var connection = Connection(tenantId, "TRENDYOL");
        var running = Failed(connection, MarketplaceJobTypes.ProductUpdate, now.AddMinutes(-3), JobStatus.RetryScheduled);
        var dead = Failed(connection, MarketplaceJobTypes.ProductUpdate, now.AddMinutes(-2), JobStatus.Dead);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(Tenant(tenantId, now));
            seed.PlatformConnections.Add(connection);
            seed.IntegrationJobs.AddRange(running, dead);
            await seed.SaveChangesAsync();
        }
        var result = await MarkAsync(tenantId, Guid.CreateVersion7(), now, running.Id, dead.Id);
        Assert.Equal((1, 0, 1), (result.Marked, result.Unchanged, result.Skipped));
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        Assert.False(await db.IntegrationJobAcknowledgements.AnyAsync(x => x.TenantId == tenantId));
    }

    private async Task<JobAcknowledgeResult> MarkAsync(Guid tenantId, Guid userId, DateTimeOffset now, params Guid[] ids)
    {
        await using var db = fixture.CreateContext();
        var result = await JobAcknowledgements.MarkAsync(db, tenantId, userId, new(ids), now, "test", CancellationToken.None);
        Assert.True(result.Succeeded);
        return result.Value!;
    }

    private async Task<DashboardIntegrationRowView> RowAsync(Guid tenantId, Guid connectionId, DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        return (await DashboardIntegrationMatrix.QueryAsync(db, tenantId, now, CancellationToken.None)).Single(x => x.ConnectionId == connectionId);
    }

    private async Task<DashboardIntegrationCellView> CellAsync(Guid tenantId, Guid connectionId, DateTimeOffset now) => (await RowAsync(tenantId, connectionId, now)).Cells["products"];

    private static Tenant Tenant(Guid id, DateTimeOffset now) => new() { Id = id, Code = $"jack-{Guid.NewGuid():N}", DisplayName = "jack", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };

    private static IntegrationJob Failed(PlatformConnection connection, string type, DateTimeOffset at, JobStatus status = JobStatus.Blocked) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = connection.TenantId,
        ConnectionId = connection.Id,
        JobType = type,
        PayloadJson = "{}",
        PayloadVersion = 1,
        PayloadHash = "h",
        JobDedupKey = $"jack:{Guid.NewGuid():N}",
        EffectIdempotencyKey = $"jack:{Guid.NewGuid():N}",
        Status = status,
        LastErrorCode = status == JobStatus.RetryScheduled ? "HTTP_503" : "PRODUCT_UPDATE_LISTING_STATE_MISSING",
        LastErrorSummary = "Ürün güncelleme kaydı eksik.",
        AvailableAt = at,
        CorrelationId = $"jack-{Guid.NewGuid():N}",
        CreatedAt = at.AddMinutes(-1),
        CompletedAt = status == JobStatus.RetryScheduled ? null : at,
        Version = 1
    };

    private static PlatformConnection Connection(Guid tenantId, string platform) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platform,
        Environment = "PRODUCTION",
        DisplayName = $"{platform} mağaza",
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{}",
        Version = 1
    };
}

// "Görüldü Olarak İşaretle" and its "Geri Al" are the owner's and administrators'; every other role gets 403.
public sealed class JobAcknowledgementRoleTests
{
    [Theory]
    [InlineData("/api/v1/jobs/acknowledgements")]
    [InlineData("/api/v1/jobs/acknowledgements/clear")]
    public void Only_the_owner_and_administrators_may_mark(string path)
    {
        var roles = RoleAuthorizationMiddleware.RolesFor("POST", path)!;
        Assert.Contains("OWNER", roles);
        Assert.Contains("ADMINISTRATOR", roles);
        Assert.DoesNotContain("OPERATIONS", roles);
        Assert.DoesNotContain("ACCOUNTING", roles);
        Assert.DoesNotContain("READONLY", roles);
    }
}
