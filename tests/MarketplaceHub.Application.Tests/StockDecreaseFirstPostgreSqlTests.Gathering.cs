using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A store's waiting price edits and increases go in one request (PriceSendGathering, off by default): fewer requests, the same lines
// with the same values as one send each. The other marketplaces' own cases are in StockDecreaseFirstPostgreSqlTests.GatheringPlatforms.cs.
public sealed partial class StockDecreaseFirstPostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData("PAZARAMA", false, 3)]
    [InlineData("PAZARAMA", true, 1)]
    [InlineData("TRENDYOL", false, 3)]
    [InlineData("TRENDYOL", true, 1)]
    [InlineData("HEPSIBURADA", false, 3)]
    [InlineData("HEPSIBURADA", true, 1)]
    [InlineData("N11", false, 3)]
    [InlineData("N11", true, 1)]
    [InlineData("SHOPIFY", false, 3)]
    [InlineData("SHOPIFY", true, 1)]
    public async Task WaitingPriceEdits_GoInOneRequest_OnlyWhenSwitchedOn(string platform, bool gather, int sends)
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

    // What a gathered send carries is what the single sends would: first prices, an offer with its own price (Özel Fiyat) and one at the panel price.
    [PostgreSqlTheory]
    [InlineData("PAZARAMA")]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("SHOPIFY")]
    public async Task AGatheredLine_IsTheLineItsOwnSendWouldCarry(string platform)
    {
        var single = await SeedStoreAsync(platform);
        await EditPricesOfThreeAsync(single);
        await PanelPriceAsync(single);
        await RunDispatchesAsync(single, gather: false);
        var gathered = await SeedStoreAsync(platform);
        await EditPricesOfThreeAsync(gathered);
        await PanelPriceAsync(gathered);
        await RunDispatchesAsync(gathered, gather: true);

        Assert.Equal(await LinesAsync(single), await LinesAsync(gathered));
        var batch = Payload(Assert.Single(await SendsAsync(gathered)).PayloadJson);
        Assert.Equal([130m, 200m, 200m], batch.Lines.Select(line => line.SalePrice).Order());
        Assert.Equal(130m, batch.Lines.Single(line => line.OfferId == gathered.Offer.Id).SalePrice);

        // The panel price is 200; the first offer keeps its own.
        async Task PanelPriceAsync(Store store)
        {
            await using var db = database.CreateContext();
            await db.ProductVariants.Where(x => x.TenantId == store.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DefaultSalePrice, 200m).SetProperty(x => x.DefaultListPrice, 210m));
            await db.ChannelOffers.Where(x => x.TenantId == store.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.FollowsPanelPrice, x => x.Id != store.Offer.Id));
        }

        async Task<List<object>> LinesAsync(Store store) => [.. (await SendsAsync(store)).SelectMany(send => Payload(send.PayloadJson).Lines).OrderBy(line => line.Barcode)
            .Select(line => (object)(line.Barcode, line.MerchantSku, line.HepsiburadaSku, line.ExternalVariantId, line.Quantity, line.SalePrice, line.ListPrice, line.PriceOmitted, line.QuantityOmitted, line.PriceHeld, line.StockHeld, line.PriceNote))];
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
        await AddOrderReadAsync(store, read);
        await using (var db = database.CreateContext())
        {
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

    // Pazarama refuses any request that carries one bad barcode: the good lines go and only the bad one is refused.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARequestRefusedOverOneLine_SendsTheOthers_AndOnlyThatLineIsRefused(bool stockToo)
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await EditPricesOfThreeAsync(store);
        await RunDispatchesAsync(store, gather: true);
        var pazarama = new FakePazarama { BadStock = stockToo ? store.Variant.Barcode : null, BadPrice = store.Variant.Barcode };

        await FinishAsync(Assert.Single(await SendsAsync(store)), pazarama, "PRICE_INVENTORY_PARTIAL_FAILURE");

        await using (var db = database.CreateContext())
        {
            var rows = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.ConnectionId == store.Connection.Id).ToListAsync();
            Assert.Equal(2, rows.Count(x => x.Result == PriceStockSendResults.Applied && x.OfferId != store.Offer.Id));
            Assert.Equal(PriceStockSendResults.Rejected, Assert.Single(rows, x => x.OfferId == store.Offer.Id).Result);
            Assert.Equal(1, await db.OperationalIssues.CountAsync(x => x.TenantId == store.Tenant.Id));
            // What Pazarama took of the bad line stays taken.
            Assert.Equal(stockToo, (await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == store.Offer.Id)).LastStockProjectionVersion is null);
        }
        Assert.Empty(await DispatchesAsync(store, "superseded"));
    }

    // Lines whose part met a passing error did not go and were not refused: nothing calls them so, what Pazarama took of them stays taken,
    // and each goes by itself with what it still owes.
    [PostgreSqlFact]
    public async Task LinesThatOnlyDidNotGo_AreNotRefused_AndGoByThemselves()
    {
        using var model = PostgreSqlTenantIsolationFixture.UseService(new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true });
        var store = await SeedStoreAsync("PAZARAMA");
        await EditPricesOfThreeAsync(store);
        await RunDispatchesAsync(store, gather: true);

        await FinishAsync(Assert.Single(await SendsAsync(store)), new() { PricesUnavailable = true }, PriceSendGathering.LeftToOwnSendCode);

        await using (var db = database.CreateContext())
        {
            Assert.All(await db.PriceStockSendLogs.AsNoTracking().Where(x => x.ConnectionId == store.Connection.Id).ToListAsync(), row => Assert.Equal((PriceStockSendResults.Failed, PazaramaBatchMapper.NotSentCode), (row.Result, row.ErrorCode)));
            Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == store.Tenant.Id));
        }
        await using (var db = database.CreateContext())
        {
            var states = await db.OfferWriteStates.AsNoTracking().Where(x => x.TenantId == store.Tenant.Id).ToListAsync();
            Assert.Equal(3, states.Count);
            Assert.All(states, state => Assert.Equal((OfferConfirmedStates.Confirmed, state.StockDesired), (state.StockConfirmedState, state.StockConfirmed)));
        }
        var own = await DispatchesAsync(store, "superseded");
        Assert.Equal(3, own.Count);
        foreach (var dispatch in own) await RunDispatchAsync(dispatch, gather: true);
        var sends = (await SendsAsync(store)).Where(x => Payload(x.PayloadJson).GatheredVariantIds is null).ToList();
        Assert.Equal(3, sends.Count);
        Assert.All(sends, send => Assert.True(Assert.Single(Payload(send.PayloadJson).Lines) is { QuantityOmitted: true, PriceOmitted: false }));
    }

    // Pazarama takes the request and refuses one line in its answer: only that line is refused, the others are confirmed.
    [PostgreSqlFact]
    public async Task ALineRefusedInTheAnswer_IsTheOnlyRefusedOne()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await EditPricesOfThreeAsync(store);
        await RunDispatchesAsync(store, gather: true);

        await FinishAsync(Assert.Single(await SendsAsync(store)), new() { RefusedInAnswer = store.Variant.Barcode }, "PRICE_INVENTORY_PARTIAL_FAILURE");

        await using var db = database.CreateContext();
        var rows = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.ConnectionId == store.Connection.Id).ToListAsync();
        Assert.Equal([store.Offer.Id], rows.Where(x => x.Result == PriceStockSendResults.Rejected).Select(x => x.OfferId));
        Assert.Equal(2, rows.Count(x => x.Result == PriceStockSendResults.Applied));
        Assert.Equal(1, await db.OperationalIssues.CountAsync(x => x.TenantId == store.Tenant.Id));
        Assert.Empty(await DispatchesAsync(store, "superseded"));
    }

    // Pazarama refuses the whole send for a reason of its own (it took no line at all): no line is refused or marked sent, and each goes by
    // itself, where a line that is really bad gets its refusal and is not sent again.
    [PostgreSqlFact]
    public async Task ASendOfWhichNothingWasTaken_RefusesNoLine_AndEachGoesByItself()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await EditPricesOfThreeAsync(store);
        await RunDispatchesAsync(store, gather: true);

        await FinishAsync(Assert.Single(await SendsAsync(store)), new() { RefusesAll = true }, PriceSendGathering.LeftToOwnSendCode);

        await AssertAllLeftUnsentAsync(store, 3);
        var own = await DispatchesAsync(store, "superseded");
        Assert.Equal(3, own.Count);
        await RunDispatchAsync(own[0], gather: true);
        var single = Assert.Single(await SendsAsync(store), x => Payload(x.PayloadJson).GatheredVariantIds is null);
        Assert.Equal("PAZARAMA_REQUEST_REJECTED", (await RunSendAsync(single, new() { RefusesAll = true })).Result.ErrorCode);
        Assert.Equal(3, (await DispatchesAsync(store, "superseded")).Count);
    }

    // Every line of the send is logged as not sent, no problem is recorded and no price is marked as sent.
    private async Task AssertAllLeftUnsentAsync(Store store, int count)
    {
        await using var db = database.CreateContext();
        var rows = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.ConnectionId == store.Connection.Id).ToListAsync();
        Assert.Equal(count, rows.Count);
        Assert.All(rows, row => Assert.Equal((PriceStockSendResults.Failed, PazaramaBatchMapper.NotSentCode), (row.Result, row.ErrorCode)));
        Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == store.Tenant.Id));
        Assert.All(await db.ChannelOffers.AsNoTracking().Where(x => x.ConnectionId == store.Connection.Id).ToListAsync(), offer => Assert.Equal((null, null), (offer.LastPriceHash, offer.LastSentSalePrice)));
    }

    // At most 500 changes go together: of 501 the last one goes alone.
    [PostgreSqlFact]
    public async Task FiveHundredAndOneWaitingEdits_GoAsFiveHundredAndOne()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await EditPriceAsync(store, store.Offer.Id, 130m);
        await AddWaitingEditsAsync(store, PriceSendGathering.MaximumJobs);

        await RunDispatchesAsync(store, gather: true);

        Assert.Equal([1, PriceSendGathering.MaximumJobs], (await SendsAsync(store)).Select(send => Payload(send.PayloadJson).Lines.Count).Order());
    }

    // The split budget runs out while Pazarama refuses every price: neither a line that stood alone nor one the split did not reach is
    // refused or marked sent, and all go by themselves.
    [PostgreSqlFact]
    public async Task WhenEveryPriceIsRefusedAndTheSplitEnds_AllLinesGoByThemselves()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await EditPriceAsync(store, store.Offer.Id, 130m);
        await AddWaitingEditsAsync(store, 39);
        await RunDispatchesAsync(store, gather: true);

        await FinishAsync(Assert.Single(await SendsAsync(store)), new() { RefusesPrices = true }, PriceSendGathering.LeftToOwnSendCode);

        await AssertAllLeftUnsentAsync(store, 40);
        var own = await DispatchesAsync(store, "superseded");
        Assert.Equal(40, own.Count);
        await RunDispatchAsync(own[0], gather: true);
        Assert.Single(await SendsAsync(store), x => Payload(x.PayloadJson).GatheredVariantIds is null);
    }

    // More sizes of the store's product, each with its price change waiting.
    private async Task AddWaitingEditsAsync(Store store, int count)
    {
        var added = Enumerable.Range(0, count).Select(number => NewVariant(store.Tenant, store.Product, $"SD-M{number}", $"8694{number:000000000}", $"Beden={number}")).ToList();
        var offers = added.Select(variant => NewOffer(store.Tenant, store.Connection, variant)).ToList();
        await using var db = database.CreateContext();
        db.ProductVariants.AddRange(added);
        db.InventoryItems.AddRange(added.Select(variant => NewStock(store.Tenant, variant)));
        db.ChannelOffers.AddRange(offers);
        db.MarketplaceVariantLinks.AddRange(added.Select(variant => NewLink(store.Tenant, store.Connection, variant)));
        await StockProjectionOutbox.EnqueuePriceChangesAsync(db, store.Tenant.Id, offers, DateTimeOffset.UtcNow, CancellationToken.None);
        await db.SaveChangesAsync();
    }

    // Two workers with a dispatch each of the same variant at the same moment: one of them waits (the store's one operation of a kind at a
    // time) and then finds the values in the first one's send.
    [PostgreSqlFact]
    public async Task TwoWorkersGatheringAtOnce_SendEachVariantOnce()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await EditPricesOfThreeAsync(store);
        await EditPriceAsync(store, store.Offer.Id, 145m);
        var same = (await DispatchesAsync(store, "price")).Where(x => x.CorrelationId == $"stock:{store.Variant.Id:N}").ToList();
        Assert.Equal(2, same.Count);
        await using (var db = database.CreateContext())
            await db.IntegrationJobs.Where(x => x.ConnectionId == store.Connection.Id && x.CorrelationId == same[0].CorrelationId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Leased));

        var results = await Task.WhenAll(same.Select(dispatch => ProcessAsync(dispatch)));
        Assert.All(results, result => Assert.True(result.Succeeded || result.ErrorCode == "CONNECTION_OPERATION_BUSY", result.ErrorCode));
        foreach (var (dispatch, result) in same.Zip(results)) if (!result.Succeeded) await RunDispatchAsync(dispatch, gather: true);

        var lines = (await SendsAsync(store)).SelectMany(send => Payload(send.PayloadJson).Lines).ToList();
        Assert.Equal(3, lines.Count);
        Assert.Equal(145m, Assert.Single(lines, line => line.OfferId == store.Offer.Id).SalePrice);
    }

    // C-2: a change made after the gathered one's own order read wait still waits for the next read when the request goes; it does not
    // join it with a value no order read has covered. The others go.
    [PostgreSqlFact]
    public async Task AChangeMadeBeforeTheBatchButStillWaitingForItsOrderRead_DoesNotJoinIt()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await EditPricesOfThreeAsync(store);
        await RunDispatchesAsync(store, gather: true);
        await EditPriceAsync(store, store.Offer.Id, 145m);
        var batch = Assert.Single(await SendsAsync(store));
        var changed = Assert.Single(await DispatchesAsync(store, "price"), x => x.Status == JobStatus.Pending);
        await AddOrderReadAsync(store, batch.CreatedAt.AddSeconds(-20));
        await using (var db = database.CreateContext())
        {
            // The gathered changes are a minute old, the order read twenty seconds, the new change ten; the batch was made after all of them.
            var payload = Payload(batch.PayloadJson) with { GatheredChangedAt = batch.CreatedAt.AddMinutes(-1) };
            await db.IntegrationJobs.Where(x => x.Id == batch.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PayloadJson, JsonSerializer.Serialize(payload)));
            await db.IntegrationJobs.Where(x => x.Id == changed.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CreatedAt, batch.CreatedAt.AddSeconds(-10)));
        }

        await SubmitAsync(Assert.Single(await SendsAsync(store)));

        Assert.DoesNotContain(Payload(Assert.Single(await SendsAsync(store)).PayloadJson).Lines, line => line.OfferId == store.Offer.Id);
        Assert.Equal(JobStatus.Pending, Assert.Single(await DispatchesAsync(store, "price"), x => x.Id == changed.Id).Status);
    }

    // Pazarama as its documents say: a request with a barcode it does not take is refused whole, what it took is answered per barcode. Driven
    // through the panel's own request splitting, as the send asked for it.
    private sealed class FakePazarama
    {
        public string? BadStock { get; init; }
        public string? BadPrice { get; init; }
        public string? RefusedInAnswer { get; init; }
        public bool RefusesAll { get; init; }
        public bool RefusesPrices { get; init; }
        public bool PricesUnavailable { get; init; }

        public GoldenMarketplace Port()
        {
            var port = new GoldenMarketplace();
            var payload = "";
            port.Answers["inventory.Push"] = args =>
            {
                payload = (string)args[0]!;
                return PazaramaPriceStockPush.PushAsync(PazaramaPriceInventoryRules.Split(payload)!, AnswerAsync, () => DateTimeOffset.UtcNow, CancellationToken.None, port.Calls[^1].Contains(" isolatesRefused ", StringComparison.Ordinal)).GetAwaiter().GetResult();
            };
            port.Answers["products.GetOperation"] = args =>
            {
                var id = (string)args[0]!;
                var (price, stock) = PazaramaBatchMapper.PayloadCodeLists(payload);
                return AdapterResult<RemoteOperationStatus>.Success(PazaramaBatchMapper.Merge(id, [.. PazaramaBatchMapper.ParseOperation(id).Select(part => (part, (IReadOnlyList<PazaramaBatchMapper.BatchItem>)(part.Sent
                    ? [.. (part.Family == "p" ? price : stock).Skip(part.Offset ?? 0).Take(part.ExpectedCount).Select(code => new PazaramaBatchMapper.BatchItem(code, code == RefusedInAnswer ? PazaramaBatchMapper.BatchState.Failed : PazaramaBatchMapper.BatchState.Succeeded, null))]
                    : [])))]));
            };
            return port;
        }

        private Task<AdapterResult<JsonDocument>> AnswerAsync(string path, string body, CancellationToken cancellationToken)
        {
            var bad = path == PazaramaHttpClient.StockUpdate ? BadStock : BadPrice;
            if (PricesUnavailable && path == PazaramaHttpClient.PriceUpdate) return Task.FromResult(AdapterResult<JsonDocument>.Failure(new(AdapterErrorClass.Remote5xx, "PAZARAMA_REMOTE_ERROR", "Pazarama yanıt vermiyor.", 503, null, null)));
            return Task.FromResult(RefusesAll || RefusesPrices && path == PazaramaHttpClient.PriceUpdate || bad is not null && body.Contains(bad, StringComparison.Ordinal)
                ? AdapterResult<JsonDocument>.Failure(new(AdapterErrorClass.Validation, "PAZARAMA_REQUEST_REJECTED", "Pazarama isteği reddetti: Ürün bulunamadı", 400, null, null))
                : AdapterResult<JsonDocument>.Success(JsonDocument.Parse($$"""{"data":"{{Guid.NewGuid():N}}","success":true}""")));
        }
    }

    // One run of a send (its SUBMIT or its POLL) against the marketplace.
    private async Task<(JobExecutionResult Result, GoldenMarketplace Port)> RunSendAsync(IntegrationJob send, FakePazarama pazarama, GoldenMarketplace? port = null)
    {
        port ??= pazarama.Port();
        await using var db = database.CreateContext();
        var payload = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == send.Id).Select(x => x.PayloadJson).SingleAsync();
        return (await GatheringProcessor(db, true, port).ProcessAsync(send.TenantId, send.ConnectionId!.Value, send.JobType, payload, send.CorrelationId, CancellationToken.None, send.Id), port);
    }

    // A send run to its end: the request, then its answer.
    private async Task FinishAsync(IntegrationJob send, FakePazarama pazarama, string code)
    {
        var (submitted, port) = await RunSendAsync(send, pazarama);
        Assert.Equal("PRICE_INVENTORY_BATCH_PENDING", submitted.ErrorCode);
        var (result, _) = await RunSendAsync(send, pazarama, port);
        Assert.Equal(code, result.ErrorCode);
        await using var db = database.CreateContext();
        await db.IntegrationJobs.Where(x => x.Id == send.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded).SetProperty(x => x.CompletedAt, DateTimeOffset.UtcNow));
    }

    private async Task<JobExecutionResult> ProcessAsync(IntegrationJob job)
    {
        await using var db = database.CreateContext();
        return await GatheringProcessor(db, true, new()).ProcessAsync(job.TenantId, job.ConnectionId!.Value, job.JobType, job.PayloadJson, job.CorrelationId, CancellationToken.None, job.Id);
    }

    private async Task AddOrderReadAsync(Store store, DateTimeOffset read)
    {
        await using var db = database.CreateContext();
        db.ConnectionSyncPolicies.Add(new() { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, ConnectionId = store.Connection.Id, ResourceType = "ORDERS", IntervalSeconds = 60, Enabled = true, Version = 1 });
        db.SyncCursors.Add(new() { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, ConnectionId = store.Connection.Id, ResourceType = OrderFreshnessGatePolicy.OrderReadCursor, LastAttemptAt = read, LastSuccessAt = read.AddSeconds(5) });
        await db.SaveChangesAsync();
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

    // İşlem Takibi: each dispatch knows the send it joined, the one that ran (SUCCEEDED), the ones it took along (CANCELLED) and one whose
    // values already waited in it. A sale then takes the first variant out of the send: its dispatch says only that it joined one, and never
    // shows the line of the older send that still names the variant, with the price before the edit.
    [PostgreSqlFact]
    public async Task ADispatchShowsTheSendItJoined_AndNoOlderOneOnceThatDroppedItsVariant()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        var offers = await EditPricesOfThreeAsync(store);
        await RunDispatchesAsync(store, gather: true);
        var first = Assert.Single(await SendsAsync(store));
        Assert.Equal(JobCompletionKind.Retry, (await SubmitAsync(first)).Result.Kind);
        await using (var db = database.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == first.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.RetryScheduled));
        var seen = (await DispatchesAsync(store, "price")).Select(x => x.Id).ToHashSet();
        foreach (var offerId in offers.Keys.Where(x => x != store.Offer.Id).Append(store.Offer.Id)) await EditPriceAsync(store, offerId, offers[offerId] + 20m);
        await RunDispatchesAsync(store, gather: true);
        var second = Assert.Single(await SendsAsync(store), x => x.Id != first.Id);
        var joined = (await DispatchesAsync(store, "price")).Where(x => !seen.Contains(x.Id)).ToList();
        Assert.Equal(3, joined.Count);
        foreach (var dispatch in joined) Assert.Equal((second.Id, (string?)JobChangeOutcomes.Running), await ShownAsync(dispatch));

        // The values already wait in the second send: the same dispatch run again joins it too.
        var again = joined.Single(x => x.Status == JobStatus.Succeeded);
        await using (var db = database.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == again.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PayloadJson, x => x.PayloadJson.Replace(second.Id.ToString("N"), first.Id.ToString("N"))));
        await RunDispatchAsync(again, gather: true);
        Assert.Equal((second.Id, (string?)JobChangeOutcomes.Running), await ShownAsync(again));

        await SellAsync(store, 1m);
        await SubmitAsync(second);
        Assert.DoesNotContain(Payload((await SendsAsync(store)).Single(x => x.Id == second.Id).PayloadJson).Lines, line => line.VariantId == store.Variant.Id);
        Assert.Equal((null, (string?)JobChangeOutcomes.JoinedGatheredSend), await ShownAsync(joined.Single(x => x.CorrelationId == $"stock:{store.Variant.Id:N}")));

        // The send a dispatch's detail shows, and what it says without a line.
        async Task<(Guid?, string?)> ShownAsync(IntegrationJob dispatch)
        {
            await using var db = database.CreateContext();
            await db.IntegrationJobs.Where(x => x.Id == dispatch.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastErrorCode, PriceSendGathering.GatheredCode).SetProperty(x => x.CompletedAt, x => x.CompletedAt ?? DateTimeOffset.UtcNow));
            var summary = (await new JobChangesService(db, new PriceStockSendLogService(db), null!, TimeProvider.System).SummaryAsync(store.Tenant.Id, dispatch.Id, CancellationToken.None)).Value!;
            return (summary.SpawnedJobs.Select(x => (Guid?)x.Id).SingleOrDefault(), summary.Outcome);
        }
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
            [PriceSendGathering.PazaramaSetting] = gather ? "true" : null,
            [PriceSendGathering.PlatformsSetting] = gather ? "TRENDYOL, hepsiburada,N11,SHOPIFY" : null
        }).Build(), TimeProvider.System);

    // The panel's link to a job (/jobs?ara={id}) looks it up with this search, newest first, at most 50: it must name that job alone.
    [PostgreSqlFact]
    public async Task TheLinkToAGatheredSend_FindsThatSendAlone()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        var offers = await EditPricesOfThreeAsync(store);
        await RunDispatchesAsync(store, gather: true);
        var send = Assert.Single(await SendsAsync(store));
        foreach (var offer in offers) await EditPriceAsync(store, offer.Key, offer.Value + 20m);
        Assert.Equal(JobCompletionKind.Retry, (await SubmitAsync(send)).Result.Kind);
        await using var db = database.CreateContext();
        var found = (await new JobOperationsService(db, TimeProvider.System).PageAsync(store.Tenant.Id, new JobListQuery(Search: send.Id.ToString(), Limit: 50), CancellationToken.None)).Value!.Items;
        Assert.Equal([send.Id], found.Select(x => x.Id));
    }
}
