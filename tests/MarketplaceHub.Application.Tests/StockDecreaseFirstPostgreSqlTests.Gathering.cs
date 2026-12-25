using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Pazarama's waiting price edits and increases go in one request (PriceSendGathering, off by default): fewer requests, the same lines
// with the same values as one send each.
public sealed partial class StockDecreaseFirstPostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData("PAZARAMA", false, 3)]
    [InlineData("PAZARAMA", true, 1)]
    [InlineData("TRENDYOL", true, 3)]
    public async Task WaitingPriceEdits_GoInOneRequest_OnlyOnPazaramaAndOnlyWhenSwitchedOn(string platform, bool gather, int sends)
    {
        var store = await SeedStoreAsync(platform);
        var offers = await EditPricesOfThreeAsync(store);

        await RunDispatchesAsync(store, gather);

        var queued = await SendsAsync(store);
        Assert.Equal(sends, queued.Count);
        Assert.All(queued, send => Assert.Equal(JobPriorityPolicy.Interactive, send.Priority));
        var lines = queued.SelectMany(send => Payload(send.PayloadJson).Lines).ToList();
        Assert.Equal(offers.OrderBy(x => x.Key).Select(x => (x.Key, x.Value, 10m)), lines.OrderBy(x => x.OfferId).Select(x => (x.OfferId, x.SalePrice, x.Quantity)));
        var closed = (await DispatchesAsync(store, "price")).Where(x => x.Status == JobStatus.Cancelled).ToList();
        Assert.Equal(sends == 1 ? 2 : 0, closed.Count);
        Assert.All(closed, dispatch => Assert.Equal((PriceSendGathering.GatheredCode, PriceSendGathering.GatheredSummary), (dispatch.LastErrorCode, dispatch.LastErrorSummary)));
    }

    // What a gathered send carries is what the single sends would, a first price among them.
    [PostgreSqlFact]
    public async Task AGatheredLine_IsTheLineItsOwnSendWouldCarry()
    {
        var single = await SeedStoreAsync("PAZARAMA");
        await EditPricesOfThreeAsync(single);
        await RunDispatchesAsync(single, gather: false);
        var gathered = await SeedStoreAsync("PAZARAMA");
        await EditPricesOfThreeAsync(gathered);
        await RunDispatchesAsync(gathered, gather: true);

        Assert.Equal(await LinesAsync(single), await LinesAsync(gathered));

        async Task<List<object>> LinesAsync(Store store) => [.. (await SendsAsync(store)).SelectMany(send => Payload(send.PayloadJson).Lines).OrderBy(line => line.Barcode)
            .Select(line => (object)(line.Barcode, line.Quantity, line.SalePrice, line.ListPrice, line.PriceOmitted, line.QuantityOmitted, line.PriceHeld, line.StockHeld))];
    }

    // A sale is never gathered, and a price edit of the sold variant stays out while the sale waits or its send is on its way.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASale_KeepsItsOwnSendAndItsPlace(bool dispatched)
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await EditPricesOfThreeAsync(store);
        await SellAsync(store, 1m);

        if (dispatched)
        {
            var sale = await LeaseNextWriteAsync();
            Assert.Equal(JobPriorityPolicy.Realtime, sale?.Priority);
            Assert.True(await CompleteAsync(sale!, await ProcessAsync(sale!, gather: true)));
        }
        await RunDispatchAsync((await DispatchesAsync(store, "price")).Last(), gather: true);

        var sends = await SendsAsync(store);
        var own = sends.Where(send => send.Priority == JobPriorityPolicy.Realtime).Select(send => Payload(send.PayloadJson)).ToList();
        Assert.Equal(dispatched ? [(store.Variant.Id, 9m)] : [], own.Select(payload => (payload.VariantId!.Value, Assert.Single(payload.Lines).Quantity)));
        var batch = Payload(Assert.Single(sends, send => send.Priority == JobPriorityPolicy.Interactive).PayloadJson);
        Assert.Equal(2, batch.Lines.Count);
        Assert.DoesNotContain(batch.Lines, line => line.VariantId == store.Variant.Id);
        Assert.Equal(JobStatus.Pending, Assert.Single(await DispatchesAsync(store, "price"), x => x.CorrelationId == $"stock:{store.Variant.Id:N}").Status);
    }

    // A stock increase waiting beside the price edits is another kind of change: each kind is gathered with its own.
    [PostgreSqlFact]
    public async Task AnIncrease_IsNotGatheredWithPriceEdits()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await CountAsync(store, 12m);
        await EditPricesOfThreeAsync(store, ownToo: false);
        await RunDispatchAsync((await DispatchesAsync(store, "price")).First(), gather: true);

        Assert.Equal(2, Payload(Assert.Single(await SendsAsync(store)).PayloadJson).Lines.Count);
        Assert.Equal(JobStatus.Pending, Assert.Single(await DispatchesAsync(store, "manual")).Status);
    }

    // Decision C holds for every gathered change: one made after the last order read waits for the next read, the older ones go.
    [PostgreSqlFact]
    public async Task AChangeStillWaitingForItsOrderRead_IsNotGathered()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await EditPricesOfThreeAsync(store);
        var read = DateTimeOffset.UtcNow.AddMinutes(-1);
        var newest = (await DispatchesAsync(store, "price"))[2];
        await using (var db = database.CreateContext())
        {
            db.ConnectionSyncPolicies.Add(new() { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, ConnectionId = store.Connection.Id, ResourceType = "ORDERS", IntervalSeconds = 60, Enabled = true, Version = 1 });
            db.SyncCursors.Add(new() { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, ConnectionId = store.Connection.Id, ResourceType = OrderFreshnessGatePolicy.OrderReadCursor, LastAttemptAt = read, LastSuccessAt = read.AddSeconds(5) });
            await db.SaveChangesAsync();
            await db.IntegrationJobs.Where(x => x.ConnectionId == store.Connection.Id && x.Id != newest.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CreatedAt, read.AddMinutes(-1)));
        }
        await RunDispatchAsync((await DispatchesAsync(store, "price"))[0], gather: true);

        Assert.Equal(2, Payload(Assert.Single(await SendsAsync(store)).PayloadJson).Lines.Count);
        Assert.Equal(newest.Id, Assert.Single(await DispatchesAsync(store, "price"), x => x.Status == JobStatus.Pending).Id);
    }

    // The price of one gathered variant changes again before the request goes: the request goes with the new price, in one piece.
    [PostgreSqlFact]
    public async Task APriceChangedBeforeTheRequest_GoesWithItsNewValueInTheSameRequest()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        var offers = await EditPricesOfThreeAsync(store);
        await RunDispatchesAsync(store, gather: true);
        await EditPriceAsync(store, store.Offer.Id, 140m);
        offers[store.Offer.Id] = 140m;

        var (result, bodies) = await SubmitAsync(Assert.Single(await SendsAsync(store)));

        Assert.Equal(JobCompletionKind.Retry, result.Kind);
        var (price, stock) = PazaramaBatchMapper.PayloadCodeLists(Assert.Single(bodies));
        Assert.Equal((3, 3), (price.Count, stock.Count));
        var send = Assert.Single(await SendsAsync(store));
        Assert.Equal(offers.OrderBy(x => x.Key), Payload(send.PayloadJson).Lines.OrderBy(x => x.OfferId).Select(x => KeyValuePair.Create(x.OfferId, x.SalePrice)));
        // The second edit joined the request that carries it: it makes none of its own.
        Assert.DoesNotContain(await DispatchesAsync(store, "price"), dispatch => dispatch.Status == JobStatus.Pending);
    }

    // The stock of one gathered variant is sold before the request goes: the sale's own send carries it, the others still go.
    [PostgreSqlFact]
    public async Task AVariantSoldBeforeTheRequest_IsLeftToTheSale_AndTheOthersGo()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await EditPricesOfThreeAsync(store);
        await RunDispatchesAsync(store, gather: true);
        await SellAsync(store, 1m);

        var (result, bodies) = await SubmitAsync(Assert.Single(await SendsAsync(store)));

        Assert.Equal(JobCompletionKind.Retry, result.Kind);
        Assert.Single(bodies);
        var lines = Payload(Assert.Single(await SendsAsync(store)).PayloadJson).Lines;
        Assert.Equal(2, lines.Count);
        Assert.DoesNotContain(lines, line => line.VariantId == store.Variant.Id);
        Assert.Equal((JobStatus.Pending, JobPriorityPolicy.Realtime), Assert.Single((await DispatchesAsync(store, "order")).Select(x => (x.Status, x.Priority))));
    }

    // Values that already wait in a gathered request are not queued a second time by another dispatch of the same variant.
    [PostgreSqlFact]
    public async Task ADispatchOfValuesAGatheredSendCarries_AddsNoSecondSend()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await CountAsync(store, 12m);
        await EditPricesOfThreeAsync(store);
        await RunDispatchAsync((await DispatchesAsync(store, "price")).First(), gather: true);
        await RunDispatchAsync(Assert.Single(await DispatchesAsync(store, "manual")), gather: true);

        var send = Assert.Single(await SendsAsync(store));
        Assert.Equal(12m, Assert.Single(Payload(send.PayloadJson).Lines, line => line.VariantId == store.Variant.Id).Quantity);
    }

    // The store's product with two more sizes, the price of each (or of the two alone) edited; the sale price by offer.
    private async Task<Dictionary<Guid, decimal>> EditPricesOfThreeAsync(Store store, bool ownToo = true)
    {
        var added = new[] { ("SD-2", "869300000102", "Beden=M"), ("SD-3", "869300000103", "Beden=L") }.Select(x => NewVariant(store.Tenant, store.Product, x.Item1, x.Item2, x.Item3)).ToList();
        var offers = added.Select(variant => NewOffer(store.Tenant, store.Connection, variant)).ToList();
        await using (var db = database.CreateContext())
        {
            db.ProductVariants.AddRange(added);
            db.InventoryItems.AddRange(added.Select(variant => NewStock(store.Tenant, variant)));
            db.ChannelOffers.AddRange(offers);
            db.MarketplaceVariantLinks.AddRange(added.Select(variant => NewLink(store.Tenant, store.Connection, variant)));
            await db.SaveChangesAsync();
        }
        var prices = new Dictionary<Guid, decimal>();
        foreach (var offerId in ownToo ? offers.Select(x => x.Id).Prepend(store.Offer.Id) : offers.Select(x => x.Id))
        {
            prices[offerId] = 130m + prices.Count;
            await EditPriceAsync(store, offerId, prices[offerId]);
        }
        return prices;
    }

    // The store's price dispatches as the queue would run them: one after the other, a closed one never.
    private async Task RunDispatchesAsync(Store store, bool gather)
    {
        while ((await DispatchesAsync(store, "price")).FirstOrDefault(x => x.Status == JobStatus.Pending) is { } next) await RunDispatchAsync(next, gather);
    }

    private async Task RunDispatchAsync(IntegrationJob job, bool gather)
    {
        await using var db = database.CreateContext();
        await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Leased));
        var result = await GatheringProcessor(db, gather, new()).ProcessAsync(job.TenantId, job.ConnectionId!.Value, job.JobType, job.PayloadJson, job.CorrelationId, CancellationToken.None, job.Id);
        Assert.True(result.Succeeded, $"{result.ErrorCode} {result.ErrorSummary}");
        await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
    }

    private async Task<JobExecutionResult> ProcessAsync(LeasedJob job, bool gather)
    {
        await using var db = database.CreateContext();
        return await GatheringProcessor(db, gather, new()).ProcessAsync(job.TenantId, job.ConnectionId!.Value, job.JobType, job.PayloadJson, job.CorrelationId, CancellationToken.None, job.Id);
    }

    // The send's SUBMIT against a scripted Pazarama that takes it, with the request bodies it got.
    private async Task<(JobExecutionResult Result, List<string> Bodies)> SubmitAsync(IntegrationJob send)
    {
        var bodies = new List<string>();
        var port = new GoldenMarketplace();
        port.Answers["inventory.Push"] = args =>
        {
            bodies.Add((string)args[0]!);
            return AdapterResult<RemoteOperationRef>.Success(new("p:op1:3:0", "PRICE_INVENTORY", DateTimeOffset.UtcNow));
        };
        await using var db = database.CreateContext();
        await db.IntegrationJobs.Where(x => x.Id == send.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Leased));
        var result = await GatheringProcessor(db, true, port).ProcessAsync(send.TenantId, send.ConnectionId!.Value, send.JobType, send.PayloadJson, send.CorrelationId, CancellationToken.None, send.Id);
        return (result, bodies);
    }

    private static MarketplaceJobProcessor GatheringProcessor(AppDbContext db, bool gather, GoldenMarketplace port) =>
        new(db, null!, null!, port, port, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FeatureFlags:ExternalWrites"] = "true",
            [PriceSendGathering.Setting] = gather ? "true" : null
        }).Build(), TimeProvider.System);
}
