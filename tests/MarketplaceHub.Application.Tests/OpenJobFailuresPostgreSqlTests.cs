using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 2 Dec 2026: Hepsiburada's Sorun showed 9 while most of its failed pushes were marked as seen. One rule
// (OpenJobFailures) for the Sorun column, its window, the Tamamlanamayan / Karar Bekleyen cards and the bell: a seen
// failure does not count; a dead or blocked job drops only when a later success covers its own target (the connection's
// stream for a read, every variant it carried for a price/stock send); a review job never drops by itself; another
// target's success hides nothing, and a send with no logged line stays open (unknown stays unknown).
[Collection("postgres-integration")]
public sealed class OpenJobFailuresPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task A_refused_variant_stays_open_until_that_variant_is_taken_and_a_review_never_closes_by_itself()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var hb = Connection(tenantId, "HEPSIBURADA");
        var push = MarketplaceJobTypes.PriceInventorySync;
        Guid variantX = Guid.CreateVersion7(), variantY = Guid.CreateVersion7(), variantR = Guid.CreateVersion7();
        // X refused; Y's send succeeded afterwards: X stays open.
        var refusedX = Job(hb, push, JobStatus.Blocked, now.AddHours(-30));
        var takenY = Job(hb, push, JobStatus.Succeeded, now.AddHours(-10), null);
        // A failed send that logged no line: nothing tells what it carried, it stays open whatever succeeds.
        var unlogged = Job(hb, push, JobStatus.Blocked, now.AddHours(-20));
        var seen = Job(hb, push, JobStatus.Dead, now.AddHours(-20));
        var policy = Job(hb, push, JobStatus.Blocked, now.AddHours(-1), "PRICE_INVENTORY_SUPERSEDED");
        // A review eight days old whose variant was taken since and after which sends succeeded: still the owner's call.
        var review = Job(hb, push, JobStatus.ManualReview, now.AddDays(-8), "EXTERNAL_EFFECT_AMBIGUOUS");
        var reviewTaken = Job(hb, push, JobStatus.Succeeded, now.AddDays(-7), null);
        await SeedAsync(now, tenantId, [hb], refusedX, takenY, unlogged, seen, policy, review, reviewTaken);
        await LogAsync(
            Line(hb, refusedX, variantX, PriceStockSendResults.Rejected, refusedX.CreatedAt),
            Line(hb, takenY, variantY, PriceStockSendResults.Applied, takenY.CreatedAt),
            Line(hb, review, variantR, PriceStockSendResults.Unknown, review.CreatedAt),
            Line(hb, reviewTaken, variantR, PriceStockSendResults.Applied, reviewTaken.CreatedAt));
        try
        {
            await using (var db = fixture.CreateContext())
                await JobAcknowledgements.MarkAsync(db, tenantId, Guid.CreateVersion7(), new([seen.Id]), now, "test", CancellationToken.None);

            var (row, failed, reviews) = await MonitorAsync(tenantId, hb.Id, now);
            Assert.Equal((2, 1), (row.FailedPushes7d, row.ManualReviewPushes));
            Assert.Equal(unlogged.Id, row.LatestFailure!.JobId);
            // The window lists the unseen newest first (CompletedAt, then Id; the unlogged send ended after X), then the seen one (owner, 3 Dec 2026).
            Assert.Equal([unlogged.Id, refusedX.Id, seen.Id], failed);
            Assert.Equal(review.Id, Assert.Single(reviews));

            // X itself is taken by a later send: X drops; the unlogged send and the review stay.
            var takenX = Job(hb, push, JobStatus.Succeeded, now.AddMinutes(-5), null);
            await SeedJobsAsync(takenX);
            await LogAsync(Line(hb, takenX, variantX, PriceStockSendResults.Applied, takenX.CreatedAt));
            (row, failed, reviews) = await MonitorAsync(tenantId, hb.Id, now);
            Assert.Equal((1, 1), (row.FailedPushes7d, row.ManualReviewPushes));
            Assert.Equal([unlogged.Id, seen.Id], failed);
        }
        finally { await CleanupAsync(tenantId); }
    }

    [PostgreSqlFact]
    public async Task The_dead_and_review_cards_count_by_the_same_rule()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var hb = Connection(tenantId, "HEPSIBURADA");
        // A read is one stream per connection: its next success closes it.
        var readRecovered = Job(hb, MarketplaceJobTypes.HepsiburadaOrderSync, JobStatus.Dead, now.AddHours(-5));
        var readSuccess = Job(hb, MarketplaceJobTypes.HepsiburadaOrderSync, JobStatus.Succeeded, now.AddHours(-4), null);
        var readSeen = Job(hb, MarketplaceJobTypes.ReturnSync, JobStatus.Dead, now.AddHours(-5));
        // No age rule: an old read nothing recovered from still counts.
        var readOld = Job(hb, MarketplaceJobTypes.ReturnSync, JobStatus.Dead, now.AddDays(-9));
        // A product write: another product's success closes nothing.
        var productOld = Job(hb, MarketplaceJobTypes.ProductUpdate, JobStatus.Dead, now.AddDays(-12));
        var productSuccess = Job(hb, MarketplaceJobTypes.ProductUpdate, JobStatus.Succeeded, now.AddHours(-1), null);
        // Reviews: an invoice's and a send's, each followed by successes of their type; neither closes by itself.
        var invoiceReview = Job(hb, InvoicingJobTypes.MarketplaceDelivery, JobStatus.ManualReview, now.AddDays(-10));
        var invoiceSuccess = Job(hb, InvoicingJobTypes.MarketplaceDelivery, JobStatus.Succeeded, now.AddHours(-1), null);
        var pushReview = Job(hb, MarketplaceJobTypes.PriceInventorySync, JobStatus.ManualReview, now.AddDays(-8));
        var pushSuccess = Job(hb, MarketplaceJobTypes.PriceInventorySync, JobStatus.Succeeded, now.AddHours(-1), null);
        await SeedAsync(now, tenantId, [hb], readRecovered, readSuccess, readSeen, readOld, productOld, productSuccess, invoiceReview, invoiceSuccess, pushReview, pushSuccess);
        try
        {
            await using (var db = fixture.CreateContext())
                await JobAcknowledgements.MarkAsync(db, tenantId, Guid.CreateVersion7(), new([readSeen.Id]), now, "test", CancellationToken.None);
            Assert.Equal((2, 2), await CardsAsync(tenantId, now));
            // A mark changes the cards at once (read live, not from the snapshot).
            await using (var db = fixture.CreateContext())
                await JobAcknowledgements.MarkAsync(db, tenantId, Guid.CreateVersion7(), new([productOld.Id, invoiceReview.Id]), now, "test", CancellationToken.None);
            Assert.Equal((1, 1), await CardsAsync(tenantId, now));
        }
        finally { await CleanupAsync(tenantId); }
    }

    [PostgreSqlFact]
    public async Task The_bell_is_silenced_only_by_a_success_of_the_same_target()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        Guid variantX = Guid.CreateVersion7(), variantY = Guid.CreateVersion7(), variantW = Guid.CreateVersion7(), variantR = Guid.CreateVersion7();
        var first = Connection(tenantId, "HEPSIBURADA");
        var second = Connection(tenantId, "TRENDYOL");
        var third = Connection(tenantId, "N11");
        var fourth = Connection(tenantId, "PAZARAMA");
        // X refused, then another variant taken: alerted a day later.
        var refusedX = Job(first, MarketplaceJobTypes.PriceInventorySync, JobStatus.Blocked, now.AddHours(-25));
        var takenY = Job(first, MarketplaceJobTypes.PriceInventorySync, JobStatus.Succeeded, now.AddHours(-24.9), null);
        // W refused, then W itself taken: no alert.
        var refusedW = Job(second, MarketplaceJobTypes.PriceInventorySync, JobStatus.Blocked, now.AddHours(-25));
        var takenW = Job(second, MarketplaceJobTypes.PriceInventorySync, JobStatus.Succeeded, now.AddHours(-24.9), null);
        // A read blocked, then the connection's read succeeded: no alert.
        var readBlocked = Job(third, MarketplaceJobTypes.N11OrderSync, JobStatus.Blocked, now.AddHours(-25));
        var readSuccess = Job(third, MarketplaceJobTypes.N11OrderSync, JobStatus.Succeeded, now.AddHours(-24.9), null);
        // A review whose variant was taken since: alerted all the same.
        var review = Job(fourth, MarketplaceJobTypes.PriceInventorySync, JobStatus.ManualReview, now.AddHours(-2));
        var reviewTaken = Job(fourth, MarketplaceJobTypes.PriceInventorySync, JobStatus.Succeeded, now.AddHours(-1), null);
        await SeedAsync(now, tenantId, [first, second, third, fourth], refusedX, takenY, refusedW, takenW, readBlocked, readSuccess, review, reviewTaken);
        await LogAsync(
            Line(first, refusedX, variantX, PriceStockSendResults.Rejected, refusedX.CreatedAt),
            Line(first, takenY, variantY, PriceStockSendResults.Applied, takenY.CreatedAt),
            Line(second, refusedW, variantW, PriceStockSendResults.Rejected, refusedW.CreatedAt),
            Line(second, takenW, variantW, PriceStockSendResults.Applied, takenW.CreatedAt),
            Line(fourth, review, variantR, PriceStockSendResults.Unknown, review.CreatedAt),
            Line(fourth, reviewTaken, variantR, PriceStockSendResults.Applied, reviewTaken.CreatedAt));
        try
        {
            await using var db = fixture.CreateContext();
            await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromDays(2), CancellationToken.None);
            var alerted = await db.PanelNotifications.Where(x => x.TenantId == tenantId && x.Href != null).Select(x => x.Href!).ToListAsync();
            Assert.Contains(JobFailureAlertPolicy.Href(refusedX.Id), alerted);
            Assert.Contains(JobFailureAlertPolicy.Href(review.Id), alerted);
            Assert.DoesNotContain(JobFailureAlertPolicy.Href(refusedW.Id), alerted);
            Assert.DoesNotContain(JobFailureAlertPolicy.Href(readBlocked.Id), alerted);
        }
        finally { await CleanupAsync(tenantId); }
    }

    // WA-2 (scan 2 Dec 2026): the bell and the counters skip the same blocks (the owner's settings, a write a newer job
    // replaced) and count the same real ones (the connection gone, out of scope or missing, an invalid payload).
    [PostgreSqlFact]
    public async Task The_bell_and_the_counters_skip_and_count_the_same_block_codes()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var hb = Connection(tenantId, "HEPSIBURADA");
        IntegrationJob Blocked(string code) => Job(hb, MarketplaceJobTypes.ShipmentAction, JobStatus.Blocked, now.AddHours(-25), code);
        var setting = new[] { Blocked("EXTERNAL_WRITE_POLICY_DISABLED"), Blocked("HEPSIBURADA_WRITE_CAPABILITY_EVIDENCE_REQUIRED"), Blocked("PAZARAMA_EXTERNAL_WRITES_DISABLED"), Blocked("CONNECTION_INACTIVE"), Blocked("PRODUCT_UPDATE_SUPERSEDED"), Blocked("PRICE_INVENTORY_SUPERSEDED"), Blocked("INVOICE_CREATION_DISABLED") };
        // A "..._DISABLED" code not on the settings list is a problem (LISTING_PROFILE_DISABLED: switch the profile on).
        var real = new[] { Blocked("LISTING_PROFILE_DISABLED"), Blocked("CONNECTION_NOT_FOUND"), Blocked("CONNECTION_OUT_OF_SCOPE"), Blocked("CONNECTION_REQUIRED"), Blocked("STOCK_PROJECTION_PAYLOAD_INVALID"), Blocked("PRODUCT_PUBLICATION_SUPERSEDED") };
        await SeedAsync(now, tenantId, [hb], [.. setting, .. real]);
        try
        {
            await using var db = fixture.CreateContext();
            var counted = await OpenJobFailures.Query(db, tenantId).Select(x => x.Id).ToListAsync();
            await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromDays(2), CancellationToken.None);
            var alerted = await db.PanelNotifications.Where(x => x.TenantId == tenantId && x.Href != null).Select(x => x.Href!).ToListAsync();
            Assert.Equal(real.Select(x => x.Id).Order(), counted.Order());
            Assert.Equal(real.Select(x => JobFailureAlertPolicy.Href(x.Id)).Order(), alerted.Order());
        }
        finally { await CleanupAsync(tenantId); }
    }

    // WA-1 (scan 2 Dec 2026): the job retention never deletes a failure the counters still count (unseen, not recovered
    // from), however old; a seen or recovered one, and a block of the owner's settings, go after the failed retention.
    [PostgreSqlFact]
    public async Task The_retention_keeps_every_open_failure_and_removes_the_seen_and_recovered_ones()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var hb = Connection(tenantId, "HEPSIBURADA");
        var old = now.AddDays(-40);
        var reviewUnseen = Job(hb, MarketplaceJobTypes.HepsiburadaReferenceSync, JobStatus.ManualReview, old);
        var reviewSeen = Job(hb, MarketplaceJobTypes.HepsiburadaReferenceSync, JobStatus.ManualReview, old.AddMinutes(1));
        var readUnseen = Job(hb, MarketplaceJobTypes.HepsiburadaReturnSync, JobStatus.Dead, old);
        var readRecovered = Job(hb, MarketplaceJobTypes.HepsiburadaOrderSync, JobStatus.Dead, old);
        var readSuccess = Job(hb, MarketplaceJobTypes.HepsiburadaOrderSync, JobStatus.Succeeded, old.AddHours(1), null);
        var blockedReal = Job(hb, MarketplaceJobTypes.ShipmentAction, JobStatus.Blocked, old, "CONNECTION_NOT_FOUND");
        var blockedSetting = Job(hb, MarketplaceJobTypes.ShipmentAction, JobStatus.Blocked, old, "EXTERNAL_WRITES_DISABLED");
        await SeedAsync(now, tenantId, [hb], reviewUnseen, reviewSeen, readUnseen, readRecovered, readSuccess, blockedReal, blockedSetting);
        try
        {
            await using var db = fixture.CreateContext();
            await JobAcknowledgements.MarkAsync(db, tenantId, Guid.CreateVersion7(), new([reviewSeen.Id]), old.AddDays(1), "test", CancellationToken.None);
            await new JobRetentionService(db, new FixedClock(now)).PurgeAsync(TimeSpan.FromDays(14), TimeSpan.FromDays(30), TimeSpan.FromDays(90), maximumBatches: 1_000, CancellationToken.None);

            var remaining = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.Id).ToListAsync();
            // The read's last success stays too: it is the stream's newest, the proof its failure was recovered from.
            Assert.Equal(new[] { reviewUnseen.Id, readUnseen.Id, blockedReal.Id, readSuccess.Id }.Order(), remaining.Order());
            Assert.Equal(new[] { reviewUnseen.Id, readUnseen.Id, blockedReal.Id }.Order(), (await OpenJobFailures.Query(db, tenantId).Select(x => x.Id).ToListAsync()).Order());
        }
        finally { await CleanupAsync(tenantId); }
    }

    // Review of WA-1: the send log keeps 90 days. A recovered price/stock send older than that must not lose the lines
    // that tell it was recovered while the job itself is still kept: it would read as "no line, open" and stay for ever.
    [PostgreSqlFact]
    public async Task A_recovered_send_older_than_the_send_log_retention_is_not_reopened_and_goes()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var hb = Connection(tenantId, "HEPSIBURADA");
        var variant = Guid.CreateVersion7();
        var refused = Job(hb, MarketplaceJobTypes.PriceInventorySync, JobStatus.Dead, now.AddDays(-100));
        var taken = Job(hb, MarketplaceJobTypes.PriceInventorySync, JobStatus.Succeeded, now.AddDays(-99), null);
        refused.JobDedupKey = $"price-inventory:{Guid.NewGuid():N}:revision:A";
        taken.JobDedupKey = $"price-inventory:{Guid.NewGuid():N}:revision:B";
        await SeedAsync(now, tenantId, [hb], refused, taken);
        await LogAsync(
            Line(hb, refused, variant, PriceStockSendResults.Rejected, refused.CreatedAt),
            Line(hb, taken, variant, PriceStockSendResults.Applied, taken.CreatedAt));
        try
        {
            await using var db = fixture.CreateContext();
            var retention = new JobRetentionService(db, new FixedClock(now));
            // The worker's order: jobs, then the send log; twice, as on two nights.
            for (var night = 0; night < 2; night++)
            {
                await retention.PurgePriceStockSendLogAsync(TimeSpan.FromDays(90), maximumBatches: 1_000, CancellationToken.None);
                Assert.Empty(await OpenJobFailures.Query(db, tenantId).Select(x => x.Id).ToListAsync());
                await retention.PurgeAsync(TimeSpan.FromDays(14), TimeSpan.FromDays(30), TimeSpan.FromDays(90), maximumBatches: 1_000, CancellationToken.None);
            }
            Assert.Empty(await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync());
            Assert.Empty(await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync());
        }
        finally { await CleanupAsync(tenantId); }
    }

    // Review of WA-1: a scheduled read's success goes after 14 days. On a stopped flow (connection passive) it was the last
    // proof that an older failure was recovered from: the failure must not open again when that success would go.
    [PostgreSqlFact]
    public async Task A_stopped_flow_keeps_the_success_that_recovered_its_old_failure()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var hb = Connection(tenantId, "HEPSIBURADA");
        var failed = Job(hb, MarketplaceJobTypes.HepsiburadaOrderSync, JobStatus.Dead, now.AddDays(-20));
        var recovered = Job(hb, MarketplaceJobTypes.HepsiburadaOrderSync, JobStatus.Succeeded, now.AddDays(-19), null);
        var olderSuccess = Job(hb, MarketplaceJobTypes.HepsiburadaOrderSync, JobStatus.Succeeded, now.AddDays(-21), null);
        foreach (var job in new[] { failed, recovered, olderSuccess }) job.JobDedupKey = $"scheduled:{Guid.NewGuid():N}";
        await SeedAsync(now, tenantId, [hb], failed, recovered, olderSuccess);
        try
        {
            await using var db = fixture.CreateContext();
            await new JobRetentionService(db, new FixedClock(now)).PurgeAsync(TimeSpan.FromDays(14), TimeSpan.FromDays(30), TimeSpan.FromDays(90), maximumBatches: 1_000, CancellationToken.None);
            Assert.Empty(await OpenJobFailures.Query(db, tenantId).Select(x => x.Id).ToListAsync());
            // Fifteen days on the failure is past the failed retention and goes; the stream's last success stays.
            await new JobRetentionService(db, new FixedClock(now.AddDays(15))).PurgeAsync(TimeSpan.FromDays(14), TimeSpan.FromDays(30), TimeSpan.FromDays(90), maximumBatches: 1_000, CancellationToken.None);
            Assert.Equal([recovered.Id], await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.Id).ToListAsync());
        }
        finally { await CleanupAsync(tenantId); }
    }

    private async Task<(PriceStockConnectionMonitorView Row, List<Guid> Failed, List<Guid> Reviews)> MonitorAsync(Guid tenantId, Guid connectionId, DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        var service = new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), new FixedClock(now));
        var row = (await service.MonitorAsync(tenantId, CancellationToken.None)).Connections.Single(x => x.ConnectionId == connectionId);
        var failed = (await service.FailedPushesAsync(tenantId, connectionId, null, 1, 50, CancellationToken.None)).Value!.Items.Select(x => x.JobId).ToList();
        var reviews = (await service.FailedPushesAsync(tenantId, connectionId, "manual-review", 1, 50, CancellationToken.None)).Value!.Items.Select(x => x.JobId).ToList();
        return (row, failed, reviews);
    }

    private async Task<(int Dead, int Review)> CardsAsync(Guid tenantId, DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        var metrics = (await new DashboardReadService(db, new FixedClock(now)).BootstrapAsync(tenantId, CancellationToken.None)).Metrics;
        return (metrics.DeadJobCount, metrics.ManualReviewJobCount);
    }

    private async Task SeedAsync(DateTimeOffset now, Guid tenantId, PlatformConnection[] connections, params IntegrationJob[] jobs)
    {
        await using var seed = fixture.CreateContext();
        seed.Tenants.Add(new Tenant { Id = tenantId, Code = $"ojf-{Guid.NewGuid():N}", DisplayName = "ojf", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
        seed.PlatformConnections.AddRange(connections);
        seed.IntegrationJobs.AddRange(jobs);
        await seed.SaveChangesAsync();
    }

    private async Task SeedJobsAsync(params IntegrationJob[] jobs)
    {
        await using var seed = fixture.CreateContext();
        seed.IntegrationJobs.AddRange(jobs);
        await seed.SaveChangesAsync();
    }

    private async Task LogAsync(params PriceStockSendLog[] lines)
    {
        await using var seed = fixture.CreateContext();
        seed.PriceStockSendLogs.AddRange(lines);
        await seed.SaveChangesAsync();
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var cleanup = fixture.CreateContext();
        await cleanup.PanelNotifications.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.PriceStockSendLogs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.DashboardSnapshots.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // One send-log line of the given job for a variant, written when the job was created.
    private static PriceStockSendLog Line(PlatformConnection connection, IntegrationJob job, Guid variantId, string result, DateTimeOffset at) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = connection.TenantId,
        ConnectionId = connection.Id,
        PlatformCode = connection.PlatformCode,
        JobId = job.Id,
        VariantId = variantId,
        OfferId = Guid.CreateVersion7(),
        Barcode = $"ojf-{variantId:N}",
        Currency = "TRY",
        Trigger = "AUTOMATIC",
        Result = result,
        CreatedAt = at,
        CompletedAt = job.CompletedAt
    };

    // A job that ended at the given moment (created a minute before).
    private static IntegrationJob Job(PlatformConnection connection, string type, JobStatus status, DateTimeOffset completedAt, string? code = "REMOTE_ERROR") => new IntegrationJob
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
