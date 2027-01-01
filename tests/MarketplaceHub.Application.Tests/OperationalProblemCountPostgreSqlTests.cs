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
        await db.JobVariantResults.Where(x => ids.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => ids.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    // Owner, 22 Dec 2026: a row opened before (its stored text lists the variants and is cut) reads from the job's recorded answers.
    [PostgreSqlFact]
    public async Task A_refused_product_send_reads_as_one_sentence_whatever_its_row_stored()
    {
        var tenant = NewTenant();
        var n11 = Connection(tenant, "N11");
        var now = DateTimeOffset.UtcNow;
        var recorded = Job(tenant, n11, JobStatus.Blocked, now, MarketplaceJobTypes.ProductCreate, "PRODUCT_BATCH_REJECTED");
        var unrecorded = Job(tenant, n11, JobStatus.Blocked, now, MarketplaceJobTypes.ProductUpdate, "PRODUCT_UPDATE_REJECTED");
        var old = Issue(tenant, n11, OperationalIssueKinds.JobFailed, MarketplaceJobTypes.ProductCreate, now);
        (old.LastJobId, old.Summary) = (recorded.Id, "N11 ürün yayınındaki tüm varyantlar reddedildi. Reddedilen: MZ066-02 (Girdiğiniz 1 nolu kat");
        var fallback = Issue(tenant, n11, OperationalIssueKinds.JobFailed, MarketplaceJobTypes.ProductUpdate, now);
        (fallback.LastJobId, fallback.Summary) = (unrecorded.Id, "N11 ürün güncellemesindeki tüm varyantlar reddedildi. Reddedilen: A-1 (Marka kısıtlı.); A-2 (Marka kısıtlı.); A-3 (Mar");
        var pending = Issue(tenant, n11, null, "pending", now);
        (pending.Code, pending.Summary) = (VariantIssueText.ListingPendingCode, "Hepsiburada: 5 varyant onay bekliyor (ürün eşleşti, satış listesinde henüz yok); fiyat ve stok gönderilmedi: A, B, C, D, E.");
        await SeedAsync([tenant], [n11], [old, fallback, pending], [recorded, unrecorded]);
        await using var db = fixture.CreateContext();
        db.JobVariantResults.AddRange(Enumerable.Range(1, 16).Select(i => new JobVariantResult
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            JobId = recorded.Id,
            Barcode = $"MZ066-{i:00}",
            StockCode = $"MZ066-{i:00}",
            Status = JobVariantResultPolicy.Rejected,
            Reason = $"Girdiğiniz {i} nolu katalog id MZ067-{i:00} mağaza ürün kodu ve MZ067-{i:00} seller stock kodu ile ürün listenizde mevcuttur.; N11_SKU_REJECTED",
            RecordedAt = now
        }));
        await db.SaveChangesAsync();

        var service = new OperationalProblemService(db);
        var rows = (await service.ListAsync(tenant.Id, new OperationalProblemQuery("open", null, null, null, 1, 50), CancellationToken.None)).Items.ToDictionary(x => x.Id);
        Assert.Equal(("N11, 16 varyantın tamamını reddetti: aynı ürünler mağazada MZ067 stok kodlarıyla zaten kayıtlı.", VariantIssueText.AlreadyInCatalogAdvice), (rows[old.Id].Headline, rows[old.Id].NextStep));
        Assert.Equal("N11 ürün güncellemesindeki tüm varyantlar reddedildi. Reddedilen: A-1, A-2 (Marka kısıtlı.); kalan varyantların nedeni İşi Aç'ta", rows[fallback.Id].Headline);
        var other = Assert.Single((await service.ListAsync(tenant.Id, new OperationalProblemQuery("open", null, OperationalProblems.OtherKind, null, 1, 50), CancellationToken.None)).Items);
        Assert.Equal(("Hepsiburada'da 5 varyant onay bekliyor, satış listesinde henüz yok; fiyat ve stok gönderilmedi: A, B, C ve 2 tane daha.", VariantIssueText.ListingPendingNext), (other.Headline, other.NextStep));
        // Nothing stored was rewritten.
        Assert.Equal(old.Summary, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.Id == old.Id)).Summary);
    }

    // L52-2: the older writers fill no ConnectionId but name the store in the key; "Diğer" with a marketplace chosen listed nothing.
    [PostgreSqlFact]
    public async Task Other_issues_are_found_by_the_store_their_key_names()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = NewTenant();
        var (trendyol, n11) = (Connection(tenant, "TRENDYOL"), Connection(tenant, "N11"));
        OperationalIssue Other(string key)
        {
            var issue = Issue(tenant, null, null, "", now);
            issue.DedupeKey = key;
            return issue;
        }
        var dashed = Other($"order-import:{trendyol.Id}:1001");
        var plain = Other($"trendyol-sale-status:{trendyol.Id:N}:8690000000001");
        var other = Other($"order-import:{n11.Id}:2001");
        var unnamed = Other($"package-transition:{Guid.NewGuid()}:Picking");
        // C-05: the run's notice of missing listings names no variant; each one has its own "İlan Bulunamadı" row, so it is not
        // listed a second time here.
        var missing = Other($"listing-not-found:{trendyol.Id}");
        missing.Code = "LISTING_NOT_FOUND";
        await SeedAsync([tenant], [trendyol, n11], [dashed, plain, other, unnamed, missing]);
        await using var db = fixture.CreateContext();

        var service = new OperationalProblemService(db);
        async Task<IReadOnlyList<OperationalProblemView>> ListAsync(string? platform, Guid? connection) =>
            (await service.ListAsync(tenant.Id, new OperationalProblemQuery("open", platform, OperationalProblems.OtherKind, connection, 1, 50), CancellationToken.None)).Items;

        var filtered = await ListAsync("TRENDYOL", null);
        Assert.Equal(new[] { dashed.Id, plain.Id }.Order(), filtered.Select(x => x.Id).Order());
        Assert.All(filtered, item => Assert.Equal(("TRENDYOL", trendyol.DisplayName), (item.PlatformCode, item.ConnectionName)));
        Assert.Equal([other.Id], (await ListAsync(null, n11.Id)).Select(x => x.Id));
        // A key that names no store is listed without the filter only, with no store.
        var all = await ListAsync(null, null);
        Assert.Equal(4, all.Count);
        Assert.Null(all.Single(x => x.Id == unnamed.Id).PlatformCode);
    }

    // L52-R1, C-05: the sizes of one product with the same problem on a store count as one; a "Diğer" record names its product, so
    // the list joins its sizes as well.
    [PostgreSqlFact]
    public async Task The_sizes_of_one_product_count_once_and_other_records_name_their_product()
    {
        var tenant = NewTenant();
        var (trendyol, n11) = (Connection(tenant, "TRENDYOL"), Connection(tenant, "N11"));
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Tepsi", Description = "x", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        ProductVariant Size(string size) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = $"TP-{size}", SkuNormalized = $"TP-{size}", Barcode = $"869{size}", BarcodeNormalized = $"869{size}", OptionSignature = $"Beden: {size}", CreatedAt = now, UpdatedAt = now };
        var (m, l, xl) = (Size("M"), Size("L"), Size("XL"));
        string Subject(ProductVariant variant) => variant.Id.ToString("D");
        OperationalIssue Other(string key)
        {
            var issue = Issue(tenant, null, null, "", now);
            issue.DedupeKey = key;
            return issue;
        }
        OperationalIssue[] others =
        [
            Other($"price-inventory:{n11.Id}:869M:N11_LINE_REJECTED"), Other($"price-inventory:{n11.Id}:TP-L:N11_LINE_REJECTED"),
            Other($"product-web-color-mapping:{product.Id}:{xl.Id}:{Guid.NewGuid()}"), Other($"price-inventory:{n11.Id}:UNKNOWN:N11_LINE_REJECTED")
        ];
        await SeedAsync([tenant], [trendyol, n11],
        [
            .. new[] { m, l, xl }.Select(variant => Issue(tenant, trendyol, OperationalIssueKinds.ListingMissing, Subject(variant), now)),
            Issue(tenant, n11, OperationalIssueKinds.ListingMissing, Subject(m), now), Issue(tenant, n11, OperationalIssueKinds.ListingMissing, Subject(l), now, seen: true),
            Issue(tenant, trendyol, OperationalIssueKinds.OfferUnsendable, Subject(m), now),
            // Two variants the panel no longer has: each by itself.
            Issue(tenant, trendyol, OperationalIssueKinds.ListingMissing, Guid.NewGuid().ToString("D"), now), Issue(tenant, trendyol, OperationalIssueKinds.ListingMissing, Guid.NewGuid().ToString("D"), now),
            Issue(tenant, trendyol, OperationalIssueKinds.SyncFailing, "ORDERS_HOT", now),
            .. others
        ]);
        await using var db = fixture.CreateContext();
        db.Products.Add(product);
        db.ProductVariants.AddRange(m, l, xl);
        await db.SaveChangesAsync();

        var service = new OperationalProblemService(db);
        var counts = await service.CountsAsync(tenant.Id, CancellationToken.None);
        // Trendyol: the lost listing of three sizes, the offer, two of gone variants, the read; N11: one open, one seen.
        Assert.Equal((6, 1), (counts.Open, counts.Seen));
        Assert.Equal([(5, 0), (1, 1)], new[] { trendyol, n11 }.Select(store => counts.Connections.Single(x => x.ConnectionId == store.Id)).Select(x => (x.Open, x.Seen)));
        var rows = (await service.ListAsync(tenant.Id, new OperationalProblemQuery("open", null, OperationalProblems.OtherKind, null, 1, 50), CancellationToken.None)).Items.ToDictionary(x => x.Id);
        // The code a refusal's sentence names is the row's code, so the shared sentence is recognised.
        Assert.Equal([(product.Id, "869M"), (product.Id, "TP-L"), (product.Id, "TP-XL"), ((Guid?)null, null)], others.Select(issue => (rows[issue.Id].ProductId, rows[issue.Id].Sku)));
        await db.ProductVariants.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        await db.Products.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
    }

    // The count is the number of rows the list shows (problem-groups.ts groupProblems): sizes whose sentence differs, or of which one
    // opened again, are rows of their own; the size's own stock code in the sentence is no difference, nor is a reopening once seen.
    [PostgreSqlFact]
    public async Task Sizes_the_list_shows_as_rows_of_their_own_count_as_their_own()
    {
        var tenant = NewTenant();
        var trendyol = Connection(tenant, "TRENDYOL");
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Tepsi", Description = "x", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var sizes = new[] { "S", "M", "L", "XL" }.Select(size => new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = $"TP-{size}", SkuNormalized = $"TP-{size}", ModelCode = "TP", OptionSignature = $"Beden: {size}", CreatedAt = now, UpdatedAt = now }).ToArray();
        OperationalIssue Of(string kind, int size, string summary, bool seen = false, bool reopened = false)
        {
            var issue = Issue(tenant, trendyol, kind, sizes[size].Id.ToString("D"), now, seen: seen);
            (issue.Summary, issue.ReopenedAt) = (summary, reopened ? now : null);
            return issue;
        }
        const string notFound = "Trendyol bu varyantın ilanını bulamıyor.";
        await SeedAsync([tenant], [trendyol],
        [
            // Two not found, one of them opened again; one refused: three rows. One seen: a row under Görülenler.
            Of(OperationalIssueKinds.ListingMissing, 0, notFound), Of(OperationalIssueKinds.ListingMissing, 1, notFound, reopened: true),
            Of(OperationalIssueKinds.ListingMissing, 2, "Trendyol bu varyantın kodunu reddetti; toplu fiyat-stok gönderimine katılmıyor."), Of(OperationalIssueKinds.ListingMissing, 3, notFound, seen: true),
            // One sentence but for the stock code, both ways it is written: one row.
            Of(OperationalIssueKinds.OfferUnsendable, 0, "'TP-S': Fiyat yok, TP-S gönderilmedi."), Of(OperationalIssueKinds.OfferUnsendable, 1, "'TP-M': Fiyat yok, TP-M gönderilmedi."),
            // Seen ones read Görüldü whether or not they opened again: one row.
            Of(OperationalIssueKinds.OfferUnsendable, 2, "Aynı.", seen: true), Of(OperationalIssueKinds.OfferUnsendable, 3, "Aynı.", seen: true, reopened: true)
        ]);
        await using var db = fixture.CreateContext();
        db.Products.Add(product);
        db.ProductVariants.AddRange(sizes);
        await db.SaveChangesAsync();
        var counts = await new OperationalProblemService(db).CountsAsync(tenant.Id, CancellationToken.None);
        Assert.Equal((4, 2), (counts.Open, counts.Seen));
        // The list pages by those rows: one a page here, the two sizes of one row together, and the total is the tab's number.
        foreach (var (tab, rows, records) in new[] { ("open", 4, 5), ("seen", 2, 3) })
        {
            var pages = new List<OperationalProblemsView>();
            for (var page = 1; page <= rows; page++) pages.Add(await new OperationalProblemService(db).ListAsync(tenant.Id, new OperationalProblemQuery(tab, null, null, null, page, 1), CancellationToken.None));
            Assert.All(pages, page => Assert.Equal(rows, page.TotalCount));
            Assert.Equal([.. Enumerable.Repeat(1, rows - 1), 2], pages.Select(page => page.Items.Count).Order());
            Assert.Equal(records, pages.SelectMany(page => page.Items).Select(item => item.Id).Distinct().Count());
            Assert.All(pages.SelectMany(page => page.Items), item => Assert.Equal("TP", item.ModelCode));
        }
        await db.ProductVariants.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        await db.Products.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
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
            Issue(tenant, null, OperationalIssueKinds.JobFailed, MarketplaceJobTypes.ProductSync, now),
            // Not counted: a deleted connection's, an issue without a kind, another tenant's, an invoice job's (the Faturalar
            // screen counts the invoice itself; review 3 Dec 2026).
            Issue(tenant, null, OperationalIssueKinds.JobFailed, InvoicingJobTypes.InvoiceDueScan, now),
            Issue(tenant, hepsiburada, OperationalIssueKinds.JobPartial, InvoicingJobTypes.MarketplaceDelivery, now),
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
            await Assert.ThrowsAnyAsync<ArgumentException>(() => service.ListAsync(tenant.Id, new OperationalProblemQuery("open", null, "INVOICE_REVIEW", null, 1, 50), CancellationToken.None));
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
            Assert.True(await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ClientKey.StartsWith(OperationalIssueAlerts.KeyPrefix + sync.Id.ToString("N"))).AllAsync(x => x.ReadAt != null));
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
            // F4-3: failing reads are errors, so their summary reaches the phone as their own entries do.
            Assert.True(PushKinds.Qualifies(PushKinds.Of(summary.ClientKey)!, summary.Severity, summary.ClientKey));
        }

        // A warning past the cap is counted in a summary of its own, which stays in the bell. Read at the same instant: the cap is
        // the Istanbul day's, and a pass some minutes later is the next day's when the test runs just before midnight.
        await using (var db = fixture.CreateContext())
        {
            db.OperationalIssues.Add(Issue(capTenant, stores[0], OperationalIssueKinds.ListingMissing, Guid.NewGuid().ToString("D"), now, notified: 0));
            await db.SaveChangesAsync();
        }
        await RaiseAsync(capTenant.Id, now);
        await using (var db = fixture.CreateContext())
        {
            var summaries = await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == capTenant.Id && x.ClientKey.StartsWith(OperationalIssueAlerts.SummaryPrefix)).OrderBy(x => x.Count).ToListAsync();
            Assert.Equal([(1, PanelNotificationSeverities.Warning), (5, PanelNotificationSeverities.Error)], summaries.Select(x => (x.Count, x.Severity)));
        }
    }

    // Scan 1 Jan 2027: an announced offer waits in the same queue for two days; 500 of them kept every newer problem of every shop silent.
    [PostgreSqlFact]
    public async Task Five_hundred_announced_offers_do_not_hold_back_a_new_problem()
    {
        var now = DateTimeOffset.UtcNow;
        var (tenant, other) = (NewTenant(), NewTenant());
        var store = Connection(tenant, "TRENDYOL");
        var otherStore = Connection(other, "N11");
        await SeedAsync([tenant, other], [store, otherStore], [.. Enumerable.Range(0, 500).Select(_ => Issue(tenant, store, OperationalIssueKinds.OfferUnsendable, Guid.NewGuid().ToString("D"), now.AddHours(-1), notified: 0))]);
        // Offers other tests left open share the pass's limit, so these may take a second one.
        for (var pass = 0; pass < 4; pass++) await RaiseAsync(tenant.Id, now.AddMinutes(pass));
        Assert.Equal(0, await RaiseAsync(tenant.Id, now.AddMinutes(5)));
        int announced;
        await using (var db = fixture.CreateContext()) announced = await db.PanelNotifications.CountAsync(x => x.TenantId == tenant.Id);
        Assert.NotEqual(0, announced);

        await SeedAsync([], [], [Issue(tenant, store, OperationalIssueKinds.OfferUnsendable, Guid.NewGuid().ToString("D"), now, notified: 0), Issue(other, otherStore, OperationalIssueKinds.SyncFailing, "ORDERS_HOT", now, notified: 0)]);
        Assert.Equal(1, await RaiseAsync(other.Id, now.AddMinutes(10)));
        await using var after = fixture.CreateContext();
        Assert.Equal(announced + 1, await after.PanelNotifications.CountAsync(x => x.TenantId == tenant.Id));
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
        // The bell never writes an offer's record (the send owns it): its token in the entry keeps it from ringing twice.
        await using (var db = fixture.CreateContext())
            Assert.Equal(0, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.Id == fresh.Id)).NotifiedOpenCount);
        Assert.Equal(0, await RaiseAsync(tenant.Id, now.AddMinutes(5)));
        // Its writer opens the marked one again (its values changed): it counts and rings.
        await ReopenAsync(marked.Id, now.AddMinutes(10));
        await AssertOpenAsync(tenant.Id, 2);
        Assert.Equal(1, await RaiseAsync(tenant.Id, now.AddMinutes(10)));
        // "Sorun Yok" reads its bell entry.
        await using (var db = fixture.CreateContext())
        {
            var variantId = PriceInventoryOfferIssues.VariantOf(fresh.DedupeKey)!.Value;
            Assert.True((await Monitor(db).MarkOffersNoProblemAsync(tenant.Id, pazarama.Id, [variantId], Guid.NewGuid(), "test", CancellationToken.None)).Succeeded);
            Assert.NotNull((await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ClientKey == OperationalIssueAlerts.ClientKey(fresh.Id, 1))).ReadAt);
        }
    }

    private static PriceStockMonitorService Monitor(AppDbContext db) => new(db, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), TimeProvider.System);

    // Review 3 Dec 2026 (1, 4): PTT AVM's draft hold writes the offer issue through the one writer: named from the start, and
    // a "Sorun Yok" the owner set on the same values holds through the next nightly pass (it neither reopens nor rings).
    [PostgreSqlFact]
    public async Task A_draft_hold_keeps_the_owners_Sorun_Yok()
    {
        var tenant = NewTenant();
        var pttAvm = Connection(tenant, "PTTAVM");
        var now = DateTimeOffset.UtcNow;
        var (product, variant) = NewVariant(tenant, now);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(pttAvm);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", SafetyStock = 0, Status = "ACTIVE", PriceVersion = 1, Version = 1 });
            await seed.SaveChangesAsync();
        }
        var plan = new FullStockReconcileRuns.Plan([], [], [], [new InvalidPriceInventoryOffer(variant.Id, variant.Sku, "PTTAVM_DRAFT_CARD", "Ürünün taslak kartı var.")]);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await FullStockReconcileRuns.RecordDraftHeldAsync(db, tenant.Id, pttAvm.Id, plan, now, CancellationToken.None);
                await db.SaveChangesAsync();
                var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
                Assert.Equal((OperationalIssueKinds.OfferUnsendable, pttAvm.Id, variant.Id.ToString("D")), (issue.Kind, issue.ConnectionId, issue.Subject));
                Assert.True((await Monitor(db).MarkOffersNoProblemAsync(tenant.Id, pttAvm.Id, [variant.Id], Guid.NewGuid(), "test", CancellationToken.None)).Succeeded);
            }
            // The next night's hold of the same values.
            await using (var db = fixture.CreateContext())
            {
                await FullStockReconcileRuns.RecordDraftHeldAsync(db, tenant.Id, pttAvm.Id, plan, now.AddDays(1), CancellationToken.None);
                await db.SaveChangesAsync();
                var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
                Assert.Equal((IssueStatus.Resolved, 1), (issue.Status, issue.OpenCount));
                Assert.Contains(OfferIssueNoProblem.MarkStart, issue.Summary, StringComparison.Ordinal);
            }
            await AssertOpenAsync(tenant.Id, 0);
            Assert.Equal(0, await RaiseAsync(tenant.Id, now.AddDays(1)));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.ChannelOffers.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.ProductVariants.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Products.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        }
    }

    private static (Product Product, ProductVariant Variant) NewVariant(Tenant tenant, DateTimeOffset now)
    {
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Tepsi", Description = "Sorun testi", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var barcode = $"869{Guid.NewGuid().ToString("N")[..10]}";
        return (product, new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = "TP-1", SkuNormalized = "TP-1", Barcode = barcode, BarcodeNormalized = barcode, OptionSignature = "Renk: Mavi", DefaultListPrice = 150m, DefaultSalePrice = 120m, CreatedAt = now, UpdatedAt = now });
    }

    // Owner, 4 Dec 2026 ("gördüm ama hep sorun var zannediyorum"): a failing read's "Görüldü" holds while the same error class
    // keeps failing, for a day: (1) the same error within the day stays quiet; (2) still failing a day after the mark, it comes
    // back once and rings; (3) another error class undoes the mark at once.
    [PostgreSqlFact]
    public async Task A_seen_read_holds_a_day_for_the_same_error_and_drops_at_once_for_another()
    {
        var tenant = NewTenant();
        var n11 = Connection(tenant, "N11");
        var now = DateTimeOffset.UtcNow;
        var cursor = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, ResourceType = "ORDERS_HOT", LastSuccessAt = now.AddDays(-1), LastAttemptAt = now.AddMinutes(-5), LastError = "N11_REMOTE_ERROR: Sunucu yanıt vermedi", LastErrorAt = now.AddMinutes(-5), ConsecutiveFailureCount = 4, Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(n11);
            seed.SyncCursors.Add(cursor);
            await seed.SaveChangesAsync();
        }
        try
        {
            await SyncAsync(now);
            Assert.Equal(1, await RaiseAsync(tenant.Id, now));
            await AcknowledgeOnlyAsync(tenant.Id, now.AddMinutes(1));
            // (1) The same error again and again within the day: still seen, no bell.
            foreach (var later in new[] { now.AddMinutes(10), now.AddHours(6), now.AddHours(23) })
            {
                await FailAgainAsync(cursor.Id, later, "N11_REMOTE_ERROR: Zaman aşımı");
                await SyncAsync(later);
                await AssertOpenAsync(tenant.Id, 0);
                Assert.Equal(0, await RaiseAsync(tenant.Id, later));
            }
            // (2) Still failing a day after the mark: back once, and it rings (its last bell was a day ago).
            await FailAgainAsync(cursor.Id, now.AddHours(24).AddMinutes(10), "N11_REMOTE_ERROR");
            await SyncAsync(now.AddHours(24).AddMinutes(10));
            await AssertOpenAsync(tenant.Id, 1);
            Assert.Equal(1, await RaiseAsync(tenant.Id, now.AddHours(24).AddMinutes(10)));
            // (3) Seen again; another error class undoes the mark at once (it rang minutes ago, so this open is announced quietly).
            await AcknowledgeOnlyAsync(tenant.Id, now.AddHours(24).AddMinutes(12));
            await SyncAsync(now.AddHours(24).AddMinutes(15));
            await AssertOpenAsync(tenant.Id, 0);
            await FailAgainAsync(cursor.Id, now.AddHours(24).AddMinutes(20), "N11_AUTH_FAILED: Yetki reddedildi");
            await SyncAsync(now.AddHours(24).AddMinutes(20));
            await AssertOpenAsync(tenant.Id, 1);
            Assert.Equal(0, await RaiseAsync(tenant.Id, now.AddHours(24).AddMinutes(20)));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.SyncCursors.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        }
    }

    private async Task AcknowledgeOnlyAsync(Guid tenantId, DateTimeOffset at)
    {
        await using var db = fixture.CreateContext();
        var id = (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenantId)).Id;
        Assert.True((await new OperationalIssueService(db, new FixedClock(at)).AcknowledgeAsync(tenantId, id, false, Guid.NewGuid(), "test", CancellationToken.None)).Succeeded);
    }

    private async Task FailAgainAsync(Guid cursorId, DateTimeOffset at, string error)
    {
        await using var db = fixture.CreateContext();
        await db.SyncCursors.Where(x => x.Id == cursorId).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastErrorAt, at).SetProperty(x => x.LastAttemptAt, at).SetProperty(x => x.LastError, error).SetProperty(x => x.ConsecutiveFailureCount, x => x.ConsecutiveFailureCount + 1));
    }

    // Review 3 Dec 2026 (3, 5): a grouped entry names every problem it announces: "Görüldü" on any of them reads it, the quiet
    // time holds for each, and the day's summary is read once no problem entry of that day is unread.
    [PostgreSqlFact]
    public async Task A_grouped_entry_names_each_problem_and_the_summary_is_read_with_the_day()
    {
        var tenant = NewTenant();
        var hepsiburada = Connection(tenant, "HEPSIBURADA");
        var now = DateTimeOffset.UtcNow;
        var lost = Enumerable.Range(0, 3).Select(_ => Issue(tenant, hepsiburada, OperationalIssueKinds.ListingMissing, Guid.NewGuid().ToString("D"), now, notified: 0)).OrderBy(x => x.Id).ToList();
        await SeedAsync([tenant], [hepsiburada], [.. lost]);
        Assert.Equal(1, await RaiseAsync(tenant.Id, now));
        // The group's last problem opens again within the day: quiet.
        await ReopenAsync(lost[2].Id, now.AddMinutes(10));
        Assert.Equal(0, await RaiseAsync(tenant.Id, now.AddMinutes(10)));
        // "Görüldü" on the second problem reads the group's entry.
        await using (var db = fixture.CreateContext())
        {
            Assert.True((await new OperationalIssueService(db, TimeProvider.System).AcknowledgeAsync(tenant.Id, lost[1].Id, false, Guid.NewGuid(), "test", CancellationToken.None)).Succeeded);
            Assert.True(await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenant.Id).AllAsync(x => x.ReadAt != null));
        }

        // The summary past the day's cap is read when every problem entry of the day is.
        var capTenant = NewTenant();
        var stores = Enumerable.Range(0, 32).Select(_ => Connection(capTenant, "N11")).ToArray();
        var reads = stores.Select(store => Issue(capTenant, store, OperationalIssueKinds.SyncFailing, "ORDERS_HOT", now, notified: 0)).ToArray();
        await SeedAsync([capTenant], stores, reads);
        await RaiseAsync(capTenant.Id, now);
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == capTenant.Id && x.ClientKey.StartsWith(OperationalIssueAlerts.SummaryPrefix) && x.ReadAt == null));
            await OperationalIssueAlerts.ReadForAsync(db, capTenant.Id, [.. reads.Select(x => x.Id)], now, CancellationToken.None);
            Assert.True(await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == capTenant.Id).AllAsync(x => x.ReadAt != null));
        }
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
        // Istanbul noon of the last day that has one (the key holds the Istanbul day): every job below stays on one day,
        // whatever the hour the suite runs.
        var istanbul = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(3));
        var noon = new DateTimeOffset(istanbul.Year, istanbul.Month, istanbul.Day, 12, 0, 0, TimeSpan.FromHours(3));
        var now = (noon > DateTimeOffset.UtcNow ? noon.AddDays(-1) : noon).ToUniversalTime();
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
        }.Stamped();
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
        Assert.Equal("Sipariş çekimi art arda 4 kez başarısız oldu.", OperationalProblemText.SyncFailing("ORDERS_HOT", 4, "Timeout while reading orders"));
        Assert.Equal("Sipariş çekimi art arda 4 kez başarısız oldu (son hata: Mağaza kapalı).", OperationalProblemText.SyncFailing("ORDERS_HOT", 4, "Mağaza kapalı."));
        var known = JobErrorMessages.Messages.First();
        Assert.Equal(known.Value, OperationalProblemText.JobReason(OperationalIssueKinds.JobFailed, known.Key, "Something broke"));
        Assert.DoesNotContain("Something", OperationalProblemText.JobReason(OperationalIssueKinds.JobFailed, "UNKNOWN_CODE", "Something broke"), StringComparison.Ordinal);
        Assert.Contains("kararınızı bekliyor", OperationalProblemText.JobReason(OperationalIssueKinds.JobPartial, null, null), StringComparison.Ordinal);
    }
}
