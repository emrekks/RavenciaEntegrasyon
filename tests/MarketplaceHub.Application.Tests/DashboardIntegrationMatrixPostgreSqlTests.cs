using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Live 10 Nov 2026: Pazarama and PTT AVM showed "Sipariş: Hata Var" with "Bazı akışlar beklenen sürenin iki katından uzun
// süredir çalışmadı" while every order read succeeded: their open-package status scans are queued only while a package
// is open, and none was. A scan with nothing to follow is no stall; one that stops while a package stays open still is.
[Collection("postgres-integration")]
public sealed class DashboardIntegrationMatrixPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task A_status_scan_silent_for_want_of_an_open_package_leaves_the_order_cell_healthy()
    {
        var tenantId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var quiet = Connection(tenantId, "PAZARAMA", "A Pazarama");
        var stalled = Connection(tenantId, "PTTAVM", "B PttAVM");
        IntegrationJob Job(PlatformConnection connection, string type, DateTimeOffset at) => new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connection.Id,
            JobType = type,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = $"matrix:{Guid.NewGuid():N}",
            EffectIdempotencyKey = $"matrix:{Guid.NewGuid():N}",
            Status = JobStatus.Succeeded,
            AvailableAt = at,
            CorrelationId = "test",
            CreatedAt = at,
            CompletedAt = at,
            Version = 1
        }.Stamped();
        ConnectionSyncPolicy Lifecycle(PlatformConnection connection) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connection.Id,
            ResourceType = "ORDER_LIFECYCLE",
            IntervalSeconds = 120,
            JitterSeconds = 10,
            Enabled = true,
            Version = 1
        };
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = stalled.Id,
            ExternalOrderId = "matrix-open",
            OrderNumber = "matrix-open",
            Currency = "TRY",
            GrossAmount = 100m,
            NetAmount = 100m,
            OrderedAt = now.AddDays(-2),
            LastRemoteModifiedAt = now.AddDays(-2),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "NEW",
            CreatedAt = now.AddDays(-2),
            UpdatedAt = now,
            Version = 1
        }.Derived();
        var package = new ShipmentPackage
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = stalled.Id,
            OrderId = order.Id,
            ExternalPackageId = "matrix-open",
            GrossAmount = 100m,
            NetAmount = 100m,
            Status = ShipmentPackageStatus.New,
            RawStatus = "kargo_yapilmasi_bekleniyor",
            StatusOccurredAt = now.AddDays(-2),
            MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown,
            CreatedAt = now.AddDays(-2),
            UpdatedAt = now,
            Version = 1
        };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Code = $"matrix-{Guid.NewGuid():N}", DisplayName = "matrix", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
            seed.PlatformConnections.AddRange(quiet, stalled);
            seed.ConnectionSyncPolicies.AddRange(Lifecycle(quiet), Lifecycle(stalled));
            seed.IntegrationJobs.AddRange(
                Job(quiet, MarketplaceJobTypes.PazaramaOrderSync, now.AddMinutes(-1)), Job(quiet, MarketplaceJobTypes.PazaramaOrderStatusSync, now.AddHours(-6)),
                Job(stalled, MarketplaceJobTypes.PttAvmOrderSync, now.AddMinutes(-1)), Job(stalled, MarketplaceJobTypes.PttAvmOrderStatusSync, now.AddHours(-6)));
            seed.Orders.Add(order);
            seed.ShipmentPackages.Add(package);
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var rows = await DashboardIntegrationMatrix.QueryAsync(db, tenantId, now, CancellationToken.None);
            var pazarama = rows.Single(x => x.ConnectionId == quiet.Id);
            Assert.Equal("ok", pazarama.Cells["orders"].State);
            Assert.Null(pazarama.Issue);
            var pttAvm = rows.Single(x => x.ConnectionId == stalled.Id);
            Assert.Equal("bad", pttAvm.Cells["orders"].State);
            Assert.Equal("Bazı akışlar beklenen sürenin iki katından uzun süredir çalışmadı.", pttAvm.Issue);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        }
    }

    // Live 1 Dec 2026 ("gecikmeyi kontrol et"): Stok showed amber "Gecikiyor · Az önce" for Hepsiburada, Pazarama and Shopify
    // while every stock job had succeeded minutes before; each had one STOCK_RECONCILIATION round politely waiting for an order
    // read (RETRY_SCHEDULED, ORDER_READ_PENDING). A normal short wait is not late; the same wait past 15 minutes, or a retry
    // after a real error, still is, and a dead job is still "Hata Var".
    [PostgreSqlFact]
    public async Task A_normal_short_wait_is_not_late_but_a_long_wait_or_a_real_retry_is()
    {
        var tenantId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var waiting = Connection(tenantId, "HEPSIBURADA", "A waiting");
        var quota = Connection(tenantId, "SHOPIFY", "B quota");
        var stuck = Connection(tenantId, "PAZARAMA", "C stuck");
        var failing = Connection(tenantId, "N11", "D failing");
        IntegrationJob Job(PlatformConnection connection, string type, DateTimeOffset at, JobStatus status = JobStatus.Succeeded, string? code = null) => new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connection.Id,
            JobType = type,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = $"matrix:{Guid.NewGuid():N}",
            EffectIdempotencyKey = $"matrix:{Guid.NewGuid():N}",
            Status = status,
            LastErrorCode = code,
            AvailableAt = now.AddMinutes(1),
            CorrelationId = "test",
            CreatedAt = at,
            CompletedAt = status == JobStatus.RetryScheduled ? null : at,
            Version = 1
        }.Stamped();
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Code = $"matrix-{Guid.NewGuid():N}", DisplayName = "matrix", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
            seed.PlatformConnections.AddRange(waiting, quota, stuck, failing);
            foreach (var connection in new[] { waiting, quota, stuck, failing })
                seed.IntegrationJobs.Add(Job(connection, MarketplaceJobTypes.StockReconciliation, now.AddMinutes(connection == stuck ? -60 : -10)));
            seed.IntegrationJobs.AddRange(
                Job(waiting, MarketplaceJobTypes.StockReconciliation, now.AddMinutes(-2), JobStatus.RetryScheduled, OrderFreshnessGatePolicy.WaitCode),
                Job(quota, MarketplaceJobTypes.StockReconciliation, now.AddMinutes(-3), JobStatus.RetryScheduled, "SHOPIFY_RATE_LIMITED"),
                Job(stuck, MarketplaceJobTypes.StockReconciliation, now.AddMinutes(-40), JobStatus.RetryScheduled, OrderFreshnessGatePolicy.WaitCode),
                Job(failing, MarketplaceJobTypes.StockReconciliation, now.AddMinutes(-2), JobStatus.RetryScheduled, "HTTP_503"),
                Job(failing, MarketplaceJobTypes.PriceInventorySync, now.AddMinutes(-1), JobStatus.Dead, "N11_STOCK_REJECTED"));
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var rows = (await DashboardIntegrationMatrix.QueryAsync(db, tenantId, now, CancellationToken.None)).ToDictionary(x => x.ConnectionId);
            Assert.Equal("ok", rows[waiting.Id].Cells["stock"].State);
            Assert.Null(rows[waiting.Id].Cells["stock"].NextAttemptAt);
            Assert.Equal("ok", rows[quota.Id].Cells["stock"].State);
            var late = rows[stuck.Id].Cells["stock"];
            Assert.Equal("warn", late.State);
            Assert.NotNull(late.NextAttemptAt);
            Assert.Equal("bad", rows[failing.Id].Cells["stock"].State);
            Assert.Equal("bad", rows[failing.Id].Cells["price"].State);
            Assert.Null(rows[waiting.Id].Issue);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        }
    }

    // 21 Dec 2026: SuccessQuery moved from one GROUP BY over every succeeded job of the window (max(CompletedAt ?? CreatedAt)) to one
    // index probe per connection and job type. The answer must stay the GROUP BY's to the microsecond: the newest completion
    // wins, a job without CompletedAt counts with its CreatedAt, and coalesced reads, the owner's inline runs, other statuses,
    // jobs before the window, other connections and other tenants never count.
    [PostgreSqlFact]
    public async Task The_newest_success_per_connection_and_job_type_is_the_group_by_answer()
    {
        var tenantId = Guid.CreateVersion7();
        var otherTenantId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var since = now.AddDays(-14);
        var first = Connection(tenantId, "TRENDYOL", "A first");
        var second = Connection(tenantId, "HEPSIBURADA", "B second");
        var notAsked = Connection(tenantId, "N11", "C not asked");
        var foreign = Connection(otherTenantId, "TRENDYOL", "D foreign");
        IntegrationJob Job(PlatformConnection connection, string type, DateTimeOffset createdAt, DateTimeOffset? completedAt, JobStatus status = JobStatus.Succeeded, string? code = null, string? dedup = null) => new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = connection.TenantId,
            ConnectionId = connection.Id,
            JobType = type,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = dedup ?? $"matrix:{Guid.NewGuid():N}",
            EffectIdempotencyKey = $"matrix:{Guid.NewGuid():N}",
            Status = status,
            LastErrorCode = code,
            AvailableAt = createdAt,
            CorrelationId = "test",
            CreatedAt = createdAt,
            CompletedAt = completedAt,
            Version = 1
        }.Stamped();
        var orders = MarketplaceJobTypes.OrderSync;
        var stock = MarketplaceJobTypes.StockReconciliation;
        var jobs = new List<IntegrationJob>
        {
            // first / orders: the newest completion wins over a later creation that completed earlier.
            Job(first, orders, now.AddHours(-5), now.AddHours(-1).AddTicks(7)),
            Job(first, orders, now.AddHours(-2), now.AddHours(-2).AddMinutes(1)),
            // ...but not a coalesced read, an inline run, a failure or a job created before the window, however new.
            Job(first, orders, now.AddMinutes(-30), now.AddMinutes(-10), code: MarketplaceSyncExecutionLock.CoalescedCode),
            Job(first, orders, now.AddMinutes(-30), now.AddMinutes(-9), dedup: $"{InlineJobKeys.ConnectionTest}{Guid.NewGuid():N}"),
            Job(first, orders, now.AddMinutes(-30), now.AddMinutes(-8), dedup: $"{InlineJobKeys.InstantOrderRead}{Guid.NewGuid():N}"),
            Job(first, orders, now.AddMinutes(-30), now.AddMinutes(-7), JobStatus.Dead, "HTTP_503"),
            Job(first, orders, since.AddMinutes(-1), now.AddMinutes(-6)),
            // first / stock: a job without CompletedAt counts with its CreatedAt, when that is the newest.
            Job(first, stock, now.AddHours(-3), now.AddHours(-3)),
            Job(first, stock, now.AddMinutes(-20), null),
            // second / stock: a completion newer than the undated job's creation still wins.
            Job(second, stock, now.AddHours(-4), null),
            Job(second, stock, now.AddHours(-5), now.AddHours(-1)),
            // second / orders: only a job whose code merely resembles the coalesced one: it counts.
            Job(second, orders, now.AddHours(-6), now.AddHours(-6), code: "SYNC_COALESCED_NOT"),
            // Never asked for: another connection of the tenant and another tenant's connection.
            Job(notAsked, orders, now.AddMinutes(-1), now.AddMinutes(-1)),
            Job(foreign, orders, now.AddMinutes(-1), now.AddMinutes(-1))
        };
        await using (var seed = fixture.CreateContext())
        {
            foreach (var id in new[] { tenantId, otherTenantId })
                seed.Tenants.Add(new Tenant { Id = id, Code = $"matrix-{Guid.NewGuid():N}", DisplayName = "matrix", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
            seed.PlatformConnections.AddRange(first, second, notAsked, foreign);
            seed.IntegrationJobs.AddRange(jobs);
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var asked = new[] { first.Id, second.Id };
            var rows = await DashboardIntegrationMatrix.SuccessQuery(db, tenantId, asked, since).ToListAsync();
            // The GROUP BY it replaced, over the same rows as the database holds them (microsecond precision).
            var expected = (await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId || x.TenantId == otherTenantId).ToListAsync())
                .Where(x => x.TenantId == tenantId && x.ConnectionId is { } id && asked.Contains(id) && x.CreatedAt >= since && x.Status == JobStatus.Succeeded
                    && DashboardIntegrationMatrix.Kinds.SelectMany(kind => kind.JobTypes).Contains(x.JobType)
                    && x.LastErrorCode != MarketplaceSyncExecutionLock.CoalescedCode
                    && !x.JobDedupKey.StartsWith(InlineJobKeys.ConnectionTest, StringComparison.Ordinal) && !x.JobDedupKey.StartsWith(InlineJobKeys.InstantOrderRead, StringComparison.Ordinal))
                .GroupBy(x => (x.ConnectionId, x.JobType))
                .Select(g => (g.Key.ConnectionId, g.Key.JobType, At: g.Max(x => x.CompletedAt ?? x.CreatedAt)))
                .OrderBy(x => x.ConnectionId).ThenBy(x => x.JobType, StringComparer.Ordinal).ToList();
            var actual = rows.Select(x => (x.ConnectionId, x.JobType, x.At)).OrderBy(x => x.ConnectionId).ThenBy(x => x.JobType, StringComparer.Ordinal).ToList();
            Assert.Equal(4, expected.Count);
            Assert.Equal(expected, actual);
            var byKey = rows.ToDictionary(x => (x.ConnectionId, x.JobType));
            Assert.Equal(jobs[0].CompletedAt!.Value.ToUnixTimeMilliseconds(), byKey[(first.Id, orders)].At.ToUnixTimeMilliseconds());
            Assert.Equal(jobs[8].CreatedAt.ToUnixTimeMilliseconds(), byKey[(first.Id, stock)].At.ToUnixTimeMilliseconds());
            Assert.Equal(jobs[10].CompletedAt!.Value.ToUnixTimeMilliseconds(), byKey[(second.Id, stock)].At.ToUnixTimeMilliseconds());
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.IntegrationJobs.Where(x => x.TenantId == tenantId || x.TenantId == otherTenantId).ExecuteDeleteAsync();
        }
    }

    private static PlatformConnection Connection(Guid tenantId, string platform, string name) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platform,
        Environment = "PRODUCTION",
        DisplayName = name,
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{}",
        Version = 1
    };
}
