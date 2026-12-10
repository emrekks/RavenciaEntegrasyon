using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Live 30 Nov 2026: Shopify send log rows stayed "Gönderildi · Yanıt Bekleniyor" after their job succeeded, because the
// operation id Shopify answers a send with carries the whole result and was cut off at 256 characters in the rows while the
// poll asked for the full id. The poll now finds its rows by the same key the submit wrote, row by row and request by
// request, and the repair settles the rows an earlier run left open from what the job stored, writing nothing else.
[Collection("postgres-integration")]
public sealed class PriceStockSendLogShopifyPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.PriceStockSendLogs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.JobAttempts.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    private static string AnswerId(IEnumerable<PriceInventoryPushLine> lines, Func<PriceInventoryPushLine, bool>? succeeded = null) => ShopifyHttpClient.EncodeCompletedOperation(
        lines.Select(line => new RemoteOperationLine(line.Barcode, succeeded?.Invoke(line) ?? true, "gid://shopify/ProductVariant/4800000000" + line.Barcode[^2..], succeeded?.Invoke(line) == false ? "SHOPIFY_INVENTORY_REJECTED" : null, false, succeeded?.Invoke(line) == false ? "stok reddedildi" : "COMPLETED")).ToList());

    [PostgreSqlFact]
    public async Task A_polled_shopify_request_settles_its_rows_although_its_id_is_longer_than_the_column()
    {
        var seed = await Seed(3);
        var id = AnswerId(seed.Lines);
        Assert.True(id.Length > 256);
        var job = await AddJob(seed, JobStatus.Leased);
        await Submit(seed, job, seed.Lines, id);

        var result = await Poll(seed, job, seed.Lines, id);

        Assert.True(result.Succeeded, result.ErrorSummary);
        await using var check = fixture.CreateContext();
        var rows = await Rows(check, seed, job.Id);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal(PriceStockSendResults.Applied, row.Result);
            Assert.NotNull(row.CompletedAt);
        });
    }

    [PostgreSqlFact]
    public async Task The_rows_of_a_shopify_request_get_that_lines_answer_each()
    {
        var seed = await Seed(2);
        var id = AnswerId(seed.Lines, line => line.OfferId == seed.Lines[0].OfferId);
        var job = await AddJob(seed, JobStatus.Leased);
        await Submit(seed, job, seed.Lines, id);

        await Poll(seed, job, seed.Lines, id);

        await using var check = fixture.CreateContext();
        var rows = await Rows(check, seed, job.Id);
        Assert.Equal(PriceStockSendResults.Applied, rows.Single(x => x.OfferId == seed.Lines[0].OfferId).Result);
        Assert.Equal((PriceStockSendResults.Rejected, "SHOPIFY_INVENTORY_REJECTED"), rows.Where(x => x.OfferId == seed.Lines[1].OfferId).Select(x => (x.Result, x.ErrorCode)).Single());
    }

    // Two jobs send the same variants seconds apart, and one job can send twice: ids that share their first 256 characters
    // are still two requests; a poll settles the rows of its own job and its own request only.
    [PostgreSqlFact]
    public async Task Two_requests_for_the_same_variants_settle_only_their_own_rows()
    {
        var seed = await Seed(2);
        var shared = new string('A', 300);
        var firstId = $"shopify-completed:{shared}1";
        var secondId = $"shopify-completed:{shared}2";
        var first = await AddJob(seed, JobStatus.Leased);
        var second = await AddJob(seed, JobStatus.Leased);
        await Submit(seed, first, seed.Lines, firstId);
        await Submit(seed, second, seed.Lines, secondId);
        // The same job sent again (an unclear answer is sent again): its earlier request's rows stay as they are.
        await Submit(seed, second, seed.Lines, $"shopify-completed:{shared}3");

        await Poll(seed, second, seed.Lines, secondId, Rejected(seed.Lines));

        await using var check = fixture.CreateContext();
        Assert.All(await Rows(check, seed, first.Id), row => Assert.Equal(PriceStockSendResults.Submitted, row.Result));
        var secondRows = await Rows(check, seed, second.Id);
        Assert.Equal(4, secondRows.Count);
        var own = secondRows.Where(x => x.ExternalRequestId == PriceStockSendLogPolicy.RequestKey(secondId)).ToList();
        var resent = secondRows.Where(x => x.ExternalRequestId == PriceStockSendLogPolicy.RequestKey($"shopify-completed:{shared}3")).ToList();
        Assert.Equal((2, 2), (own.Count, resent.Count));
        Assert.All(own, row => Assert.Equal(PriceStockSendResults.Rejected, row.Result));
        Assert.All(resent, row => Assert.Equal(PriceStockSendResults.Submitted, row.Result));
    }

    // Live 30 Nov 2026: the rows were written with the id cut off at 256 characters (the old key) by a job that has since
    // succeeded. The repair recognises them by that key and closes each from the job's stored answer, a Shopify id by its
    // lines, a long Pazarama split id by the offer's marks. Without the legacy key matching, every row stays open.
    [PostgreSqlFact]
    public async Task Rows_written_with_the_old_truncated_key_of_a_succeeded_job_are_closed_by_the_repair()
    {
        var seed = await Seed(3);
        var shopifyId = AnswerId(seed.Lines, line => line.OfferId != seed.Lines[2].OfferId);
        Assert.True(shopifyId.Length > 256);
        var shopifyJob = await AddJob(seed, JobStatus.Succeeded, shopifyId, seed.Lines);
        var split = await Seed(2, "PAZARAMA");
        var splitId = "pazarama-split:" + string.Join(",", Enumerable.Range(1, 24).Select(index => Guid.NewGuid().ToString("N")));
        Assert.True(splitId.Length > 256);
        var splitJob = await AddJob(split, JobStatus.Succeeded, splitId, split.Lines);
        var submitted = JsonSerializer.Deserialize<PriceInventoryJobPayload>(splitJob.PayloadJson)!.SubmittedAt!.Value;
        await using (var db = fixture.CreateContext())
        {
            // What this send's poll recorded on the offers: the values the lines carried, at the job's SubmittedAt.
            await db.ChannelOffers.Where(x => x.TenantId == split.Tenant.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.LastSentQuantity, 5m).SetProperty(x => x.LastSentSalePrice, 120m).SetProperty(x => x.LastSentListPrice, 150m).SetProperty(x => x.LastSentAt, submitted));
            var old = DateTimeOffset.UtcNow.AddDays(-2);
            foreach (var (s, job, id) in new[] { (seed, shopifyJob, shopifyId), (split, splitJob, splitId) })
                foreach (var line in s.Lines)
                {
                    var row = PriceStockSendLogPolicy.Row(s.Tenant.Id, s.Connection.Id, s.Connection.PlatformCode, job.Id, line, null, PriceStockSendTriggers.Automatic, id, old);
                    Assert.NotEqual(PriceStockSendLogPolicy.RequestKey(id), PriceStockSendLogPolicy.LegacyRequestKey(id));
                    row.ExternalRequestId = PriceStockSendLogPolicy.LegacyRequestKey(id);
                    db.PriceStockSendLogs.Add(row);
                }
            await db.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
            await new JobRetentionService(db, fixture.TimeProvider).SettleUnfinishedPriceStockSendLogsAsync(5, CancellationToken.None);

        await using var check = fixture.CreateContext();
        var shopifyRows = await Rows(check, seed, shopifyJob.Id);
        Assert.Equal(PriceStockSendResults.Applied, shopifyRows.Single(x => x.OfferId == seed.Lines[0].OfferId).Result);
        Assert.Equal(PriceStockSendResults.Applied, shopifyRows.Single(x => x.OfferId == seed.Lines[1].OfferId).Result);
        Assert.Equal(PriceStockSendResults.Rejected, shopifyRows.Single(x => x.OfferId == seed.Lines[2].OfferId).Result);
        Assert.All(await Rows(check, split, splitJob.Id), row => Assert.Equal(PriceStockSendResults.Applied, row.Result));
    }

    // A poll job the repair marked UNKNOWN (no answer stored) and the owner retries by hand: the real answer replaces the
    // placeholder instead of the rows staying UNKNOWN while the offers are recorded.
    [PostgreSqlFact]
    public async Task A_manual_retry_replaces_the_repairs_placeholder_with_the_real_answer()
    {
        var seed = await Seed(2);
        var id = "opaque-" + new string('x', 300);
        var job = await AddJob(seed, JobStatus.ManualReview, id, seed.Lines);
        await Submit(seed, job, seed.Lines, id, DateTimeOffset.UtcNow.AddDays(-2));
        await using (var db = fixture.CreateContext())
            await new JobRetentionService(db, fixture.TimeProvider).SettleUnfinishedPriceStockSendLogsAsync(5, CancellationToken.None);
        await using (var check = fixture.CreateContext())
            Assert.All(await Rows(check, seed, job.Id), row => Assert.Equal((PriceStockSendResults.Unknown, PriceStockSendResults.UnrecordedCode), (row.Result, row.ErrorCode)));

        var result = await Poll(seed, job, seed.Lines, id, seed.Lines.Select((line, index) => new RemoteOperationLine(line.Barcode, index == 0, null, index == 0 ? null : "SHOPIFY_INVENTORY_REJECTED", false, index == 0 ? "COMPLETED" : "stok reddedildi")).ToList());

        Assert.NotNull(result);
        await using var after = fixture.CreateContext();
        var rows = await Rows(after, seed, job.Id);
        var applied = rows.Single(x => x.OfferId == seed.Lines[0].OfferId);
        Assert.Equal((PriceStockSendResults.Applied, (string?)null, (string?)null), (applied.Result, applied.ErrorCode, applied.ErrorMessage));
        Assert.Equal((PriceStockSendResults.Rejected, "SHOPIFY_INVENTORY_REJECTED"), (rows.Single(x => x.OfferId == seed.Lines[1].OfferId).Result, rows.Single(x => x.OfferId == seed.Lines[1].OfferId).ErrorCode));
    }

    [PostgreSqlFact]
    public async Task The_repair_settles_what_the_job_stored_leaves_the_rest_and_writes_nothing_else()
    {
        var seed = await Seed(3);
        var provableId = AnswerId(seed.Lines);
        var provable = await AddJob(seed, JobStatus.Succeeded, provableId, seed.Lines);
        var unprovable = await AddJob(seed, JobStatus.ManualReview, "opaque-batch-id", seed.Lines);
        var running = await AddJob(seed, JobStatus.RetryScheduled, AnswerId(seed.Lines), seed.Lines);
        var old = DateTimeOffset.UtcNow.AddDays(-2);
        await Submit(seed, provable, seed.Lines, provableId, old);
        await Submit(seed, unprovable, seed.Lines, "opaque-batch-id", old);
        await Submit(seed, running, seed.Lines, AnswerId(seed.Lines), old);
        // A row an earlier poll already settled keeps its outcome.
        await using (var db = fixture.CreateContext())
        {
            db.PriceStockSendLogs.Add(PriceStockSendLogPolicy.Row(seed.Tenant.Id, seed.Connection.Id, "SHOPIFY", provable.Id, seed.Lines[0], null, PriceStockSendTriggers.Automatic, "settled-before", old, PriceStockSendResults.Rejected, "X", "kept"));
            await db.SaveChangesAsync();
        }
        var before = await Snapshot(seed);

        IReadOnlyDictionary<string, int> settled;
        await using (var db = fixture.CreateContext())
            settled = await new JobRetentionService(db, fixture.TimeProvider).SettleUnfinishedPriceStockSendLogsAsync(5, CancellationToken.None);
        IReadOnlyDictionary<string, int> again;
        await using (var db = fixture.CreateContext())
            again = await new JobRetentionService(db, fixture.TimeProvider).SettleUnfinishedPriceStockSendLogsAsync(5, CancellationToken.None);

        Assert.True(settled.GetValueOrDefault(PriceStockSendResults.Applied) >= 3);
        Assert.True(settled.GetValueOrDefault(PriceStockSendResults.Unknown) >= 3);
        await using var check = fixture.CreateContext();
        var provableRows = (await Rows(check, seed, provable.Id)).Where(x => x.ExternalRequestId == PriceStockSendLogPolicy.RequestKey(provableId)).ToList();
        Assert.Equal(3, provableRows.Count);
        Assert.All(provableRows, row => Assert.Equal((PriceStockSendResults.Applied, true), (row.Result, row.CompletedAt is not null)));
        var unknownRows = await Rows(check, seed, unprovable.Id);
        Assert.All(unknownRows, row =>
        {
            Assert.Equal(PriceStockSendResults.Unknown, row.Result);
            Assert.Contains("Sonuç kaydı tamamlanamadı", row.ErrorMessage);
        });
        Assert.All(await Rows(check, seed, running.Id), row => Assert.Equal(PriceStockSendResults.Submitted, row.Result));
        var kept = (await Rows(check, seed, provable.Id)).Single(x => x.ExternalRequestId == "settled-before");
        Assert.Equal((PriceStockSendResults.Rejected, "X", "kept"), (kept.Result, kept.ErrorCode, kept.ErrorMessage));
        // Nothing but the log rows changed: offers, jobs and the effect and outbox records are as they were.
        Assert.Equal(before, await Snapshot(seed));
        // Run again: nothing is left to settle for these rows (idempotent).
        Assert.Equal(0, again.GetValueOrDefault(PriceStockSendResults.Applied));
    }

    private sealed record Seeded(Tenant Tenant, PlatformConnection Connection, IReadOnlyList<PriceInventoryPushLine> Lines);

    private async Task<Seeded> Seed(int count, string platform = "SHOPIFY")
    {
        var now = DateTimeOffset.UtcNow;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"shopify-log-{Guid.NewGuid():N}", DisplayName = "shopify-log", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        CreatedTenants.Add(tenant.Id);
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = "Shopify",
            ExternalStoreId = $"shop-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "2026-10",
            SettingsJson = "{\"ExternalWritesEnabled\":true}"
        };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        var lines = new List<PriceInventoryPushLine>();
        for (var index = 1; index <= count; index++)
        {
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Ürün {index} {tag}", Description = "Gönderim geçmişi", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
            var barcode = $"SHOPIFY-{tag}-BLACK-{index:00}";
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = barcode, SkuNormalized = barcode, Barcode = barcode, BarcodeNormalized = barcode, OptionSignature = barcode, CreatedAt = now, UpdatedAt = now };
            var inventory = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 5m, Available = 5m };
            var offer = new ChannelOffer
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = connection.Id,
                VariantId = variant.Id,
                ListPrice = 150m,
                SalePrice = 120m,
                Currency = "TRY",
                VatRate = 20m,
                VatInclusion = "INCLUDED",
                RoundingMode = "HALF_EVEN",
                Status = "ACTIVE",
                LastSentCode = barcode,
                LastSentQuantity = 6m,
                LastSentSalePrice = 130m,
                LastSentListPrice = 150m
            };
            db.Products.Add(product); db.ProductVariants.Add(variant); db.InventoryItems.Add(inventory); db.ChannelOffers.Add(offer);
            lines.Add(new(variant.Id, offer.Id, barcode, 5m, 150m, 120m, "TRY", inventory.ProjectionVersion, offer.PriceVersion, $"hash-{index}", barcode));
        }
        await db.SaveChangesAsync();
        return new(tenant, connection, lines);
    }

    private async Task<IntegrationJob> AddJob(Seeded seed, JobStatus status, string? operationId = null, IReadOnlyList<PriceInventoryPushLine>? lines = null)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7();
        var payload = new PriceInventoryJobPayload(id, seed.Connection.Id, operationId is null ? "SUBMIT" : "POLL", "hash", "{}", lines ?? seed.Lines, operationId, operationId is null ? null : now.AddDays(-2), Trigger: PriceStockSendTriggers.Automatic, Automatic: true);
        var job = new IntegrationJob
        {
            Id = id,
            TenantId = seed.Tenant.Id,
            ConnectionId = seed.Connection.Id,
            JobType = MarketplaceJobTypes.PriceInventorySync,
            PayloadJson = JsonSerializer.Serialize(payload),
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = $"pi:{id:N}",
            EffectIdempotencyKey = $"pi:{id:N}",
            Status = status,
            AvailableAt = now,
            CorrelationId = "shopify-log",
            CreatedAt = now.AddDays(-2),
            CompletedAt = status is JobStatus.Succeeded or JobStatus.ManualReview ? now.AddDays(-2).AddMinutes(1) : null,
            Version = 1
        }.Stamped();
        await using var db = fixture.CreateContext();
        db.IntegrationJobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    private async Task Submit(Seeded seed, IntegrationJob job, IReadOnlyList<PriceInventoryPushLine> lines, string id, DateTimeOffset? at = null)
    {
        var payload = new PriceInventoryJobPayload(job.Id, seed.Connection.Id, "POLL", "hash", "{}", lines, id, DateTimeOffset.UtcNow.AddMinutes(-1), Trigger: PriceStockSendTriggers.Automatic, Automatic: true);
        await using var db = fixture.CreateContext();
        await PriceStockSendLogRecorder.AddAsync(db, seed.Tenant.Id, seed.Connection.Id, "SHOPIFY", job, payload, id, at ?? DateTimeOffset.UtcNow, PriceStockSendResults.Submitted, null, null, CancellationToken.None);
        await db.SaveChangesAsync();
    }

    private static IReadOnlyList<RemoteOperationLine> Rejected(IReadOnlyList<PriceInventoryPushLine> lines) =>
        lines.Select(line => new RemoteOperationLine(line.Barcode, false, null, "SHOPIFY_INVENTORY_REJECTED", false, "stok reddedildi")).ToList();

    // The poll of a Shopify send: the marketplace's answer is the one the operation id carries (nothing is called).
    private async Task<JobExecutionResult> Poll(Seeded seed, IntegrationJob job, IReadOnlyList<PriceInventoryPushLine> lines, string id, IReadOnlyList<RemoteOperationLine>? answer = null)
    {
        var payload = new PriceInventoryJobPayload(job.Id, seed.Connection.Id, "POLL", "hash", "{}", lines, id, DateTimeOffset.UtcNow.AddMinutes(-1), Trigger: PriceStockSendTriggers.Automatic, Automatic: true);
        var decoded = answer ?? ShopifyHttpClient.DecodeCompletedLines(id) ?? [];
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, null!, new OperationPort(new RemoteOperationStatus(id, "COMPLETED", decoded)), null!, null!, null!, null!, null!, null!, null!,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), fixture.TimeProvider);
        return await processor.ProcessAsync(seed.Tenant.Id, seed.Connection.Id, MarketplaceJobTypes.PriceInventorySync, JsonSerializer.Serialize(payload), "shopify-log", CancellationToken.None, job.Id);
    }

    private static Task<List<PriceStockSendLog>> Rows(AppDbContext db, Seeded seed, Guid jobId) =>
        db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id && x.JobId == jobId).ToListAsync();

    // Everything the repair must leave alone, as text.
    private async Task<string> Snapshot(Seeded seed)
    {
        await using var db = fixture.CreateContext();
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id).OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.Version, x.LastSentCode, x.LastSentQuantity, x.LastSentSalePrice, x.LastSentListPrice, x.LastSentAt, x.LastPriceHash, x.LastStockProjectionVersion }).ToListAsync();
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id).OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.Status, x.Version, x.PayloadJson, x.CompletedAt, x.AttemptCount, x.LastErrorCode }).ToListAsync();
        var effects = await db.ExternalEffectRecords.AsNoTracking().CountAsync(x => x.TenantId == seed.Tenant.Id);
        var outbox = await db.IntegrationOutboxEvents.AsNoTracking().CountAsync(x => x.TenantId == seed.Tenant.Id);
        return JsonSerializer.Serialize(new { offers, jobs, effects, outbox });
    }

    private sealed class OperationPort(RemoteOperationStatus operation) : IProductPort
    {
        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteOperationStatus>.Success(operation));

        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
