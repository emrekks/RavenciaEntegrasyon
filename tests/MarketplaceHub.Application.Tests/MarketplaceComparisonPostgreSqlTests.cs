using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Pazaryeri Karşılaştırması, slice 1 (stock on Trendyol), against the real schema with a scripted marketplace (no
// marketplace is called): the owner's start, the background read and its stored result, and that nothing is written that
// a marketplace or the panel's stock would see.
[Collection("postgres-integration")]
public sealed partial class MarketplaceComparisonPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.MarketplaceComparisonRows.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.MarketplaceComparisonSamePages.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.MarketplaceComparisonRuns.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.FullStockReconcileRuns.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.JobAttempts.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    [PostgreSqlFact]
    public async Task A_started_comparison_reads_the_stock_and_stores_same_different_unreadable_unmatched_and_missing()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        var started = await StartAsync(seed, clock);
        var runId = Assert.Single(started.Runs).Id;
        Assert.Equal(MarketplaceComparisonStatuses.Pending, started.Runs[0].Status);

        var result = await RunJob(seed, runId, new ScriptedProductPort { Catalog = seed.Catalog() }, clock);
        Assert.True(result.Succeeded, result.ErrorSummary);
        Assert.Equal("MARKETPLACE_COMPARISON_COMPLETED", result.ErrorCode);

        await using var db = fixture.CreateContext();
        var comparison = await db.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        Assert.Equal((MarketplaceComparisonStatuses.Completed, 1, 2, 1, 1, (int?)1, 5), (comparison.Status, comparison.Same, comparison.Different, comparison.Unreadable, comparison.Unmatched, comparison.Missing, comparison.ListingsRead));
        var rows = await db.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId).ToListAsync();
        var higher = rows.Single(x => x.VariantId == seed.Higher.Id);
        Assert.Equal((MarketplaceComparisonOutcomes.Different, MarketplaceComparisonDirections.MarketplaceHigher, "0", "2", 2m), (higher.Outcome, higher.Direction, higher.PanelValue, higher.MarketplaceValue, higher.Difference));
        // Panel 5 less safety stock 1: the panel would send 4, Trendyol holds 4.
        Assert.Equal(MarketplaceComparisonOutcomes.Same, rows.Single(x => x.VariantId == seed.Safety.Id).Outcome);
        Assert.Equal((MarketplaceComparisonOutcomes.Different, -7m), (rows.Single(x => x.VariantId == seed.Lower.Id).Outcome, rows.Single(x => x.VariantId == seed.Lower.Id).Difference!.Value));
        // An answer without a stock is unreadable, never 0.
        var noStock = rows.Single(x => x.VariantId == seed.NoStock.Id);
        Assert.Equal((MarketplaceComparisonOutcomes.Unreadable, MarketplaceComparisonNotes.NoStockInAnswer, (string?)null), (noStock.Outcome, noStock.Note, noStock.MarketplaceValue));
        var unmatched = rows.Single(x => x.Outcome == MarketplaceComparisonOutcomes.Unmatched);
        Assert.Equal(("869199999999", MarketplaceComparisonNotes.NoLink, "9", MarketplaceComparisonDirections.MarketplaceOnSale), (unmatched.ExternalCode, unmatched.Note, unmatched.MarketplaceValue, unmatched.Direction));
        var missing = rows.Single(x => x.Outcome == MarketplaceComparisonOutcomes.Missing);
        Assert.Equal((seed.Missing.Id, "SC-MISSING"), (missing.VariantId!.Value, missing.Sku));
        // Nothing a marketplace or the panel's stock would see: no other job, offers and stock untouched.
        Assert.Equal([MarketplaceJobTypes.MarketplaceComparison], await db.IntegrationJobs.Where(x => x.TenantId == seed.Tenant.Id).Select(x => x.JobType).ToArrayAsync());
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Higher.Id);
        Assert.Equal((1L, (DateTimeOffset?)null), (offer.Version, offer.LastSentAt));
        Assert.Equal(0m, (await db.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == seed.Higher.Id)).OnHand);
        Assert.False(await db.StockLedgerEntries.AnyAsync(x => x.TenantId == seed.Tenant.Id));
    }

    // V8a-2: "yolda" is said of the offer whose own stock a job still open carries, not of every difference while the store has
    // some job; an offer with an open "cannot be sent" record says so.
    [PostgreSqlFact]
    public async Task A_stock_difference_says_on_its_way_only_for_the_offer_a_job_carries()
    {
        using var _ = PostgreSqlTenantIsolationFixture.UseService(new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true });
        var seed = await Seed();
        var clock = new MovableClock(Start);
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        await using (var db = fixture.CreateContext())
        {
            var key = $"send-{seed.Tenant.Id:N}";
            var job = MarketplaceHub.Infrastructure.Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(seed.Tenant.Id, seed.Connection.Id, MarketplaceJobTypes.PriceInventorySync, "{}", key, "test", Start.AddDays(1)) { EffectIdempotencyKey = key, TriggerType = "stock", CreatedAt = Start });
            var offer = await db.ChannelOffers.SingleAsync(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Higher.Id);
            db.OfferWriteStates.Add(new OfferWriteState
            {
                OfferId = offer.Id,
                TenantId = seed.Tenant.Id,
                ConnectionId = seed.Connection.Id,
                VariantId = seed.Higher.Id,
                PlatformCode = "TRENDYOL",
                StockMode = OfferLaneModes.Send,
                StockDesired = 0m,
                StockDesiredVersion = 1,
                StockInFlightJobId = job.Id,
                StockInFlightVersion = 1,
                StockInFlightValue = 0m,
                StockInFlightAt = Start,
                StockConfirmedState = OfferConfirmedStates.None,
                PriceConfirmedState = OfferConfirmedStates.None,
                CreatedAt = Start,
                UpdatedAt = Start
            });
            await PriceInventoryOfferIssues.RecordAsync(db, new IssueRecorder(db), seed.Tenant.Id, seed.Connection.Id, seed.Lower.Id, "CHANNEL_OFFER_INVALID", "SC-LOWER gönderilemedi.", Start, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = seed.Catalog() }, clock)).Succeeded);

        await using var check = fixture.CreateContext();
        var rows = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId).ToListAsync();
        Assert.Equal("Fiyat-stok gönderimi yolda", rows.Single(x => x.VariantId == seed.Higher.Id).Note);
        Assert.Equal("Bu teklif gönderilemiyor, nedeni Sorunlar'da", rows.Single(x => x.VariantId == seed.Lower.Id).Note);
    }

    [PostgreSqlFact]
    public async Task The_start_is_refused_while_a_run_of_the_marketplace_is_under_way_and_a_repeat_answers_the_same_runs()
    {
        var seed = await Seed();
        await using var db = fixture.CreateContext();
        var service = new MarketplaceComparisonService(db, new MovableClock(Start));
        var command = new StartMarketplaceComparisonCommand([seed.Connection.Id], [MarketplaceComparisonFields.Stock]);
        var first = await service.StartAsync(seed.Tenant.Id, null, command, "key-1", "test", CancellationToken.None);
        Assert.True(first.Succeeded);
        var repeat = await service.StartAsync(seed.Tenant.Id, null, command, "key-1", "test", CancellationToken.None);
        Assert.Equal(first.Value!.Runs[0].Id, repeat.Value!.Runs[0].Id);
        var second = await service.StartAsync(seed.Tenant.Id, null, command, "key-2", "test", CancellationToken.None);
        Assert.Equal(("MARKETPLACE_COMPARISON_RUNNING", 409), (second.Error!.Code, second.Error.Status));
        Assert.Equal(1, await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.Tenant.Id));
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id);
        Assert.Equal((JobPriorityPolicy.Recovery, MarketplaceComparisonPolicy.Trigger), (job.Priority, job.TriggerType));
        // A field no marketplace gives yet is refused, never guessed.
        var refused = await new MarketplaceComparisonService(db, new MovableClock(Start)).StartAsync(seed.Tenant.Id, null, new([seed.Connection.Id], ["COST"]), "key-3", "test", CancellationToken.None);
        Assert.Equal("VALIDATION_FAILED", refused.Error!.Code);
    }

    [PostgreSqlFact]
    public async Task Several_marketplaces_selected_start_one_run_each()
    {
        var seed = await Seed("HEPSIBURADA");
        var connectionIds = new List<Guid> { seed.Connection.Id };
        await using (var db = fixture.CreateContext())
        {
            foreach (var platform in new[] { "N11", "PAZARAMA", "PTTAVM", "SHOPIFY" })
            {
                var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = $"{platform} mağaza", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
                db.PlatformConnections.Add(connection);
                connectionIds.Add(connection.Id);
            }
            await db.SaveChangesAsync();
        }
        await using var check = fixture.CreateContext();
        var started = await new MarketplaceComparisonService(check, new MovableClock(Start)).StartAsync(seed.Tenant.Id, null, new([.. connectionIds], [MarketplaceComparisonFields.Stock]), "multi", "test", CancellationToken.None);
        Assert.True(started.Succeeded, started.Error?.Message);
        Assert.Equal(connectionIds.Order().ToArray(), started.Value!.Runs.Select(x => x.ConnectionId).Order().ToArray());
        Assert.Equal(5, await check.IntegrationJobs.CountAsync(x => x.TenantId == seed.Tenant.Id && x.JobType == MarketplaceJobTypes.MarketplaceComparison));
    }

    [PostgreSqlFact]
    public async Task Hepsiburada_compares_the_hb_sku_listing_and_names_what_its_send_skips_or_cannot_see()
    {
        var seed = await Seed("HEPSIBURADA");
        var clock = new MovableClock(Start);
        await using (var db = fixture.CreateContext())
        {
            // Higher and Safety carry a verified merchantSku + hbSku pair; Safety is fulfilled by Hepsiburada. Lower's link has
            // no hbSku (its id is the barcode): Hepsiburada's stock send skips it.
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.Higher.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, "HBCV0000HIGHER"));
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.Safety.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, "HBCV0000SAFETY").SetProperty(x => x.FulfilledByMarketplace, true));
        }
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        var catalog = new List<RemoteCatalogProduct>
        {
            // The same merchantSku also listed under another hbSku: the hbSku the send writes to is the compared one.
            RemoteCoded("HBCV0000OTHER", "SC-HIGHER", null, 9m),
            RemoteCoded("HBCV0000HIGHER", "SC-HIGHER", seed.Higher.Barcode, 2m),
            RemoteCoded("HBCV0000SAFETY", "SC-SAFETY", seed.Safety.Barcode, 4m),
            Remote(seed.Lower.Barcode!, 3m)
        };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock)).Succeeded);
        await using var check = fixture.CreateContext();
        var rows = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId).ToListAsync();
        var higher = rows.Single(x => x.VariantId == seed.Higher.Id && x.Outcome != MarketplaceComparisonOutcomes.SecondListing);
        Assert.Equal((MarketplaceComparisonOutcomes.Different, MarketplaceComparisonDirections.MarketplaceHigher, "HBCV0000HIGHER"), (higher.Outcome, higher.Direction, higher.ExternalCode));
        Assert.Equal("HBCV0000OTHER", rows.Single(x => x.VariantId == seed.Higher.Id && x.Outcome == MarketplaceComparisonOutcomes.SecondListing).ExternalCode);
        var safety = rows.Single(x => x.VariantId == seed.Safety.Id);
        Assert.Equal((MarketplaceComparisonOutcomes.Unreadable, MarketplaceComparisonNotes.MarketplaceFulfilled), (safety.Outcome, safety.Note));
        var lower = rows.Single(x => x.VariantId == seed.Lower.Id);
        Assert.Equal((MarketplaceComparisonOutcomes.Skipped, MarketplaceComparisonNotes.HepsiburadaLinkUnverified), (lower.Outcome, lower.Note));
    }

    [PostgreSqlFact]
    public async Task Durdur_ends_a_waiting_run_at_once_and_a_running_one_at_its_next_page()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        await using (var db = fixture.CreateContext())
            Assert.Equal(MarketplaceComparisonStatuses.Cancelled, (await new MarketplaceComparisonService(db, clock).CancelAsync(seed.Tenant.Id, runId, CancellationToken.None)).Value!.Status);
        var port = new ScriptedProductPort { Catalog = seed.Catalog() };
        var result = await RunJob(seed, runId, port, clock);
        Assert.Equal("MARKETPLACE_COMPARISON_ALREADY_DONE", result.ErrorCode);
        Assert.Equal(0, port.Reads);
    }

    [PostgreSqlFact]
    public async Task The_result_lists_differences_filters_and_exports_and_another_tenant_sees_none_of_it()
    {
        var seed = await Seed();
        var other = await Seed();
        var clock = new MovableClock(Start);
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = seed.Catalog() }, clock)).Succeeded);

        await using var db = fixture.CreateContext();
        var service = new MarketplaceComparisonService(db, clock);
        var page = (await service.RowsAsync(seed.Tenant.Id, runId, new MarketplaceComparisonRowQuery(), 1, 50, CancellationToken.None)).Value!;
        // Every outcome but the same ones, differences first and the marketplace selling more than the panel holds first.
        Assert.Equal(5, page.TotalCount);
        Assert.Equal(seed.Higher.Id, page.Items[0].VariantId);
        Assert.Equal(seed.Lower.Id, page.Items[1].VariantId);
        var higherOnly = (await service.RowsAsync(seed.Tenant.Id, runId, new([MarketplaceComparisonOutcomes.Different], MarketplaceComparisonDirections.MarketplaceHigher), 1, 50, CancellationToken.None)).Value!;
        Assert.Equal([seed.Higher.Id], higherOnly.Items.Select(x => x.VariantId!.Value).ToArray());
        var same = (await service.RowsAsync(seed.Tenant.Id, runId, new([MarketplaceComparisonOutcomes.Same]), 1, 50, CancellationToken.None)).Value!;
        Assert.Equal([seed.Safety.Id], same.Items.Select(x => x.VariantId!.Value).ToArray());
        Assert.Equal("RESOURCE_NOT_FOUND", (await service.RowsAsync(other.Tenant.Id, runId, new(), 1, 50, CancellationToken.None)).Error!.Code);
        Assert.Equal("RESOURCE_NOT_FOUND", (await service.CancelAsync(other.Tenant.Id, runId, CancellationToken.None)).Error!.Code);
        Assert.Empty(await service.RunsAsync(other.Tenant.Id, CancellationToken.None));

        var export = (await service.ExportAsync(seed.Tenant.Id, runId, new([MarketplaceComparisonOutcomes.Different]), CancellationToken.None)).Value!;
        using var stream = new MemoryStream(export.Content);
        var sheet = MarketplaceHub.Infrastructure.Imports.ImportFileReader.ReadXlsxTable(stream, 10_000_000);
        Assert.Equal(("Renk", "Stok Kodu"), (sheet.Headers[4], sheet.Headers[6]));
        Assert.Equal(["SC-HIGHER", "SC-LOWER"], sheet.Rows.Select(row => row.Cells[6]).ToArray());
    }

    [PostgreSqlFact]
    public async Task A_connection_keeps_its_last_five_runs()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        var first = (await StartAsync(seed, clock, "k0")).Runs[0].Id;
        Assert.True((await RunJob(seed, first, new ScriptedProductPort { Catalog = seed.Catalog() }, clock)).Succeeded);
        for (var index = 1; index <= 5; index++)
        {
            clock.Advance(TimeSpan.FromMinutes(10));
            var runId = (await StartAsync(seed, clock, $"k{index}")).Runs[0].Id;
            Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = seed.Catalog() }, clock)).Succeeded);
        }
        await using var db = fixture.CreateContext();
        Assert.Equal(5, await db.MarketplaceComparisonRuns.CountAsync(x => x.TenantId == seed.Tenant.Id));
        Assert.False(await db.MarketplaceComparisonRuns.AnyAsync(x => x.Id == first));
        Assert.False(await db.MarketplaceComparisonRows.AnyAsync(x => x.RunId == first));
        // Only the newest two keep their detailed rows; the older history keeps its summary figures.
        var kept = await db.MarketplaceComparisonRuns.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id).OrderByDescending(x => x.CreatedAt).ToListAsync();
        Assert.Equal([false, false, true, true, true], kept.Select(x => x.RowsPurgedAt is not null).ToArray());
        Assert.All(kept.Skip(2), run => Assert.Equal(1, run.Same));
        var withRows = await db.MarketplaceComparisonRows.Where(x => kept.Select(run => run.Id).Contains(x.RunId)).Select(x => x.RunId).Distinct().ToListAsync();
        Assert.Equal(kept.Take(2).Select(x => x.Id).Order().ToArray(), withRows.Order().ToArray());
        var views = await ListAndHistoryAsync(new MarketplaceComparisonService(db, clock), seed);
        Assert.Equal((true, 5, 2), (views[^1].RowsPurged, views[0].RetentionRunsKept, views[0].RetentionRowsKept));
        // The newest run's change figures come from the previous run of the same fields.
        Assert.Equal(kept[1].Id, views[0].Previous!.Id);
    }

    // The connection's newest run and its history, newest first.
    private static async Task<List<MarketplaceComparisonRunView>> ListAndHistoryAsync(MarketplaceComparisonService service, Seeded seed) =>
        [.. await service.RunsAsync(seed.Tenant.Id, CancellationToken.None), .. (await service.HistoryAsync(seed.Tenant.Id, seed.Connection.Id, 1, 25, CancellationToken.None)).Items];

    [PostgreSqlFact]
    public async Task One_key_answers_only_for_the_comparison_it_started()
    {
        var seed = await Seed();
        var second = IdempotencyTargetKit.Connection(seed.Tenant.Id, "N11");
        await using (var db = fixture.CreateContext()) { db.PlatformConnections.Add(second); await db.SaveChangesAsync(); }
        Task<ServiceResult<MarketplaceComparisonStarted>> Start(params string[] fields) => StartOn([seed.Connection.Id], fields);
        async Task<ServiceResult<MarketplaceComparisonStarted>> StartOn(Guid[] stores, params string[] fields)
        {
            await using var db = fixture.CreateContext();
            return await new MarketplaceComparisonService(db, new MovableClock(MarketplaceComparisonPostgreSqlTests.Start)).StartAsync(seed.Tenant.Id, null, new(stores, fields), "one-key", "test", CancellationToken.None);
        }
        var first = await Start(MarketplaceComparisonFields.Stock);
        Assert.True(first.Succeeded, first.Error?.Message);
        Assert.Equal(first.Value!.Runs[0].Id, (await Start(MarketplaceComparisonFields.Stock)).Value?.Runs[0].Id);
        var other = await Start(MarketplaceComparisonFields.Stock, MarketplaceComparisonFields.SalePrice);
        Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (other.Error!.Status, other.Error.Code));
        // Another store, and the same store with one more: other requests, no run of them starts.
        foreach (var stores in new Guid[][] { [second.Id], [seed.Connection.Id, second.Id] })
            Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (await StartOn(stores, MarketplaceComparisonFields.Stock)).Error is { } refused ? (refused.Status, refused.Code) : default);
        await using var check = fixture.CreateContext();
        Assert.Equal([seed.Connection.Id], await check.MarketplaceComparisonRuns.Where(x => x.TenantId == seed.Tenant.Id).Select(x => x.ConnectionId).ToListAsync());
    }

    [PostgreSqlFact]
    public async Task The_change_figures_compare_only_with_a_previous_run_of_the_same_scope_and_fields()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        async Task<Guid> Complete(string key, string[] fields)
        {
            await using var db = fixture.CreateContext();
            var started = await new MarketplaceComparisonService(db, clock).StartAsync(seed.Tenant.Id, null, new([seed.Connection.Id], fields), key, "test", CancellationToken.None);
            Assert.True((await RunJob(seed, started.Value!.Runs[0].Id, new ScriptedProductPort { Catalog = seed.Catalog() }, clock)).Succeeded);
            clock.Advance(TimeSpan.FromMinutes(5));
            return started.Value.Runs[0].Id;
        }
        var stockOnly = await Complete("a", [MarketplaceComparisonFields.Stock]);
        var stockAgain = await Complete("b", [MarketplaceComparisonFields.Stock]);
        var withPrice = await Complete("c", [MarketplaceComparisonFields.Stock, MarketplaceComparisonFields.SalePrice]);
        await using var check = fixture.CreateContext();
        var views = (await ListAndHistoryAsync(new MarketplaceComparisonService(check, clock), seed)).ToDictionary(x => x.Id);
        Assert.Null(views[stockOnly].Previous);
        Assert.Equal(stockOnly, views[stockAgain].Previous!.Id);
        // Other fields: no comparable previous run, no change figures.
        Assert.Null(views[withPrice].Previous);
    }

    [PostgreSqlFact]
    public async Task A_read_over_several_pages_resumes_after_a_cut_without_a_second_row_for_any_listing()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        var catalog = seed.Catalog();
        var pages = new List<IReadOnlyList<RemoteCatalogProduct>> { catalog.Take(2).ToList(), catalog.Skip(2).Take(2).ToList(), catalog.Skip(4).ToList() };
        // The second page fails (a network fault): the first page is kept with its cursor, the job is retried.
        var cut = await RunJob(seed, runId, new ScriptedProductPort { Pages = pages, FailAtPage1 = new AdapterError(AdapterErrorClass.TransientNetwork, "NET", "ağ", null, null, null) }, clock, markJob: false);
        Assert.Equal(JobCompletionKind.Retry, cut.Kind);
        await using (var db = fixture.CreateContext())
        {
            var halfway = await db.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
            Assert.Equal((MarketplaceComparisonStatuses.Running, 1, "1"), (halfway.Status, halfway.PagesRead, halfway.NextCursor));
        }
        var port = new ScriptedProductPort { Pages = pages };
        Assert.True((await RunJob(seed, runId, port, clock)).Succeeded);
        // It read on from the saved page, never from the start again.
        Assert.Equal("1,2", string.Join(",", port.Cursors));
        await using var check = fixture.CreateContext();
        var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        Assert.Equal((MarketplaceComparisonStatuses.Completed, 3, 1, 2, 1, 1, (int?)1), (comparison.Status, comparison.PagesRead, comparison.Same, comparison.Different, comparison.Unreadable, comparison.Unmatched, comparison.Missing));
        Assert.False(await check.MarketplaceComparisonRows.AnyAsync(x => x.RunId == runId && x.Outcome == MarketplaceComparisonOutcomes.SecondListing));
    }

    [PostgreSqlFact]
    public async Task The_marketplaces_limit_pauses_only_the_comparison_and_never_backs_the_connection_off()
    {
        var seed = await Seed("SHOPIFY");
        var clock = new MovableClock(Start);
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        var catalog = seed.Catalog();
        var pages = new List<IReadOnlyList<RemoteCatalogProduct>> { catalog.Take(2).ToList(), catalog.Skip(2).ToList() };
        var throttled = new AdapterError(AdapterErrorClass.RateLimit, "SHOPIFY_RATE_LIMITED", "Shopify API sınırına ulaşıldı.", 200, TimeSpan.FromSeconds(45), null);
        var paused = await RunJob(seed, runId, new ScriptedProductPort { Pages = pages, FailAtPage1 = throttled }, clock, markJob: false);
        Assert.True(paused.Continues);
        Assert.False(paused.BackOffConnection);
        Assert.Equal(TimeSpan.FromSeconds(45), paused.RetryAfter);
        await using var check = fixture.CreateContext();
        var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        Assert.Equal((MarketplaceComparisonStatuses.Running, 1, "1"), (comparison.Status, comparison.PagesRead, comparison.NextCursor));
    }

    [PostgreSqlFact]
    public async Task A_listing_awaiting_approval_or_rejected_is_named_by_its_state_never_missing()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        var catalog = new List<RemoteCatalogProduct>
        {
            // Missing's only listing was rejected; NoStock's waits for approval; Higher has a live listing beside a waiting one.
            Remote(seed.Missing.Barcode!, 2m) with { IsPendingApproval = true, ApprovalStatus = "REJECTED", RejectionReason = "Görsel eksik" },
            Remote(seed.NoStock.Barcode!, 1m) with { IsPendingApproval = true, ApprovalStatus = "PENDING_APPROVAL" },
            RemoteCoded("WAIT-1", "SC-HIGHER", null, 5m) with { IsPendingApproval = true, ApprovalStatus = "PENDING_APPROVAL" },
            Remote(seed.Higher.Barcode!, 2m), Remote(seed.Safety.Barcode!, 4m), Remote(seed.Lower.Barcode!, 3m)
        };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock)).Succeeded);
        await using var check = fixture.CreateContext();
        var rows = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId).ToListAsync();
        Assert.Equal((MarketplaceComparisonOutcomes.NotApproved, "Reddedildi: Görsel eksik"), (rows.Single(x => x.VariantId == seed.Missing.Id).Outcome, rows.Single(x => x.VariantId == seed.Missing.Id).Note));
        Assert.Equal((MarketplaceComparisonOutcomes.NotApproved, "Onay Bekliyor"), (rows.Single(x => x.VariantId == seed.NoStock.Id).Outcome, rows.Single(x => x.VariantId == seed.NoStock.Id).Note));
        // The live listing is compared; the waiting one is neither a second listing nor a row of its own.
        Assert.Equal(MarketplaceComparisonOutcomes.Different, Assert.Single(rows, x => x.VariantId == seed.Higher.Id).Outcome);
        Assert.DoesNotContain(rows, x => x.Outcome == MarketplaceComparisonOutcomes.Missing);
        var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        Assert.Equal((2, (int?)0, 0), (comparison.NotApproved, comparison.Missing, comparison.SecondListing));
        var groups = (await new MarketplaceComparisonService(check, clock).GroupsAsync(seed.Tenant.Id, runId, new MarketplaceComparisonRowQuery(), CancellationToken.None)).Value!;
        Assert.Contains(groups.Models.SelectMany(model => model.Colours).SelectMany(colour => colour.Rows), row => row.VariantId == seed.Missing.Id && row.OutcomeLabel == "Pazaryerinde Onaylanmamış");
    }

    [PostgreSqlFact]
    public async Task A_ptt_model_listed_by_its_colours_and_sizes_is_on_the_marketplace_never_missing_or_unmatched()
    {
        var seed = await Seed("PTTAVM");
        var clock = new MovableClock(Start);
        await using (var db = fixture.CreateContext())
        {
            // Higher and Lower are two variants of the model MZ-1 (Siyah M, Siyah L); their links carry the panel codes.
            await db.ProductVariants.Where(x => x.Id == seed.Higher.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ModelCode, "MZ-1").SetProperty(x => x.OptionSignature, "Renk: Siyah | Beden: M"));
            await db.ProductVariants.Where(x => x.Id == seed.Lower.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ModelCode, "MZ-1").SetProperty(x => x.OptionSignature, "Renk: Siyah | Beden: L"));
        }
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        // PTT AVM lists the model's values as separate entries ("{model}/{id}", no barcode, no stock of their own), as live.
        static RemoteCatalogVariant Value(string id, string value) => new($"MZ-1/{id}", $"MZ-1-{value}", null, "MZ-1", new Dictionary<string, string> { [PttAvmVariantMapper.VariantNameOption] = value }, false, 120m, null, 10m, 0m, "TRY", "{}");
        var model = new RemoteCatalogProduct("MZ-1", "MZ-1", "Model", "", null, null, null, null, [], [Value("101", "Siyah"), Value("102", "M"), Value("103", "L")], "{}");
        var catalog = new List<RemoteCatalogProduct> { model, Remote(seed.Safety.Barcode!, 4m), Remote(seed.NoStock.Barcode!, null) };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock)).Succeeded);
        await using var check = fixture.CreateContext();
        var rows = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId).ToListAsync();
        foreach (var variant in new[] { seed.Higher.Id, seed.Lower.Id })
        {
            var row = Assert.Single(rows, x => x.VariantId == variant);
            Assert.Equal((MarketplaceComparisonOutcomes.Unreadable, MarketplaceComparisonNotes.PttModelValuesOnly, "MZ-1"), (row.Outcome, row.Note, row.ExternalCode));
        }
        // The value entries are not listings the panel lacks; only the variant truly not listed is missing.
        Assert.DoesNotContain(rows, x => x.Outcome == MarketplaceComparisonOutcomes.Unmatched);
        Assert.Equal([seed.Missing.Id], rows.Where(x => x.Outcome == MarketplaceComparisonOutcomes.Missing).Select(x => x.VariantId!.Value).ToArray());
    }

    [PostgreSqlFact]
    public async Task A_listing_read_again_later_in_the_run_is_not_its_own_second_listing()
    {
        var seed = await Seed("SHOPIFY");
        var clock = new MovableClock(Start);
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        static RemoteCatalogProduct WithLevel(RemoteCatalogProduct product, decimal stock) =>
            product with { Variants = [product.Variants[0] with { StockQuantity = stock, InventoryLevels = [new("1", "Depo", stock, "{}")] }] };
        // Shopify pages by update time: the Higher product was updated during the run and comes back on the last page.
        var pages = new List<IReadOnlyList<RemoteCatalogProduct>>
        {
            new List<RemoteCatalogProduct> { WithLevel(Remote(seed.Higher.Barcode!, 2m), 2m), WithLevel(Remote(seed.Lower.Barcode!, 10m), 10m) },
            new List<RemoteCatalogProduct> { WithLevel(Remote(seed.Higher.Barcode!, 7m), 7m) }
        };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Pages = pages }, clock)).Succeeded);
        await using var check = fixture.CreateContext();
        var rows = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId && x.VariantId == seed.Higher.Id).ToListAsync();
        Assert.Equal((MarketplaceComparisonOutcomes.Different, "2"), (Assert.Single(rows).Outcome, rows[0].MarketplaceValue));
        // Shopify's cursor does not move under a read: what it did not list is still "Pazaryerinde Yok".
        var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        Assert.Equal((0, (int?)3, 2), (comparison.ListShifts, comparison.Missing, comparison.ListingsRead));
        Assert.Equal(3, await check.MarketplaceComparisonRows.CountAsync(x => x.RunId == runId && x.Outcome == MarketplaceComparisonOutcomes.Missing && x.Note == MarketplaceComparisonNotes.NotListed));
    }

    [PostgreSqlFact]
    public async Task A_start_that_loses_the_race_keeps_the_earlier_results()
    {
        var seed = await Seed();
        await using (var db = fixture.CreateContext())
        {
            for (var index = 0; index < MarketplaceComparisonRetention.Settings.Default.RunsKept; index++)
                db.MarketplaceComparisonRuns.Add(new MarketplaceComparisonRun { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, BatchId = Guid.NewGuid(), Scope = MarketplaceComparisonPolicy.ScopeAll, Fields = MarketplaceComparisonFields.Stock, Status = MarketplaceComparisonStatuses.Completed, CreatedAt = Start.AddHours(-10 + index), Version = 1 });
            await db.SaveChangesAsync();
        }
        // Another start of the same connection saves its open run first (between this start's check and its save).
        var rival = new BeforeSave(async () =>
        {
            await using var other = fixture.CreateContext();
            other.MarketplaceComparisonRuns.Add(new MarketplaceComparisonRun { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, BatchId = Guid.NewGuid(), Scope = MarketplaceComparisonPolicy.ScopeAll, Fields = MarketplaceComparisonFields.Stock, Status = MarketplaceComparisonStatuses.Pending, CreatedAt = Start, Version = 1 });
            await other.SaveChangesAsync();
        }, entries => entries.Entries<MarketplaceComparisonRun>().Any(entry => entry.State == EntityState.Added));
        await using (var db = fixture.CreateContextWith(rival))
        {
            var lost = await new MarketplaceComparisonService(db, new MovableClock(Start)).StartAsync(seed.Tenant.Id, null, new([seed.Connection.Id], [MarketplaceComparisonFields.Stock]), "race", "test", CancellationToken.None);
            Assert.Equal(("MARKETPLACE_COMPARISON_RUNNING", 409), (lost.Error!.Code, lost.Error.Status));
        }
        await using var check = fixture.CreateContext();
        Assert.Equal(MarketplaceComparisonRetention.Settings.Default.RunsKept, await check.MarketplaceComparisonRuns.CountAsync(x => x.TenantId == seed.Tenant.Id && x.Status == MarketplaceComparisonStatuses.Completed));
    }

    [PostgreSqlFact]
    public async Task Durdur_on_a_waiting_run_its_job_takes_meanwhile_sets_the_flag_instead_of_failing()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        // The job takes the run (Running, a new version) between Durdur's read and its save.
        var job = new BeforeSave(async () =>
        {
            await using var other = fixture.CreateContext();
            await other.MarketplaceComparisonRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, MarketplaceComparisonStatuses.Running).SetProperty(x => x.Version, x => x.Version + 1));
        }, entries => entries.Entries<MarketplaceComparisonRun>().Any(entry => entry.State == EntityState.Modified));
        await using (var db = fixture.CreateContextWith(job))
        {
            var cancelled = await new MarketplaceComparisonService(db, clock).CancelAsync(seed.Tenant.Id, runId, CancellationToken.None);
            Assert.True(cancelled.Succeeded);
            Assert.True(cancelled.Value!.CancelRequested);
        }
        await using var check = fixture.CreateContext();
        var run = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        Assert.Equal((MarketplaceComparisonStatuses.Running, true), (run.Status, run.CancelRequested));
    }

    // Runs an action once, just before the first save whose tracked changes match.
    private sealed class BeforeSave(Func<Task> action, Func<Microsoft.EntityFrameworkCore.ChangeTracking.ChangeTracker, bool> when) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private bool done;

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!done && eventData.Context is { } context && when(context.ChangeTracker))
            {
                done = true;
                await action();
            }
            return result;
        }
    }

    [PostgreSqlFact]
    public async Task A_run_stopped_halfway_computes_no_missing_listings()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        var catalog = seed.Catalog();
        var pages = new List<IReadOnlyList<RemoteCatalogProduct>> { catalog.Take(2).ToList(), catalog.Skip(2).ToList() };
        var port = new ScriptedProductPort
        {
            Pages = pages,
            // Durdur pressed while the first page is read: the run ends before the second.
            BeforePage = async index => { if (index == 0) { await using var db = fixture.CreateContext(); await new MarketplaceComparisonService(db, clock).CancelAsync(seed.Tenant.Id, runId, CancellationToken.None); } }
        };
        var result = await RunJob(seed, runId, port, clock);
        Assert.Equal("MARKETPLACE_COMPARISON_CANCELLED", result.ErrorCode);
        await using var check = fixture.CreateContext();
        var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        Assert.Equal((MarketplaceComparisonStatuses.Cancelled, (int?)null, 1), (comparison.Status, comparison.Missing, comparison.PagesRead));
        Assert.False(await check.MarketplaceComparisonRows.AnyAsync(x => x.RunId == runId && x.Outcome == MarketplaceComparisonOutcomes.Missing));
    }

    [PostgreSqlFact]
    public async Task A_run_whose_job_died_or_was_purged_is_closed_and_never_blocks_a_new_start()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        var first = (await StartAsync(seed, clock, "k-dead")).Runs[0];
        // The job died while the run read (left RUNNING), then the job retention removed it.
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceComparisonRuns.Where(x => x.Id == first.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, MarketplaceComparisonStatuses.Running));
            await db.IntegrationJobs.Where(x => x.Id == first.JobId).ExecuteDeleteAsync();
            var view = (await new MarketplaceComparisonService(db, clock).RunAsync(seed.Tenant.Id, first.Id, CancellationToken.None)).Value!;
            Assert.Equal((MarketplaceComparisonStatuses.Failed, (int?)null), (view.Status, view.Missing));
        }
        var second = await StartAsync(seed, clock, "k-next");
        Assert.Equal(MarketplaceComparisonStatuses.Pending, second.Runs[0].Status);
        await using var check = fixture.CreateContext();
        var closed = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == first.Id);
        Assert.Equal((MarketplaceComparisonStatuses.Failed, (int?)null), (closed.Status, closed.Missing));
        Assert.NotNull(closed.CompletedAt);
        // Durdur on a run whose job is gone closes it at once.
        await check.MarketplaceComparisonRuns.Where(x => x.Id == second.Runs[0].Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, MarketplaceComparisonStatuses.Running));
        await check.IntegrationJobs.Where(x => x.Id == second.Runs[0].JobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Dead));
        Assert.Equal(MarketplaceComparisonStatuses.Cancelled, (await new MarketplaceComparisonService(check, clock).CancelAsync(seed.Tenant.Id, second.Runs[0].Id, CancellationToken.None)).Value!.Status);
    }

    [PostgreSqlFact]
    public async Task Ambiguous_duplicate_skipped_and_differently_cased_listings_are_read_as_such()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        await using (var db = fixture.CreateContext())
        {
            // The Lower variant's link is stored lower-case; the marketplace answers upper-case.
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.Lower.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, "sc-lower").SetProperty(x => x.ExternalBarcode, (string?)null).SetProperty(x => x.ExternalSku, "sc-lower"));
            // The Higher variant's link was not found on the marketplace: the stock send skips it.
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.Higher.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.NotFound));
            // The Missing variant's link shares its stock code with NoStock's link: a listing carrying it is ambiguous.
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.Missing.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalSku, "SHARED"));
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.NoStock.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalSku, "SHARED"));
        }
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        var catalog = new List<RemoteCatalogProduct>
        {
            Remote(seed.Higher.Barcode!, 2m), Remote(seed.Safety.Barcode!, 4m), Remote(seed.Safety.Barcode!, 9m),
            RemoteCoded("SC-LOWER", "SC-LOWER", null, 3m), RemoteCoded("X-1", "SHARED", null, 5m), Remote(seed.NoStock.Barcode!, 1m)
        };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock)).Succeeded);
        await using var check = fixture.CreateContext();
        var rows = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId).ToListAsync();
        var higher = rows.Single(x => x.VariantId == seed.Higher.Id);
        Assert.Equal((MarketplaceComparisonOutcomes.Skipped, MarketplaceComparisonNotes.LinkSkipped), (higher.Outcome, higher.Note));
        // The second listing of the Safety variant is named beside it with the compared listing's code.
        var second = rows.Single(x => x.Outcome == MarketplaceComparisonOutcomes.SecondListing);
        Assert.Equal((seed.Safety.Id, "9"), (second.VariantId!.Value, second.MarketplaceValue));
        Assert.EndsWith($"asıl ilan: {seed.Safety.Barcode}", second.Note);
        Assert.Equal((MarketplaceComparisonOutcomes.Different, -7m), (rows.Single(x => x.VariantId == seed.Lower.Id).Outcome, rows.Single(x => x.VariantId == seed.Lower.Id).Difference!.Value));
        Assert.Equal(MarketplaceComparisonNotes.Ambiguous, rows.Single(x => x.ExternalCode == "X-1").Note);
        // The variant the ambiguous listing could be is not counted as missing on the marketplace.
        Assert.DoesNotContain(rows, x => x.Outcome == MarketplaceComparisonOutcomes.Missing);
        var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        // Different: the lower-cased link's listing and the NoStock listing (1 against 6).
        Assert.Equal((1, 2, (int?)0), (comparison.Skipped, comparison.Different, comparison.Missing));
    }

    [PostgreSqlFact]
    public async Task A_passive_offer_shows_both_values_and_the_listing_the_send_addresses_is_the_compared_one()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.VariantId == seed.Lower.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "PASSIVE"));
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        // Two pages: the Higher variant is first listed under another code (archived, an old content), then under its own
        // barcode, the code the send addresses: that one is compared, the first becomes the second listing.
        var pages = new List<IReadOnlyList<RemoteCatalogProduct>>
        {
            new List<RemoteCatalogProduct> { RemoteCoded("OLD-1", "SC-HIGHER", null, 7m, archived: true), Remote(seed.Lower.Barcode!, 3m) },
            new List<RemoteCatalogProduct> { Remote(seed.Higher.Barcode!, 2m) }
        };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Pages = pages }, clock)).Succeeded);
        await using var check = fixture.CreateContext();
        var rows = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId).ToListAsync();
        var passive = rows.Single(x => x.VariantId == seed.Lower.Id);
        Assert.Equal((MarketplaceComparisonOutcomes.PassiveOffer, "10", "3", MarketplaceComparisonNotes.PassiveOfferNote), (passive.Outcome, passive.PanelValue, passive.MarketplaceValue, passive.Note));
        var compared = rows.Single(x => x.VariantId == seed.Higher.Id && x.Outcome != MarketplaceComparisonOutcomes.SecondListing);
        Assert.Equal((MarketplaceComparisonOutcomes.Different, "2", seed.Higher.Barcode), (compared.Outcome, compared.MarketplaceValue, compared.ExternalCode));
        var second = rows.Single(x => x.VariantId == seed.Higher.Id && x.Outcome == MarketplaceComparisonOutcomes.SecondListing);
        Assert.Equal(("OLD-1", "7"), (second.ExternalCode, second.MarketplaceValue));
        Assert.EndsWith($"asıl ilan: {seed.Higher.Barcode}", second.Note);
        var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        Assert.Equal((1, 1, 1), (comparison.PassiveOffer, comparison.SecondListing, comparison.Different));

        // The grouped list: the Higher model (a difference) first and open, its second listing beside it.
        var groups = (await new MarketplaceComparisonService(check, clock).GroupsAsync(seed.Tenant.Id, runId, new MarketplaceComparisonRowQuery(), CancellationToken.None)).Value!;
        Assert.True(groups.Models[0].HasDifference);
        Assert.Contains(groups.Models[0].Colours.SelectMany(x => x.Rows), x => x.VariantId == seed.Higher.Id);
        Assert.Equal((0m, 2m), (groups.Models[0].PanelTotal, groups.Models[0].MarketplaceTotal));
    }

    [PostgreSqlFact]
    public async Task A_trendyol_variant_id_listed_under_other_barcodes_shows_them_unmatched_never_as_second_listings()
    {
        // Live 9 Dec 2026: Trendyol variantId 1013134938 carries the panel's barcode and two others the panel does not know
        // (one on sale with stock 1, one archived). The link holds the variantId as its id and the barcode the send addresses.
        var seed = await Seed();
        var clock = new MovableClock(Start);
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.Higher.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, "1013134938"));
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        var catalog = new List<RemoteCatalogProduct>
        {
            RemoteCoded("1013134938", "0101010101421", "0101010101421", 1m),
            RemoteCoded("1013134938", "TYBU1UAP2DEKDB6M94", "TYBU1UAP2DEKDB6M94", 0m, archived: true),
            RemoteCoded("1013134938", "SC-HIGHER", seed.Higher.Barcode, 2m),
            // The same barcode read twice (archived) is a real second listing, as before.
            RemoteCoded("1013134938", "SC-HIGHER", seed.Higher.Barcode, 0m, archived: true),
            Remote(seed.Safety.Barcode!, 4m), Remote(seed.Lower.Barcode!, 3m), Remote(seed.NoStock.Barcode!, null), Remote(seed.Missing.Barcode!, 2m)
        };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock)).Succeeded);
        await using var check = fixture.CreateContext();
        var rows = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId).ToListAsync();
        // The panel's barcode is the compared listing: panel 0, Trendyol 2.
        var compared = rows.Single(x => x.VariantId == seed.Higher.Id && x.Outcome != MarketplaceComparisonOutcomes.SecondListing);
        Assert.Equal((MarketplaceComparisonOutcomes.Different, "2", "1013134938"), (compared.Outcome, compared.MarketplaceValue, compared.ExternalCode));
        var second = rows.Single(x => x.Outcome == MarketplaceComparisonOutcomes.SecondListing);
        Assert.Equal((seed.Higher.Id, "0"), (second.VariantId!.Value, second.MarketplaceValue));
        // The other barcodes are listings of their own the panel does not know; the one with stock is flagged on sale.
        var unmatched = rows.Where(x => x.Outcome == MarketplaceComparisonOutcomes.Unmatched).OrderBy(x => x.Barcode).ToList();
        Assert.Equal(["0101010101421", "TYBU1UAP2DEKDB6M94"], unmatched.Select(x => x.Barcode!).ToArray());
        Assert.All(unmatched, row => Assert.Equal((MarketplaceComparisonNotes.NoLink, (Guid?)null, "1013134938"), (row.Note, row.VariantId, row.ExternalCode)));
        Assert.Equal((MarketplaceComparisonDirections.MarketplaceOnSale, (string?)null), (unmatched[0].Direction, unmatched[1].Direction));
        var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        Assert.Equal((1, 2, (int?)0), (comparison.SecondListing, comparison.Unmatched, comparison.Missing));
    }

    [PostgreSqlFact]
    public async Task Chosen_models_compare_the_chosen_fields_one_row_per_variant_naming_what_differs()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        var model = new ProductModel { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ModelCode = "MZ-1", ModelCodeKey = "MZ-1", Title = "Model", Description = "Açıklama", VatRate = 20m, VatInclusion = "INCLUDED", CreatedAt = Start, UpdatedAt = Start };
        await using (var db = fixture.CreateContext())
        {
            db.ProductModels.Add(model);
            await db.SaveChangesAsync();
            await db.Products.Where(x => x.Id == seed.Higher.ProductId || x.Id == seed.Lower.ProductId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.FamilyId, (Guid?)model.Id));
        }
        StartMarketplaceComparisonCommand command = new([seed.Connection.Id], [MarketplaceComparisonFields.Stock, MarketplaceComparisonFields.SalePrice, MarketplaceComparisonFields.Title, MarketplaceComparisonFields.Vat], [seed.Higher.ProductId]);
        MarketplaceComparisonStarted started;
        await using (var db = fixture.CreateContext())
        {
            var result = await new MarketplaceComparisonService(db, clock).StartAsync(seed.Tenant.Id, null, command, "models", "test", CancellationToken.None);
            Assert.True(result.Succeeded, result.Error?.Message);
            started = result.Value!;
        }
        // The chosen card brings its whole model: Lower's card is a colour of the same model.
        Assert.Equal((MarketplaceComparisonPolicy.ScopeModels, 1), (started.Runs[0].Scope, started.Runs[0].ScopeModelCount));
        var runId = started.Runs[0].Id;
        // Higher: Trendyol sells at 125 what the panel prices at 120; Lower matches. Safety (another model), a listing the
        // panel does not know and the linked Missing variant are outside the chosen model: no row for them.
        var catalog = new List<RemoteCatalogProduct>
        {
            Remote(seed.Higher.Barcode!, 0m) with { Title = "Ürün SC-HIGHER" },
            Remote(seed.Lower.Barcode!, 10m) with { Title = "Ürün SC-LOWER" },
            Remote(seed.Safety.Barcode!, 9m), Remote("869199999999", 9m)
        };
        catalog[0] = catalog[0] with { Variants = [catalog[0].Variants[0] with { SalePrice = 125m }] };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = catalog }, clock)).Succeeded);
        await using var check = fixture.CreateContext();
        var rows = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId).ToListAsync();
        Assert.Equal(new[] { seed.Higher.Id, seed.Lower.Id }.Order().ToArray(), rows.Select(x => x.VariantId!.Value).Order().ToArray());
        var higher = rows.Single(x => x.VariantId == seed.Higher.Id);
        Assert.Equal((MarketplaceComparisonOutcomes.Different, ",SALE_PRICE,", "0", "0"), (higher.Outcome, higher.DifferingFields, higher.PanelValue, higher.MarketplaceValue));
        Assert.Equal(MarketplaceComparisonOutcomes.Same, rows.Single(x => x.VariantId == seed.Lower.Id).Outcome);
        var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        Assert.Equal((1, 1, 0, (int?)0), (comparison.Different, comparison.Same, comparison.Unmatched, comparison.Missing));

        var service = new MarketplaceComparisonService(check, clock);
        var priced = (await service.RowsAsync(seed.Tenant.Id, runId, new MarketplaceComparisonRowQuery([MarketplaceComparisonOutcomes.Different, MarketplaceComparisonOutcomes.Same], Field: MarketplaceComparisonFields.SalePrice), 1, 50, CancellationToken.None)).Value!;
        var row = Assert.Single(priced.Items);
        var cell = row.Cells!.Single(x => x.Field == MarketplaceComparisonFields.SalePrice);
        Assert.Equal(("Satış Fiyatı", MarketplaceComparisonOutcomes.Different, "120.00", "125.00"), (cell.FieldLabel, cell.Outcome, cell.Panel, cell.Marketplace));
        Assert.Equal([MarketplaceComparisonFields.SalePrice], row.DifferingFields!);
        var export = (await service.ExportAsync(seed.Tenant.Id, runId, new([MarketplaceComparisonOutcomes.Different]), CancellationToken.None)).Value!;
        using var stream = new MemoryStream(export.Content);
        var sheet = MarketplaceHub.Infrastructure.Imports.ImportFileReader.ReadXlsxTable(stream, 10_000_000);
        var panelColumn = sheet.Headers.ToList().IndexOf("Satış Fiyatı Panel");
        Assert.True(panelColumn > 0);
        Assert.Equal(("120.00", "125.00", "Satış Fiyatı"), (sheet.Rows[0].Cells[panelColumn], sheet.Rows[0].Cells[panelColumn + 1], sheet.Rows[0].Cells[1]));
    }

    [PostgreSqlFact]
    public async Task Shopify_compares_the_stock_of_the_one_active_location_the_send_writes_to()
    {
        var seed = await Seed("SHOPIFY");
        var clock = new MovableClock(Start);
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        static RemoteInventoryLevel Level(string id, decimal quantity) => new(id, $"Depo {id}", quantity, "{}");
        var catalog = new List<RemoteCatalogProduct>
        {
            Remote(seed.Higher.Barcode!, 2m) with { Variants = [Remote(seed.Higher.Barcode!, 2m).Variants[0] with { InventoryLevels = [Level("1", 2m)] }] },
            Remote(seed.Lower.Barcode!, 10m) with { Variants = [Remote(seed.Lower.Barcode!, 10m).Variants[0] with { InventoryLevels = [Level("1", 10m)] }] },
            Remote(seed.Safety.Barcode!, null) with { Variants = [Remote(seed.Safety.Barcode!, null).Variants[0] with { InventoryLevels = [Level("1", 2m), Level("2", 2m)] }] }
        };
        var port = new ScriptedProductPort { Catalog = catalog };
        Assert.True((await RunJob(seed, runId, port, clock)).Succeeded);
        // The read asked for the levels (the per-variant inventory read beside the page).
        Assert.All(port.Filters, filter => Assert.True(filter.InventoryLevels));
        await using var check = fixture.CreateContext();
        var rows = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId).ToListAsync();
        Assert.Equal((MarketplaceComparisonOutcomes.Different, "2"), (rows.Single(x => x.VariantId == seed.Higher.Id).Outcome, rows.Single(x => x.VariantId == seed.Higher.Id).MarketplaceValue));
        Assert.Equal(MarketplaceComparisonOutcomes.Same, rows.Single(x => x.VariantId == seed.Lower.Id).Outcome);
        Assert.Equal((MarketplaceComparisonOutcomes.Unreadable, MarketplaceComparisonNotes.MultiLocation), (rows.Single(x => x.VariantId == seed.Safety.Id).Outcome, rows.Single(x => x.VariantId == seed.Safety.Id).Note));
    }

    // Characterisation of one page's recording (RecordPage), recorded from the code before it was broken into stages: three
    // pages on Trendyol with the stock, sale price and title fields. A listing under another code that a later page's
    // better listing replaces (its row becomes the second listing), a stand-in awaiting approval that a live listing
    // replaces (its row goes), a variant only awaiting approval, a weaker later listing, a passive offer, an archived
    // listing whose difference the send skips, a listing without stock in the answer on a passive offer, a listing the
    // panel does not know and one not on sale that it does not know. Every stored row and every count is pinned.
    [PostgreSqlFact]
    public async Task Golden_a_three_page_read_records_every_row_as_before()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.VariantId == seed.Higher.Id || x.VariantId == seed.NoStock.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "PASSIVE"));
        Guid runId;
        await using (var db = fixture.CreateContext())
        {
            var started = await new MarketplaceComparisonService(db, clock).StartAsync(seed.Tenant.Id, null,
                new([seed.Connection.Id], [MarketplaceComparisonFields.Stock, MarketplaceComparisonFields.SalePrice, MarketplaceComparisonFields.Title]), "golden", "test", CancellationToken.None);
            Assert.True(started.Succeeded, started.Error?.Message);
            runId = started.Value!.Runs[0].Id;
        }
        var pages = new List<IReadOnlyList<RemoteCatalogProduct>>
        {
            new List<RemoteCatalogProduct>
            {
                RemoteCoded("OLD-S", "SC-SAFETY", null, 4m), Remote(seed.Higher.Barcode!, 2m),
                Remote(seed.Lower.Barcode!, 7m) with { IsPendingApproval = true }, Remote("869188888888", 1m) with { IsPendingApproval = true }
            },
            new List<RemoteCatalogProduct>
            {
                Remote(seed.Safety.Barcode!, 4m), RemoteCoded(seed.Lower.Barcode!, "SC-LOWER", seed.Lower.Barcode, 3m, archived: true),
                Remote(seed.Missing.Barcode!, 5m) with { IsPendingApproval = true }
            },
            new List<RemoteCatalogProduct> { RemoteCoded("DUP-S", "SC-SAFETY", null, 1m), Remote(seed.NoStock.Barcode!, null), Remote("869199999999", 9m) }
        };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Pages = pages }, clock)).Succeeded);

        await using var check = fixture.CreateContext();
        var skus = await check.ProductVariants.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id).ToDictionaryAsync(x => x.Id, x => x.Sku);
        string Related(string? ids) => ids is null ? "" : string.Join(',', ids.Split(',').Select(id => skus[Guid.Parse(id)]));
        var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        var actual = new List<string>
        {
            $"{comparison.Status}|{comparison.PagesRead}|{comparison.ListingsRead}|{comparison.Same}|{comparison.Different}|{comparison.Unreadable}|{comparison.Unmatched}|{comparison.Missing}|{comparison.Skipped}|{comparison.PassiveOffer}|{comparison.SecondListing}|{comparison.NotApproved}|{comparison.ListShifts}|{comparison.Error}"
        };
        actual.AddRange((await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId).ToListAsync())
            .Select(x => $"{x.Outcome}|{x.Field}|{x.Direction}|{(x.VariantId is { } id ? skus[id] : "")}|{x.Sku}|{x.Barcode}|{x.Title}|{x.ModelCode}|{x.PanelValue}|{x.MarketplaceValue}|{x.Difference?.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{x.Note}|{x.ExternalCode}|{Related(x.RelatedVariantIds)}|{x.Brand}|{x.Colour}|{x.Size}|{x.PrimaryRank}|{x.Cells}|{x.DifferingFields}")
            .Order(StringComparer.Ordinal));
        var expected = """"
            COMPLETED|3|7|0|1|1|1|0|1|1|2|1|0|
            DIFFERENT|STOCK||SC-SAFETY|SC-SAFETY|869100000002|Ürün SC-SAFETY||4|4|0.0000||869100000002|||||3|[{"field":"STOCK","outcome":"SAME","panel":"4","marketplace":"4","note":null},{"field":"SALE_PRICE","outcome":"SAME","panel":"120.00","marketplace":"120.00","note":null},{"field":"TITLE","outcome":"DIFFERENT","panel":"\u00DCr\u00FCn SC-SAFETY","marketplace":"\u0130lan 869100000002","note":null}]|,TITLE,
            NOT_APPROVED|||SC-MISSING|SC-MISSING|869100000005|Ürün SC-MISSING|||||Onaylanmamış ilan; pazaryeri onay durumunu belirtmedi|869100000005|||||-1||
            PASSIVE_OFFER|STOCK||SC-HIGHER|SC-HIGHER|869100000001|Ürün SC-HIGHER||0|2|2.0000|Paneldeki teklif pasif: stok gönderilmiyor|869100000001|||||3|[{"field":"STOCK","outcome":"DIFFERENT","panel":"0","marketplace":"2","note":null},{"field":"SALE_PRICE","outcome":"SAME","panel":"120.00","marketplace":"120.00","note":null},{"field":"TITLE","outcome":"DIFFERENT","panel":"\u00DCr\u00FCn SC-HIGHER","marketplace":"\u0130lan 869100000001","note":null}]|,STOCK,TITLE,
            SECOND_LISTING|||SC-SAFETY|SC-SAFETY|869100000002|Ürün SC-SAFETY|||1||Aynı varyantın ikinci ilanı; asıl ilan: 869100000002|DUP-S|SC-SAFETY||||||
            SECOND_LISTING|||SC-SAFETY|SC-SAFETY|869100000002|Ürün SC-SAFETY|||4||Aynı varyantın ikinci ilanı; asıl ilan: 869100000002|OLD-S|SC-SAFETY|||||[{"field":"STOCK","outcome":"SAME","panel":"4","marketplace":"4","note":null},{"field":"SALE_PRICE","outcome":"SAME","panel":"120.00","marketplace":"120.00","note":null},{"field":"TITLE","outcome":"DIFFERENT","panel":"\u00DCr\u00FCn SC-SAFETY","marketplace":"\u0130lan OLD-S","note":null}]|,TITLE,
            SKIPPED|STOCK|MARKETPLACE_LOWER|SC-LOWER|SC-LOWER|869100000003|Ürün SC-LOWER||10|3|-7.0000|İlan pazaryerinde arşivde: stok gönderimi satışı açmaz|869100000003|||||2|[{"field":"STOCK","outcome":"DIFFERENT","panel":"10","marketplace":"3","note":null},{"field":"SALE_PRICE","outcome":"SAME","panel":"120.00","marketplace":"120.00","note":null},{"field":"TITLE","outcome":"DIFFERENT","panel":"\u00DCr\u00FCn SC-LOWER","marketplace":"\u0130lan 869100000003","note":null}]|,STOCK,TITLE,
            UNMATCHED||MARKETPLACE_ON_SALE||869199999999|869199999999|İlan 869199999999|M-869199999999||9||Panelde eşleşen varyant yok|869199999999|||||||
            UNREADABLE|STOCK||SC-NOSTOCK|SC-NOSTOCK|869100000004|Ürün SC-NOSTOCK||6|||Bu pazaryerinde aktif teklif yok|869100000004|||||3|[{"field":"STOCK","outcome":"UNREADABLE","panel":"6","marketplace":null,"note":"Pazaryeri yan\u0131t\u0131nda stok yok"},{"field":"SALE_PRICE","outcome":"SAME","panel":"120.00","marketplace":"120.00","note":null},{"field":"TITLE","outcome":"DIFFERENT","panel":"\u00DCr\u00FCn SC-NOSTOCK","marketplace":"\u0130lan 869100000004","note":null}]|
            """".Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        Assert.Equal(expected, actual);
    }

    private static RemoteCatalogProduct RemoteCoded(string id, string sku, string? barcode, decimal? stock, bool archived = false) =>
        new($"P-{id}", $"M-{id}", $"İlan {id}", "", null, null, null, null, [],
            [new RemoteCatalogVariant(id, sku, barcode, $"M-{id}", new Dictionary<string, string>(), archived, 120m, 150m, 20m, stock, "TRY", "{}")], "{}");

    private sealed record Seeded(Tenant Tenant, PlatformConnection Connection, ProductVariant Higher, ProductVariant Safety, ProductVariant Lower, ProductVariant NoStock, ProductVariant Missing)
    {
        // Higher: panel 0, Trendyol 2. Safety: panel 5 less safety 1, Trendyol 4. Lower: panel 10, Trendyol 3. NoStock: no stock
        // in the answer. A listing no panel variant carries. Missing is linked but not listed.
        public List<RemoteCatalogProduct> Catalog() =>
        [
            Remote(Higher.Barcode!, 2m), Remote(Safety.Barcode!, 4m), Remote(Lower.Barcode!, 3m), Remote(NoStock.Barcode!, null), Remote("869199999999", 9m),
            // A product waiting for approval is not on sale and is not read as a listing.
            Remote("869188888888", 1m) with { IsPendingApproval = true }
        ];
    }

    private async Task<Seeded> Seed(string platform = "TRENDYOL")
    {
        var tenant = NewTenant($"comparison-{platform.ToLowerInvariant()}");
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = $"{platform} mağaza",
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}"
        };
        var variants = new[] { ("SC-HIGHER", "869100000001", 0m, 0m), ("SC-SAFETY", "869100000002", 5m, 1m), ("SC-LOWER", "869100000003", 10m, 0m), ("SC-NOSTOCK", "869100000004", 6m, 0m), ("SC-MISSING", "869100000005", 2m, 0m) }
            .Select(x => (Pair: NewVariant(tenant, x.Item1, x.Item2), OnHand: x.Item3, Safety: x.Item4)).ToList();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        foreach (var (pair, onHand, safety) in variants)
        {
            db.Products.Add(pair.Product);
            db.ProductVariants.Add(pair.Variant);
            db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = pair.Variant.Id, LocationCode = "MAIN", OnHand = onHand, Available = onHand });
            db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = pair.Variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", SafetyStock = safety, Status = "ACTIVE" });
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = pair.Variant.Id, ExternalId = pair.Variant.Barcode!, ExternalBarcode = pair.Variant.Barcode, ExternalSku = pair.Variant.Sku, Version = 1 });
        }
        await db.SaveChangesAsync();
        return new(tenant, connection, variants[0].Pair.Variant, variants[1].Pair.Variant, variants[2].Pair.Variant, variants[3].Pair.Variant, variants[4].Pair.Variant);
    }

    private async Task<MarketplaceComparisonStarted> StartAsync(Seeded seed, TimeProvider clock, string key = "start")
    {
        await using var db = fixture.CreateContext();
        var started = await new MarketplaceComparisonService(db, clock).StartAsync(seed.Tenant.Id, null, new([seed.Connection.Id], [MarketplaceComparisonFields.Stock]), key, "test", CancellationToken.None);
        Assert.True(started.Succeeded, started.Error?.Message);
        return started.Value!;
    }

    // The run's job through the processor, as the worker runs it.
    // An hourly check's read, through the real job, twice over the same marketplace answer: one tenant keeps its "same"
    // rows as before PRF-011's second step (KeepSameRows), the other keeps its "same" results beside its rows and the
    // database refuses any "same" row of it. Three pages and a cut after the first (the next slice loads what the first kept):
    // an earlier "same" listing gives way to the listing the send addresses (it becomes the second listing), a later weaker
    // listing of a "same" variant is a second listing naming the kept one, a linked variant not listed is "Pazaryerinde Yok".
    // Every count, every other row, what the plan reads and the difference set it chooses are the same.
    [PostgreSqlFact]
    public async Task An_hourly_read_writes_no_same_row_and_reads_counts_and_plans_as_the_rows_did()
    {
        async Task<(Seeded Seed, Guid RunId)> ReadAsync(bool keepSameRows)
        {
            var seed = await Seed();
            var clock = new MovableClock(Start);
            var runId = (await StartAsync(seed, clock)).Runs[0].Id;
            var reconcileId = Guid.CreateVersion7();
            await using (var db = fixture.CreateContext())
            {
                db.FullStockReconcileRuns.Add(new FullStockReconcileRun { Id = reconcileId, TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, Status = FullStockReconcilePolicy.Running, Trigger = FullStockReconcilePolicy.ScheduledTrigger, RequestKey = $"hourly-{reconcileId:N}", PlannedJson = "[]", Cycle = FullStockReconcileCycles.Hourly, Phase = FullStockReconcilePhases.Read, CreatedAt = Start });
                await db.SaveChangesAsync();
                await db.MarketplaceComparisonRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Purpose, MarketplaceComparisonPurposes.NightlyRead).SetProperty(x => x.ReconcileRunId, reconcileId));
            }
            var trigger = $"test_no_same_{seed.Tenant.Id:N}";
            async Task DdlAsync(params string[] statements)
            {
                await using var db = fixture.CreateContext();
                foreach (var statement in statements) await db.Database.ExecuteSqlRawAsync(statement);
            }
            if (!keepSameRows)
                await DdlAsync($"CREATE FUNCTION {trigger}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'a same row was written'; END $f$",
                    $"CREATE TRIGGER {trigger} BEFORE INSERT OR UPDATE ON catalog.marketplace_comparison_rows FOR EACH ROW WHEN (NEW.\"TenantId\" = '{seed.Tenant.Id}'::uuid AND NEW.\"Outcome\" = 'SAME') EXECUTE FUNCTION {trigger}()");
            try
            {
                var pages = new List<IReadOnlyList<RemoteCatalogProduct>>
                {
                    // Safety under its stock code only (not the code the send addresses): "same", for now its compared listing.
                    new List<RemoteCatalogProduct> { RemoteCoded("OLD-S", "SC-SAFETY", null, 4m), Remote(seed.Higher.Barcode!, 2m) },
                    // Safety under its barcode takes the place; Lower differs.
                    new List<RemoteCatalogProduct> { Remote(seed.Safety.Barcode!, 4m), Remote(seed.Lower.Barcode!, 3m) },
                    // A weaker listing of Safety (a second listing), no stock in an answer, a listing the panel does not know.
                    new List<RemoteCatalogProduct> { RemoteCoded("DUP-S", "SC-SAFETY", null, 1m), Remote(seed.NoStock.Barcode!, null), Remote("869199999999", 9m) }
                };
                var settings = new Dictionary<string, string?> { ["MarketplaceSync:FullStockReconcile:Hourly:KeepSameRows"] = keepSameRows ? "true" : "false" };
                var cut = await RunJob(seed, runId, new ScriptedProductPort { Pages = pages, FailAtPage1 = new AdapterError(AdapterErrorClass.TransientNetwork, "NET", "ağ", null, null, null) }, clock, markJob: false, settings);
                Assert.Equal(JobCompletionKind.Retry, cut.Kind);
                Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Pages = pages }, clock, settings: settings)).Succeeded);
            }
            finally
            {
                if (!keepSameRows) await DdlAsync($"DROP TRIGGER IF EXISTS {trigger} ON catalog.marketplace_comparison_rows", $"DROP FUNCTION IF EXISTS {trigger}()");
            }
            return (seed, runId);
        }

        var (rowsSeed, rowsRun) = await ReadAsync(keepSameRows: true);
        var (asideSeed, asideRun) = await ReadAsync(keepSameRows: false);

        async Task<(string Counts, List<string> Rows, List<string> Read, List<string> Choices, int SameRows, int Kept)> TraceAsync(Seeded seed, Guid runId)
        {
            await using var db = fixture.CreateContext();
            var skus = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id).ToDictionaryAsync(x => x.Id, x => x.Sku);
            var comparison = await db.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
            var counts = $"{comparison.Status}|{comparison.PagesRead}|{comparison.ListingsRead}|{comparison.Same}|{comparison.Different}|{comparison.Unreadable}|{comparison.Unmatched}|{comparison.Missing}|{comparison.Skipped}|{comparison.PassiveOffer}|{comparison.SecondListing}|{comparison.NotApproved}|{comparison.Error}";
            string Related(string? ids) => ids is null ? "" : string.Join(',', ids.Split(',').Select(id => skus[Guid.Parse(id)]));
            var rows = (await db.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId && x.Outcome != MarketplaceComparisonOutcomes.Same).ToListAsync())
                .Select(x => $"{x.Outcome}|{x.Field}|{x.Direction}|{(x.VariantId is { } id ? skus[id] : "")}|{x.Sku}|{x.Barcode}|{x.Title}|{x.ModelCode}|{x.PanelValue}|{x.MarketplaceValue}|{x.Difference}|{x.Note}|{x.ExternalCode}|{Related(x.RelatedVariantIds)}|{x.Brand}|{x.Colour}|{x.Size}|{x.PrimaryRank}|{x.Cells}|{x.DifferingFields}")
                .Order(StringComparer.Ordinal).ToList();
            var read = await FullStockReconcileNightly.ReadRowsAsync(db, seed.Tenant.Id, runId, CancellationToken.None);
            string Cells(NightlyReadRow row) => string.Join(";", row.Cells.Select(cell => $"{cell.Field}:{cell.Outcome}:{cell.Panel}:{cell.Marketplace}:{cell.Note}"));
            var readText = read.Select(row => $"{skus[row.VariantId]}|{row.Outcome}|{Cells(row)}|{row.Note}").Order(StringComparer.Ordinal).ToList();
            var candidates = await db.ChannelOffers.AsNoTracking().Where(x => x.ConnectionId == seed.Connection.Id).Select(x => x.VariantId).ToListAsync();
            var choices = NightlyDiffPolicy.Select(read, candidates).Choices.Select(choice => $"{skus[choice.VariantId]}|{choice.Kind}|{choice.DiffFields}|{choice.Note}").Order(StringComparer.Ordinal).ToList();
            return (counts, rows, readText, choices,
                await db.MarketplaceComparisonRows.CountAsync(x => x.RunId == runId && x.Outcome == MarketplaceComparisonOutcomes.Same),
                await MarketplaceComparisonSameLedger.CountAsync(db, seed.Tenant.Id, runId, CancellationToken.None));
        }

        var before = await TraceAsync(rowsSeed, rowsRun);
        var after = await TraceAsync(asideSeed, asideRun);
        Assert.Equal(before.Counts, after.Counts);
        Assert.Equal(before.Rows, after.Rows);
        Assert.Equal(before.Read, after.Read);
        Assert.Equal(before.Choices, after.Choices);
        // Safety's earlier listing became its second listing; the weaker later one names the kept listing as the compared one.
        Assert.Equal(2, after.Rows.Count(row => row.StartsWith($"{MarketplaceComparisonOutcomes.SecondListing}|||SC-SAFETY|", StringComparison.Ordinal)));
        Assert.Contains(after.Rows, row => row.Contains("|OLD-S|", StringComparison.Ordinal) && row.Contains($"asıl ilan: {asideSeed.Safety.Barcode}", StringComparison.Ordinal));
        Assert.Contains(after.Rows, row => row.Contains("|DUP-S|", StringComparison.Ordinal) && row.Contains($"asıl ilan: {asideSeed.Safety.Barcode}", StringComparison.Ordinal));
        Assert.Contains(after.Read, row => row.StartsWith($"SC-SAFETY|{MarketplaceComparisonOutcomes.Same}|", StringComparison.Ordinal));
        Assert.Contains(after.Choices, choice => choice.StartsWith($"SC-SAFETY|{NightlyReadKinds.Same}|", StringComparison.Ordinal));
        Assert.Equal((1, 0), (before.SameRows, before.Kept));
        Assert.Equal((0, 1), (after.SameRows, after.Kept));

        // Once the cycle planned, nothing of them is left; the read keeps its count.
        await using (var db = fixture.CreateContext())
        {
            var run = await db.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.TenantId == asideSeed.Tenant.Id);
            run.Phase = FullStockReconcilePhases.Send;
            await FullStockReconcileHourly.DropSameRowsAsync(db, new ConfigurationBuilder().Build(), run, asideRun);
        }
        await using var check = fixture.CreateContext();
        Assert.Equal(0, await MarketplaceComparisonSameLedger.CountAsync(check, asideSeed.Tenant.Id, asideRun, CancellationToken.None));
        Assert.Equal(1, (await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == asideRun)).Same);
        Assert.True((await new MarketplaceComparisonService(check, new MovableClock(Start)).RunAsync(asideSeed.Tenant.Id, asideRun, CancellationToken.None)).Value!.SameRowsDropped);
    }

    private async Task<JobExecutionResult> RunJob(Seeded seed, Guid runId, ScriptedProductPort port, TimeProvider clock, bool markJob = true, Dictionary<string, string?>? settings = null)
    {
        await using var db = fixture.CreateContext();
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.JobDedupKey == $"comparison:{runId:N}");
        var configuration = new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" };
        foreach (var (key, value) in settings ?? []) configuration[key] = value;
        var processor = new MarketplaceJobProcessor(db, null!, null!, port, null!, null!, null!, null!, null!, null!, null!,
            new ConfigurationBuilder().AddInMemoryCollection(configuration).Build(), clock);
        var result = await processor.ProcessAsync(seed.Tenant.Id, seed.Connection.Id, job.JobType, job.PayloadJson, job.CorrelationId, CancellationToken.None, job.Id);
        if (!markJob) return result;
        await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, result.Succeeded ? JobStatus.Succeeded : JobStatus.Blocked));
        return result;
    }

    private static RemoteCatalogProduct Remote(string barcode, decimal? stock) =>
        new($"P-{barcode}", $"M-{barcode}", $"İlan {barcode}", "", null, null, null, null, [],
            [new RemoteCatalogVariant(barcode, barcode, barcode, $"M-{barcode}", new Dictionary<string, string>(), false, 120m, 150m, 20m, stock, "TRY", "{}")], "{}");

    private static Tenant NewTenant(string code)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Start, UpdatedAt = Start, Version = 1 };
        CreatedTenants.Add(tenant.Id);
        return tenant;
    }

    private static (Product Product, ProductVariant Variant) NewVariant(Tenant tenant, string sku, string barcode)
    {
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Ürün {sku}", Description = "Karşılaştırma testi", Status = ProductStatus.Active, CreatedAt = Start, UpdatedAt = Start };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), Barcode = barcode, BarcodeNormalized = barcode, OptionSignature = sku, CreatedAt = Start, UpdatedAt = Start };
        return (product, variant);
    }

    private sealed class MovableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public void Advance(TimeSpan by) => now = now.Add(by);
        public override DateTimeOffset GetUtcNow() => now;
    }

    // The marketplace: a whole-catalog read answers Catalog in one page; every other call is refused, so a run that
    // reached a write would fail.
    private sealed class ScriptedProductPort : IProductPort
    {
        // One page (Catalog), or several (Pages): the cursor is the next page's index.
        public IReadOnlyList<RemoteCatalogProduct> Catalog { get; init; } = [];
        public IReadOnlyList<IReadOnlyList<RemoteCatalogProduct>>? Pages { get; init; }
        // Called before a page is answered (its index): a test stops the run there or cuts the read.
        public Func<int, Task>? BeforePage { get; init; }
        public AdapterError? FailAtPage1 { get; init; }
        // The total each page names (by its index); without it every page names the listings of all pages.
        public IReadOnlyList<int?>? Totals { get; init; }
        // What the adapter says it could not read of the first page.
        public IReadOnlyList<AdapterPageIssue>? Issues { get; init; }
        public int Reads { get; private set; }
        public List<string?> Cursors { get; } = [];
        public List<ProductReadFilter> Filters { get; } = [];

        public async Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken)
        {
            Reads++;
            Cursors.Add(page.Cursor);
            Filters.Add(filter);
            var pages = Pages ?? [Catalog];
            var index = page.Cursor is null ? 0 : int.Parse(page.Cursor, System.Globalization.CultureInfo.InvariantCulture);
            if (BeforePage is not null) await BeforePage(index);
            if (index == 1 && FailAtPage1 is { } error) return AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Failure(error);
            var more = index + 1 < pages.Count;
            return AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(pages[index], more ? (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : null, more, Totals is { } totals ? totals[index] : pages.Sum(x => x.Count), index == 0 ? Issues : null));
        }

        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) => throw new NotSupportedException();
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
