using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Stages 4 and 5 (plan 2 Dec 2026). One count: the Sorun cell, Sorunlu Bağlantı, the "N Konu Bekliyor" pill, the menu badge
// and the Sorunlar window's Açık tab read the same server count (unseen open problems), so the same data gives every one
// the same number. The bell rings once per problem and open, never for a seen one or a nightly re-check. Failed jobs keep
// ringing through the job alerts as before (one per connection, job type, code and day).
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
            // An offer the automatic send cannot take (review 3 Dec 2026): a problem like the others.
            Issue(tenant, hepsiburada, OperationalIssueKinds.OfferUnsendable, Guid.NewGuid().ToString("D"), now),
            // A tenant-wide job (no connection): counted, in no connection's row.
            Issue(tenant, null, OperationalIssueKinds.JobFailed, "INVOICE_DUE_SCAN", now),
            // Not counted: a deleted connection's, an issue without a kind, another tenant's.
            Issue(tenant, deleted, OperationalIssueKinds.JobFailed, MarketplaceJobTypes.ProductUpdate, now),
            Issue(tenant, hepsiburada, null, "legacy", now),
            Issue(other, foreign, OperationalIssueKinds.JobFailed, MarketplaceJobTypes.ProductUpdate, now)
        ]);

        await AssertCountsAsync(tenant.Id, hepsiburada.Id, trendyol.Id, open: 8, seen: 1, hepsiburadaOpen: 6, hepsiburadaSeen: 1);

        // "Görüldü" on one missing listing takes it off every counter at once.
        await using (var db = fixture.CreateContext())
            Assert.True((await new OperationalIssueService(db, TimeProvider.System).AcknowledgeAsync(tenant.Id, lost[0].Id, false, Guid.NewGuid(), "test", CancellationToken.None)).Succeeded);
        await AssertCountsAsync(tenant.Id, hepsiburada.Id, trendyol.Id, open: 7, seen: 2, hepsiburadaOpen: 5, hepsiburadaSeen: 2);

        await using (var db = fixture.CreateContext())
        {
            var service = new OperationalProblemService(db);
            var listings = await service.ListAsync(tenant.Id, new OperationalProblemQuery("open", "hepsiburada", OperationalIssueKinds.ListingMissing, null, 1, 50), CancellationToken.None);
            Assert.Equal(2, listings.TotalCount);
            Assert.All(listings.Items, item => Assert.Equal(("HEPSIBURADA", hepsiburada.DisplayName), (item.PlatformCode, item.ConnectionName)));
            Assert.Equal(1, (await service.ListAsync(tenant.Id, new OperationalProblemQuery("history", null, null, null, 1, 50), CancellationToken.None)).TotalCount);
            // "Diğer": the kind-less issue is listed on request, never counted.
            var others = await service.ListAsync(tenant.Id, new OperationalProblemQuery("open", null, OperationalProblems.OtherKind, null, 1, 50), CancellationToken.None);
            Assert.Equal((OperationalProblems.OtherKind, null), (Assert.Single(others.Items).Kind, Assert.Single(others.Items).Subject));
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

    // Review 3 Dec 2026: a read failing again within a day of its bell (a flapping read) is announced silently; a tenant gets
    // at most DailyCap problem entries a day, the rest in one summary. A problem marked "Görüldü" while the pass ran has its
    // entry read.
    [PostgreSqlFact]
    public async Task The_issue_bell_rings_once_per_open_waits_a_day_for_a_flapping_problem_and_caps_the_day()
    {
        var tenant = NewTenant();
        var hepsiburada = Connection(tenant, "HEPSIBURADA");
        var now = DateTimeOffset.UtcNow;
        var sync = Issue(tenant, hepsiburada, OperationalIssueKinds.SyncFailing, "ORDERS_HOT", now, notified: 0);
        var seen = Issue(tenant, hepsiburada, OperationalIssueKinds.SyncFailing, "RETURNS", now, seen: true, notified: 0);
        // Announced before stage 5 (the migration's 1 / 1) and a job problem (the job alerts ring for those): no entry here.
        var known = Issue(tenant, hepsiburada, OperationalIssueKinds.SyncFailing, "QUESTIONS", now);
        var job = Issue(tenant, hepsiburada, OperationalIssueKinds.JobFailed, MarketplaceJobTypes.ProductUpdate, now, notified: 0);
        var lost = Enumerable.Range(0, 4).Select(_ => Issue(tenant, hepsiburada, OperationalIssueKinds.ListingMissing, Guid.NewGuid().ToString("D"), now, notified: 0)).ToList();
        await SeedAsync([tenant], [hepsiburada], [sync, seen, known, job, .. lost]);

        // The failing read and one entry for the four missing listings; the next pass rings nothing.
        Assert.Equal(2, await RaiseAsync(tenant.Id, now));
        Assert.Equal(0, await RaiseAsync(tenant.Id, now.AddMinutes(5)));
        await using (var db = fixture.CreateContext())
        {
            Assert.Contains(OperationalIssueAlerts.ClientKey(sync.Id, 1), await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.ClientKey).ToListAsync());
            Assert.Equal(0, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.Id == job.Id)).NotifiedOpenCount);
        }

        // Opened again within the day: announced silently. Opened again a day after its bell: one more entry, "(Yeniden)".
        await ReopenAsync(sync.Id, now.AddMinutes(10));
        Assert.Equal(0, await RaiseAsync(tenant.Id, now.AddMinutes(15)));
        await ReopenAsync(sync.Id, now.AddHours(25));
        Assert.Equal(1, await RaiseAsync(tenant.Id, now.AddHours(25)));
        await using (var db = fixture.CreateContext())
        {
            var reopened = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ClientKey == OperationalIssueAlerts.ClientKey(sync.Id, 3));
            Assert.EndsWith("(Yeniden)", reopened.Title, StringComparison.Ordinal);
            // "Görüldü" reads the problem's bell entries.
            Assert.True((await new OperationalIssueService(db, TimeProvider.System).AcknowledgeAsync(tenant.Id, sync.Id, false, Guid.NewGuid(), "test", CancellationToken.None)).Succeeded);
            Assert.True(await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ClientKey.StartsWith(OperationalIssueAlerts.IssuePrefix(sync.Id))).AllAsync(x => x.ReadAt != null));
        }

        // The day's cap: 35 new failing reads on 35 connections give 30 entries and one summary counting 5 (the cap counts the day's entries).
        var capTenant = NewTenant();
        var stores = Enumerable.Range(0, 35).Select(_ => Connection(capTenant, "N11")).ToArray();
        await SeedAsync([capTenant], stores, [.. stores.Select(store => Issue(capTenant, store, OperationalIssueKinds.SyncFailing, "ORDERS_HOT", now, notified: 0))]);
        await RaiseAsync(capTenant.Id, now);
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(OperationalIssueAlerts.DailyCap, await db.PanelNotifications.CountAsync(x => x.TenantId == capTenant.Id && x.ClientKey.StartsWith(OperationalIssueAlerts.KeyPrefix)));
            var summary = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == capTenant.Id && x.ClientKey.StartsWith(OperationalIssueAlerts.SummaryPrefix));
            Assert.Equal(5, summary.Count);
        }
    }

    // Review 3 Dec 2026 (1): a new failure after "Görüldü" undoes the mark AND rings. A missing listing marked seen whose link
    // changes state later (healed and lost again) counts again and rings once.
    [PostgreSqlFact]
    public async Task A_new_state_after_Goruldu_counts_again_and_rings()
    {
        var tenant = NewTenant();
        var hepsiburada = Connection(tenant, "HEPSIBURADA");
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Tepsi", Description = "Sorun testi", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var barcode = $"869{Guid.NewGuid().ToString("N")[..10]}";
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = "TP-1", SkuNormalized = "TP-1", Barcode = barcode, BarcodeNormalized = barcode, OptionSignature = "Renk: Mavi", DefaultListPrice = 150m, DefaultSalePrice = 120m, CreatedAt = now, UpdatedAt = now };
        var link = new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = hepsiburada.Id, VariantId = variant.Id, ExternalId = "HB-1", HealthStatus = MarketplaceVariantLinkHealth.NotFound, HealthChangedAt = now.AddHours(-2), HealthReason = "Kod bulunamadı.", Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(hepsiburada);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.MarketplaceVariantLinks.Add(link);
            await seed.SaveChangesAsync();
        }
        try
        {
            await SyncAsync(now);
            Assert.Equal(1, await RaiseAsync(tenant.Id, now));
            var key = OperationalIssueKeys.Listing(hepsiburada.Id, variant.Id);
            Guid issueId;
            await using (var db = fixture.CreateContext())
            {
                issueId = (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == key)).Id;
                Assert.True((await new OperationalIssueService(db, TimeProvider.System).AcknowledgeAsync(tenant.Id, issueId, false, Guid.NewGuid(), "test", CancellationToken.None)).Succeeded);
            }
            // The nightly re-check of the same state: still seen, no bell.
            await SyncAsync(now.AddHours(8));
            Assert.Equal(0, await RaiseAsync(tenant.Id, now.AddHours(8)));
            await AssertOpenAsync(tenant.Id, 0);

            // A day later the link changed state (lost again): the mark goes, the count comes back and the bell rings.
            await using (var db = fixture.CreateContext())
                await db.MarketplaceVariantLinks.Where(x => x.Id == link.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Rejected).SetProperty(x => x.HealthChangedAt, now.AddHours(26)));
            await SyncAsync(now.AddHours(26));
            await AssertOpenAsync(tenant.Id, 1);
            Assert.Equal(1, await RaiseAsync(tenant.Id, now.AddHours(26)));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.MarketplaceVariantLinks.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.ProductVariants.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Products.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        }
    }

    // Review 3 Dec 2026 (6): an offer the automatic send cannot take is a problem (OFFER_UNSENDABLE): counted, listed, a new one
    // rings. One the owner marked "Sorun Yok" (resolved) neither counts nor rings until its writer opens it again.
    [PostgreSqlFact]
    public async Task An_unsendable_offer_is_a_problem_and_Sorun_Yok_keeps_it_quiet()
    {
        var tenant = NewTenant();
        var pazarama = Connection(tenant, "PAZARAMA");
        var now = DateTimeOffset.UtcNow;
        OperationalIssue Offer(bool resolved, int notified) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            DedupeKey = PriceInventoryOfferIssues.Key(pazarama.Id, Guid.NewGuid()),
            Code = "PAZARAMA_BARCODE_INVALID",
            Summary = "Pazarama barkodu geçersiz.",
            Status = resolved ? IssueStatus.Resolved : IssueStatus.Open,
            FirstSeenAt = now,
            LastSeenAt = now,
            OccurrenceCount = 1,
            ResolvedAt = resolved ? now : null,
            OpenCount = 1,
            NotifiedOpenCount = notified
        };
        var fresh = Offer(false, 0);
        var marked = Offer(true, 1);
        await SeedAsync([tenant], [pazarama], [fresh, marked]);
        await SyncAsync(now);
        await AssertOpenAsync(tenant.Id, 1);
        await using (var db = fixture.CreateContext())
        {
            var named = await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
            Assert.All(named, issue => Assert.Equal((OperationalIssueKinds.OfferUnsendable, pazarama.Id), (issue.Kind, issue.ConnectionId)));
            var listed = await new OperationalProblemService(db).ListAsync(tenant.Id, new OperationalProblemQuery("open", null, OperationalIssueKinds.OfferUnsendable, null, 1, 50), CancellationToken.None);
            Assert.Equal(fresh.Id, Assert.Single(listed.Items).Id);
        }
        Assert.Equal(1, await RaiseAsync(tenant.Id, now));
        // Its writer opens the marked one again (its values changed): it counts and rings.
        await ReopenAsync(marked.Id, now.AddMinutes(10));
        await AssertOpenAsync(tenant.Id, 2);
        Assert.Equal(1, await RaiseAsync(tenant.Id, now.AddMinutes(10)));
    }

    // Review 3 Dec 2026 (8): the bell's pass writing the record between an owner's read and save does not refuse "Görüldü".
    [PostgreSqlFact]
    public async Task Goruldu_wins_over_a_bell_pass_that_wrote_the_record_meanwhile()
    {
        var tenant = NewTenant();
        var hepsiburada = Connection(tenant, "HEPSIBURADA");
        var issue = Issue(tenant, hepsiburada, OperationalIssueKinds.SyncFailing, "ORDERS_HOT", DateTimeOffset.UtcNow, notified: 0);
        await SeedAsync([tenant], [hepsiburada], [issue]);
        var interceptor = new BeforeSave(async () =>
        {
            await using var other = fixture.CreateContext();
            await other.OperationalIssues.Where(x => x.Id == issue.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.NotifiedOpenCount, 1));
        });
        await using var db = fixture.CreateContextWith(interceptor);
        var result = await new OperationalIssueService(db, TimeProvider.System).AcknowledgeAsync(tenant.Id, issue.Id, false, Guid.NewGuid(), "test", CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Message);
        await using var check = fixture.CreateContext();
        Assert.NotNull((await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.Id == issue.Id)).AcknowledgedAt);
    }

    private sealed class BeforeSave(Func<Task> action) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private bool done;

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!done && eventData.Context?.ChangeTracker.Entries<OperationalIssue>().Any(x => x.State == EntityState.Modified) == true)
            {
                done = true;
                await action();
            }
            return result;
        }
    }

    private async Task ReopenAsync(Guid issueId, DateTimeOffset at)
    {
        await using var db = fixture.CreateContext();
        await db.OperationalIssues.Where(x => x.Id == issueId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, IssueStatus.Open).SetProperty(x => x.ReopenedAt, at)
            .SetProperty(x => x.AcknowledgedAt, (DateTimeOffset?)null).SetProperty(x => x.OpenCount, x => x.OpenCount + 1));
    }

    private async Task SyncAsync(DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        await new OperationalIssueSync(db, new FixedClock(now)).RunAsync(CancellationToken.None);
    }

    private async Task AssertOpenAsync(Guid tenantId, int open)
    {
        await using var db = fixture.CreateContext();
        Assert.Equal(open, (await OperationalProblems.CountsAsync(db, tenantId, CancellationToken.None)).Open);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // Review 3 Dec 2026 (1-3): failed jobs ring through the job alerts exactly as before stage 5, whatever their problem record
    // says: one per connection, job type, error code and Istanbul day, judged job by job. A problem whose jobs were seen rings
    // again for a new failure; a block rings after a day per job while a dead job rings at once; an invoice job whose invoice
    // has its own open notice is not alerted, and the next invoice job without one is. The issue alerts write none of these.
    [PostgreSqlFact]
    public async Task Failed_jobs_keep_ringing_as_before_job_by_job()
    {
        var tenant = NewTenant();
        var hepsiburada = Connection(tenant, "HEPSIBURADA");
        var now = DateTimeOffset.UtcNow;
        var lookback = TimeSpan.FromDays(3);
        var seenYesterday = Job(tenant, hepsiburada, JobStatus.Dead, now.AddDays(-1), MarketplaceJobTypes.ProductUpdate, "PRODUCT_UPDATE_STATE_MISSING");
        await SeedAsync([tenant], [hepsiburada], [], [seenYesterday]);
        await using (var db = fixture.CreateContext())
            Assert.True((await JobAcknowledgements.MarkAsync(db, tenant.Id, Guid.NewGuid(), new JobAcknowledgeCommand([seenYesterday.Id]), now.AddDays(-1).AddMinutes(1), "test", CancellationToken.None)).Succeeded);
        await SyncAsync(now);
        Assert.Equal(0, await JobAlertsAsync(tenant.Id, now, lookback));

        // Today: a new failure of the same flow and code (its problem was seen) rings; another code rings; the same code again does not.
        var sameCode = Job(tenant, hepsiburada, JobStatus.Dead, now.AddHours(-3), MarketplaceJobTypes.ProductUpdate, "PRODUCT_UPDATE_STATE_MISSING");
        var otherCode = Job(tenant, hepsiburada, JobStatus.Dead, now.AddHours(-2), MarketplaceJobTypes.ProductUpdate, "PRODUCT_UPDATE_PAYLOAD_INVALID");
        await SeedAsync([], [], [], [sameCode, otherCode]);
        await SyncAsync(now);
        await AssertOpenAsync(tenant.Id, 1);
        Assert.Equal(2, await JobAlertsAsync(tenant.Id, now, lookback));
        await SeedAsync([], [], [], [Job(tenant, hepsiburada, JobStatus.Dead, now.AddHours(-1), MarketplaceJobTypes.ProductUpdate, "PRODUCT_UPDATE_STATE_MISSING")]);
        Assert.Equal(0, await JobAlertsAsync(tenant.Id, now, lookback));
        // The issue alerts write nothing for a job problem.
        Assert.Equal(0, await RaiseAsync(tenant.Id, now));

        // A block an hour old waits (judged per job), a dead job of the same flow beside it rings at once.
        var blocked = Job(tenant, hepsiburada, JobStatus.Blocked, now.AddHours(-1), MarketplaceJobTypes.ProductCreate, "PRODUCT_PUBLICATION_STATE_MISSING");
        var dead = Job(tenant, hepsiburada, JobStatus.Dead, now.AddMinutes(-30), MarketplaceJobTypes.ProductCreate, "PRODUCT_PUBLICATION_PAYLOAD_INVALID");
        await SeedAsync([], [], [], [blocked, dead]);
        Assert.Equal(1, await JobAlertsAsync(tenant.Id, now, lookback));
        Assert.Equal(1, await JobAlertsAsync(tenant.Id, now.AddHours(24), lookback));

        // Invoices: covered by its own open invoice notice, no job alert; the next invoice job of the same code without one rings.
        var coveredInvoice = Guid.NewGuid();
        var covered = Job(tenant, hepsiburada, JobStatus.Dead, now.AddMinutes(-20), InvoicingJobTypes.InvoiceSubmit, "EFATURAM_REJECTED", $$"""{"invoiceId":"{{coveredInvoice:D}}"}""");
        await SeedAsync([], [], [], [covered]);
        await using (var db = fixture.CreateContext())
        {
            db.PanelNotifications.Add(new PanelNotification { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClientKey = $"{InvoiceProblemNoticePolicy.KeyPrefix}{coveredInvoice:N}:1", Severity = PanelNotificationSeverities.Error, Category = "INVOICE", Title = "Fatura Sorunu", Message = "m", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }
        Assert.Equal(0, await JobAlertsAsync(tenant.Id, now, lookback));
        await SeedAsync([], [], [], [Job(tenant, hepsiburada, JobStatus.Dead, now.AddMinutes(-10), InvoicingJobTypes.InvoiceSubmit, "EFATURAM_REJECTED", $$"""{"invoiceId":"{{Guid.NewGuid():D}}"}""")]);
        Assert.Equal(1, await JobAlertsAsync(tenant.Id, now, lookback));
    }

    // The job alerts' new rows for this tenant (the pass covers every tenant).
    private async Task<int> JobAlertsAsync(Guid tenantId, DateTimeOffset now, TimeSpan lookback)
    {
        await using var db = fixture.CreateContext();
        var before = await db.PanelNotifications.CountAsync(x => x.TenantId == tenantId && x.ClientKey.StartsWith(JobFailureAlertPolicy.KeyPrefix) && !x.ClientKey.StartsWith(OperationalIssueAlerts.KeyPrefix));
        await JobFailureAlerts.RaiseAsync(db, now, lookback, CancellationToken.None);
        return await db.PanelNotifications.CountAsync(x => x.TenantId == tenantId && x.ClientKey.StartsWith(JobFailureAlertPolicy.KeyPrefix) && !x.ClientKey.StartsWith(OperationalIssueAlerts.KeyPrefix)) - before;
    }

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

    private static IntegrationJob Job(Tenant tenant, PlatformConnection connection, JobStatus status, DateTimeOffset at, string jobType = MarketplaceJobTypes.PriceInventorySync, string code = "HEPSIBURADA_INVENTORY_UPLOAD_REFUSED", string payload = "{}")
    {
        var id = Guid.CreateVersion7();
        return new IntegrationJob
        {
            Id = id,
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            JobType = jobType,
            PayloadJson = payload,
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = $"problem-count:{id:N}",
            EffectIdempotencyKey = $"problem-count:{id:N}",
            Status = status,
            AvailableAt = at,
            CorrelationId = "problem-count",
            CreatedAt = at.AddSeconds(-5),
            CompletedAt = at,
            LastErrorCode = code,
            LastErrorSummary = "Upload refused",
            Version = 1
        };
    }
}

// The Turkish wording of a problem needs no database (review 3 Dec 2026: kept apart from the PostgreSQL class).
public sealed class OperationalProblemTextTests
{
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
}
