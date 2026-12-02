using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 2 Dec 2026: Hepsiburada's Sorun showed 9 while six of its failed pushes had been followed by successful ones and
// five were marked as seen. One rule (OpenJobFailures) for the Sorun column, its window, the Tamamlanamayan / Karar
// Bekleyen cards and the bell: a seen failure does not count; a one-off flow failure drops at the flow's next success;
// a review push no longer stays forever; a record job (product, invoice) is closed by neither another success nor age.
[Collection("postgres-integration")]
public sealed class OpenJobFailuresPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task The_sorun_count_and_its_window_leave_out_seen_recovered_and_week_old_failures()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var hb = Connection(tenantId, "HEPSIBURADA");
        var other = Connection(tenantId, "TRENDYOL");
        var push = MarketplaceJobTypes.PriceInventorySync;
        var recovered = Job(hb, push, JobStatus.Blocked, now.AddHours(-30));
        var seen = Job(hb, push, JobStatus.Dead, now.AddHours(-20));
        var reviewRecovered = Job(hb, push, JobStatus.ManualReview, now.AddHours(-26));
        var reviewOld = Job(hb, push, JobStatus.ManualReview, now.AddDays(-8));
        var policy = Job(hb, push, JobStatus.Blocked, now.AddHours(-1), "PRICE_INVENTORY_SUPERSEDED");
        var success = Job(hb, push, JobStatus.Succeeded, now.AddHours(-10), null);
        var open = Job(hb, push, JobStatus.Blocked, now.AddHours(-2));
        var openReview = Job(hb, push, JobStatus.ManualReview, now.AddHours(-3));
        // Another connection's success says nothing about this one.
        var otherSuccess = Job(other, push, JobStatus.Succeeded, now.AddMinutes(-1), null);
        await SeedAsync(now, tenantId, [hb, other], recovered, seen, reviewRecovered, reviewOld, policy, success, open, openReview, otherSuccess);
        try
        {
            await using (var db = fixture.CreateContext())
                await JobAcknowledgements.MarkAsync(db, tenantId, Guid.CreateVersion7(), new([seen.Id]), now, "test", CancellationToken.None);

            await using (var db = fixture.CreateContext())
            {
                var service = new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), new FixedClock(now));
                var row = (await service.MonitorAsync(tenantId, CancellationToken.None)).Connections.Single(x => x.ConnectionId == hb.Id);
                Assert.Equal((1, 1), (row.FailedPushes7d, row.ManualReviewPushes));
                Assert.Equal(open.Id, row.LatestFailure!.JobId);
                // The window lists the same rows.
                var failed = (await service.FailedPushesAsync(tenantId, hb.Id, null, 1, 50, CancellationToken.None)).Value!;
                Assert.Equal(open.Id, Assert.Single(failed.Items).JobId);
                var review = (await service.FailedPushesAsync(tenantId, hb.Id, "manual-review", 1, 50, CancellationToken.None)).Value!;
                Assert.Equal(openReview.Id, Assert.Single(review.Items).JobId);
            }

            // The next success of the connection's push closes the rest at once.
            await using (var seed = fixture.CreateContext())
            {
                seed.IntegrationJobs.Add(Job(hb, push, JobStatus.Succeeded, now.AddMinutes(-1), null));
                await seed.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
            {
                var row = (await new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), new FixedClock(now)).MonitorAsync(tenantId, CancellationToken.None)).Connections.Single(x => x.ConnectionId == hb.Id);
                Assert.Equal((0, 0), (row.FailedPushes7d, row.ManualReviewPushes));
                Assert.Null(row.LatestFailure);
            }
        }
        finally { await CleanupAsync(tenantId); }
    }

    [PostgreSqlFact]
    public async Task The_dead_and_review_cards_count_by_the_same_rule_and_record_jobs_wait_for_the_owner()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var hb = Connection(tenantId, "HEPSIBURADA");
        var deadRecovered = Job(hb, MarketplaceJobTypes.HepsiburadaOrderSync, JobStatus.Dead, now.AddHours(-5));
        var orderSuccess = Job(hb, MarketplaceJobTypes.HepsiburadaOrderSync, JobStatus.Succeeded, now.AddHours(-4), null);
        var deadSeen = Job(hb, MarketplaceJobTypes.ReturnSync, JobStatus.Dead, now.AddHours(-5));
        var deadOld = Job(hb, MarketplaceJobTypes.ReturnSync, JobStatus.Dead, now.AddDays(-9));
        var deadOpen = Job(hb, MarketplaceJobTypes.ReturnSync, JobStatus.Dead, now.AddHours(-1));
        // A product write and an invoice delivery: another record's success and the week passing close neither.
        var productOld = Job(hb, MarketplaceJobTypes.ProductUpdate, JobStatus.Dead, now.AddDays(-12));
        var productSuccess = Job(hb, MarketplaceJobTypes.ProductUpdate, JobStatus.Succeeded, now.AddHours(-1), null);
        var invoiceReview = Job(hb, InvoicingJobTypes.MarketplaceDelivery, JobStatus.ManualReview, now.AddDays(-10));
        var invoiceSuccess = Job(hb, InvoicingJobTypes.MarketplaceDelivery, JobStatus.Succeeded, now.AddHours(-1), null);
        var pushReview = Job(hb, MarketplaceJobTypes.PriceInventorySync, JobStatus.ManualReview, now.AddDays(-8));
        await SeedAsync(now, tenantId, [hb], deadRecovered, orderSuccess, deadSeen, deadOld, deadOpen, productOld, productSuccess, invoiceReview, invoiceSuccess, pushReview);
        try
        {
            await using (var db = fixture.CreateContext())
                await JobAcknowledgements.MarkAsync(db, tenantId, Guid.CreateVersion7(), new([deadSeen.Id]), now, "test", CancellationToken.None);
            await using (var db = fixture.CreateContext())
            {
                var metrics = (await new DashboardReadService(db, new FixedClock(now)).BootstrapAsync(tenantId, CancellationToken.None)).Metrics;
                Assert.Equal((2, 1), (metrics.DeadJobCount, metrics.ManualReviewJobCount));
            }
            // A mark changes the cards at once (read live, not from the snapshot).
            await using (var db = fixture.CreateContext())
                await JobAcknowledgements.MarkAsync(db, tenantId, Guid.CreateVersion7(), new([productOld.Id, invoiceReview.Id]), now, "test", CancellationToken.None);
            await using (var db = fixture.CreateContext())
            {
                var metrics = (await new DashboardReadService(db, new FixedClock(now)).BootstrapAsync(tenantId, CancellationToken.None)).Metrics;
                Assert.Equal((1, 0), (metrics.DeadJobCount, metrics.ManualReviewJobCount));
            }
        }
        finally { await CleanupAsync(tenantId); }
    }

    [PostgreSqlFact]
    public async Task A_blocked_job_its_flow_recovered_from_raises_no_day_later_bell_alert()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var hb = Connection(tenantId, "HEPSIBURADA");
        var other = Connection(tenantId, "TRENDYOL");
        var recovered = Job(hb, MarketplaceJobTypes.PriceInventorySync, JobStatus.Blocked, now.AddHours(-25));
        var success = Job(hb, MarketplaceJobTypes.PriceInventorySync, JobStatus.Succeeded, now.AddHours(-24.9), null);
        var stillBlocked = Job(other, MarketplaceJobTypes.PriceInventorySync, JobStatus.Blocked, now.AddHours(-25));
        await SeedAsync(now, tenantId, [hb, other], recovered, success, stillBlocked);
        try
        {
            await using var db = fixture.CreateContext();
            await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromDays(2), CancellationToken.None);
            Assert.False(await db.PanelNotifications.AnyAsync(x => x.TenantId == tenantId && x.Href == JobFailureAlertPolicy.Href(recovered.Id)));
            Assert.True(await db.PanelNotifications.AnyAsync(x => x.TenantId == tenantId && x.Href == JobFailureAlertPolicy.Href(stillBlocked.Id)));
        }
        finally { await CleanupAsync(tenantId); }
    }

    private async Task SeedAsync(DateTimeOffset now, Guid tenantId, PlatformConnection[] connections, params IntegrationJob[] jobs)
    {
        await using var seed = fixture.CreateContext();
        seed.Tenants.Add(new Tenant { Id = tenantId, Code = $"ojf-{Guid.NewGuid():N}", DisplayName = "ojf", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
        seed.PlatformConnections.AddRange(connections);
        seed.IntegrationJobs.AddRange(jobs);
        await seed.SaveChangesAsync();
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var cleanup = fixture.CreateContext();
        await cleanup.PanelNotifications.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.DashboardSnapshots.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // A job that ended at the given moment (created a minute before).
    private static IntegrationJob Job(PlatformConnection connection, string type, JobStatus status, DateTimeOffset completedAt, string? code = "REMOTE_ERROR") => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = connection.TenantId,
        ConnectionId = connection.Id,
        JobType = type,
        PayloadJson = "{}",
        PayloadVersion = 1,
        PayloadHash = "h",
        JobDedupKey = $"ojf:{Guid.NewGuid():N}",
        EffectIdempotencyKey = $"ojf:{Guid.NewGuid():N}",
        Status = status,
        LastErrorCode = code,
        LastErrorSummary = code is null ? null : "Uzak hata.",
        AvailableAt = completedAt,
        CorrelationId = $"ojf-{Guid.NewGuid():N}",
        CreatedAt = completedAt.AddMinutes(-1),
        CompletedAt = completedAt,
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
