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
        public List<string> Operations { get; } = [];
        public GoldenMarketplace Port { get; } = new();

        public Marketplace(string platform)
        {
            Port.Answers["inventory.Push"] = args =>
            {
                var json = (string)args[0]!;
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
                return AdapterResult<RemoteOperationRef>.Success(new(id, "PRICE_INVENTORY", Start.AddMinutes(number)));
            };
            Port.Answers["products.GetOperation"] = args =>
            {
                var id = (string)args[0]!;
                if (!released.Contains(id)) return AdapterResult<RemoteOperationStatus>.Success(new(id, "IN_PROGRESS", []));
                // PTT AVM answers per product (the code its import linked), the others per barcode.
                IReadOnlyList<RemoteOperationLine> lines = platform == "HEPSIBURADA" ? [] : [new(platform == "PTTAVM" ? "SP-MODEL" : Barcode, true, null, null, false)];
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
        var draft = await new PriceInventoryComposer(db).BuildAsync(run.Tenant.Id, run.Connection.Id, CancellationToken.None, productId: seed.ProductId);
        Assert.True(draft.Succeeded, draft.Error?.Code);
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(jobId, run.Connection.Id, "SUBMIT", draft.Value!.PayloadHash, draft.Value.PayloadJson, draft.Value.Lines, null, null, ProductId: seed.ProductId, Manual: true));
        db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"superseded-test:{jobId:N}", EffectIdempotencyKey = $"price-inventory:{jobId:N}", Status = JobStatus.Leased, AvailableAt = Start, CorrelationId = "test", CreatedAt = Start, Version = 1 });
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
            await db.IntegrationJobs.Where(x => x.Id == dead).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Dead).SetProperty(x => x.LastErrorCode, "PRICE_INVENTORY_OUTCOME_UNKNOWN"));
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
}
