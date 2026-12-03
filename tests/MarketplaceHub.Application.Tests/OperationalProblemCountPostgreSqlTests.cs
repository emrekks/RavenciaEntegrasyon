using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Stages 4 and 5 (plan 2 Dec 2026). One count: the Sorun cell, Sorunlu Bağlantı, the "N Konu Bekliyor" pill, the menu badge
// and the Sorunlar window's Açık tab read the same server count (unseen open problems), so the same data gives every one
// the same number. The bell rings once per problem and open, never for a seen one or a nightly re-check.
[Collection("postgres-integration")]
public sealed class OperationalProblemCountPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private readonly List<Guid> tenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var ids = tenants.ToArray();
        await using var db = fixture.CreateContext();
        await db.PanelNotifications.Where(x => ids.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(x => x.TenantId != null && ids.Contains(x.TenantId.Value)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => ids.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    [PostgreSqlFact]
    public async Task Every_counter_reads_the_same_number_from_the_same_data()
    {
        var tenant = NewTenant();
        var other = NewTenant();
        var hepsiburada = Connection(tenant, "HEPSIBURADA");
        var trendyol = Connection(tenant, "TRENDYOL");
        var deleted = Connection(tenant, "N11", "DELETED");
        var foreign = Connection(other, "HEPSIBURADA");
        var now = DateTimeOffset.UtcNow;
        var lost = Enumerable.Range(0, 3).Select(index => Issue(tenant, hepsiburada, OperationalIssueKinds.ListingMissing, Guid.NewGuid().ToString("D"), now.AddMinutes(-index))).ToList();
        var seenLost = Issue(tenant, hepsiburada, OperationalIssueKinds.ListingMissing, Guid.NewGuid().ToString("D"), now, seen: true);
        await SeedAsync([tenant, other], [hepsiburada, trendyol, deleted, foreign],
        [
            Issue(tenant, hepsiburada, OperationalIssueKinds.JobFailed, MarketplaceJobTypes.PriceInventorySync, now),
            Issue(tenant, hepsiburada, OperationalIssueKinds.JobPartial, MarketplaceJobTypes.PriceInventorySync, now),
            .. lost,
            seenLost,
            Issue(tenant, hepsiburada, OperationalIssueKinds.SyncFailing, "ORDERS_HOT", now, resolved: true),
            Issue(tenant, trendyol, OperationalIssueKinds.SyncFailing, "ORDERS_HOT", now),
            // A tenant-wide job (no connection): counted, in no connection's row.
            Issue(tenant, null, OperationalIssueKinds.JobFailed, "INVOICE_DUE_SCAN", now),
            // Not counted: a deleted connection's, an issue without a kind, another tenant's.
            Issue(tenant, deleted, OperationalIssueKinds.JobFailed, MarketplaceJobTypes.ProductUpdate, now),
            Issue(tenant, hepsiburada, null, "legacy", now),
            Issue(other, foreign, OperationalIssueKinds.JobFailed, MarketplaceJobTypes.ProductUpdate, now)
        ]);

        await AssertCountsAsync(tenant.Id, hepsiburada.Id, trendyol.Id, open: 7, seen: 1, hepsiburadaOpen: 5, hepsiburadaSeen: 1);

        // "Görüldü" on one missing listing takes it off every counter at once.
        await using (var db = fixture.CreateContext())
            Assert.True((await new OperationalIssueService(db, TimeProvider.System).AcknowledgeAsync(tenant.Id, lost[0].Id, false, Guid.NewGuid(), "test", CancellationToken.None)).Succeeded);
        await AssertCountsAsync(tenant.Id, hepsiburada.Id, trendyol.Id, open: 6, seen: 2, hepsiburadaOpen: 4, hepsiburadaSeen: 2);

        await using (var db = fixture.CreateContext())
        {
            var service = new OperationalProblemService(db);
            var listings = await service.ListAsync(tenant.Id, new OperationalProblemQuery("open", "hepsiburada", OperationalIssueKinds.ListingMissing, null, 1, 50), CancellationToken.None);
            Assert.Equal(2, listings.TotalCount);
            Assert.All(listings.Items, item => Assert.Equal(("HEPSIBURADA", hepsiburada.DisplayName), (item.PlatformCode, item.ConnectionName)));
            Assert.Equal(1, (await service.ListAsync(tenant.Id, new OperationalProblemQuery("history", null, null, null, 1, 50), CancellationToken.None)).TotalCount);
            await Assert.ThrowsAsync<ArgumentException>(() => service.ListAsync(tenant.Id, new OperationalProblemQuery("open", null, "INVOICE_REVIEW", null, 1, 50), CancellationToken.None));
        }
    }

    private async Task AssertCountsAsync(Guid tenantId, Guid hepsiburadaId, Guid trendyolId, int open, int seen, int hepsiburadaOpen, int hepsiburadaSeen)
    {
        await using var db = fixture.CreateContext();
        var service = new OperationalProblemService(db);
        var counts = await service.CountsAsync(tenantId, CancellationToken.None);
        var openList = await service.ListAsync(tenantId, new OperationalProblemQuery(null, null, null, null, 1, 2), CancellationToken.None);
        var seenList = await service.ListAsync(tenantId, new OperationalProblemQuery("seen", null, null, null, 1, 2), CancellationToken.None);
        var cell = await service.ListAsync(tenantId, new OperationalProblemQuery("open", null, null, hepsiburadaId, 1, 2), CancellationToken.None);
        // The menu badge / pill (counts.Open), the Açık tab (its total and the list's own counts), the Sorun cells (per
        // connection, plus the tenant-wide one), the window opened from a cell (its connection's total).
        Assert.Equal(open, counts.Open);
        Assert.Equal(open, openList.TotalCount);
        Assert.Equal(counts, openList.Counts with { Connections = counts.Connections });
        Assert.Equal(counts.Connections, openList.Counts.Connections);
        Assert.Equal(open, counts.Connections.Sum(x => x.Open) + 1);
        Assert.Equal(seen, counts.Seen);
        Assert.Equal(seen, seenList.TotalCount);
        var row = counts.Connections.Single(x => x.ConnectionId == hepsiburadaId);
        Assert.Equal((hepsiburadaOpen, hepsiburadaSeen), (row.Open, row.Seen));
        Assert.Equal(hepsiburadaOpen, cell.TotalCount);
        Assert.Equal(1, counts.Connections.Single(x => x.ConnectionId == trendyolId).Open);
        // Sorunlu Bağlantı: the connections with an unseen open problem.
        Assert.Equal(2, counts.Connections.Count(x => x.Open > 0));
        Assert.Equal(1, counts.History);
    }

    [PostgreSqlFact]
    public async Task The_bell_rings_once_per_problem_and_open_never_for_a_seen_one_or_a_recheck()
    {
        var tenant = NewTenant();
        var hepsiburada = Connection(tenant, "HEPSIBURADA");
        var now = DateTimeOffset.UtcNow;
        var sync = Issue(tenant, hepsiburada, OperationalIssueKinds.SyncFailing, "ORDERS_HOT", now, notified: 0);
        var seen = Issue(tenant, hepsiburada, OperationalIssueKinds.SyncFailing, "RETURNS", now, seen: true, notified: 0);
        // Announced by the old job alerts before stage 5 (the migration's 1 / 1).
        var known = Issue(tenant, hepsiburada, OperationalIssueKinds.JobFailed, MarketplaceJobTypes.ProductUpdate, now);
        var lost = Enumerable.Range(0, 4).Select(_ => Issue(tenant, hepsiburada, OperationalIssueKinds.ListingMissing, Guid.NewGuid().ToString("D"), now, notified: 0)).ToList();
        // A job blocked an hour ago: the bell waits a day for a block, as the job alerts did.
        var blocked = Job(tenant, hepsiburada, JobStatus.Blocked, now.AddHours(-1));
        var blockedIssue = Issue(tenant, hepsiburada, OperationalIssueKinds.JobFailed, MarketplaceJobTypes.PriceInventorySync, now, notified: 0);
        blockedIssue.LastJobId = blocked.Id;
        await SeedAsync([tenant], [hepsiburada], [sync, seen, known, .. lost, blockedIssue], [blocked]);

        // The failing read and one entry for the four missing listings.
        Assert.Equal(2, await RaiseAsync(tenant.Id, now));
        Assert.Equal(0, await RaiseAsync(tenant.Id, now.AddMinutes(5)));
        await using (var db = fixture.CreateContext())
        {
            var keys = await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.ClientKey).ToListAsync();
            Assert.Contains(OperationalIssueAlerts.ClientKey(sync.Id, 1), keys);
            Assert.Equal(2, keys.Count);
            Assert.All(await db.OperationalIssues.AsNoTracking().Where(x => lost.Select(item => item.Id).Contains(x.Id)).ToListAsync(), issue => Assert.Equal(1, issue.NotifiedOpenCount));
            Assert.Equal(0, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.Id == blockedIssue.Id)).NotifiedOpenCount);
        }

        // Closed and opened again: one more entry under the next open's key; the re-check after it rings nothing.
        await using (var db = fixture.CreateContext())
        {
            var issue = await db.OperationalIssues.SingleAsync(x => x.Id == sync.Id);
            issue.Status = IssueStatus.Resolved;
            issue.ResolvedAt = now;
            await db.SaveChangesAsync();
            issue.Status = IssueStatus.Open;
            issue.ReopenedAt = now.AddMinutes(1);
            issue.OpenCount++;
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, await RaiseAsync(tenant.Id, now.AddMinutes(10)));
        Assert.Equal(0, await RaiseAsync(tenant.Id, now.AddMinutes(15)));
        await using (var db = fixture.CreateContext())
        {
            var reopened = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ClientKey == OperationalIssueAlerts.ClientKey(sync.Id, 2));
            Assert.EndsWith("(Yeniden)", reopened.Title, StringComparison.Ordinal);

            // "Görüldü" reads the problem's bell entries.
            Assert.True((await new OperationalIssueService(db, TimeProvider.System).AcknowledgeAsync(tenant.Id, sync.Id, false, Guid.NewGuid(), "test", CancellationToken.None)).Succeeded);
            Assert.True(await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ClientKey.StartsWith(OperationalIssueAlerts.IssuePrefix(sync.Id))).AllAsync(x => x.ReadAt != null));
        }

        // A day after the block, it rings.
        Assert.Equal(1, await RaiseAsync(tenant.Id, now.AddHours(24)));
    }

    [Fact]
    public void A_problem_is_told_in_Turkish_only()
    {
        Assert.Null(OperationalProblemText.Turkish("Request failed with status code 500"));
        Assert.Equal("Ürün bulunamadı", OperationalProblemText.Turkish(" Ürün bulunamadı "));
        Assert.Equal("Sipariş okuma art arda 4 kez başarısız oldu.", OperationalProblemText.SyncFailing("ORDERS_HOT", 4, "Timeout while reading orders"));
        Assert.Equal("Sipariş okuma art arda 4 kez başarısız oldu. Son hata: Mağaza kapalı.", OperationalProblemText.SyncFailing("ORDERS_HOT", 4, "Mağaza kapalı."));
        var known = JobErrorMessages.Messages.First();
        Assert.Equal(known.Value, OperationalProblemText.JobReason(OperationalIssueKinds.JobFailed, known.Key, "Something broke"));
        Assert.DoesNotContain("Something", OperationalProblemText.JobReason(OperationalIssueKinds.JobFailed, "UNKNOWN_CODE", "Something broke"), StringComparison.Ordinal);
        Assert.Contains("kararınızı bekliyor", OperationalProblemText.JobReason(OperationalIssueKinds.JobPartial, null, null), StringComparison.Ordinal);
    }

    // The pass covers every tenant; only this tenant's new bell entries are counted.
    private async Task<int> RaiseAsync(Guid tenantId, DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        var before = await db.PanelNotifications.CountAsync(x => x.TenantId == tenantId);
        await OperationalIssueAlerts.RaiseAsync(db, now, CancellationToken.None);
        return await db.PanelNotifications.CountAsync(x => x.TenantId == tenantId) - before;
    }

    private async Task SeedAsync(Tenant[] newTenants, PlatformConnection[] connections, OperationalIssue[] issues, IntegrationJob[]? jobs = null)
    {
        await using var db = fixture.CreateContext();
        db.Tenants.AddRange(newTenants);
        db.PlatformConnections.AddRange(connections);
        db.OperationalIssues.AddRange(issues);
        if (jobs is not null) db.IntegrationJobs.AddRange(jobs);
        await db.SaveChangesAsync();
    }

    private Tenant NewTenant()
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"problem-count-{Guid.NewGuid():N}", DisplayName = "problem count", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Version = 1 };
        tenants.Add(tenant.Id);
        return tenant;
    }

    private static PlatformConnection Connection(Tenant tenant, string platformCode, string status = "ACTIVE") => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} sayaç testi",
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = status,
        ApiVersion = "V1",
        SettingsJson = "{}",
        Version = 1
    };

    // notified: the open the bell already announced (1: a row from before stage 5, 0: a new problem).
    private static OperationalIssue Issue(Tenant tenant, PlatformConnection? connection, string? kind, string subject, DateTimeOffset at, bool seen = false, bool resolved = false, int notified = 1) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        DedupeKey = $"issue:{kind ?? "none"}:{connection?.Id.ToString("N") ?? "tenant"}:{subject}:{Guid.NewGuid():N}",
        Kind = kind,
        ConnectionId = connection?.Id,
        Subject = subject,
        Code = kind ?? "LEGACY",
        Summary = "Sayaç testi sorunu.",
        Status = resolved ? IssueStatus.Resolved : IssueStatus.Open,
        FirstSeenAt = at.AddHours(-1),
        LastSeenAt = at,
        OccurrenceCount = 1,
        ResolvedAt = resolved ? at : null,
        ResolutionKind = resolved ? OperationalIssueKinds.ResolvedAuto : null,
        AcknowledgedAt = seen ? at : null,
        OpenCount = 1,
        NotifiedOpenCount = notified
    };

    private static IntegrationJob Job(Tenant tenant, PlatformConnection connection, JobStatus status, DateTimeOffset at)
    {
        var id = Guid.CreateVersion7();
        return new IntegrationJob
        {
            Id = id,
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            JobType = MarketplaceJobTypes.PriceInventorySync,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = $"problem-count:{id:N}",
            EffectIdempotencyKey = $"problem-count:{id:N}",
            Status = status,
            AvailableAt = at,
            CorrelationId = "problem-count",
            CreatedAt = at.AddSeconds(-5),
            CompletedAt = at,
            LastErrorCode = "HEPSIBURADA_INVENTORY_UPLOAD_REFUSED",
            LastErrorSummary = "Upload refused",
            Version = 1
        };
    }
}
