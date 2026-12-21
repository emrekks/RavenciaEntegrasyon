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

            // The jobs stay as they were and stay listed; the counts tell them apart.
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(JobStatus.Blocked, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == red.Id)).Status);
                var service = new JobOperationsService(db, TimeProvider.System);
                var all = (await service.PageAsync(tenantId, new JobListQuery(), CancellationToken.None)).Value!.Items;
                Assert.Equal(2, all.Count);
                Assert.All(all, job => Assert.NotNull(job.AcknowledgedAt));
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

    // Owner, 21 Dec 2026: "toplu görüldü işaretlenmiyor ... Görüldüleri gösterme vs filtreleme yapılmıyor." The bulk mark takes
    // every unseen failure the list's filters hold (only the tenant's, only failed jobs, a repeat marks nothing), and
    // "Görülenleri Gizle" leaves the seen failures out of the page while every other job stays.
    [PostgreSqlFact]
    public async Task The_bulk_mark_takes_the_filtered_unseen_failures_once_and_hide_seen_leaves_them_out()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var otherTenantId = Guid.CreateVersion7();
        var trendyol = Connection(tenantId, "TRENDYOL");
        var hepsiburada = Connection(tenantId, "HEPSIBURADA");
        var foreign = Connection(otherTenantId, "TRENDYOL");
        var blocked = Failed(trendyol, MarketplaceJobTypes.ProductUpdate, now.AddHours(-2));
        var dead = Failed(trendyol, MarketplaceJobTypes.ProductUpdate, now.AddHours(-1), JobStatus.Dead);
        var retrying = Failed(trendyol, MarketplaceJobTypes.ProductUpdate, now.AddMinutes(-30), JobStatus.RetryScheduled);
        var otherPlatform = Failed(hepsiburada, MarketplaceJobTypes.ProductUpdate, now.AddMinutes(-20));
        var old = Failed(trendyol, MarketplaceJobTypes.ProductUpdate, now.AddDays(-3));
        var foreignJob = Failed(foreign, MarketplaceJobTypes.ProductUpdate, now.AddMinutes(-10));
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.AddRange(Tenant(tenantId, now), Tenant(otherTenantId, now));
            seed.PlatformConnections.AddRange(trendyol, hepsiburada, foreign);
            seed.IntegrationJobs.AddRange(blocked, dead, retrying, otherPlatform, old, foreignJob);
            await seed.SaveChangesAsync();
        }
        try
        {
            var filter = new JobListQuery(Since: now.AddDays(-1), Platforms: ["TRENDYOL"]);
            await using (var db = fixture.CreateContext())
            {
                var result = await JobAcknowledgements.MarkMatchingAsync(db, tenantId, Guid.CreateVersion7(), filter, now, "test", CancellationToken.None);
                Assert.Equal(new JobAcknowledgeMatchingResult(2, false), result.Value);
            }
            await using (var db = fixture.CreateContext())
            {
                var marked = await db.IntegrationJobAcknowledgements.AsNoTracking().Where(x => x.TenantId == tenantId || x.TenantId == otherTenantId).Select(x => x.JobId).ToListAsync();
                Assert.Equal(new[] { blocked.Id, dead.Id }.Order(), marked.Order());
                Assert.Equal(2, await db.AuditLogs.CountAsync(x => x.TenantId == tenantId && x.Action == JobAcknowledgements.MarkedAction));
                // The same request again: nothing is left to mark.
                var again = await JobAcknowledgements.MarkMatchingAsync(db, tenantId, Guid.CreateVersion7(), filter, now, "test", CancellationToken.None);
                Assert.Equal(new JobAcknowledgeMatchingResult(0, false), again.Value);
                // An unknown status matches nothing.
                Assert.Equal(0, (await JobAcknowledgements.MarkMatchingAsync(db, tenantId, Guid.CreateVersion7(), filter with { Status = "NOPE" }, now, "test", CancellationToken.None)).Value!.Marked);
            }
            await using (var db = fixture.CreateContext())
            {
                var service = new JobOperationsService(db, TimeProvider.System);
                var all = (await service.PageAsync(tenantId, new JobListQuery(), CancellationToken.None)).Value!.Items.Select(x => x.Id).ToList();
                Assert.Equal(5, all.Count);
                var unseen = (await service.PageAsync(tenantId, new JobListQuery(HideSeen: true), CancellationToken.None)).Value!.Items.Select(x => x.Id).ToList();
                Assert.Equal(new[] { retrying.Id, otherPlatform.Id, old.Id }.Order(), unseen.Order());
                var grouped = (await service.PageAsync(tenantId, new JobListQuery(HideSeen: true, GroupByModel: true), CancellationToken.None)).Value!.Items;
                Assert.DoesNotContain(grouped, x => x.Id == blocked.Id || x.Id == dead.Id);
            }
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            Guid[] tenants = [tenantId, otherTenantId];
            await cleanup.IntegrationJobAcknowledgements.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
        }
    }

    // Owner, 1 Dec 2026: "Görülenler bildirim yapmasın." Stage 5 (plan 2 Dec 2026): failed jobs ring through the job alerts,
    // what no job alert covers through the issue alerts. A failed job marked as seen raises no bell entry, the failing read is
    // no notice of the notification center any more (it is a SYNC_FAILING problem), and a new failure of the same flow clears
    // the mark and rings once.
    [PostgreSqlFact]
    public async Task A_seen_failure_raises_no_notice_and_a_new_failure_does()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var connection = Connection(tenantId, "HEPSIBURADA");
        const string code = "HEPSIBURADA_REMOTE_ERROR";
        Guid userId = Guid.CreateVersion7();
        var blockedLongAgo = Failed(connection, MarketplaceJobTypes.ProductUpdate, now.AddHours(-25));
        var reviewA = Failed(connection, MarketplaceJobTypes.ProductApprovalReconcile, now.AddHours(-3), JobStatus.ManualReview);
        reviewA.LastErrorCode = code;
        var reviewB = Failed(connection, MarketplaceJobTypes.ProductApprovalReconcile, now.AddHours(-2), JobStatus.ManualReview);
        reviewB.LastErrorCode = code;
        var cursor = new SyncCursor
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connection.Id,
            ResourceType = "ORDERS_HOT",
            LastSuccessAt = now.AddDays(-6),
            LastAttemptAt = now.AddHours(-2),
            LastError = code,
            LastErrorAt = now.AddHours(-2),
            ConsecutiveFailureCount = 14,
            Version = 1
        };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(Tenant(tenantId, now));
            seed.PlatformConnections.Add(connection);
            seed.IntegrationJobs.AddRange(blockedLongAgo, reviewA, reviewB);
            seed.SyncCursors.Add(cursor);
            await seed.SaveChangesAsync();
        }
        try
        {
            Assert.DoesNotContain(await AttentionAsync(tenantId, now), notice => notice.Code == AttentionNoticePolicy.SyncCursorFailingCode);
            await MarkAsync(tenantId, userId, now, blockedLongAgo.Id, reviewA.Id, reviewB.Id);
            await SyncAndAlertAsync(now);
            await using (var db = fixture.CreateContext())
            {
                // The marked jobs raise no job alert; the failing read rings once, in Turkish.
                Assert.False(await db.PanelNotifications.AnyAsync(x => x.TenantId == tenantId && x.ClientKey.StartsWith(JobFailureAlertPolicy.KeyPrefix) && !x.ClientKey.StartsWith(OperationalIssueAlerts.KeyPrefix)));
                var alerts = await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenantId && x.ClientKey.StartsWith(OperationalIssueAlerts.KeyPrefix)).ToListAsync();
                var sync = Assert.Single(alerts);
                Assert.Equal(AttentionNoticePolicy.FailingTitle, sync.Title);
                Assert.DoesNotContain(code, sync.Message, StringComparison.Ordinal);
            }
            // The next passes (and the nightly re-check) ring nothing more.
            await SyncAndAlertAsync(now.AddMinutes(5));
            await using (var db = fixture.CreateContext())
                Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == tenantId && x.ClientKey.StartsWith(OperationalIssueAlerts.KeyPrefix)));

            // A new failure of the reviewed flow: its problem's mark goes and it rings once.
            var reviewC = Failed(connection, MarketplaceJobTypes.ProductApprovalReconcile, now.AddMinutes(-5), JobStatus.ManualReview);
            reviewC.LastErrorCode = code;
            await using (var seed = fixture.CreateContext())
            {
                seed.IntegrationJobs.Add(reviewC);
                await seed.SaveChangesAsync();
            }
            await SyncAndAlertAsync(now.AddMinutes(10));
            await SyncAndAlertAsync(now.AddMinutes(15));
            await using (var db = fixture.CreateContext())
                Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == tenantId && x.Href == JobFailureAlertPolicy.Href(reviewC.Id)));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.PanelNotifications.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.OperationalIssues.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.SyncCursors.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.IntegrationJobAcknowledgements.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        }
    }

    private async Task SyncAndAlertAsync(DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        await new OperationalIssueSync(db, new FixedClock(now)).RunAsync(CancellationToken.None);
        await OperationalIssueAlerts.RaiseAsync(db, now, CancellationToken.None);
        // Failed jobs ring through the job alerts, as before stage 5.
        await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromDays(2), CancellationToken.None);
    }

    private async Task<IReadOnlyList<AttentionNoticeView>> AttentionAsync(Guid tenantId, DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        return await new AttentionNoticeService(db).ListAsync(tenantId, CancellationToken.None);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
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

    private static IntegrationJob Failed(PlatformConnection connection, string type, DateTimeOffset at, JobStatus status = JobStatus.Blocked) => new IntegrationJob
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
    }.Stamped();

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
    [InlineData("/api/v1/jobs/acknowledgements/matching")]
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
