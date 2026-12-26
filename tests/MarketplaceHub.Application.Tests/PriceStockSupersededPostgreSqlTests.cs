using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Audit of 6 Dec 2026, the price/stock write path against PostgreSQL:
// - COD-003: two sends of one offer whose answers come back in reverse order (the older one last) on every marketplace: the
//   older answer no longer leaves the newer value recorded as what the marketplace holds; its mark goes back to "not sent".
// - IND-001: that poll queues one follow-up dispatch in its own save, so the current value goes within one poll instead of
//   the 15-minute catch-up scan; never while another send of the offer still waits for its answer, never twice for one poll,
//   never with the automatic writes off.
// - IND-007: an unclear request's open effect record is closed SUPERSEDED once later sends of the same offers are confirmed
//   for every field it carried.
// The marketplace below is scripted; all codes and quantities are made up.
[Collection("postgres-integration")]
public sealed class PriceStockSupersededPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;
    private const string Barcode = "869300000001";
    private const string Sku = "SP-1";

    private sealed record Seed(GoldenRun Run, Guid ProductId, Guid VariantId, Guid OfferId);

    // One product with one variant on a connection of the platform, stock 5 at projection 1, external writes on, the automatic
    // price and stock policies on (and PTT AVM's manual one), nothing sent yet.
    private async Task<Seed> SeedAsync(string platform)
    {
        var run = new GoldenRun(fixture, platform) { ConnectionSettingsJson = "{\"ExternalWritesEnabled\":true}" };
        run.Settings["FeatureFlags:ExternalWrites"] = "true";
        Guid productId = Guid.Empty, variantId = Guid.Empty, offerId = Guid.Empty;
        await run.SeedAsync(db =>
        {
            var product = new Product { Id = run.NewId(), TenantId = run.Tenant.Id, Title = "Gönderim sırası ürünü", Description = "test", Status = ProductStatus.Active, CreatedAt = Start, UpdatedAt = Start };
            productId = product.Id;
            db.Products.Add(product);
            if (platform == "PTTAVM")
                db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, ProductId = product.Id, ExternalId = "SP-MODEL", ExternalCode = "SP-MODEL" });
            var variant = new ProductVariant { Id = run.NewId(), TenantId = run.Tenant.Id, ProductId = product.Id, Sku = Sku, SkuNormalized = Sku, Barcode = Barcode, BarcodeNormalized = Barcode, ModelCode = "SP-MODEL", OptionSignature = "Renk=Siyah|Beden=S", CreatedAt = Start, UpdatedAt = Start };
            variantId = variant.Id;
            db.ProductVariants.Add(variant);
            db.InventoryItems.Add(new InventoryItem { Id = run.NewId(), TenantId = run.Tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 5m, Available = 5m, ProjectionVersion = 1 });
            var offer = new ChannelOffer { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, VariantId = variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" };
            offerId = offer.Id;
            db.ChannelOffers.Add(offer);
            var externalId = platform switch { "HEPSIBURADA" => "HBV00001SUPERSEDED", "SHOPIFY" => "gid://shopify/ProductVariant/80001", _ => Barcode };
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, VariantId = variant.Id, ExternalId = externalId, ExternalBarcode = Barcode, ExternalSku = Sku, Version = 1 });
            foreach (var policy in new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock, MarketplaceExternalWritePolicies.Manual })
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, ResourceType = policy, IntervalSeconds = 0, Enabled = true, UserDefined = true });
        });
        return new(run, productId, variantId, offerId);
    }

    // A scripted marketplace: every request gets its own operation id; an operation answers IN_PROGRESS until released,
    // then COMPLETED with the line applied (Hepsiburada lists only refused lines, so its answer is empty).
    private sealed class Marketplace
    {
        private readonly HashSet<string> released = new(StringComparer.Ordinal);
        // Operations whose line Trendyol refuses for its price (the reason given).
        public Dictionary<string, string> RefusedForPrice { get; } = new(StringComparer.Ordinal);
        public List<string> Operations { get; } = [];
        public List<string> Bodies { get; } = [];
        // The next push is refused with Trendyol's 15-minute repeat answer (the request was not taken).
        public bool RefuseNextAsRepeat { get; set; }
        // The code the answer names a line by (the variant's Trendyol code).
        public string AnswerBarcode { get; set; } = Barcode;
        // Operations answered with a line of their own (a Shopify send cut off part-way).
        public Dictionary<string, RemoteOperationLine> LineAnswers { get; } = new(StringComparer.Ordinal);
        // Every later operation answered with this line (a lasting cut).
        public RemoteOperationLine? EveryLine { get; set; }
        // Added to the time a request is taken at, for a test that moves its clock on between sends.
        public TimeSpan Later { get; set; }
        public int RepeatRefusals { get; private set; }
        public GoldenMarketplace Port { get; } = new();

        public Marketplace(string platform)
        {
            Port.Answers["inventory.Push"] = args =>
            {
                var json = (string)args[0]!;
                if (RefuseNextAsRepeat)
                {
                    RefuseNextAsRepeat = false;
                    RepeatRefusals++;
                    return AdapterResult<RemoteOperationRef>.Failure(Infrastructure.Adapters.Trendyol.ErrorMapping.TrendyolErrorMapper.RepeatRequest(System.Net.HttpStatusCode.BadRequest, "15 dakika boyunca aynı isteği tekrarlı olarak atamazsınız!", null)!);
                }
                Bodies.Add(json);
                var number = Operations.Count + 1;
                string id;
                if (platform == "PAZARAMA")
                {
                    var (price, stock) = PazaramaBatchMapper.PayloadCodeLists(json);
                    var parts = new List<string>();
                    if (price.Count > 0) parts.Add($"p:op{number}p:{price.Count}:0");
                    if (stock.Count > 0) parts.Add($"s:op{number}s:{stock.Count}:0");
                    id = string.Join('|', parts);
                }
                else id = $"op-{number}";
                Operations.Add(id);
                return AdapterResult<RemoteOperationRef>.Success(new(id, "PRICE_INVENTORY", Start.AddMinutes(number) + Later));
            };
            Port.Answers["products.GetOperation"] = args =>
            {
                var id = (string)args[0]!;
                if (!released.Contains(id)) return AdapterResult<RemoteOperationStatus>.Success(new(id, "IN_PROGRESS", []));
                if (RefusedForPrice.TryGetValue(id, out var reason))
                    return AdapterResult<RemoteOperationStatus>.Success(new(id, "COMPLETED", [new(AnswerBarcode, false, null, "TRENDYOL_LINE_REJECTED", false, "FAILED", [reason])]));
                if ((LineAnswers.TryGetValue(id, out var own) ? own : EveryLine) is { } answered)
                    return AdapterResult<RemoteOperationStatus>.Success(new(id, "COMPLETED", [answered]));
                // PTT AVM answers per product (the code its import linked), the others per barcode.
                IReadOnlyList<RemoteOperationLine> lines = platform == "HEPSIBURADA" ? [] : [new(platform == "PTTAVM" ? "SP-MODEL" : AnswerBarcode, true, null, null, false)];
                return AdapterResult<RemoteOperationStatus>.Success(new(id, "COMPLETED", lines));
            };
        }

        public void Release(int operation) => released.Add(Operations[operation - 1]);
    }

    private async Task SetStockAsync(Seed seed, decimal available, long projection)
    {
        await using var db = fixture.CreateContext();
        await db.InventoryItems.Where(x => x.VariantId == seed.VariantId && x.LocationCode == "MAIN")
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Available, available).SetProperty(x => x.OnHand, available).SetProperty(x => x.ProjectionVersion, projection));
    }

    // The job a user's "Platformlarda Güncelle" queues, built by the panel's own composer now.
    private async Task<Guid> QueueManualSendAsync(Seed seed)
    {
        var run = seed.Run;
        var jobId = run.NewId();
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        var draft = await new PriceInventoryComposer(db).BuildAsync(run.Tenant.Id, run.Connection.Id, new() { ProductId = seed.ProductId }, CancellationToken.None);
        Assert.True(draft.Succeeded, draft.Error?.Code);
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(jobId, run.Connection.Id, "SUBMIT", draft.Value!.PayloadHash, draft.Value.PayloadJson, draft.Value.Lines, null, null, ProductId: seed.ProductId, Manual: true));
        db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"superseded-test:{jobId:N}", EffectIdempotencyKey = $"price-inventory:{jobId:N}", Status = JobStatus.Leased, AvailableAt = Start, CorrelationId = "test", CreatedAt = Start, Version = 1 }.Stamped());
        await db.SaveChangesAsync();
        return jobId;
    }

    // One run of a job with the payload its last run left on it.
    private async Task<JobExecutionResult> RunOnceAsync(Seed seed, Marketplace marketplace, Guid jobId, string label)
    {
        IntegrationJob job;
        await using (var db = fixture.CreateContext())
            job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
        seed.Run.Clock.Advance(TimeSpan.FromSeconds(30));
        return await seed.Run.RunAsync(label, job.JobType, marketplace.Port, job.PayloadJson, job.Id);
    }

    private async Task<ChannelOffer> OfferAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == seed.OfferId);
    }

    private async Task<List<IntegrationJob>> JobsAsync(Seed seed, string jobType)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == jobType).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync();
    }

    // The follow-up dispatches the polls queued (IND-001), not the panel's own changes.
    private async Task<List<IntegrationJob>> FollowUpsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.StockProjectionDispatch && x.JobDedupKey.StartsWith("stock-superseded:"))
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync();
    }

    private static List<PriceInventoryPushLine> Lines(IntegrationJob job) => JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson)!.Lines.ToList();

    // Runs the follow-up dispatch, then the send it queued until its answer is recorded. Returns the send's line.
    private async Task<PriceInventoryPushLine> RunFollowUpAsync(Seed seed, Marketplace marketplace, IntegrationJob dispatch)
    {
        var before = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Select(x => x.Id).ToHashSet();
        Assert.True((await RunOnceAsync(seed, marketplace, dispatch.Id, "follow-up-dispatch")).Succeeded);
        var send = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => !before.Contains(x.Id));
        Assert.Equal(PriceStockSendTriggers.Automatic, JsonSerializer.Deserialize<PriceInventoryJobPayload>(send.PayloadJson)!.Trigger);
        // The send keeps the place of the dispatch that made it.
        Assert.Equal(dispatch.Priority, send.Priority);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, send.Id, "follow-up-submit")).Kind);
        marketplace.Release(marketplace.Operations.Count);
        Assert.True((await RunOnceAsync(seed, marketplace, send.Id, "follow-up-poll")).Succeeded);
        return Assert.Single(Lines(send));
    }

    public static TheoryData<string> Platforms => new() { "TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY" };

    // J1 carries 5 (projection 1) and waits; the stock becomes 4 (projection 2) and J2 carries it; J2's answer comes first, then
    // J1's. Which one the marketplace applied last is not known, so 4 goes once more, by itself and at once.
    [PostgreSqlTheory]
    [MemberData(nameof(Platforms))]
    public async Task TwoSendsAnsweredInReverseOrder_SetTheOlderMarkBack_AndOneFollowUpSendsTheCurrentStock(string platform)
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync(platform);
        var marketplace = new Marketplace(platform);
        var j1 = await QueueManualSendAsync(seed);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, j1, "j1-submit")).Kind);
        await SetStockAsync(seed, 4m, 2);
        var j2 = await QueueManualSendAsync(seed);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, j2, "j2-submit")).Kind);
        marketplace.Release(2);
        var j2Poll = await RunOnceAsync(seed, marketplace, j2, "j2-poll");
        Assert.True(j2Poll.Succeeded, $"{j2Poll.Kind} {j2Poll.ErrorCode} {j2Poll.ErrorSummary}");
        var afterJ2 = await OfferAsync(seed);
        Assert.Equal((2L, 4m), (afterJ2.LastStockProjectionVersion, afterJ2.LastSentQuantity));
        Assert.Empty(await JobsAsync(seed, MarketplaceJobTypes.StockProjectionDispatch));

        marketplace.Release(1);
        Assert.True((await RunOnceAsync(seed, marketplace, j1, "j1-poll")).Succeeded);
        var afterJ1 = await OfferAsync(seed);
        // The marketplace may hold 5: the stock mark says "not sent" and the confirmed value is the one J1 carried.
        Assert.Null(afterJ1.LastStockProjectionVersion);
        Assert.Equal(5m, afterJ1.LastSentQuantity);
        var dispatch = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.StockProjectionDispatch));
        Assert.Equal(StockProjectionOutboxPolicy.SupersededDedupKey(seed.Run.Connection.Id, seed.VariantId, j1), dispatch.JobDedupKey);
        Assert.Equal(StockProjectionOutboxPolicy.SupersededSourceEvent(j1), JsonDocument.Parse(dispatch.PayloadJson).RootElement.GetProperty("sourceEventId").GetString());
        // The marketplace may hold 5 while the panel has 4: a decrease, ahead of the price edits (owner, 16 Dec 2026); no order
        // took the unit, so not ahead of a sale (17 Dec 2026).
        Assert.Equal(JobPriorityPolicy.Writes, dispatch.Priority);

        // The same answer read again (a retried poll) queues nothing more.
        await RunOnceAsync(seed, marketplace, j1, "j1-poll-again");
        Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.StockProjectionDispatch));

        var sent = await RunFollowUpAsync(seed, marketplace, dispatch);
        Assert.Equal((4m, false, 2L), (sent.Quantity, sent.QuantityOmitted, sent.ProjectionVersion));
        var settled = await OfferAsync(seed);
        Assert.Equal((2L, 4m), (settled.LastStockProjectionVersion, settled.LastSentQuantity));
        // The follow-up's own answer was current: no further dispatch.
        Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.StockProjectionDispatch));
    }

    // The same two answers in reverse order, the unit taken by an order: the correction lowers what a sale lowered, so it goes
    // ahead of every other decrease (17 Dec 2026). An order taken before the stale send was queued was in its values already
    // and is no cause of the correction.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", true)]
    [InlineData("PAZARAMA", true)]
    [InlineData("PAZARAMA", false)]
    public async Task ALateAnswersCorrectionOfASale_TakesTheSalesPlace(string platform, bool soldAfterTheStaleSend)
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync(platform);
        var marketplace = new Marketplace(platform);
        var j1 = await QueueManualSendAsync(seed);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, j1, "j1-submit")).Kind);
        await SetStockAsync(seed, 4m, 2);
        await RecordOrderTookAUnitAsync(seed, soldAfterTheStaleSend ? Start.AddSeconds(1) : Start.AddMinutes(-1));
        var j2 = await QueueManualSendAsync(seed);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, j2, "j2-submit")).Kind);
        marketplace.Release(2);
        Assert.True((await RunOnceAsync(seed, marketplace, j2, "j2-poll")).Succeeded);
        marketplace.Release(1);
        Assert.True((await RunOnceAsync(seed, marketplace, j1, "j1-poll")).Succeeded);

        var dispatch = Assert.Single(await FollowUpsAsync(seed));
        Assert.Equal(soldAfterTheStaleSend ? JobPriorityPolicy.Realtime : JobPriorityPolicy.Writes, dispatch.Priority);
        var sent = await RunFollowUpAsync(seed, marketplace, dispatch);
        Assert.Equal(4m, sent.Quantity);
    }

    // The stock row an order read writes when it takes a unit (OrderIngestionService.OrderLineSource), recorded at the time given.
    private async Task RecordOrderTookAUnitAsync(Seed seed, DateTimeOffset at)
    {
        await using var db = fixture.CreateContext();
        var item = await db.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == seed.VariantId && x.LocationCode == "MAIN");
        var key = $"order-stock-received:{item.Id:N}:{Guid.NewGuid():N}";
        db.StockLedgerEntries.Add(new StockLedgerEntry
        {
            Id = seed.Run.NewId(),
            TenantId = seed.Run.Tenant.Id,
            InventoryItemId = item.Id,
            MovementType = ProductActivityTypes.OrderReceived,
            QuantityDelta = -1m,
            SourceType = "ORDER_LINE",
            SourceId = "line-1",
            SourceEventId = key,
            IdempotencyKey = key,
            OccurredAt = at,
            RecordedAt = at,
            CorrelationId = "order:test"
        });
        await db.SaveChangesAsync();
    }

    // The follow-up of a late answer goes ahead of the queue only when it lowers what the marketplace may hold: more stock
    // than the answer carried, or a price alone, waits as any other change. Pazarama records its answers on a path of its own.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", "more-stock")]
    [InlineData("TRENDYOL", "price-only")]
    [InlineData("PAZARAMA", "more-stock")]
    [InlineData("PAZARAMA", "price-only")]
    public async Task AFollowUpThatCarriesMoreStockOrOnlyThePrice_WaitsInTheQueue(string platform, string change)
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync(platform);
        var marketplace = new Marketplace(platform);
        var j1 = await QueueManualSendAsync(seed);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, j1, "j1-submit")).Kind);
        if (change == "more-stock") await SetStockAsync(seed, 6m, 2);
        else
        {
            await using var db = fixture.CreateContext();
            await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SalePrice, 110m).SetProperty(x => x.PriceVersion, 2L));
        }
        var j2 = await QueueManualSendAsync(seed);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, j2, "j2-submit")).Kind);
        marketplace.Release(2);
        Assert.True((await RunOnceAsync(seed, marketplace, j2, "j2-poll")).Succeeded);
        marketplace.Release(1);
        Assert.True((await RunOnceAsync(seed, marketplace, j1, "j1-poll")).Succeeded);

        var dispatch = Assert.Single(await FollowUpsAsync(seed));
        Assert.Equal(JobPriorityPolicy.Interactive, dispatch.Priority);
        var sent = await RunFollowUpAsync(seed, marketplace, dispatch);
        Assert.Equal(change == "more-stock" ? (6m, 120m) : (5m, 110m), (sent.Quantity, sent.SalePrice));
    }

    // The follow-up's values already wait in the queue behind the price edits (another change's dispatch queued them after the
    // late answer): that job absorbs the follow-up, as before, and takes its place ahead of the queue.
    [PostgreSqlFact]
    public async Task AWaitingSendThatAbsorbsADecreasesFollowUp_IsRaised()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("PAZARAMA");
        var marketplace = new Marketplace("PAZARAMA");
        var j1 = await QueueManualSendAsync(seed);
        await RunOnceAsync(seed, marketplace, j1, "j1-submit");
        await SetStockAsync(seed, 4m, 2);
        var j2 = await QueueManualSendAsync(seed);
        await RunOnceAsync(seed, marketplace, j2, "j2-submit");
        marketplace.Release(2);
        Assert.True((await RunOnceAsync(seed, marketplace, j2, "j2-poll")).Succeeded);
        marketplace.Release(1);
        Assert.True((await RunOnceAsync(seed, marketplace, j1, "j1-poll")).Succeeded);
        var followUp = Assert.Single(await FollowUpsAsync(seed));

        var before = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Select(x => x.Id).ToHashSet();
        await RunDispatchAsync(seed, marketplace, "another-change");
        var waiting = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => !before.Contains(x.Id));
        Assert.Equal((4m, JobPriorityPolicy.Interactive), (Assert.Single(Lines(waiting)).Quantity, waiting.Priority));

        Assert.True((await RunOnceAsync(seed, marketplace, followUp.Id, "follow-up-dispatch")).Succeeded);
        var absorbed = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => !before.Contains(x.Id));
        Assert.Equal((waiting.Id, JobStatus.Pending, JobPriorityPolicy.Writes), (absorbed.Id, absorbed.Status, absorbed.Priority));
    }

    // Trendyol confirmed 4 (projection 1); a cancellation makes it 5 and that send waits for its answer; an order makes it 4
    // again and the dispatch settles 4 without a request (it is the confirmed value). The late answer of the 5 then queues the
    // follow-up that sends 4, instead of leaving Trendyol on 5 until the catch-up scan. With the automatic writes switched off
    // meanwhile, nothing is queued (the mark still says "not sent").
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Trendyol_ALateAnswerAfterAnEqualValueWasSettled_QueuesOneFollowUp_OnlyWhileTheWritesAreOpen(bool writesOpenAtAnswer)
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        await ConfirmAsync(seed, 4m, projection: 1);
        await SetStockAsync(seed, 4m, 1);

        await SetStockAsync(seed, 5m, 2);
        await RunDispatchAsync(seed, marketplace, "cancel");
        var jA = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync));
        Assert.Equal(5m, Assert.Single(Lines(jA)).Quantity);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, jA.Id, "a-submit")).Kind);
        await SetStockAsync(seed, 4m, 3);
        await RunDispatchAsync(seed, marketplace, "order");
        Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync));
        Assert.Equal(3L, (await OfferAsync(seed)).LastStockProjectionVersion);

        if (!writesOpenAtAnswer)
        {
            await using var db = fixture.CreateContext();
            await db.ConnectionSyncPolicies.Where(x => x.ConnectionId == seed.Run.Connection.Id && x.ResourceType == MarketplaceExternalWritePolicies.Stock).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Enabled, false));
        }
        marketplace.Release(1);
        Assert.True((await RunOnceAsync(seed, marketplace, jA.Id, "a-poll")).Succeeded);
        var offer = await OfferAsync(seed);
        Assert.Equal(((long?)null, 5m), (offer.LastStockProjectionVersion, offer.LastSentQuantity));
        var followUps = await FollowUpsAsync(seed);
        if (!writesOpenAtAnswer)
        {
            Assert.Empty(followUps);
            return;
        }
        var sent = await RunFollowUpAsync(seed, marketplace, Assert.Single(followUps));
        Assert.Equal((4m, 3L), (sent.Quantity, sent.ProjectionVersion));
        Assert.Equal((3L, 4m), ((await OfferAsync(seed)).LastStockProjectionVersion, (await OfferAsync(seed)).LastSentQuantity));
    }

    // In-flight guard: 5 (J_A) and then 3 (J_B) wait for their answers, and 4 is settled without a request. J_A's stale answer
    // queues nothing while J_B still waits (J_B's poll decides); J_B's stale answer, with nothing else on its way, queues the
    // one follow-up that sends 4.
    [PostgreSqlFact]
    public async Task Trendyol_AStaleAnswerQueuesNothingWhileAnotherSendOfTheOfferWaits()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        await ConfirmAsync(seed, 4m, projection: 1);
        await SetStockAsync(seed, 4m, 1);
        await SetStockAsync(seed, 5m, 2);
        var jA = await QueueManualSendAsync(seed);
        await RunOnceAsync(seed, marketplace, jA, "a-submit");
        await SetStockAsync(seed, 3m, 3);
        var jB = await QueueManualSendAsync(seed);
        await RunOnceAsync(seed, marketplace, jB, "b-submit");
        await SetStockAsync(seed, 4m, 4);
        await RunDispatchAsync(seed, marketplace, "order");
        Assert.Equal(4L, (await OfferAsync(seed)).LastStockProjectionVersion);

        marketplace.Release(1);
        Assert.True((await RunOnceAsync(seed, marketplace, jA, "a-poll")).Succeeded);
        Assert.Empty(await FollowUpsAsync(seed));
        marketplace.Release(2);
        Assert.True((await RunOnceAsync(seed, marketplace, jB, "b-poll")).Succeeded);
        var followUp = Assert.Single(await FollowUpsAsync(seed));
        Assert.Equal(StockProjectionOutboxPolicy.SupersededDedupKey(seed.Run.Connection.Id, seed.VariantId, jB), followUp.JobDedupKey);
        Assert.Equal(4m, (await RunFollowUpAsync(seed, marketplace, followUp)).Quantity);
    }

    // IND-007: a dead send whose answer never became clear left its effect record open (and the sweep's notice when it closed
    // it unresolved). A later confirmed send of the same offer for every field it carried closes both as superseded; a record
    // whose job may still run is left to that job.
    [PostgreSqlFact]
    public async Task AConfirmedLaterSend_ClosesTheOpenEffectOfADeadUnclearSendOfTheSameOffer()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        var dead = await QueueManualSendAsync(seed);
        var retrying = await QueueManualSendAsync(seed);
        Guid deadEffect, retryingEffect;
        await using (var db = fixture.CreateContext())
        {
            await db.IntegrationJobs.Where(x => x.Id == dead).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Dead).SetProperty(x => x.LastErrorCode, "PRICE_INVENTORY_OUTCOME_UNKNOWN").SetProperty(x => x.CompletedAt, Start));
            await db.IntegrationJobs.Where(x => x.Id == retrying).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.RetryScheduled));
            var unresolved = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, EffectType = MarketplaceJobTypes.PriceInventorySync, IdempotencyKey = $"price-inventory:{dead:N}", CreatedAt = Start.AddMinutes(-30), SentAt = Start.AddMinutes(-30), CompletedAt = Start.AddMinutes(-1), Outcome = ExternalEffectReconcilePolicy.UnresolvedOutcome };
            var open = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, EffectType = MarketplaceJobTypes.PriceInventorySync, IdempotencyKey = $"price-inventory:{retrying:N}", CreatedAt = Start.AddMinutes(-30), SentAt = Start.AddMinutes(-30) };
            (deadEffect, retryingEffect) = (unresolved.Id, open.Id);
            db.ExternalEffectRecords.AddRange(unresolved, open);
            db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, DedupeKey = $"external-effect:{unresolved.Id}", Code = "EXTERNAL_EFFECT_UNRESOLVED", Summary = "test", Status = IssueStatus.Open, FirstSeenAt = Start.AddMinutes(-1), LastSeenAt = Start.AddMinutes(-1) });
            await db.SaveChangesAsync();
        }

        var later = await QueueManualSendAsync(seed);
        await RunOnceAsync(seed, marketplace, later, "later-submit");
        marketplace.Release(1);
        Assert.True((await RunOnceAsync(seed, marketplace, later, "later-poll")).Succeeded);

        await using var check = fixture.CreateContext();
        var closed = await check.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.Id == deadEffect);
        Assert.Equal(ExternalEffectReconcilePolicy.SupersededOutcome, closed.Outcome);
        Assert.Equal(IssueStatus.Resolved, (await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.DedupeKey == $"external-effect:{deadEffect}")).Status);
        var stillOpen = await check.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.Id == retryingEffect);
        Assert.Equal(((DateTimeOffset?)null, (string?)null), (stillOpen.CompletedAt, stillOpen.Outcome));
    }

    // The values Trendyol last confirmed for the barcode, with every mark current (projection given, the price as sent).
    private async Task ConfirmAsync(Seed seed, decimal quantity, long projection)
    {
        await using var db = fixture.CreateContext();
        var offer = await db.ChannelOffers.SingleAsync(x => x.Id == seed.OfferId);
        offer.LastSentCode = Barcode;
        offer.LastSentQuantity = quantity;
        offer.LastSentSalePrice = PriceInventoryComposer.OutboundSalePrice(offer);
        offer.LastSentListPrice = PriceInventoryComposer.OutboundListPrice(offer);
        offer.LastSentAt = Start.AddHours(-1);
        offer.LastPriceHash = PriceInventoryComposer.StandardPriceHash(offer);
        offer.LastStockProjectionVersion = projection;
        await db.SaveChangesAsync();
    }

    // An automatic stock dispatch for the variant (a change in the panel), run once.
    private async Task RunDispatchAsync(Seed seed, Marketplace marketplace, string label)
    {
        var payload = JsonSerializer.Serialize(new { variantId = seed.VariantId, sourceEventId = $"manual:{label}" });
        seed.Run.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True((await seed.Run.RunAsync(label, MarketplaceJobTypes.StockProjectionDispatch, marketplace.Port, payload, seed.Run.NewId())).Succeeded);
    }

    // What the queue does with a job after its run (the harness runs jobs without the queue).
    private async Task MarkAsync(Seed seed, Guid jobId, JobStatus status)
    {
        var at = seed.Run.Clock.GetUtcNow();
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status).SetProperty(x => x.CompletedAt, status == JobStatus.Succeeded ? at : null));
    }

    // A manual send run to its confirmed answer.
    private async Task<Guid> SendConfirmedAsync(Seed seed, Marketplace marketplace, string label)
    {
        var job = await QueueManualSendAsync(seed);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, job, $"{label}-submit")).Kind);
        marketplace.Release(marketplace.Operations.Count);
        Assert.True((await RunOnceAsync(seed, marketplace, job, $"{label}-poll")).Succeeded);
        await MarkAsync(seed, job, JobStatus.Succeeded);
        return job;
    }

    // Review of 7 Dec 2026 (IND-001 as the audit drew it): 5 is confirmed; J1 carries 6 and waits; an order makes it 4 and the
    // REAL automatic dispatch queues J2 (4) under the values' own dedup key; J2's answer comes first and J2 succeeds; J1's
    // comes last. Returns J1 (answered) and J2. `beforeJ1Answer` runs just before J1's answer is read.
    private async Task<(Guid J1, IntegrationJob J2)> ReverseOrderWithAnAutomaticNewerSendAsync(Seed seed, Marketplace marketplace, Func<Task>? beforeJ1Answer = null)
    {
        await SendConfirmedAsync(seed, marketplace, "j0");
        await SetStockAsync(seed, 6m, 2);
        var j1 = await QueueManualSendAsync(seed);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, j1, "j1-submit")).Kind);
        var j1Operation = marketplace.Operations.Count;
        await SetStockAsync(seed, 4m, 3);
        await RunDispatchAsync(seed, marketplace, "order");
        var j2 = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey.StartsWith("price-inventory:", StringComparison.Ordinal));
        Assert.Equal(4m, Assert.Single(Lines(j2)).Quantity);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, j2.Id, "j2-submit")).Kind);
        marketplace.Release(marketplace.Operations.Count);
        Assert.True((await RunOnceAsync(seed, marketplace, j2.Id, "j2-poll")).Succeeded);
        await MarkAsync(seed, j2.Id, JobStatus.Succeeded);
        if (beforeJ1Answer is not null) await beforeJ1Answer();
        marketplace.Release(j1Operation);
        var answer = await RunOnceAsync(seed, marketplace, j1, "j1-poll");
        // A passive connection refuses the poll itself (the answer is read once it is active again).
        if (beforeJ1Answer is null) Assert.True(answer.Succeeded);
        await MarkAsync(seed, j1, answer.Succeeded ? JobStatus.Succeeded : JobStatus.Blocked);
        return (j1, j2);
    }

    // (a) exactly one follow-up request goes out, with 4; (b) the same stale answer read twice and the follow-up dispatch run
    // twice still give one; (d) the 15-minute catch-up scan afterwards sends nothing more. Trendyol refuses the identical body
    // within 15 minutes as a whole request: the send waits out the window and goes then.
    [PostgreSqlTheory]
    [MemberData(nameof(Platforms))]
    public async Task AFollowUpAfterAnAutomaticNewerSendThatSucceededFirst_SendsTheCurrentStockOnce(string platform)
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync(platform);
        var marketplace = new Marketplace(platform);
        var (j1, j2) = await ReverseOrderWithAnAutomaticNewerSendAsync(seed, marketplace);
        Assert.Equal(((long?)null, 6m), ((await OfferAsync(seed)).LastStockProjectionVersion, (await OfferAsync(seed)).LastSentQuantity));
        await RunOnceAsync(seed, marketplace, j1, "j1-poll-again");
        var dispatch = Assert.Single(await FollowUpsAsync(seed));

        var pushesBefore = marketplace.Operations.Count;
        Assert.True((await RunOnceAsync(seed, marketplace, dispatch.Id, "follow-up-dispatch")).Succeeded);
        Assert.True((await RunOnceAsync(seed, marketplace, dispatch.Id, "follow-up-dispatch-again")).Succeeded);
        var send = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey.Contains(PriceInventoryOutboxPolicy.SupersededMarker, StringComparison.Ordinal));
        Assert.Equal(PriceInventoryOutboxPolicy.SupersededSendDedupKey(j2.JobDedupKey, j1), send.JobDedupKey);
        Assert.Equal(4m, Assert.Single(Lines(send)).Quantity);

        if (platform == "TRENDYOL")
        {
            marketplace.RefuseNextAsRepeat = true;
            var refused = await RunOnceAsync(seed, marketplace, send.Id, "follow-up-repeat");
            Assert.Equal((JobCompletionKind.Retry, "TRENDYOL_REPEAT_REQUEST_WAIT", (TimeSpan?)TimeSpan.FromMinutes(15)), (refused.Kind, refused.ErrorCode, refused.RetryAfter));
            Assert.Equal(1, marketplace.RepeatRefusals);
            seed.Run.Clock.Advance(TimeSpan.FromMinutes(15));
        }
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, send.Id, "follow-up-submit")).Kind);
        marketplace.Release(marketplace.Operations.Count);
        Assert.True((await RunOnceAsync(seed, marketplace, send.Id, "follow-up-poll")).Succeeded);
        await MarkAsync(seed, send.Id, JobStatus.Succeeded);
        Assert.Equal(pushesBefore + 1, marketplace.Operations.Count);
        Assert.Equal((3L, 4m), ((await OfferAsync(seed)).LastStockProjectionVersion, (await OfferAsync(seed)).LastSentQuantity));

        // (d) the catch-up scan and the follow-up dispatch once more: nothing more goes.
        var sends = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count;
        await using (var db = fixture.CreateContext())
        {
            db.IntegrationJobs.Add(new IntegrationJob { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, JobType = MarketplaceJobTypes.StockReconciliation, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"scheduled:stock-reconcile-short:{Guid.NewGuid():N}", EffectIdempotencyKey = $"e-{Guid.NewGuid():N}", Status = JobStatus.Pending, AvailableAt = Start, CorrelationId = "t", CreatedAt = Start, Version = 1 }.Stamped());
            await db.SaveChangesAsync();
        }
        var round = (await JobsAsync(seed, MarketplaceJobTypes.StockReconciliation)).Single();
        Assert.True((await RunOnceAsync(seed, marketplace, round.Id, "catch-up")).Succeeded);
        Assert.True((await RunOnceAsync(seed, marketplace, dispatch.Id, "follow-up-dispatch-late")).Succeeded);
        Assert.Equal(sends, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count);
        Assert.Equal(pushesBefore + 1, marketplace.Operations.Count);
    }

    // (c) with the automatic writes switched off when J1's answer comes: no follow-up.
    [PostgreSqlFact]
    public async Task NoFollowUpWhileTheWritesAreOff()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        await ReverseOrderWithAnAutomaticNewerSendAsync(seed, marketplace, async () =>
        {
            await using var db = fixture.CreateContext();
            await db.ConnectionSyncPolicies.Where(x => x.ConnectionId == seed.Run.Connection.Id && x.ResourceType == MarketplaceExternalWritePolicies.Stock).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Enabled, false));
        });
        Assert.Empty(await FollowUpsAsync(seed));
    }

    // The follow-up's own gate (StockProjectionOutbox.EnqueueSupersededAsync), run for real: an ACTIVE or VERIFIED connection
    // with its automatic writes open gets one dispatch; a PASSIVE one, one with the writes off, or an inactive offer gets none.
    [PostgreSqlTheory]
    [InlineData("ACTIVE", true, true, true)]
    [InlineData("VERIFIED", true, true, true)]
    [InlineData("PASSIVE", true, true, false)]
    [InlineData("ACTIVE", false, true, false)]
    [InlineData("ACTIVE", true, false, false)]
    public async Task TheFollowUpGate_QueuesOnlyForAnOperationalConnectionWithOpenWritesAndAnActiveOffer(string connectionStatus, bool writesOpen, bool offerActive, bool queued)
    {
        var seed = await SeedAsync("TRENDYOL");
        await using (var db = fixture.CreateContext())
        {
            await db.PlatformConnections.Where(x => x.Id == seed.Run.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, connectionStatus));
            if (!writesOpen) await db.ConnectionSyncPolicies.Where(x => x.ConnectionId == seed.Run.Connection.Id && x.ResourceType == MarketplaceExternalWritePolicies.Price).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Enabled, false));
            if (!offerActive) await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "PASSIVE"));
        }
        var polled = Guid.CreateVersion7();
        await using (var db = fixture.CreateContext())
        {
            await StockProjectionOutbox.EnqueueSupersededAsync(db, seed.Run.Tenant.Id, seed.Run.Connection.Id, polled, [seed.VariantId], Start, CancellationToken.None);
            await db.SaveChangesAsync();
        }
        Assert.Equal(queued ? 1 : 0, (await FollowUpsAsync(seed)).Count);
    }

    // Review of 7 Dec 2026, item 1: J2 was submitted before the stale answer but its completion is written after it (the
    // queue writes it after the handler). It must not count as a later send: the follow-up still goes.
    [PostgreSqlFact]
    public async Task ANewerSendSubmittedBeforeTheStaleAnswer_DoesNotAbsorbTheFollowUp_EvenIfItsCompletionIsWrittenLater()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        var (_, j2) = await ReverseOrderWithAnAutomaticNewerSendAsync(seed, marketplace);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == j2.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CompletedAt, Start.AddDays(1)));
        Assert.True((await RunOnceAsync(seed, marketplace, Assert.Single(await FollowUpsAsync(seed)).Id, "follow-up-dispatch")).Succeeded);
        Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey.Contains(PriceInventoryOutboxPolicy.SupersededMarker, StringComparison.Ordinal));
    }

    // Item 2: a queued job of the same values that leaves the stock out (price only) does not absorb a follow-up that sends the
    // stock (its rebuild at SUBMIT would end superseded, and the stock would wait for the catch-up scan).
    [PostgreSqlFact]
    public async Task AQueuedPriceOnlyJobOfTheSameValues_DoesNotAbsorbAStockFollowUp()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        var (j1, j2) = await ReverseOrderWithAnAutomaticNewerSendAsync(seed, marketplace);
        // The price-only job holds the values' own key (J2 gave it up, as a retired job does).
        var priceOnly = Assert.Single(Lines(j2)) with { QuantityOmitted = true };
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == j2.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.JobDedupKey, PriceInventoryOutboxPolicy.RetiredDedupKey(j2.JobDedupKey, j2.Id)));
        await AddQueuedSendAsync(seed, priceOnly, j2.JobDedupKey);
        Assert.True((await RunOnceAsync(seed, marketplace, Assert.Single(await FollowUpsAsync(seed)).Id, "follow-up-dispatch")).Succeeded);
        var key = PriceInventoryOutboxPolicy.SupersededSendDedupKey(j2.JobDedupKey, j1);
        var sent = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey == key);
        Assert.Equal((4m, false), (Assert.Single(Lines(sent)).Quantity, Lines(sent)[0].QuantityOmitted));
    }

    // Item 3: the marketplace refused these very values (the newer job ended PRICE_INVENTORY_REJECTED): the follow-up does not
    // send them once more, as the automatic send does not.
    [PostgreSqlFact]
    public async Task AFollowUpDoesNotSendValuesTheMarketplaceRefused()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        var (_, j2) = await ReverseOrderWithAnAutomaticNewerSendAsync(seed, marketplace);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == j2.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Blocked).SetProperty(x => x.LastErrorCode, "PRICE_INVENTORY_REJECTED"));
        var sends = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count;
        Assert.True((await RunOnceAsync(seed, marketplace, Assert.Single(await FollowUpsAsync(seed)).Id, "follow-up-dispatch")).Succeeded);
        Assert.Equal(sends, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count);
    }

    // Item 4: three stale answers for one offer queue three follow-ups; the first one's send absorbs the others while it is
    // queued and once it went after their stale answers: one request.
    [PostgreSqlFact]
    public async Task ThreeFollowUpsForTheSameValues_SendOneRequest()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        await ReverseOrderWithAnAutomaticNewerSendAsync(seed, marketplace);
        await using (var db = fixture.CreateContext())
        {
            foreach (var polled in new[] { Guid.CreateVersion7(), Guid.CreateVersion7() })
                await StockProjectionOutbox.EnqueueSupersededAsync(db, seed.Run.Tenant.Id, seed.Run.Connection.Id, polled, [seed.VariantId], seed.Run.Clock.GetUtcNow(), CancellationToken.None);
            await db.SaveChangesAsync();
        }
        var dispatches = await FollowUpsAsync(seed);
        Assert.Equal(3, dispatches.Count);
        var pushes = marketplace.Operations.Count;
        Assert.True((await RunOnceAsync(seed, marketplace, dispatches[0].Id, "dispatch-1")).Succeeded);
        Assert.True((await RunOnceAsync(seed, marketplace, dispatches[2].Id, "dispatch-3")).Succeeded);
        var send = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey.Contains(PriceInventoryOutboxPolicy.SupersededMarker, StringComparison.Ordinal));
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, send.Id, "send-submit")).Kind);
        Assert.True((await RunOnceAsync(seed, marketplace, dispatches[1].Id, "dispatch-2")).Succeeded);
        marketplace.Release(marketplace.Operations.Count);
        Assert.True((await RunOnceAsync(seed, marketplace, send.Id, "send-poll")).Succeeded);
        Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey.Contains(PriceInventoryOutboxPolicy.SupersededMarker, StringComparison.Ordinal));
        Assert.Equal(pushes + 1, marketplace.Operations.Count);
        Assert.Equal((3L, 4m), ((await OfferAsync(seed)).LastStockProjectionVersion, (await OfferAsync(seed)).LastSentQuantity));
    }

    // Review round 3 (Trendyol): J1 carries 6 and waits; the stock comes back to the confirmed 5 and the dispatch settles it; the
    // price becomes 110 and its price-only send H is refused for its price (PRICE_INVENTORY_REJECTED); J1's stale answer comes.
    // The stock 5 (without the refused price) has the same values' key as H, but H never carried the stock: neither the
    // follow-up nor the 15-minute catch-up scan may be held back by H's refusal. Before, both stopped on H's key for good.
    [PostgreSqlTheory]
    [InlineData("follow-up")]
    [InlineData("catch-up")]
    public async Task ARefusedPriceOnlyJobOfTheSameValues_DoesNotHoldBackTheStock(string path)
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        await SendConfirmedAsync(seed, marketplace, "j0");
        await SetStockAsync(seed, 6m, 2);
        var j1 = await QueueManualSendAsync(seed);
        await RunOnceAsync(seed, marketplace, j1, "j1-submit");
        var j1Operation = marketplace.Operations.Count;
        await SetStockAsync(seed, 5m, 3);
        await RunDispatchAsync(seed, marketplace, "order");
        Assert.Equal(3L, (await OfferAsync(seed)).LastStockProjectionVersion);
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SalePrice, 110m).SetProperty(x => x.PriceVersion, x => x.PriceVersion + 1));
        await RunDispatchAsync(seed, marketplace, "price");
        var h = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey.StartsWith("price-inventory:", StringComparison.Ordinal) && Lines(x).Single().QuantityOmitted);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, h.Id, "h-submit")).Kind);
        marketplace.RefusedForPrice[marketplace.Operations[^1]] = "Fiyat bilgisi geçersiz";
        marketplace.Release(marketplace.Operations.Count);
        var refused = await RunOnceAsync(seed, marketplace, h.Id, "h-poll");
        Assert.Equal("PRICE_INVENTORY_REJECTED", refused.ErrorCode);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == h.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Blocked).SetProperty(x => x.LastErrorCode, refused.ErrorCode).SetProperty(x => x.CompletedAt, seed.Run.Clock.GetUtcNow()));
        marketplace.Release(j1Operation);
        Assert.True((await RunOnceAsync(seed, marketplace, j1, "j1-poll")).Succeeded);
        await MarkAsync(seed, j1, JobStatus.Succeeded);
        Assert.Null((await OfferAsync(seed)).LastStockProjectionVersion);

        if (path == "follow-up")
            Assert.True((await RunOnceAsync(seed, marketplace, Assert.Single(await FollowUpsAsync(seed)).Id, "follow-up-dispatch")).Succeeded);
        else
        {
            await using (var db = fixture.CreateContext())
            {
                db.IntegrationJobs.Add(new IntegrationJob { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, JobType = MarketplaceJobTypes.StockReconciliation, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"scheduled:stock-reconcile-short:{Guid.NewGuid():N}", EffectIdempotencyKey = $"e-{Guid.NewGuid():N}", Status = JobStatus.Pending, AvailableAt = Start, CorrelationId = "t", CreatedAt = Start, Version = 1 }.Stamped());
                await db.SaveChangesAsync();
            }
            Assert.True((await RunOnceAsync(seed, marketplace, (await JobsAsync(seed, MarketplaceJobTypes.StockReconciliation)).Single().Id, "catch-up")).Succeeded);
        }
        var stock = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.Id != h.Id && x.CreatedAt > h.CreatedAt);
        var line = Assert.Single(Lines(stock));
        Assert.Equal((5m, false, true), (line.Quantity, line.QuantityOmitted, line.PriceOmitted));
    }

    // Review round 3, recommendation: an earlier follow-up of the same values that ended unclear (dead) does not hold back the
    // follow-up of a later stale answer (nobody would send them once its hour passed); only a refusal of the values does.
    [PostgreSqlFact]
    public async Task AnUnclearDeadFollowUp_DoesNotHoldBackTheNextFollowUp()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        await ReverseOrderWithAnAutomaticNewerSendAsync(seed, marketplace);
        Assert.True((await RunOnceAsync(seed, marketplace, Assert.Single(await FollowUpsAsync(seed)).Id, "dispatch-1")).Succeeded);
        var first = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey.Contains(PriceInventoryOutboxPolicy.SupersededMarker, StringComparison.Ordinal));
        await using (var db = fixture.CreateContext())
        {
            await db.IntegrationJobs.Where(x => x.Id == first.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Dead).SetProperty(x => x.LastErrorCode, "PRICE_INVENTORY_OUTCOME_UNKNOWN").SetProperty(x => x.CompletedAt, seed.Run.Clock.GetUtcNow()));
            await StockProjectionOutbox.EnqueueSupersededAsync(db, seed.Run.Tenant.Id, seed.Run.Connection.Id, Guid.CreateVersion7(), [seed.VariantId], seed.Run.Clock.GetUtcNow(), CancellationToken.None);
            await db.SaveChangesAsync();
        }
        Assert.True((await RunOnceAsync(seed, marketplace, (await FollowUpsAsync(seed))[1].Id, "dispatch-2")).Succeeded);
        Assert.Equal(2, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count(x => x.JobDedupKey.Contains(PriceInventoryOutboxPolicy.SupersededMarker, StringComparison.Ordinal)));
    }

    // A job queued by hand for the given line under the given key (another send of the same values, not gone yet).
    private async Task AddQueuedSendAsync(Seed seed, PriceInventoryPushLine line, string dedupKey)
    {
        var id = Guid.CreateVersion7();
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(id, seed.Run.Connection.Id, "SUBMIT", "h", "{}", [line], null, null, Automatic: true));
        await using var db = fixture.CreateContext();
        db.IntegrationJobs.Add(new IntegrationJob { Id = id, TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = dedupKey, EffectIdempotencyKey = dedupKey, Status = JobStatus.Pending, AvailableAt = Start.AddDays(1), CorrelationId = "t", CreatedAt = Start, Version = 1 }.Stamped());
        await db.SaveChangesAsync();
    }

    // Decision B (review of 7 Dec 2026): J1 (6) waits; the writes go off, the stock becomes 4 meanwhile, the writes come on
    // again and the baseline marks 4 as sent without sending it. J1's late answer sets nothing back and queues nothing: the
    // value changed while the writes were off does not go by itself.
    [PostgreSqlFact]
    public async Task AStaleAnswerAfterTheWritesWereSwitchedBackOn_SendsNothingByItself()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        await SendConfirmedAsync(seed, marketplace, "j0");
        await SetStockAsync(seed, 6m, 2);
        var j1 = await QueueManualSendAsync(seed);
        await RunOnceAsync(seed, marketplace, j1, "j1-submit");
        await SetStockAsync(seed, 4m, 3);
        await using (var db = fixture.CreateContext())
        {
            await AutomaticPriceStockWrites.MarkCurrentValuesSentAsync(db, seed.Run.Tenant.Id, seed.Run.Connection.Id, "TRENDYOL", CancellationToken.None);
            await db.SaveChangesAsync();
        }
        Assert.Equal(((long?)3L, (string?)null), ((await OfferAsync(seed)).LastStockProjectionVersion, (await OfferAsync(seed)).LastSentCode));
        marketplace.Release(marketplace.Operations.Count);
        Assert.True((await RunOnceAsync(seed, marketplace, j1, "j1-poll")).Succeeded);
        Assert.Equal(3L, (await OfferAsync(seed)).LastStockProjectionVersion);
        Assert.Empty(await FollowUpsAsync(seed));
    }

    // IND-007 tightened (review of 7 Dec 2026), on the record itself: an unclear request of two lines (stock and price of one
    // barcode, stock of another) whose jobs ended at `ended`; rows of other requests decide whether it is superseded.
    private sealed record EffectCase(Guid TenantId, Guid ConnectionId, Guid RecordId, PriceInventoryPushLine First, PriceInventoryPushLine Second, DateTimeOffset Ended);

    private async Task<EffectCase> SeedEffectAsync(Seed seed)
    {
        var ended = Start.AddMinutes(10);
        var first = new PriceInventoryPushLine(seed.VariantId, seed.OfferId, Barcode, 5m, 150m, 120m, "TRY", 1, 1, "hash-1");
        var otherOffer = Guid.CreateVersion7();
        var second = new PriceInventoryPushLine(Guid.CreateVersion7(), otherOffer, "869300000002", 3m, 150m, 120m, "TRY", 1, 1, "hash-2", PriceOmitted: true);
        var key = $"price-inventory:effect-{Guid.NewGuid():N}";
        var record = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, EffectType = MarketplaceJobTypes.PriceInventorySync, IdempotencyKey = key, CreatedAt = Start, SentAt = Start };
        await using var db = fixture.CreateContext();
        var jobId = Guid.CreateVersion7();
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(jobId, seed.Run.Connection.Id, "SUBMIT", "h", "{}", [first, second], null, null, Automatic: true));
        db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = key, EffectIdempotencyKey = key, Status = JobStatus.Dead, LastErrorCode = "PRICE_INVENTORY_OUTCOME_UNKNOWN", AvailableAt = Start, CorrelationId = "t", CreatedAt = Start, CompletedAt = ended, Version = 1 }.Stamped());
        db.ExternalEffectRecords.Add(record);
        await db.SaveChangesAsync();
        return new(seed.Run.Tenant.Id, seed.Run.Connection.Id, record.Id, first, second, ended);
    }

    private async Task AddRowAsync(EffectCase effect, PriceInventoryPushLine line, string result, DateTimeOffset at)
    {
        await using var db = fixture.CreateContext();
        db.PriceStockSendLogs.Add(PriceStockSendLogPolicy.Row(effect.TenantId, effect.ConnectionId, "TRENDYOL", Guid.CreateVersion7(), line, null, PriceStockSendTriggers.Automatic, "op", at, result));
        await db.SaveChangesAsync();
    }

    private async Task<string?> SettleAsync(EffectCase effect)
    {
        await using (var db = fixture.CreateContext())
            await PriceInventoryEffectSupersession.SettleAsync(db, effect.TenantId, effect.ConnectionId, [effect.First.OfferId], new FrozenClock(Start.AddHours(1)), CancellationToken.None);
        await using var check = fixture.CreateContext();
        return (await check.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.Id == effect.RecordId)).Outcome;
    }

    [PostgreSqlTheory]
    [InlineData("partial-coverage")]
    [InlineData("other-field")]
    [InlineData("unchanged")]
    [InlineData("other-barcode")]
    [InlineData("before-the-last-attempt")]
    [InlineData("covered")]
    public async Task AnUnclearRequestIsSupersededOnlyByConfirmedLaterSendsOfEveryFieldAtTheSameAddress(string scenario)
    {
        var seed = await SeedAsync("TRENDYOL");
        var effect = await SeedEffectAsync(seed);
        var later = effect.Ended.AddMinutes(1);
        var stockOnly = effect.First with { PriceOmitted = true };
        var priceOnly = effect.First with { QuantityOmitted = true };
        switch (scenario)
        {
            case "partial-coverage":
                await AddRowAsync(effect, effect.First, PriceStockSendResults.Applied, later);
                break;
            case "other-field":
                await AddRowAsync(effect, stockOnly, PriceStockSendResults.Applied, later);
                await AddRowAsync(effect, effect.Second with { QuantityOmitted = true, PriceOmitted = false }, PriceStockSendResults.Applied, later);
                break;
            case "unchanged":
                await AddRowAsync(effect, effect.First, PriceStockSendResults.Unchanged, later);
                await AddRowAsync(effect, effect.Second, PriceStockSendResults.Applied, later);
                break;
            case "other-barcode":
                await AddRowAsync(effect, effect.First with { Barcode = "869399999999" }, PriceStockSendResults.Applied, later);
                await AddRowAsync(effect, effect.Second, PriceStockSendResults.Applied, later);
                break;
            case "before-the-last-attempt":
                // Confirmed between the first and the last attempt of the unclear job: it may still have landed after it.
                await AddRowAsync(effect, effect.First, PriceStockSendResults.Applied, effect.Ended.AddMinutes(-1));
                await AddRowAsync(effect, effect.Second, PriceStockSendResults.Applied, effect.Ended.AddMinutes(-1));
                break;
            default:
                await AddRowAsync(effect, stockOnly, PriceStockSendResults.Applied, later);
                await AddRowAsync(effect, priceOnly, PriceStockSendResults.Superseded, later);
                await AddRowAsync(effect, effect.Second, PriceStockSendResults.Applied, later);
                break;
        }
        var outcome = await SettleAsync(effect);
        Assert.Equal(scenario == "covered" ? ExternalEffectReconcilePolicy.SupersededOutcome : null, outcome);
    }

    // YAZMA-B (review of 7 Dec 2026). Trendyol refused a price-and-stock line for its price (TrendyolPriceRefusal): its stock was
    // not written either, and the next automatic send of the same values goes with the stock alone (owner decision of 27 Nov
    // 2026). The key of those values (which does not name the omitted price) was held by the refused job for good, so that
    // stock never went until it changed again. Now the refused job gives the key up for the stock-only send, once.
    private const string PriceReason = "Girilen satış fiyatı geçersiz.";

    // What the queue writes on a job after its run (the harness runs jobs without the queue).
    private async Task EndAsync(Seed seed, Guid jobId, JobExecutionResult result)
    {
        var status = result.Succeeded ? JobStatus.Succeeded : result.Kind == JobCompletionKind.ManualReview ? JobStatus.ManualReview : JobStatus.Blocked;
        var at = seed.Run.Clock.GetUtcNow();
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status)
            .SetProperty(x => x.LastErrorCode, result.ErrorCode).SetProperty(x => x.CompletedAt, at));
    }

    // Submits the job, has the marketplace answer it (refused with the reason when given) and ends it as the queue would.
    private async Task<JobExecutionResult> SendToEndAsync(Seed seed, Marketplace marketplace, Guid jobId, string label, string? refusal = null)
    {
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, jobId, $"{label}-submit")).Kind);
        if (refusal is not null) marketplace.RefusedForPrice[marketplace.Operations[^1]] = refusal;
        marketplace.Release(marketplace.Operations.Count);
        var result = await RunOnceAsync(seed, marketplace, jobId, $"{label}-poll");
        await EndAsync(seed, jobId, result);
        return result;
    }

    // The 15-minute catch-up scan, run once.
    private async Task RunCatchUpAsync(Seed seed, Marketplace marketplace, string label)
    {
        var id = Guid.CreateVersion7();
        await using (var db = fixture.CreateContext())
        {
            db.IntegrationJobs.Add(new IntegrationJob { Id = id, TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, JobType = MarketplaceJobTypes.StockReconciliation, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"scheduled:stock-reconcile-short:{id:N}", EffectIdempotencyKey = $"e-{id:N}", Status = JobStatus.Pending, AvailableAt = Start, CorrelationId = "t", CreatedAt = Start, Version = 1 }.Stamped());
            await db.SaveChangesAsync();
        }
        Assert.True((await RunOnceAsync(seed, marketplace, id, label)).Succeeded);
    }

    // The key the catch-up scan's request has now (built as the scan builds it), to show a held send is held by that key.
    private async Task<string> CatchUpKeyAsync(Seed seed)
    {
        await using var db = fixture.CreateContext(new FrozenClock(seed.Run.Clock.GetUtcNow()));
        var draft = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { Automatic = true, HoldFirstPrices = true }, CancellationToken.None);
        Assert.True(draft.Succeeded, draft.Error?.Code);
        return PriceInventoryOutboxPolicy.DedupKey(seed.Run.Connection.Id, draft.Value!.Lines);
    }

    private async Task<OperationalIssue?> PriceRefusalMarkAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == seed.Run.Tenant.Id && x.DedupeKey == TrendyolPriceRefusal.Key(seed.Run.Connection.Id, seed.VariantId));
    }

    // 5 at 120 TL is confirmed; an order makes the stock 4 and the automatic dispatch queues H, the price (120) with the stock
    // (rule of 18 Nov 2026); the marketplace refuses H's line with `refusal`. H ends as the queue ends it.
    private async Task<IntegrationJob> RefusedAutomaticSendAsync(Seed seed, Marketplace marketplace, string refusal)
    {
        await SendConfirmedAsync(seed, marketplace, "j0");
        await SetStockAsync(seed, 4m, 2);
        await RunDispatchAsync(seed, marketplace, "order");
        var h = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey.StartsWith("price-inventory:", StringComparison.Ordinal));
        var line = Assert.Single(Lines(h));
        Assert.Equal((4m, false, false), (line.Quantity, line.QuantityOmitted, line.PriceOmitted));
        Assert.Equal("PRICE_INVENTORY_REJECTED", (await SendToEndAsync(seed, marketplace, h.Id, "h", refusal)).ErrorCode);
        Assert.Equal(1L, (await OfferAsync(seed)).LastStockProjectionVersion);
        return h;
    }

    // (1) The stock-only send of the refused values goes, by the catch-up scan or by a dispatch of the variant with nothing
    // new: one job under the values' own key (the refused job gives it up), the stock 4 without a price; Trendyol takes it and
    // the stock is recorded as sent while the price mark stays open. Afterwards neither path sends anything more.
    [PostgreSqlTheory]
    [InlineData("catch-up")]
    [InlineData("dispatch")]
    public async Task Trendyol_AfterAPriceRefusal_TheStockOnlySendOfTheSameValuesGoesOnce(string path)
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        var h = await RefusedAutomaticSendAsync(seed, marketplace, PriceReason);
        Assert.Equal(IssueStatus.Open, (await PriceRefusalMarkAsync(seed))!.Status);
        Assert.Equal(h.JobDedupKey, await CatchUpKeyAsync(seed));
        var pushes = marketplace.Operations.Count;

        if (path == "catch-up") await RunCatchUpAsync(seed, marketplace, "catch-up");
        else await RunDispatchAsync(seed, marketplace, "dispatch");
        var jobs = await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync);
        Assert.Equal(PriceInventoryOutboxPolicy.RetiredDedupKey(h.JobDedupKey, h.Id), jobs.Single(x => x.Id == h.Id).JobDedupKey);
        var stock = Assert.Single(jobs, x => x.JobDedupKey == h.JobDedupKey);
        var line = Assert.Single(Lines(stock));
        Assert.Equal((4m, false, true, true), (line.Quantity, line.QuantityOmitted, line.PriceOmitted, line.PriceHeld));

        Assert.True((await SendToEndAsync(seed, marketplace, stock.Id, "stock")).Succeeded);
        Assert.Equal(pushes + 1, marketplace.Operations.Count);
        var item = System.Text.Json.Nodes.JsonNode.Parse(marketplace.Bodies[^1])!["items"]!.AsArray().Single()!;
        Assert.Equal(4, item["quantity"]!.GetValue<int>());
        Assert.Null(item["salePrice"]);
        Assert.Null(item["listPrice"]);
        var offer = await OfferAsync(seed);
        Assert.Equal((2L, 4m), (offer.LastStockProjectionVersion, offer.LastSentQuantity));
        Assert.Equal(IssueStatus.Open, (await PriceRefusalMarkAsync(seed))!.Status);

        var count = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count;
        seed.Run.Clock.Advance(TimeSpan.FromHours(2));
        await RunCatchUpAsync(seed, marketplace, "catch-up-after");
        await RunDispatchAsync(seed, marketplace, "dispatch-after");
        Assert.Equal(count, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count);
        Assert.Equal(pushes + 1, marketplace.Operations.Count);
    }

    // (2) No loop: the released stock-only send is refused as well (the line carried no price, so this is not a price
    // refusal). Its own refusal holds those values: the catch-up scan and a dispatch send nothing more, also hours later.
    // One line: one extra request per price refusal (a mixed batch: at most two, PriceInventoryOutboxPolicy.CarriesEveryField).
    [PostgreSqlFact]
    public async Task Trendyol_AStockOnlySendRefusedAgain_IsNotSentAgainByItself()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        var h = await RefusedAutomaticSendAsync(seed, marketplace, PriceReason);
        var pushes = marketplace.Operations.Count;
        await RunCatchUpAsync(seed, marketplace, "catch-up");
        var stock = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey == h.JobDedupKey);
        Assert.Equal("PRICE_INVENTORY_REJECTED", (await SendToEndAsync(seed, marketplace, stock.Id, "stock", PriceReason)).ErrorCode);
        Assert.Equal(1L, (await OfferAsync(seed)).LastStockProjectionVersion);

        var count = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count;
        await RunCatchUpAsync(seed, marketplace, "catch-up-2");
        await RunDispatchAsync(seed, marketplace, "dispatch-2");
        seed.Run.Clock.Advance(TimeSpan.FromHours(2));
        await RunCatchUpAsync(seed, marketplace, "catch-up-3");
        Assert.Equal(h.JobDedupKey, await CatchUpKeyAsync(seed));
        Assert.Equal(count, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count);
        Assert.Equal(pushes + 1, marketplace.Operations.Count);
    }

    // (3) Nothing changes elsewhere: a refusal that is not about the price alone on Trendyol, a refused price whose mark the
    // owner resolved (the line carries the price again), and a refusal on n11 and Shopify (no price-refusal record there): the
    // catch-up scan builds the same values under the same key and the refused job holds it, now and hours later, as before.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", "Stok ve fiyat bilgisi hatalı.", false)]
    [InlineData("TRENDYOL", PriceReason, true)]
    [InlineData("N11", PriceReason, false)]
    [InlineData("SHOPIFY", PriceReason, false)]
    public async Task OtherRefusals_StillHoldTheSameValues(string platform, string reason, bool ownerResolvesTheMark)
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync(platform);
        var marketplace = new Marketplace(platform);
        var h = await RefusedAutomaticSendAsync(seed, marketplace, reason);
        var mark = await PriceRefusalMarkAsync(seed);
        Assert.Equal(platform == "TRENDYOL" && reason == PriceReason, mark is not null);
        if (ownerResolvesTheMark)
        {
            await using var db = fixture.CreateContext();
            await db.OperationalIssues.Where(x => x.Id == mark!.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, IssueStatus.Resolved).SetProperty(x => x.ResolvedAt, seed.Run.Clock.GetUtcNow()));
        }
        Assert.Equal(h.JobDedupKey, await CatchUpKeyAsync(seed));
        var pushes = marketplace.Operations.Count;
        var count = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count;
        await RunCatchUpAsync(seed, marketplace, "catch-up");
        seed.Run.Clock.Advance(TimeSpan.FromHours(2));
        await RunCatchUpAsync(seed, marketplace, "catch-up-later");
        Assert.Equal(count, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count);
        Assert.Equal(h.JobDedupKey, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Single(x => x.Id == h.Id).JobDedupKey);
        Assert.Equal(pushes, marketplace.Operations.Count);
    }

    // (1) on the follow-up path (IND-001): J1 carries 6 and waits; the price becomes 110 and an order makes the stock 4; the
    // dispatch's H (4 at 110) is refused for its price; J1's stale answer sets the stock mark back and queues the follow-up,
    // whose stock-only send has H's values. H's price refusal no longer withholds it: the stock 4 goes, once.
    [PostgreSqlFact]
    public async Task Trendyol_APriceRefusedJobOfTheSameValues_DoesNotWithholdTheStockOnlyFollowUp()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        var (dispatch, send) = await StockOnlyFollowUpBesideAPriceRefusalAsync(seed, marketplace);
        var pushes = marketplace.Operations.Count;
        Assert.True((await SendToEndAsync(seed, marketplace, send.Id, "follow-up")).Succeeded);
        Assert.Equal((3L, 4m), ((await OfferAsync(seed)).LastStockProjectionVersion, (await OfferAsync(seed)).LastSentQuantity));

        var count = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count;
        await RunCatchUpAsync(seed, marketplace, "catch-up");
        Assert.True((await RunOnceAsync(seed, marketplace, dispatch.Id, "follow-up-dispatch-again")).Succeeded);
        Assert.Equal(count, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count);
        Assert.Equal(pushes + 1, marketplace.Operations.Count);
    }

    // Review of YAZMA-B, item 1: the stock-only follow-up is refused itself (not for a price: it carried none). The catch-up scan
    // and a dispatch then find H under the values' own key; H's price refusal no longer gives the key up while the refused
    // follow-up stands for those values, so they do not go once more (before: one more request with the refused values).
    [PostgreSqlFact]
    public async Task Trendyol_ARefusedStockOnlyFollowUp_KeepsThePriceRefusedJobsKey()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        var (_, send) = await StockOnlyFollowUpBesideAPriceRefusalAsync(seed, marketplace);
        Assert.Equal("PRICE_INVENTORY_REJECTED", (await SendToEndAsync(seed, marketplace, send.Id, "follow-up", "Stok bilgisi geçersiz.")).ErrorCode);
        var key = await CatchUpKeyAsync(seed);
        var h = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Single(x => x.JobDedupKey == key);
        var pushes = marketplace.Operations.Count;
        var count = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count;

        await RunCatchUpAsync(seed, marketplace, "catch-up");
        await RunDispatchAsync(seed, marketplace, "dispatch");
        seed.Run.Clock.Advance(TimeSpan.FromHours(2));
        await RunCatchUpAsync(seed, marketplace, "catch-up-later");
        Assert.Equal(count, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count);
        Assert.Equal(h.JobDedupKey, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Single(x => x.Id == h.Id).JobDedupKey);
        Assert.Equal(pushes, marketplace.Operations.Count);
    }

    // Review of YAZMA-B, item 2: while the stock-only follow-up is still queued, a dispatch of the variant with nothing new builds
    // the same values: it does not take H's key over and open a second job of them. The follow-up then goes alone, once.
    [PostgreSqlFact]
    public async Task Trendyol_AQueuedStockOnlyFollowUp_IsNotDoubledByADispatchOfTheSameValues()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        var (_, send) = await StockOnlyFollowUpBesideAPriceRefusalAsync(seed, marketplace);
        var key = await CatchUpKeyAsync(seed);
        var count = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count;
        await RunDispatchAsync(seed, marketplace, "dispatch-while-queued");
        Assert.Equal(count, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count);
        Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey == key);

        var pushes = marketplace.Operations.Count;
        Assert.True((await SendToEndAsync(seed, marketplace, send.Id, "follow-up")).Succeeded);
        await RunDispatchAsync(seed, marketplace, "dispatch-after");
        await RunCatchUpAsync(seed, marketplace, "catch-up-after");
        Assert.Equal(count, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Count);
        Assert.Equal(pushes + 1, marketplace.Operations.Count);
    }

    // Second review of YAZMA-B, item 1: the stock-only follow-up wrote 4 and succeeded. The owner keeps 1 as safety stock (3 is
    // sent), then 0 again: the line of 4 is built again under H's key. A follow-up that succeeded does not stand for those values
    // (before, H's key stayed held and Trendyol kept 3 while the panel said 4): 4 goes, once.
    [PostgreSqlFact]
    public async Task Trendyol_ASafetyStockRoundTripAfterASucceededFollowUp_SendsTheStockAgain()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        var (_, send) = await StockOnlyFollowUpBesideAPriceRefusalAsync(seed, marketplace);
        var key = await CatchUpKeyAsync(seed);
        Assert.True((await SendToEndAsync(seed, marketplace, send.Id, "follow-up")).Succeeded);

        await SetSafetyStockAsync(seed, 1m);
        await RunCatchUpAsync(seed, marketplace, "catch-up-safety-1");
        var three = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => Lines(x) is [{ Quantity: 3m }]);
        Assert.True((await SendToEndAsync(seed, marketplace, three.Id, "three")).Succeeded);
        await SetSafetyStockAsync(seed, 0m);
        Assert.Equal(key, await CatchUpKeyAsync(seed));
        var pushes = marketplace.Operations.Count;
        await RunCatchUpAsync(seed, marketplace, "catch-up-safety-0");
        var four = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey == key);
        Assert.True((await SendToEndAsync(seed, marketplace, four.Id, "four")).Succeeded);
        Assert.Equal(pushes + 1, marketplace.Operations.Count);
        var item = System.Text.Json.Nodes.JsonNode.Parse(marketplace.Bodies[^1])!["items"]!.AsArray().Single()!;
        Assert.Equal((4, (System.Text.Json.Nodes.JsonNode?)null), (item["quantity"]!.GetValue<int>(), item["salePrice"]));
        Assert.Equal(4m, (await OfferAsync(seed)).LastSentQuantity);

        await RunCatchUpAsync(seed, marketplace, "catch-up-after");
        Assert.Equal(pushes + 1, marketplace.Operations.Count);
    }

    // Second review of 7 Dec 2026, item 2 (every marketplace, before this package): 5 is confirmed. The owner keeps 1 as safety
    // stock (4 is sent and succeeds under its values' key E), then 0 (5 is sent), then 1 again: the line of 4 has E's key, and
    // E's old success answered for it, so the marketplace kept 5 while the panel said 4 (overselling). E no longer stands once
    // the send of 5 went after it: 4 goes, once, by the catch-up scan and by the panel's send alike; nothing more afterwards.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", "catch-up")]
    [InlineData("TRENDYOL", "panel")]
    [InlineData("N11", "catch-up")]
    [InlineData("N11", "panel")]
    [InlineData("SHOPIFY", "catch-up")]
    public async Task ASafetyStockRoundTrip_SendsTheStockAgain_Once(string platform, string path)
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync(platform);
        var marketplace = new Marketplace(platform);
        await SendConfirmedAsync(seed, marketplace, "j0");
        async Task<IntegrationJob?> SendAsync(string label)
        {
            var before = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Select(x => x.Id).ToHashSet();
            if (path == "catch-up") await RunCatchUpAsync(seed, marketplace, label);
            else await PanelSendAsync(seed);
            var added = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Where(x => !before.Contains(x.Id)).ToList();
            if (added.Count == 0) return null;
            var job = Assert.Single(added);
            Assert.True((await SendToEndAsync(seed, marketplace, job.Id, label)).Succeeded);
            return job;
        }

        await SetSafetyStockAsync(seed, 1m);
        var e = await SendAsync("four");
        Assert.Equal(4m, Assert.Single(Lines(e!)).Quantity);
        await SetSafetyStockAsync(seed, 0m);
        Assert.Equal(5m, Assert.Single(Lines((await SendAsync("five"))!)).Quantity);
        await SetSafetyStockAsync(seed, 1m);
        var pushes = marketplace.Operations.Count;
        var again = await SendAsync("four-again");
        Assert.NotNull(again);
        Assert.Equal((e!.JobDedupKey, 4m), (again!.JobDedupKey, Assert.Single(Lines(again)).Quantity));
        Assert.Equal(pushes + 1, marketplace.Operations.Count);
        Assert.Equal(4m, (await OfferAsync(seed)).LastSentQuantity);
        Assert.Equal(PriceInventoryOutboxPolicy.RetiredDedupKey(e.JobDedupKey, e.Id), (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Single(x => x.Id == e.Id).JobDedupKey);

        // No loop: the catch-up scan, hours later too, sends nothing more.
        await RunCatchUpAsync(seed, marketplace, "catch-up-after");
        seed.Run.Clock.Advance(TimeSpan.FromHours(2));
        await RunCatchUpAsync(seed, marketplace, "catch-up-later");
        Assert.Equal(pushes + 1, marketplace.Operations.Count);
    }

    // 8 Dec 2026 (follow-up of the week's reviews): a Shopify send cut off part-way ends Succeeded with
    // PRICE_INVENTORY_LINES_NOT_SENT and its note says the rest goes with the next send; the line's stock mark stays. Its
    // success held the values' key, so the 15-minute catch-up scan built the very same line and sent nothing: the stock (4)
    // waited for a new value or the hourly or nightly read. Now the success does not stand for the part it never sent, but
    // (review of 8 Dec 2026) for the automatic send only an hour after the job ended, the rule of every failure that does not
    // pass: six scans within the hour send nothing more, the first scan after it sends the same values once, nothing after.
    // The cut is a problem record until the stock goes.
    [PostgreSqlTheory]
    [InlineData("price-only")]
    [InlineData("not-sent")]
    public async Task Shopify_ASendCutOffPartWay_GoesAgainAnHourLater_Once(string cut)
    {
        using var culture = JobGolden.InvariantCulture();
        var (seed, marketplace, cutOff) = await CutOffSendAsync(cut == "price-only" ? PriceOnlyLine : NotSentLine);
        var pushes = marketplace.Operations.Count;
        Assert.Equal(1, await OpenNotSentIssuesAsync(seed));

        // Six scans within the hour: nothing more goes.
        for (var scan = 0; scan < 6; scan++)
        {
            Assert.Null(await CatchUpAsync(seed, marketplace, $"within-{scan}"));
            seed.Run.Clock.Advance(TimeSpan.FromMinutes(9));
        }
        Assert.Equal(pushes, marketplace.Operations.Count);

        // After the hour the same values go once.
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(10));
        var again = await CatchUpAsync(seed, marketplace, "after-hour");
        Assert.NotNull(again);
        Assert.Equal((cutOff.JobDedupKey, 4m), (again!.JobDedupKey, Assert.Single(Lines(again)).Quantity));
        Assert.Equal(PriceInventoryOutboxPolicy.RetiredDedupKey(cutOff.JobDedupKey, cutOff.Id), (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Single(x => x.Id == cutOff.Id).JobDedupKey);
        Assert.True((await SendToEndAsync(seed, marketplace, again.Id, "after-hour")).Succeeded);
        Assert.Equal(pushes + 1, marketplace.Operations.Count);
        Assert.Equal(4m, (await OfferAsync(seed)).LastSentQuantity);
        Assert.Equal(0, await OpenNotSentIssuesAsync(seed));

        // No loop: the catch-up scan, hours later too, sends nothing more.
        await RunCatchUpAsync(seed, marketplace, "catch-up-after");
        seed.Run.Clock.Advance(TimeSpan.FromHours(2));
        await RunCatchUpAsync(seed, marketplace, "catch-up-later");
        Assert.Equal(pushes + 1, marketplace.Operations.Count);
    }

    // Review of 8 Dec 2026: Shopify keeps writing the price and never the stock (a lasting refusal): one request an hour, not
    // one every 15-minute scan, and the problem record counts each cut so the owner sees it in Sorunlar.
    [PostgreSqlFact]
    public async Task Shopify_ALastingCut_CostsOneSendAnHour_AndStaysVisible()
    {
        using var culture = JobGolden.InvariantCulture();
        var (seed, marketplace, _) = await CutOffSendAsync(PriceOnlyLine);
        marketplace.EveryLine = PriceOnlyLine;
        var pushes = marketplace.Operations.Count;
        for (var hour = 1; hour <= 3; hour++)
        {
            // Three scans within the hour after the last cut: nothing goes.
            for (var scan = 0; scan < 3; scan++)
            {
                seed.Run.Clock.Advance(TimeSpan.FromMinutes(15));
                Assert.Null(await CatchUpAsync(seed, marketplace, $"h{hour}-s{scan}"));
            }
            // The first scan after the hour sends once, and is cut again.
            seed.Run.Clock.Advance(TimeSpan.FromMinutes(20));
            var job = await CatchUpAsync(seed, marketplace, $"h{hour}");
            Assert.NotNull(job);
            var result = await SendToEndAsync(seed, marketplace, job!.Id, $"h{hour}");
            Assert.Equal((true, "PRICE_INVENTORY_LINES_NOT_SENT"), (result.Succeeded, result.ErrorCode));
            Assert.Equal(pushes + hour, marketplace.Operations.Count);
        }
        await using var db = fixture.CreateContext();
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.DedupeKey == PriceStockService.NotSentIssueKey(seed.Run.Connection.Id, Barcode));
        Assert.Equal((IssueStatus.Open, 4), (issue.Status, issue.OccurrenceCount));
    }

    // The owner's own send within the hour (JobEnqueuer, no automatic time) goes at once: pressing the button is his decision
    // (PriceInventoryDocComplianceTests.SucceededSendStillStands_NotForThePartItsOwnCutOffSendNeverSent). Only Shopify cuts a
    // send part-way, and the panel offers no per-product price/stock send for Shopify (InventoryService refuses it,
    // ACTIVE_CONNECTION_REQUIRED), so that path is pinned by the rule test, not here.

    // Second review of 8 Dec 2026: after a cut, the next send writes the stock while Shopify refuses the price
    // (SHOPIFY_STOCK_ONLY_APPLIED). The stock went through, so the cut's "not sent" record closes; the price refusal ends the
    // job is blocked with its own code (the stock was written, so it is not "all refused"; its own problem comes from the job).
    [PostgreSqlFact]
    public async Task Shopify_ACutWhoseStockGoesWithARefusedPrice_ClosesItsNotSentRecord()
    {
        using var culture = JobGolden.InvariantCulture();
        var (seed, marketplace, _) = await CutOffSendAsync(PriceOnlyLine);
        Assert.Equal(1, await OpenNotSentIssuesAsync(seed));
        marketplace.EveryLine = new(Barcode, false, null, PriceStockService.StockOnlyAppliedCode, false, "Fiyat reddedildi");
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(65));
        var job = await CatchUpAsync(seed, marketplace, "stock-only");
        Assert.NotNull(job);
        var result = await SendToEndAsync(seed, marketplace, job!.Id, "stock-only");
        // Still Blocked, as before (the owner's rule: an old error drops with a later success); only its code and text no longer say "every line refused".
        Assert.Equal((JobCompletionKind.Blocked, PriceStockService.StockWrittenPriceRefusedCode, "Pazar yeri stoğu yazdı, fiyatı reddetti."), (result.Kind, result.ErrorCode, result.ErrorSummary));
        Assert.Equal(4m, (await OfferAsync(seed)).LastSentQuantity);
        Assert.Equal(0, await OpenNotSentIssuesAsync(seed));
    }

    // Shopify writes the price and refuses the stock for good: the price is recorded as sent (offer, send log and write model), the
    // stock is not, and neither goes again by itself, as after any refusal; the next stock change goes with the price as before.
    [PostgreSqlFact]
    public async Task Shopify_ARefusedStockWhosePriceWasWritten_KeepsThePriceAndIsNotSentAgain()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("SHOPIFY");
        var marketplace = new Marketplace("SHOPIFY");
        await SendConfirmedAsync(seed, marketplace, "j0");
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(u => u.SetProperty(x => x.SalePrice, 110m).SetProperty(x => x.PriceVersion, x => x.PriceVersion + 1));
        await SetSafetyStockAsync(seed, 1m);
        marketplace.LineAnswers[$"op-{marketplace.Operations.Count + 1}"] = new(Barcode, false, null, PriceStockService.StockRefusedPriceWrittenCode, false, "Stock refused");
        var job = await CatchUpAsync(seed, marketplace, "refused");
        var result = await SendToEndAsync(seed, marketplace, job!.Id, "refused");

        Assert.Equal((JobCompletionKind.ManualReview, "PRICE_INVENTORY_PARTIAL_FAILURE"), (result.Kind, result.ErrorCode));
        var offer = await OfferAsync(seed);
        Assert.Equal((110m, 5m), (offer.LastSentSalePrice, offer.LastSentQuantity));
        await using (var db = fixture.CreateContext())
        {
            var row = await db.PriceStockSendLogs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobId == job.Id);
            Assert.Equal((PriceStockSendResults.Rejected, PriceStockService.StockRefusedPriceWrittenCode, "Fiyat yazıldı, stok reddedildi: Stock refused."), (row.Result, row.ErrorCode, row.ErrorMessage));
            var model = await db.OfferWriteStates.AsNoTracking().SingleAsync(x => x.OfferId == seed.OfferId);
            Assert.Equal((110m, "APPLIED", 5m, "REJECTED"), (model.PriceConfirmedSale, model.PriceLastResult, model.StockConfirmed, model.StockLastResult));
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.Code == "SHOPIFY_INVENTORY_REJECTED");
            Assert.Equal((IssueStatus.Open, $"{Barcode}: Fiyat yazıldı, stok reddedildi: Stock refused."), (issue.Status, issue.Summary));
        }

        var pushes = marketplace.Operations.Count;
        for (var scan = 0; scan < 3; scan++)
        {
            seed.Run.Clock.Advance(TimeSpan.FromMinutes(65));
            Assert.Null(await CatchUpAsync(seed, marketplace, $"later-{scan}"));
        }
        marketplace.Later = TimeSpan.FromMinutes(3 * 65);
        Assert.Equal(pushes, marketplace.Operations.Count);

        await SetSafetyStockAsync(seed, 2m);
        var next = await CatchUpAsync(seed, marketplace, "next");
        var line = Assert.Single(Lines(next!));
        Assert.Equal((3m, 110m, false), (line.Quantity, line.SalePrice, line.PriceOmitted));
        Assert.True((await SendToEndAsync(seed, marketplace, next!.Id, "next")).Succeeded);
        Assert.Equal(0, await OpenLineIssuesAsync(seed));
    }

    // Second review of 8 Dec 2026: a cut code whose barcode then changes. The offer's next send goes to the new code, so the
    // old code's "not sent" record closes with it instead of waiting 30 days for the retention.
    [PostgreSqlFact]
    public async Task Shopify_ACutCodeThatChanges_ClosesItsNotSentRecordWithTheNextSend()
    {
        using var culture = JobGolden.InvariantCulture();
        var (seed, marketplace, _) = await CutOffSendAsync(NotSentLine);
        Assert.Equal(1, await OpenNotSentIssuesAsync(seed));
        const string newBarcode = "869300000009";
        await using (var db = fixture.CreateContext())
        {
            await db.ProductVariants.Where(x => x.Id == seed.VariantId).ExecuteUpdateAsync(u => u.SetProperty(x => x.Barcode, newBarcode).SetProperty(x => x.BarcodeNormalized, newBarcode));
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.VariantId).ExecuteUpdateAsync(u => u.SetProperty(x => x.ExternalBarcode, newBarcode));
        }
        marketplace.AnswerBarcode = newBarcode;
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(65));
        var job = await CatchUpAsync(seed, marketplace, "new-code");
        Assert.NotNull(job);
        Assert.Equal(newBarcode, Assert.Single(Lines(job!)).Barcode);
        Assert.True((await SendToEndAsync(seed, marketplace, job.Id, "new-code")).Succeeded);
        Assert.Equal(0, await OpenNotSentIssuesAsync(seed));
    }

    // L05-4: 5 is confirmed, the send of 4 is cut off, and the panel wants 5 again: the marketplace holds it, so nothing is
    // sent and no answer would ever close the "not sent" record; the 15-minute pass closes it.
    [PostgreSqlFact]
    public async Task Shopify_ACutValueTakenBack_ClosesItsNotSentRecordWithoutASend()
    {
        using var culture = JobGolden.InvariantCulture();
        var (seed, marketplace, _) = await CutOffSendAsync(NotSentLine);
        var pushes = marketplace.Operations.Count;
        await CatchUpAsync(seed, marketplace, "still-due");
        Assert.Equal(1, await OpenNotSentIssuesAsync(seed));
        await SetSafetyStockAsync(seed, 0m);
        await CatchUpAsync(seed, marketplace, "taken-back");
        Assert.Equal(pushes, marketplace.Operations.Count);
        Assert.Equal(0, await OpenNotSentIssuesAsync(seed));
    }

    // L05-4 (live: a Shopify record of 19 Dec stayed open though Shopify held the panel's stock). What kept such a record open: the
    // confirmed value stood only on the offer's model row, not on LastSent*; the record carried no offer id; its price was owed
    // although it only says the stock did not go; its offer was gone.
    [PostgreSqlTheory]
    [InlineData("model-row")]
    [InlineData("no-offer-id")]
    [InlineData("price-written")]
    [InlineData("offer-gone")]
    public async Task Shopify_ANotSentRecordWithNothingLeftToSend_Closes(string why)
    {
        using var culture = JobGolden.InvariantCulture();
        // As the panel runs: the offer's model row is kept with every send.
        using var kept = PostgreSqlTenantIsolationFixture.UseService(new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true });
        var (seed, marketplace, _) = await CutOffSendAsync(why == "price-written" ? PriceOnlyLine : NotSentLine);
        if (why != "offer-gone") await SetSafetyStockAsync(seed, 0m);
        await using (var db = fixture.CreateContext())
        {
            if (why == "model-row") await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(u => u.SetProperty(x => x.LastSentQuantity, (decimal?)null));
            if (why == "no-offer-id") await db.OperationalIssues.Where(x => x.TenantId == seed.Run.Tenant.Id && x.Code == PriceStockService.NotSentRowCode).ExecuteUpdateAsync(u => u.SetProperty(x => x.Subject, (string?)null));
            if (why == "offer-gone") await db.OperationalIssues.Where(x => x.TenantId == seed.Run.Tenant.Id && x.Code == PriceStockService.NotSentRowCode).ExecuteUpdateAsync(u => u.SetProperty(x => x.Subject, Guid.CreateVersion7().ToString("D")));
            if (why == "price-written")
            {
                await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(u => u.SetProperty(x => x.SalePrice, 110m).SetProperty(x => x.PriceVersion, x => x.PriceVersion + 1));
                await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.VariantId).ExecuteUpdateAsync(u => u.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.NotFound));
            }
        }
        await CatchUpAsync(seed, marketplace, why);
        Assert.Equal(0, await OpenNotSentIssuesAsync(seed));
    }

    // The panel wants the value the model row still holds, but the row no longer vouches for it (the answer of a later send is not
    // known, or two sends met), or the row could not be read: the send's own decision does not trust it, so the record stays.
    [PostgreSqlTheory]
    [InlineData("stock", OfferConfirmedStates.Unknown)]
    [InlineData("stock", OfferConfirmedStates.Ambiguous)]
    [InlineData("price", OfferConfirmedStates.Unknown)]
    [InlineData("unreadable", null)]
    public async Task Shopify_ANotSentRecordStaysOpen_WhileTheConfirmedValueIsInDoubt(string lane, string? state)
    {
        using var culture = JobGolden.InvariantCulture();
        using var kept = PostgreSqlTenantIsolationFixture.UseService(new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true });
        var (seed, marketplace, _) = await CutOffSendAsync(NotSentLine);
        await SetSafetyStockAsync(seed, 0m);
        await using (var db = fixture.CreateContext())
        {
            var row = db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId);
            if (lane == "stock") Assert.Equal(1, await row.ExecuteUpdateAsync(u => u.SetProperty(x => x.StockConfirmedState, state)));
            if (lane == "price") Assert.Equal(1, await row.ExecuteUpdateAsync(u => u.SetProperty(x => x.PriceConfirmedState, state)));
        }
        using var unreadable = lane == "unreadable" ? PostgreSqlTenantIsolationFixture.UseService(new OfferWriteModel(true, null, TimeSpan.Zero) { Mirror = true }) : null;
        await CatchUpAsync(seed, marketplace, lane);
        Assert.Equal(1, await OpenNotSentIssuesAsync(seed));
    }

    // L26-3: the store's two notes the 15-minute pass answers close with it: the stock held for the closed price switch, and the
    // offers without a panel stock once the pass finds every offer's stock, whether or not it has anything to send; that one stays
    // while an offer still has none.
    [PostgreSqlTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ThePassClosesTheStoresHeldStockAndMissingStockNotes(bool due, bool missing)
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("SHOPIFY");
        if (!due) await SendConfirmedAsync(seed, new Marketplace("SHOPIFY"), "j0");
        var connectionId = seed.Run.Connection.Id;
        string[] keys = [$"stock-projection-price-policy:{connectionId:N}", $"price-inventory-inventory-required:{connectionId:N}"];
        await using (var db = fixture.CreateContext())
        {
            if (missing)
            {
                var other = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ProductId = seed.ProductId, Sku = "NO-STOCK", SkuNormalized = "NO-STOCK", OptionSignature = "Renk=Siyah|Beden=M", CreatedAt = Start, UpdatedAt = Start };
                db.ProductVariants.Add(other);
                db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = connectionId, VariantId = other.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" });
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = connectionId, VariantId = other.Id, ExternalId = "gid://shopify/ProductVariant/80002", Version = 1 });
            }
            db.OperationalIssues.AddRange(keys.Select(key => new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, DedupeKey = key, Code = "X", Summary = "x", Status = IssueStatus.Open, FirstSeenAt = Start, LastSeenAt = Start, OccurrenceCount = 1 }));
            await db.SaveChangesAsync();
        }
        Assert.Equal(due, await CatchUpAsync(seed, new Marketplace("SHOPIFY"), "notes") is not null);
        await using var check = fixture.CreateContext();
        Assert.All(await check.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && keys.Contains(x.DedupeKey)).ToListAsync(), issue => Assert.Equal(missing && issue.DedupeKey == keys[1] ? IssueStatus.Open : IssueStatus.Resolved, issue.Status));
        if (!missing) return;
        // The pass saw it again though it had nothing to send: 30 days of such passes do not close it by age.
        var seen = await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.DedupeKey == keys[1]);
        Assert.Equal(("INVENTORY_REQUIRED", 2), (seen.Code, seen.OccurrenceCount));
        Assert.True(seen.LastSeenAt > Start);
        Assert.Contains("NO-STOCK", seen.Summary, StringComparison.Ordinal);
    }

    // The stock is back at the confirmed value, but the price is still owed (the link's code is unknown, so the build leaves the
    // offer out), or the build itself failed and says nothing of the offers: the "not sent" record stays.
    [PostgreSqlTheory]
    [InlineData("price-owed")]
    [InlineData("build-failed")]
    public async Task Shopify_ACutValueTakenBack_KeepsItsRecord_WhileThePriceIsOwedOrTheBuildFails(string why)
    {
        using var culture = JobGolden.InvariantCulture();
        var (seed, marketplace, _) = await CutOffSendAsync(NotSentLine);
        await SetSafetyStockAsync(seed, 0m);
        await using (var db = fixture.CreateContext())
        {
            if (why == "price-owed")
            {
                await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(u => u.SetProperty(x => x.SalePrice, 110m).SetProperty(x => x.PriceVersion, x => x.PriceVersion + 1));
                await db.MarketplaceVariantLinks.Where(x => x.VariantId == seed.VariantId).ExecuteUpdateAsync(u => u.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.NotFound));
            }
            else await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "PASSIVE"));
        }
        Assert.Null(await CatchUpAsync(seed, marketplace, why));
        Assert.Equal(1, await OpenNotSentIssuesAsync(seed));
    }

    // 27-4: a refused code's record closes with the next send of the code the marketplace takes.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("SHOPIFY")]
    [InlineData("PAZARAMA")]
    public async Task ARefusedCodesRecord_ClosesOnceTheMarketplaceTakesALaterSend(string platform)
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync(platform);
        var marketplace = new Marketplace(platform) { EveryLine = RefusedLine(platform) };
        await SendToEndAsync(seed, marketplace, await QueueManualSendAsync(seed), "refused");
        Assert.Equal(1, await OpenLineIssuesAsync(seed));

        marketplace.EveryLine = null;
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(20));
        await SetStockAsync(seed, 6m, 2);
        Assert.True((await SendToEndAsync(seed, marketplace, await QueueManualSendAsync(seed), "taken")).Succeeded);
        Assert.Equal(0, await OpenLineIssuesAsync(seed));
    }

    // An older send the marketplace takes only after a newer one was refused says nothing of the newer values.
    [PostgreSqlFact]
    public async Task ARefusedCodesRecord_StaysOpen_WhenAnOlderSendIsTakenLate()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("N11");
        var marketplace = new Marketplace("N11");
        var older = await QueueManualSendAsync(seed);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, older, "older-submit")).Kind);
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(1));
        await SetStockAsync(seed, 6m, 2);
        marketplace.LineAnswers["op-2"] = RefusedLine("N11");
        await SendToEndAsync(seed, marketplace, await QueueManualSendAsync(seed), "newer");
        Assert.Equal(1, await OpenLineIssuesAsync(seed));
        marketplace.Release(1);
        Assert.True((await RunOnceAsync(seed, marketplace, older, "older-poll")).Succeeded);
        Assert.Equal(1, await OpenLineIssuesAsync(seed));
    }

    private static RemoteOperationLine RefusedLine(string platform) =>
        new(platform == "HEPSIBURADA" ? Sku : Barcode, false, null, platform == "PAZARAMA" ? "PAZARAMA_PRICE_STOCK_REJECTED" : $"{platform}_LINE_REJECTED", false, "Satır reddedildi");

    private async Task<int> OpenLineIssuesAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var prefix = $"price-inventory:{seed.Run.Connection.Id}:{Barcode}:";
        return await db.OperationalIssues.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.DedupeKey.StartsWith(prefix) && x.Status != IssueStatus.Resolved);
    }

    private static readonly RemoteOperationLine PriceOnlyLine = new(Barcode, false, null, PriceStockService.PriceOnlyAppliedCode, true, "PRICE_ONLY_APPLIED");
    private static readonly RemoteOperationLine NotSentLine = new(Barcode, false, null, "SHOPIFY_RATE_LIMITED", true, PriceStockService.NotSentLineStatus);

    // 5 is confirmed on Shopify; a safety stock of 1 makes the catch-up send 4, cut off with `cut`; the job ends as the queue
    // ends it (Succeeded, PRICE_INVENTORY_LINES_NOT_SENT) and the catch-up builds the same key again.
    private async Task<(Seed Seed, Marketplace Marketplace, IntegrationJob CutOff)> CutOffSendAsync(RemoteOperationLine cut)
    {
        var seed = await SeedAsync("SHOPIFY");
        var marketplace = new Marketplace("SHOPIFY");
        await SendConfirmedAsync(seed, marketplace, "j0");
        await SetSafetyStockAsync(seed, 1m);
        marketplace.LineAnswers[$"op-{marketplace.Operations.Count + 1}"] = cut;
        var cutOff = await CatchUpAsync(seed, marketplace, "four");
        Assert.NotNull(cutOff);
        var result = await SendToEndAsync(seed, marketplace, cutOff!.Id, "four");
        Assert.Equal((true, "PRICE_INVENTORY_LINES_NOT_SENT"), (result.Succeeded, result.ErrorCode));
        Assert.NotEqual(4m, (await OfferAsync(seed)).LastSentQuantity);
        Assert.Equal(cutOff.JobDedupKey, await CatchUpKeyAsync(seed));
        return (seed, marketplace, cutOff);
    }

    // One catch-up scan; the price/stock job it queued, if any.
    private async Task<IntegrationJob?> CatchUpAsync(Seed seed, Marketplace marketplace, string label)
    {
        var before = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Select(x => x.Id).ToHashSet();
        await RunCatchUpAsync(seed, marketplace, label);
        return (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).SingleOrDefault(x => !before.Contains(x.Id));
    }

    private async Task<int> OpenNotSentIssuesAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.DedupeKey == PriceStockService.NotSentIssueKey(seed.Run.Connection.Id, Barcode) && x.Status != IssueStatus.Resolved);
    }

    // Item 2, the barcode round trip: 4 is sent to code A (E); the variant's code becomes B and 4 is sent there; the code becomes
    // A again. Nothing was sent to A since E, so A's listing still holds what E sent: E still stands and nothing goes to A.
    [PostgreSqlFact]
    public async Task Trendyol_ABarcodeRoundTrip_LeavesTheFirstCodesSendStanding()
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await SeedAsync("TRENDYOL");
        var marketplace = new Marketplace("TRENDYOL");
        await SendConfirmedAsync(seed, marketplace, "j0");
        await SetSafetyStockAsync(seed, 1m);
        await RunCatchUpAsync(seed, marketplace, "four");
        var e = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey.StartsWith("price-inventory:", StringComparison.Ordinal));
        Assert.True((await SendToEndAsync(seed, marketplace, e.Id, "four")).Succeeded);
        await SetBarcodeAsync(seed, marketplace, "869300000009");
        var other = await CatchUpKeyAsync(seed);
        await RunCatchUpAsync(seed, marketplace, "code-b");
        Assert.True((await SendToEndAsync(seed, marketplace, Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey == other).Id, "code-b")).Succeeded);
        await SetBarcodeAsync(seed, marketplace, Barcode);
        Assert.Equal(e.JobDedupKey, await CatchUpKeyAsync(seed));
        var pushes = marketplace.Operations.Count;
        await RunCatchUpAsync(seed, marketplace, "code-a");
        Assert.Equal(pushes, marketplace.Operations.Count);
        Assert.Equal(e.JobDedupKey, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Single(x => x.Id == e.Id).JobDedupKey);
    }

    // The variant's Trendyol code changes, saved as a link edit is (the save resets the offer's send marks: a new address).
    private async Task SetBarcodeAsync(Seed seed, Marketplace marketplace, string barcode)
    {
        await using var db = fixture.CreateContext();
        var link = await db.MarketplaceVariantLinks.SingleAsync(x => x.VariantId == seed.VariantId);
        link.ExternalBarcode = barcode;
        link.ExternalId = barcode;
        link.Version++;
        await db.SaveChangesAsync();
        marketplace.AnswerBarcode = barcode;
    }

    // The panel's settings as the run's (external writes on).
    private static Microsoft.Extensions.Configuration.IConfiguration PanelConfiguration(Seed seed) =>
        Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(new Microsoft.Extensions.Configuration.ConfigurationBuilder(), seed.Run.Settings).Build();

    // "Platformlarda Güncelle" for the product, through the panel's own service.
    private async Task PanelSendAsync(Seed seed)
    {
        await using var db = fixture.CreateContext(new FrozenClock(seed.Run.Clock.GetUtcNow()));
        var service = new InventoryService(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), TimeProvider.System), new FrozenClock(seed.Run.Clock.GetUtcNow()), PanelConfiguration(seed));
        var result = await service.EnqueueProductPriceInventorySyncAsync(seed.Run.Tenant.Id, seed.ProductId, seed.Run.Connection.Id, $"k-{Guid.NewGuid():N}", "test", CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Code);
    }

    // The owner's safety stock edit, through the panel's own service (it clears the stock mark and queues the variant's dispatch).
    private async Task SetSafetyStockAsync(Seed seed, decimal safetyStock)
    {
        await using var db = fixture.CreateContext(new FrozenClock(seed.Run.Clock.GetUtcNow()));
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == seed.OfferId);
        var service = new InventoryService(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), TimeProvider.System), new FrozenClock(seed.Run.Clock.GetUtcNow()), PanelConfiguration(seed));
        var result = await service.UpdateOfferAsync(seed.Run.Tenant.Id, Guid.NewGuid(), offer.Id, offer.Version,
            new UpdateChannelOfferCommand(offer.ListPrice, offer.SalePrice, offer.Currency, offer.VatRate, offer.VatInclusion, offer.RoundingMode, safetyStock, offer.Status, "güvenlik stoğu"), CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Code);
    }

    // J1 carries 6 and waits; the price becomes 110 and an order makes the stock 4; the dispatch's H (4 at 110) is refused for
    // its price; J1's stale answer sets the stock mark back and queues the follow-up dispatch, run here: its send (queued, not
    // run) carries the stock 4 without the price, under {H's key}:superseded:{J1}. Returns the dispatch and that send.
    private async Task<(IntegrationJob Dispatch, IntegrationJob Send)> StockOnlyFollowUpBesideAPriceRefusalAsync(Seed seed, Marketplace marketplace)
    {
        await SendConfirmedAsync(seed, marketplace, "j0");
        await SetStockAsync(seed, 6m, 2);
        var j1 = await QueueManualSendAsync(seed);
        Assert.Equal(JobCompletionKind.Retry, (await RunOnceAsync(seed, marketplace, j1, "j1-submit")).Kind);
        var j1Operation = marketplace.Operations.Count;
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SalePrice, 110m).SetProperty(x => x.PriceVersion, x => x.PriceVersion + 1));
        await SetStockAsync(seed, 4m, 3);
        await RunDispatchAsync(seed, marketplace, "order");
        var h = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey.StartsWith("price-inventory:", StringComparison.Ordinal));
        Assert.Equal((4m, 110m, false), (Assert.Single(Lines(h)).Quantity, Lines(h)[0].SalePrice, Lines(h)[0].PriceOmitted));
        Assert.Equal("PRICE_INVENTORY_REJECTED", (await SendToEndAsync(seed, marketplace, h.Id, "h", PriceReason)).ErrorCode);
        marketplace.Release(j1Operation);
        Assert.True((await RunOnceAsync(seed, marketplace, j1, "j1-poll")).Succeeded);
        await MarkAsync(seed, j1, JobStatus.Succeeded);
        Assert.Null((await OfferAsync(seed)).LastStockProjectionVersion);

        var dispatch = Assert.Single(await FollowUpsAsync(seed));
        Assert.True((await RunOnceAsync(seed, marketplace, dispatch.Id, "follow-up-dispatch")).Succeeded);
        var send = Assert.Single(await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync), x => x.JobDedupKey == PriceInventoryOutboxPolicy.SupersededSendDedupKey(h.JobDedupKey, j1));
        Assert.Equal((4m, false, true), (Assert.Single(Lines(send)).Quantity, Lines(send)[0].QuantityOmitted, Lines(send)[0].PriceOmitted));
        Assert.Equal(h.JobDedupKey, await CatchUpKeyAsync(seed));
        return (dispatch, send);
    }
}
