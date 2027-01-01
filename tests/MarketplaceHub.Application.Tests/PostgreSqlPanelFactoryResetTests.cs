using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Paneli Tamamen Sıfırla (12 Nov 2026): tenant A starts again from zero; its connections, credentials and settings stay,
// and tenant B is not touched. Uses the full-reset scenario's seed (two marketplace stores and an e-invoice provider
// with orders, invoices, products, stock, finance, references, jobs and logs) for both tenants.
public sealed partial class PostgreSqlConnectionFullResetTests
{
    [PostgreSqlFact]
    public async Task PanelFactoryReset_EmptiesEveryDeletedTableOfTheTenant_KeepsTheRest_AndLeavesTheOtherTenant()
    {
        var a = NewSeed("pf-a");
        var b = NewSeed("pf-b");
        try
        {
            await SeedAsync(a);
            await SeedAsync(b);
            foreach (var seed in new[] { a, b }) await SeedPanelExtrasAsync(seed.Tenant.Id, seed.PanelProduct.Id, seed.Reset.Id);
            var tables = await TenantTablesAsync();
            var aBefore = await TenantCountsAsync(tables, a.Tenant.Id);
            var bBefore = await TenantCountsAsync(tables, b.Tenant.Id);
            // Every group the panel lists has rows to remove.
            foreach (var group in PanelFactoryResetInventory.Groups.Where(x => x != PanelFactoryResetInventory.LegacyConnections))
                Assert.True(PanelFactoryResetInventory.Tables.Where(x => x.Group == group && x.Action == PanelResetAction.Delete).Sum(x => aBefore.GetValueOrDefault(x.Name)) > 0, group.Key);

            Guid jobId;
            await using (var db = fixture.CreateContext())
            {
                var service = NewPanelService(db);
                var wrong = await service.RequestAsync(a.Tenant.Id, Guid.CreateVersion7(), null, new PanelFactoryResetCommand("PANELI SIFIRLA"), "corr", CancellationToken.None);
                Assert.Equal(("VALIDATION_FAILED", 422), (wrong.Error!.Code, wrong.Error.Status));
                var view = await service.RequestAsync(a.Tenant.Id, Guid.CreateVersion7(), null, new PanelFactoryResetCommand(" PANELİ SIFIRLA "), "corr", CancellationToken.None);
                Assert.True(view.Succeeded, view.Error?.Message);
                Assert.Equal("PENDING", view.Value!.Job!.Status);
                Assert.True(view.Value.Total > 0);
                // A second request while it is open is refused, never answered as if it had started (D-5).
                var again = await service.RequestAsync(a.Tenant.Id, Guid.CreateVersion7(), null, new PanelFactoryResetCommand("PANELİ SIFIRLA"), "corr", CancellationToken.None);
                Assert.Equal(("PANEL_RESET_ALREADY_RUNNING", 409), (again.Error!.Code, again.Error.Status));
                jobId = view.Value.Job.JobId;
            }
            // The request cancelled the tenant's waiting jobs; the worker leases the reset.
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(JobStatus.Cancelled, (await db.IntegrationJobs.SingleAsync(x => x.Id == a.OtherJob.Id)).Status);
                Assert.Equal(JobStatus.Pending, (await db.IntegrationJobs.SingleAsync(x => x.Id == b.OtherJob.Id)).Status);
                Assert.Null((await db.IntegrationJobs.SingleAsync(x => x.Id == jobId)).ConnectionId);
                // Nothing else of the tenant starts while the reset waits or runs, the scheduler's reads included.
                var scheduled = Job(a.Tenant.Id, a.Other.Id, MarketplaceJobTypes.OrderSync, JobStatus.Pending);
                db.IntegrationJobs.Add(scheduled);
                await db.SaveChangesAsync();
                var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
                Assert.Null(await leases.TryLeaseAsync(TimeSpan.FromMinutes(5), null, null, CancellationToken.None, onlyJobId: scheduled.Id));
                Assert.NotNull(await leases.TryLeaseAsync(TimeSpan.FromMinutes(5), null, null, CancellationToken.None, onlyJobId: jobId));
            }
            await using (var db = fixture.CreateContext())
            {
                var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
                var result = await NewPanelService(db).RunAsync(a.Tenant.Id, jobId, job.PayloadJson, CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            var aAfter = await TenantCountsAsync(tables, a.Tenant.Id);
            foreach (var table in tables)
            {
                var entry = PanelFactoryResetInventory.Find(table)!;
                long expected = entry.Action switch
                {
                    // The Admin Paneli's notice stays with its mark, push claim and push.
                    PanelResetAction.Delete when table is "ops.panel_notifications" or "ops.panel_notification_user_states" or "ops.push_claims" or "ops.push_deliveries" => 1,
                    // The running reset with its attempt and the event that tells the panels.
                    PanelResetAction.Delete => table is "integration.jobs" or "integration.job_attempts" or "integration.outbox_events" ? 1 : 0,
                    // SEC-002: the audit log stays whole and gains the request's row and the run's row.
                    _ when table is "ops.audit_logs" => aBefore[table] + 2,
                    // The revoked credential and the deleted connection with its sync policy, cost figures and store directory row went (Eski Bağlantı Kayıtları).
                    _ when table is "iam.tenant_settings" or "integration.platform_credentials" or "integration.platform_connections" or "integration.store_claims" or "integration.store_cost_figures" or "integration.connection_sync_policies" => aBefore[table] - 1,
                    _ => aBefore[table]
                };
                Assert.True(expected == aAfter[table], $"{table}: expected {expected}, found {aAfter[table]}");
            }
            Assert.Equal(bBefore, await TenantCountsAsync(tables, b.Tenant.Id));
            // Every dashboard table of the tenant is empty.
            Assert.All(tables.Where(x => x.StartsWith("dashboard.", StringComparison.Ordinal)), table => Assert.Equal(0, aAfter[table]));

            await using var verification = fixture.CreateContext();
            Assert.Equal([$"{AdminNoticePolicy.BackupPrefix}destination:pf"], await verification.PanelNotifications.Where(x => x.TenantId == a.Tenant.Id).Select(x => x.ClientKey).ToListAsync());
            Assert.Equal(PanelJobTypes.FactoryReset, (await verification.IntegrationJobs.SingleAsync(x => x.TenantId == a.Tenant.Id)).JobType);
            Assert.Equal(100, (await verification.IntegrationJobs.SingleAsync(x => x.Id == jobId)).ProgressPercent);
            // SEC-002: the earlier trail stays; who asked for what and what the run removed, category by category, are added.
            var trail = await verification.AuditLogs.Where(x => x.TenantId == a.Tenant.Id).OrderBy(x => x.Id).ToListAsync();
            Assert.Equal(["PRODUCT_UPDATED", "PANEL_RESET_REQUESTED", "PANEL_FACTORY_RESET"], trail.Select(x => x.Action));
            Assert.Equal(string.Join(',', PanelFactoryResetInventory.Groups.Select(x => x.Key)), trail[1].Reason);
            Assert.Equal(jobId.ToString("D"), trail[1].CorrelationId);
            Assert.Contains(";by=INVOICES:", trail[2].Reason, StringComparison.Ordinal);
            Assert.Contains(",LOGS:", trail[2].Reason, StringComparison.Ordinal);
            // The test database holds many tenants: an unknown account's sign-in record is no one tenant's and stays.
            Assert.True(await verification.AuditLogs.AnyAsync(x => x.TenantId == null && x.CorrelationId == $"pf-anon-{a.Tenant.Id:N}"));
            // Right after the reset nothing is left to count: its own job, attempt, audit row and events, and the rebuilt
            // empty dashboard summary are not records to remove.
            await using (var countDb = fixture.CreateContext())
            {
                var after = (await NewPanelService(countDb).GetAsync(a.Tenant.Id, CancellationToken.None)).Value!;
                Assert.All(after.Groups, x => Assert.True(x.Count == 0, $"{x.Key}: {x.Count}"));
            }
            Assert.All(await verification.FileAssets.Where(x => x.TenantId == a.Tenant.Id).ToListAsync(), x => Assert.Equal(PanelFactoryResetService.FileDropStatus, x.Status));
            Assert.Equal("ACTIVE", (await verification.FileAssets.SingleAsync(x => x.Id == b.ManualPdf.Id)).Status);
            Assert.Equal(["appearance"], await verification.TenantSettings.Where(x => x.TenantId == a.Tenant.Id).Select(x => x.Key).ToListAsync());
            // The connections stay as they were, with their credentials; their waits went, the other tenant's stayed.
            Assert.Equal(3, await verification.PlatformConnections.CountAsync(x => x.TenantId == a.Tenant.Id && x.Status == "ACTIVE"));
            Assert.Equal(0, await verification.PlatformConnections.CountAsync(x => x.TenantId == a.Tenant.Id && x.Status == "DELETED"));
            Assert.Equal(0, await verification.PlatformCredentials.CountAsync(x => x.TenantId == a.Tenant.Id && x.RevokedAt != null));
            Assert.Equal(0, await BackoffsAsync(verification, a.Tenant.Id));
            Assert.Equal(2, await BackoffsAsync(verification, b.Tenant.Id));
        }
        finally
        {
            foreach (var seed in new[] { a, b })
            {
                await DeletePanelExtrasAsync(seed.Tenant.Id);
                await DeleteTenantAsync(seed.Tenant.Id);
            }
        }
    }

    [PostgreSqlFact]
    public async Task PanelCategoryReset_Products_TakesStockToo_DetachesTheOrderLines_AndKeepsTheOrders()
    {
        var a = NewSeed("pc-a");
        try
        {
            await SeedAsync(a);
            Guid jobId;
            await using (var db = fixture.CreateContext())
            {
                var service = NewPanelService(db);
                var unknown = await service.RequestAsync(a.Tenant.Id, Guid.CreateVersion7(), null, new PanelFactoryResetCommand("Verileri sil", ["NOPE"]), "corr", CancellationToken.None);
                Assert.Equal(422, unknown.Error!.Status);
                var view = await service.RequestAsync(a.Tenant.Id, Guid.CreateVersion7(), null, new PanelFactoryResetCommand(" verileri sil ", ["PRODUCTS"]), "corr", CancellationToken.None);
                Assert.True(view.Succeeded, view.Error?.Message);
                Assert.Equal(["STOCK", "PRODUCTS"], view.Value!.Job!.Categories);
                Assert.False(view.Value.Job.Full);
                jobId = view.Value.Job.JobId;
                await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, JobStatus.Leased));
            }
            var ordersBefore = await CountAsync("sales.orders", a.Tenant.Id);
            await using (var db = fixture.CreateContext())
            {
                var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
                var result = await NewPanelService(db).RunAsync(a.Tenant.Id, jobId, job.PayloadJson, CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }
            foreach (var table in new[] { "catalog.products", "catalog.product_variants", "catalog.marketplace_product_links", "inventory.inventory_items", "inventory.channel_offers", "inventory.stock_ledger_entries" })
                Assert.Equal(0, await CountAsync(table, a.Tenant.Id));
            Assert.Equal(ordersBefore, await CountAsync("sales.orders", a.Tenant.Id));
            Assert.True(await CountAsync("billing.invoices", a.Tenant.Id) > 0);
            await using var verification = fixture.CreateContext();
            Assert.All(await verification.OrderLines.Where(x => x.TenantId == a.Tenant.Id).ToListAsync(), line => Assert.Null(line.VariantId));
            var last = await verification.AuditLogs.OrderByDescending(x => x.Id).FirstAsync(x => x.TenantId == a.Tenant.Id);
            Assert.Equal("PANEL_DATA_RESET", last.Action);
            Assert.StartsWith("PRODUCTS,STOCK;removed=", last.Reason, StringComparison.Ordinal);
            Assert.Contains(";by=STOCK:", last.Reason, StringComparison.Ordinal);
        }
        finally
        {
            await DeletePanelExtrasAsync(a.Tenant.Id);
            await DeleteTenantAsync(a.Tenant.Id);
        }
    }

    // Owner, 1 Jan 2027: emptying other data leaves the invoice that waits to be sent waiting; emptying the job list itself ends the job, and the
    // invoice says it stopped before E-Faturam, so the owner can send it again.
    [PostgreSqlTheory]
    [InlineData("QUESTIONS", false, JobStatus.Pending)]
    [InlineData("NOTIFICATIONS", false, JobStatus.Pending)]
    [InlineData("JOBS", true, JobStatus.Pending)]
    [InlineData("JOBS", true, JobStatus.Blocked)]
    public async Task PanelCategoryReset_LeavesAWaitingInvoiceSubmission_OrMarksItsInvoice(string category, bool ends, JobStatus waits)
    {
        var a = NewSeed("pc-inv");
        try
        {
            await SeedAsync(a);
            var invoiceId = a.OtherInvoice.Id;
            Guid submitId, readId;
            await using (var db = fixture.CreateContext())
            {
                await db.Invoices.Where(x => x.Id == invoiceId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, InvoiceStatus.Submitting).SetProperty(x => x.LastErrorCode, (string?)null)
                    .SetProperty(x => x.ExternalReference, (string?)null).SetProperty(x => x.EttnUuid, (string?)null).SetProperty(x => x.InvoiceNumber, (string?)null));
                await db.InvoiceSubmissionAttempts.Where(x => x.InvoiceId == invoiceId).ExecuteDeleteAsync();
                var submit = Job(a.Tenant.Id, a.Other.Id, InvoicingJobTypes.InvoiceSubmit, waits);
                submit.PayloadJson = JsonSerializer.Serialize(new { invoiceId });
                var read = Job(a.Tenant.Id, a.Other.Id, MarketplaceJobTypes.OrderSync, JobStatus.Pending);
                db.IntegrationJobs.AddRange(submit, read);
                // What a waiting submission asks before it may take "not found" as never issued.
                db.OperationalIssues.Add(new OperationalIssue
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = a.Tenant.Id,
                    DedupeKey = InvoiceProviderIdentityPolicy.UuidMismatchIssueKey(a.Other.Id),
                    Code = InvoiceProviderIdentityPolicy.UuidNotHonouredCode,
                    Summary = "E-Faturam kendi numarasını tutuyor",
                    FirstSeenAt = DateTimeOffset.UtcNow,
                    LastSeenAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
                (submitId, readId) = (submit.Id, read.Id);
            }
            Guid jobId;
            await using (var db = fixture.CreateContext())
            {
                var asked = await NewPanelService(db).RequestAsync(a.Tenant.Id, Guid.CreateVersion7(), null, new PanelFactoryResetCommand("Verileri sil", [category]), "corr", CancellationToken.None);
                Assert.True(asked.Succeeded, asked.Error?.Message);
                jobId = asked.Value!.Job!.JobId;
            }
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(ends && waits == JobStatus.Pending ? JobStatus.Cancelled : waits, await db.IntegrationJobs.Where(x => x.Id == submitId).Select(x => x.Status).SingleAsync());
                Assert.Equal(JobStatus.Cancelled, await db.IntegrationJobs.Where(x => x.Id == readId).Select(x => x.Status).SingleAsync());
                await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, JobStatus.Leased));
                var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
                var result = await NewPanelService(db).RunAsync(a.Tenant.Id, jobId, job.PayloadJson, CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }
            await using var after = fixture.CreateContext();
            Assert.Equal(ends ? [] : [JobStatus.Pending], await after.IntegrationJobs.Where(x => x.Id == submitId).Select(x => x.Status).ToListAsync());
            Assert.True(await InvoiceBillingRules.ProviderKeepsOwnIdAsync(after, a.Tenant.Id, a.Other.Id, CancellationToken.None));
            var invoice = await after.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId);
            Assert.Equal((InvoiceStatus.Submitting, ends ? InvoiceSubmissionOutcomePolicy.WithdrawnCode : null), (invoice.Status, invoice.LastErrorCode));
        }
        finally
        {
            await DeletePanelExtrasAsync(a.Tenant.Id);
            await DeleteTenantAsync(a.Tenant.Id);
        }
    }

    // VERITABANI-DAGITIM-16: the connection keys restrict, so Eski Bağlantı Kayıtları removes a deleted connection's tariffs
    // and report files itself, even without Promotions; an open connection's stay. A deleted connection whose orders stay
    // (Siparişler not chosen) is kept, and the job note says so instead of a plain success.
    [PostgreSqlFact]
    public async Task LegacyConnections_WithoutPromotions_RemovesADeletedConnectionsTariffsAndFiles_AndNamesTheOnesKept()
    {
        var a = NewSeed("pl-a");
        var gone = Connection(a.Tenant.Id, "TRENDYOL", $"pl-gone-{Guid.NewGuid():N}"[..20]);
        gone.Status = "DELETED";
        CommissionTariff Tariff(Guid connectionId) => new() { Id = Guid.CreateVersion7(), TenantId = a.Tenant.Id, ConnectionId = connectionId, PlatformCode = "TRENDYOL", PeriodStart = fixture.Now.AddDays(-7), PeriodEnd = fixture.Now, PeriodText = "hafta", FileName = "tarife.xlsx", FileHash = Guid.NewGuid().ToString("N"), UploadedAt = fixture.Now };
        var goneTariff = Tariff(gone.Id);
        var openTariff = Tariff(a.Reset.Id);
        try
        {
            await SeedAsync(a);
            await using (var db = fixture.CreateContext())
            {
                db.PlatformConnections.Add(gone);
                db.CommissionTariffs.AddRange(goneTariff, openTariff);
                db.PromotionOfferFiles.Add(new PromotionOfferFile { Id = Guid.CreateVersion7(), TenantId = a.Tenant.Id, ConnectionId = gone.Id, PlatformCode = "TRENDYOL", Kind = PromotionOfferKinds.Plus, FileName = "plus.xlsx", FileHash = "h", UploadedAt = fixture.Now, RowsJson = "[]" });
                db.AdReportFiles.Add(new AdReportFile { Id = Guid.CreateVersion7(), TenantId = a.Tenant.Id, ConnectionId = gone.Id, PlatformCode = "TRENDYOL", FileName = "reklam.xlsx", FileHash = "h", ExportedAt = fixture.Now, UploadedAt = fixture.Now, CampaignsJson = "[]" });
                await db.SaveChangesAsync();
                // The other store was deleted too, but its orders stay: Siparişler is not chosen.
                await db.PlatformConnections.Where(x => x.Id == a.Other.Id).ExecuteUpdateAsync(x => x.SetProperty(c => c.Status, "DELETED"));
            }
            Guid jobId;
            await using (var db = fixture.CreateContext())
            {
                var view = await NewPanelService(db).RequestAsync(a.Tenant.Id, Guid.CreateVersion7(), null, new PanelFactoryResetCommand("verileri sil", [PanelFactoryResetInventory.LegacyConnections.Key]), "corr", CancellationToken.None);
                Assert.True(view.Succeeded, view.Error?.Message);
                Assert.DoesNotContain("PROMOTIONS", view.Value!.Job!.Categories);
                jobId = view.Value.Job.JobId;
                await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, JobStatus.Leased));
            }
            await using (var db = fixture.CreateContext())
            {
                var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
                var result = await NewPanelService(db).RunAsync(a.Tenant.Id, jobId, job.PayloadJson, CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
                Assert.Contains("1 silinmiş bağlantı, kayıtları başka veri türünde durduğu için kaldı", result.ErrorSummary, StringComparison.Ordinal);
            }
            await using var verification = fixture.CreateContext();
            Assert.False(await verification.PlatformConnections.AnyAsync(x => x.Id == gone.Id));
            Assert.False(await verification.CommissionTariffs.AnyAsync(x => x.ConnectionId == gone.Id));
            Assert.False(await verification.PromotionOfferFiles.AnyAsync(x => x.ConnectionId == gone.Id));
            Assert.False(await verification.AdReportFiles.AnyAsync(x => x.ConnectionId == gone.Id));
            Assert.True(await verification.CommissionTariffs.AnyAsync(x => x.Id == openTariff.Id));
            Assert.Equal("DELETED", (await verification.PlatformConnections.SingleAsync(x => x.Id == a.Other.Id)).Status);
        }
        finally
        {
            await using (var db = fixture.CreateContext())
                await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM catalog.commission_tariffs WHERE "TenantId" = {a.Tenant.Id}""");
            await DeleteTenantAsync(a.Tenant.Id);
        }
    }

    // Ürün etiketleri, review M2: Marka Listesi alone. A model code several models hold: the branded models go with their brands,
    // which used to take the products' tags with them (the links cascade). The reset merges those models into one, so the model
    // that is left holds the tags of all of them (PanelFactoryResetInventory copies them itself; since 16 Dec 2026 no card move
    // carries a tag). A model only one brand holds keeps its id and its tags; another tenant's tags are not touched.
    [PostgreSqlFact]
    public async Task TheBrandListReset_KeepsTheTagsOfTheModelsItMergesIntoOne()
    {
        var now = fixture.Now;
        Tenant NewTenant(string code) => new() { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var tenant = NewTenant("pb-tags");
        var other = NewTenant("pb-tags-other");
        var cards = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var tags = new Dictionary<string, Guid>(StringComparer.Ordinal);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                db.Tenants.AddRange(tenant, other);
                Guid Brand(Guid tenantId, string name)
                {
                    var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenantId, Name = name, NormalizedName = name.ToUpperInvariant(), IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 };
                    db.Brands.Add(brand);
                    return brand.Id;
                }
                void Card(Guid tenantId, string key, Guid? brandId, string modelCode)
                {
                    var card = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = key, BrandId = brandId, Status = ProductStatus.Active, CreatedAt = now.AddMinutes(cards.Count), UpdatedAt = now, Version = 1 };
                    db.Products.Add(card);
                    var sku = $"PB-{Guid.NewGuid():N}"[..24].ToUpperInvariant();
                    db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = card.Id, Sku = sku, SkuNormalized = sku, ModelCode = modelCode, OptionSignature = $"Renk: {key}", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 });
                    cards[key] = card.Id;
                }
                var (ravencia, lavian, foreign) = (Brand(tenant.Id, "Ravencia"), Brand(tenant.Id, "Lavian"), Brand(other.Id, "Ravencia"));
                Card(tenant.Id, "Siyah", ravencia, "MZ050");
                Card(tenant.Id, "Mavi", ravencia, "MZ050");
                Card(tenant.Id, "Bej", lavian, "MZ050");
                Card(tenant.Id, "Tek", ravencia, "MZ060");
                // MZ070: a model without a brand beside a branded one; the reset leaves the first and gives it the second's cards.
                Card(tenant.Id, "Markasız", null, "MZ070");
                Card(tenant.Id, "Markalı", lavian, "MZ070");
                Card(other.Id, "Yabancı", foreign, "MZ050");
                foreach (var (tenantId, name) in new[] { (tenant.Id, "Penye Bluz"), (tenant.Id, "Yazlık"), (tenant.Id, "Kışlık"), (tenant.Id, "Keten"), (tenant.Id, "40+"), (other.Id, "Penye Bluz") })
                {
                    var tag = new ProductTag { Id = Guid.CreateVersion7(), TenantId = tenantId, Name = name, NameKey = ProductTagNamePolicy.Key(name), CreatedAt = now, UpdatedAt = now };
                    db.Set<ProductTag>().Add(tag);
                    tags[$"{(tenantId == tenant.Id ? "" : "other:")}{name}"] = tag.Id;
                }
                await db.SaveChangesAsync();
                foreach (var id in new[] { tenant.Id, other.Id }) await ProductModelLinks.ReconcileTenantAsync(db, id, DateTimeOffset.UtcNow, CancellationToken.None);
                Assert.Equal(2, await db.ProductModels.CountAsync(x => x.TenantId == tenant.Id && x.ModelCodeKey == "MZ050"));
                Assert.Equal(2, await db.ProductModels.CountAsync(x => x.TenantId == tenant.Id && x.ModelCodeKey == "MZ070"));
                var service = new ProductTagService(db, TimeProvider.System);
                // Ravencia's MZ050 holds Penye Bluz, Lavian's MZ050 Yazlık, the one-brand MZ060 Kışlık.
                foreach (var (tenantId, card, tag) in new[] { (tenant.Id, "Siyah", "Penye Bluz"), (tenant.Id, "Bej", "Yazlık"), (tenant.Id, "Tek", "Kışlık"), (tenant.Id, "Markasız", "Keten"), (tenant.Id, "Markalı", "40+"), (tenant.Id, "Markalı", "Yazlık"), (other.Id, "Yabancı", "other:Penye Bluz") })
                    Assert.True((await service.AssignAsync(tenantId, new([cards[card]], [tags[tag]], []), CancellationToken.None)).Succeeded);
            }
            Guid oneBrandModel, brandlessModel;
            await using (var db = fixture.CreateContext())
            {
                oneBrandModel = (await db.Products.AsNoTracking().SingleAsync(x => x.Id == cards["Tek"])).FamilyId!.Value;
                brandlessModel = (await db.Products.AsNoTracking().SingleAsync(x => x.Id == cards["Markasız"])).FamilyId!.Value;
            }

            await using (var db = fixture.CreateContext())
            {
                var payload = JsonSerializer.Serialize(new { KeepSessionId = (Guid?)null, ActorUserId = Guid.Empty, Categories = new[] { PanelFactoryResetInventory.Brands.Key } });
                var result = await NewPanelService(db).RunAsync(tenant.Id, Guid.CreateVersion7(), payload, CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await using var verification = fixture.CreateContext();
            Assert.False(await verification.Brands.AnyAsync(x => x.TenantId == tenant.Id));
            var model = await verification.ProductModels.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ModelCodeKey == "MZ050");
            Assert.Null(model.BrandId);
            var families = await verification.Products.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id, x => x.FamilyId);
            Assert.All(new[] { "Siyah", "Mavi", "Bej" }, key => Assert.Equal(model.Id, families[cards[key]]));
            Assert.Equal(oneBrandModel, families[cards["Tek"]]);
            Assert.All(new[] { "Markasız", "Markalı" }, key => Assert.Equal(brandlessModel, families[cards[key]]));
            var links = (await verification.Set<ProductModelTag>().AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync()).Select(x => (x.ModelId, x.TagId)).ToHashSet();
            Assert.Equal(new HashSet<(Guid, Guid)> { (model.Id, tags["Penye Bluz"]), (model.Id, tags["Yazlık"]), (oneBrandModel, tags["Kışlık"]),
                (brandlessModel, tags["Keten"]), (brandlessModel, tags["40+"]), (brandlessModel, tags["Yazlık"]) }, links);
            Assert.Equal(5, await verification.Set<ProductTag>().CountAsync(x => x.TenantId == tenant.Id));
            // The other tenant keeps its brand, its model and its tag.
            Assert.True(await verification.Brands.AnyAsync(x => x.TenantId == other.Id));
            var otherLink = await verification.Set<ProductModelTag>().AsNoTracking().SingleAsync(x => x.TenantId == other.Id);
            Assert.Equal((tags["other:Penye Bluz"], (await verification.Products.AsNoTracking().SingleAsync(x => x.Id == cards["Yabancı"])).FamilyId), (otherLink.TagId, (Guid?)otherLink.ModelId));
        }
        finally
        {
            foreach (var id in new[] { tenant.Id, other.Id })
            {
                // The cards first: a brand takes its models along, and a model with a card cannot go.
                await using (var db = fixture.CreateContext())
                    await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM catalog.product_variants WHERE "TenantId" = {id}; DELETE FROM catalog.products WHERE "TenantId" = {id};""");
                await DeletePanelExtrasAsync(id);
                await DeleteTenantAsync(id);
            }
        }
    }

    private async Task<long> CountAsync(string table, Guid tenantId) => (await TenantCountsAsync([table], tenantId))[table];

    private PanelFactoryResetService NewPanelService(AppDbContext db) => new(db, fixture.TimeProvider, new NoDashboard(), NullLogger<PanelFactoryResetService>.Instance);

    private static Task<int> BackoffsAsync(AppDbContext db, Guid tenantId) => db.Database.SqlQuery<int>($"""
        SELECT count(*)::int AS "Value" FROM integration.connection_backoffs b JOIN integration.platform_connections c ON c."Id" = b."ConnectionId" WHERE c."TenantId" = {tenantId}
        """).SingleAsync();

    // The logs, lists and settings the full-reset seed does not reach.
    private async Task SeedPanelExtrasAsync(Guid tenantId, Guid productId, Guid connectionId)
    {
        await using var db = fixture.CreateContext();
        db.Categories.Add(new Category { Id = Guid.CreateVersion7(), TenantId = tenantId, Name = "Elbise", NormalizedName = "elbise", Path = "Elbise", CreatedAt = fixture.Now, UpdatedAt = fixture.Now });
        db.ProductOptions.Add(new ProductOption { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = productId, Label = "Beden", NormalizedKey = "beden" });
        db.MarketplaceQuestionTemplates.Add(new MarketplaceQuestionTemplate { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = "Kargo", Text = "Siparişiniz yarın kargoda.", CreatedAt = fixture.Now, UpdatedAt = fixture.Now });
        db.ConnectionAttributeDefaults.Add(new ConnectionAttributeDefault { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ExternalAttributeId = "1192", AttributeName = "Menşei", CustomValue = "TR", UpdatedAt = fixture.Now });
        var deletedConnection = Connection(tenantId, "TRENDYOL", $"pf-deleted-{Guid.NewGuid():N}"[..20]);
        deletedConnection.Status = "DELETED";
        // Its store directory row goes with it (the foreign key restricts).
        db.StoreClaims.Add(new() { TenantId = tenantId, ConnectionId = deletedConnection.Id, Kind = "KEY", PlatformCode = deletedConnection.PlatformCode, Fingerprint = new string('a', 64), ClaimedAt = fixture.Now });
        db.PlatformConnections.Add(deletedConnection);
        // So do its cost figures; those of the store that stays are a setting and stay.
        db.StoreCostFigures.AddRange(new[] { connectionId, deletedConnection.Id }.Select(store => new StoreCostFigures { TenantId = tenantId, ConnectionId = store, Cargo = 80m, UpdatedAt = fixture.Now }));
        db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = deletedConnection.Id, ResourceType = "ORDERS", IntervalSeconds = 180, Enabled = false });
        db.PlatformCredentials.Add(new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, CredentialType = "BASIC", ProtectedPayload = "old", MaskedHint = "***0", CreatedAt = fixture.Now.AddDays(-3), RevokedAt = fixture.Now.AddDays(-1), Version = 1 });
        db.Brands.Add(new Brand { Id = Guid.CreateVersion7(), TenantId = tenantId, Name = "Ravencia", NormalizedName = "ravencia", CreatedAt = fixture.Now, UpdatedAt = fixture.Now });
        db.AuditLogs.Add(new AuditLog { TenantId = tenantId, Action = "PRODUCT_UPDATED", TargetType = "Product", TargetId = "x", Reason = "test", CorrelationId = "corr", CreatedAt = fixture.Now });
        // A failed sign-in of an unknown account: no tenant, no user.
        db.AuditLogs.Add(new AuditLog { TenantId = null, Action = "AUTH_LOGIN_FAILED", TargetType = "User", Reason = "unknown-account; ip=pf-test", CorrelationId = $"pf-anon-{tenantId:N}", CreatedAt = fixture.Now });
        db.AiUsageLogs.Add(new AiUsageLog { Id = Guid.CreateVersion7(), TenantId = tenantId, Feature = "TEST", Model = "test", Status = "OK", CreatedAt = fixture.Now });
        db.ApiIdempotencyRecords.Add(new ApiIdempotencyRecord { Id = Guid.CreateVersion7(), TenantId = tenantId, RouteTemplate = "/api/v1/test", IdempotencyKey = $"pf-{Guid.NewGuid():N}", RequestHash = "hash", State = "COMPLETED", CreatedAt = fixture.Now, ExpiresAt = fixture.Now.AddDays(1) });
        db.IntegrationOutboxEvents.Add(new IntegrationOutboxEvent { Id = Guid.CreateVersion7(), TenantId = tenantId, ResourceType = "orders", OperationType = "update", AggregateType = "Order", AggregateId = Guid.CreateVersion7(), PayloadJson = JsonSerializer.Serialize(new { }), CreatedAt = fixture.Now, NextAttemptAt = fixture.Now });
        db.DashboardSnapshots.Add(new DashboardSnapshot { TenantId = tenantId, UpdatedAt = fixture.Now });
        db.TenantSettings.AddRange(
            new TenantSetting { TenantId = tenantId, Key = "appearance", ValueJson = "{}", UpdatedAt = fixture.Now, Version = 1 },
            new TenantSetting { TenantId = tenantId, Key = "invoice-workspace-hidden-packages", ValueJson = "[]", UpdatedAt = fixture.Now, Version = 1 });
        // Ürün etiketleri: the tag name stays (Keep), its link to the product's model goes with the products (Delete).
        var tag = new ProductTag { Id = Guid.CreateVersion7(), TenantId = tenantId, Name = "Penye Bluz", NameKey = ProductTagNamePolicy.Key("Penye Bluz"), CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        db.Set<ProductTag>().Add(tag);
        await db.SaveChangesAsync();
        // The bell: a notice of the Admin Paneli (kept) beside an ordinary one (goes), each with a mark, a push claim and a push to a phone.
        var user = PushTestData.NewUser();
        db.Users.Add(user);
        var owner = user.Id;
        var phone = new PushDevice { Id = Guid.CreateVersion7(), TenantId = tenantId, UserId = owner, DeviceToken = $"{Guid.NewGuid():N}{Guid.NewGuid():N}", Environment = PushEnvironments.Sandbox, CreatedAt = fixture.Now, LastSeenAt = fixture.Now };
        db.PushDevices.Add(phone);
        foreach (var key in new[] { $"{AdminNoticePolicy.BackupPrefix}destination:pf", "n-pf" })
        {
            var notice = new PanelNotification { Id = Guid.CreateVersion7(), TenantId = tenantId, ClientKey = key, Severity = PanelNotificationSeverities.Info, Category = "ACCOUNT", Title = "Test", Message = "Test", CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
            db.PanelNotifications.Add(notice);
            db.PanelNotificationUserStates.Add(new PanelNotificationUserState { TenantId = tenantId, NotificationId = notice.Id, UserId = owner, ReadAt = fixture.Now });
            db.Set<PushClaim>().Add(new PushClaim { TenantId = tenantId, NotificationId = notice.Id, ClaimedAt = fixture.Now });
            db.Set<PushDelivery>().Add(new PushDelivery { Id = Guid.CreateVersion7(), TenantId = tenantId, NotificationId = notice.Id, DeviceId = phone.Id, Kind = "test", Body = "Test", Href = "/", State = PushDeliveryStates.Sent, NextAttemptAt = fixture.Now, CreatedAt = fixture.Now });
        }
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""INSERT INTO catalog.product_model_tags ("TenantId", "ModelId", "TagId", "CreatedAt") SELECT p."TenantId", p."FamilyId", {tag.Id}, {fixture.Now} FROM catalog.products p WHERE p."Id" = {productId}""");
    }

    private async Task DeletePanelExtrasAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            DELETE FROM ops.panel_notifications WHERE "TenantId"={{tenantId}};
            DELETE FROM iam.users WHERE "Id" IN (SELECT "UserId" FROM ops.push_devices WHERE "TenantId"={{tenantId}});
            DELETE FROM dashboard.snapshot WHERE "TenantId"={{tenantId}};
            DELETE FROM catalog.categories WHERE "TenantId"={{tenantId}};
            DELETE FROM catalog.brands WHERE "TenantId"={{tenantId}};
            DELETE FROM sales.marketplace_question_templates WHERE "TenantId"={{tenantId}};
            DELETE FROM catalog.connection_attribute_defaults WHERE "TenantId"={{tenantId}};
            DELETE FROM ops.ai_usage_logs WHERE "TenantId"={{tenantId}};
            DELETE FROM ops.audit_logs WHERE "TenantId" IS NULL AND "CorrelationId" = {{$"pf-anon-{tenantId:N}"}};
            DELETE FROM ops.api_idempotency_records WHERE "TenantId"={{tenantId}};
            DELETE FROM iam.tenant_settings WHERE "TenantId"={{tenantId}};
            """);
    }

    private async Task<List<string>> TenantTablesAsync()
    {
        await using var db = fixture.CreateContext();
        return await db.Database.SqlQuery<string>($"""
            SELECT t.table_schema || '.' || t.table_name AS "Value" FROM information_schema.tables t
            WHERE t.table_type = 'BASE TABLE' AND t.table_schema = ANY({PanelFactoryResetInventory.Schemas})
              AND EXISTS (SELECT 1 FROM information_schema.columns c WHERE c.table_schema = t.table_schema AND c.table_name = t.table_name AND c.column_name = 'TenantId')
            ORDER BY 1
            """).ToListAsync();
    }

    private async Task<Dictionary<string, long>> TenantCountsAsync(IEnumerable<string> tables, Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await connection.OpenAsync();
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            var quoted = string.Join('.', table.Split('.').Select(part => $"\"{part}\""));
            await using var command = new NpgsqlCommand($"""SELECT count(*) FROM {quoted} WHERE "TenantId"=@tenant""", connection);
            command.Parameters.AddWithValue("tenant", tenantId);
            counts[table] = (long)(await command.ExecuteScalarAsync())!;
        }
        return counts;
    }
}
