using System.Data.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Decision C (OrderFreshnessGatePolicy): a stock change waits for an order read of the store that started after it. One that leaves
// nothing to sell does not (OrderFreshnessWait.SoldOutAsync): a 0 raises no marketplace's number, whatever orders are still unread.
// In these stores the last order read ended before the change, so whatever must wait waits.
public sealed partial class StockDecreaseFirstPostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("SHOPIFY")]
    public async Task TheLastPieceSold_GoesAtOnce_WithoutTheOrderRead(string platform)
    {
        var store = await SeedUnreadStoreAsync(platform);
        await SellAsync(store, 10m);
        Assert.Null((await DispatchAnswerAsync(store, "order")).ErrorCode);

        var line = Assert.Single(Payload(Assert.Single(await SendsAsync(store)).PayloadJson).Lines);
        Assert.Equal((0m, false), (line.Quantity, line.QuantityOmitted));
    }

    // PTT AVM's send may carry the product's other variants, whose numbers are not 0.
    [PostgreSqlFact]
    public async Task OnPttAvm_TheLastPieceSold_StillWaits()
    {
        var store = await SeedUnreadStoreAsync("PTTAVM");
        await SellAsync(store, 10m);
        await AssertWaitsAsync(store, "order");
    }

    [PostgreSqlFact]
    public async Task ASaleThatLeavesAPiece_StillWaits()
    {
        var store = await SeedUnreadStoreAsync("N11");
        await SellAsync(store, 9m);
        await AssertWaitsAsync(store, "order");
    }

    // What counts is the number the store would get: 2 left behind a safety stock of 2 is 0 there, 3 left is 1. A count by hand that
    // ends at 0 is a decrease like a sale.
    [PostgreSqlTheory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public async Task TheSafetyStock_IsTakenOffFirst(int left, bool waits)
    {
        var store = await SeedUnreadStoreAsync("HEPSIBURADA");
        await using (var db = database.CreateContext())
            await db.ChannelOffers.Where(x => x.Id == store.Offer.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SafetyStock, 2m));
        await CountAsync(store, left);
        if (waits) await AssertWaitsAsync(store, "manual");
        else
        {
            Assert.Null((await DispatchAnswerAsync(store, "manual")).ErrorCode);
            Assert.Equal(0m, Assert.Single(Payload(Assert.Single(await SendsAsync(store)).PayloadJson).Lines).Quantity);
        }
    }

    // A price edit is no decrease: with nothing in stock it waits as before. So does a change whose stock row is gone: nothing is known to be 0.
    [PostgreSqlFact]
    public async Task APriceEditAtZero_AndAVariantWithoutAStockRow_StillWait()
    {
        var store = await SeedUnreadStoreAsync("N11");
        await SellAsync(store, 10m);
        await EditPriceAsync(store, store.Offer.Id, 130m);
        await AssertWaitsAsync(store, "price");

        await using (var db = database.CreateContext())
            await db.InventoryItems.Where(x => x.VariantId == store.Variant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LocationCode, "GONE"));
        await AssertWaitsAsync(store, "order");
    }

    // One size sold out, its sibling sold down to 4: the first goes alone, the sibling keeps waiting.
    [PostgreSqlFact]
    public async Task OnlyTheSizeThatIsGone_Goes()
    {
        var store = await SeedUnreadStoreAsync("TRENDYOL");
        var siblingOffer = await AddSiblingAsync(store);
        Store sibling;
        await using (var db = database.CreateContext())
            sibling = store with { Variant = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.ProductId == store.Product.Id && x.Id != store.Variant.Id) };
        await ProjectAsync(store, (NewLine(store, 10m), -60), (NewLine(sibling, 6m), -60));

        var answers = new Dictionary<string, string?>();
        foreach (var dispatch in await DispatchesAsync(store, "order")) answers[dispatch.CorrelationId] = (await AnswerAsync(dispatch)).ErrorCode;
        Assert.Equal(new Dictionary<string, string?> { [$"stock:{store.Variant.Id:N}"] = null, [$"stock:{sibling.Variant.Id:N}"] = OrderFreshnessGatePolicy.WaitCode }, answers);
        var line = Assert.Single(Payload(Assert.Single(await SendsAsync(store)).PayloadJson).Lines);
        Assert.Equal((store.Variant.Id, 0m), (line.VariantId, line.Quantity));
        Assert.NotEqual(siblingOffer, line.OfferId);
    }

    // The last piece of a variant in a waiting gathered request is sold: its 0 goes at once by itself, the request goes without it.
    [PostgreSqlFact]
    public async Task TheLastPieceOfAGatheredVariant_GoesByItself_AndTheOthersGoWithoutIt()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await EditPricesOfThreeAsync(store);
        await RunDispatchesAsync(store, gather: true);
        var gathered = Assert.Single(await SendsAsync(store));
        await AddOrderReadAsync(store, DateTimeOffset.UtcNow.AddMinutes(-1));
        await SellAsync(store, 10m);
        await RunDispatchAsync(Assert.Single(await DispatchesAsync(store, "order")), gather: true);

        var own = Assert.Single(await SendsAsync(store), x => x.Id != gathered.Id);
        Assert.Equal((store.Variant.Id, 0m, JobPriorityPolicy.Realtime), (Assert.Single(Payload(own.PayloadJson).Lines).VariantId, Assert.Single(Payload(own.PayloadJson).Lines).Quantity, own.Priority));
        var (result, bodies) = await SubmitAsync(gathered);
        Assert.Equal(JobCompletionKind.Retry, result.Kind);
        Assert.Single(bodies);
        var lines = Payload((await SendsAsync(store)).Single(x => x.Id == gathered.Id).PayloadJson).Lines;
        Assert.Equal(2, lines.Count);
        Assert.DoesNotContain(lines, line => line.VariantId == store.Variant.Id);
    }

    // The unread order was a cancellation: the piece comes back with its own change, which raises the number, so it waits for the read.
    [PostgreSqlFact]
    public async Task APieceThatComesBack_WaitsForTheOrderRead()
    {
        var store = await SeedUnreadStoreAsync("N11");
        await SellAsync(store, 10m);
        Assert.Null((await DispatchAnswerAsync(store, "order")).ErrorCode);
        await CountAsync(store, 11m);
        var back = Assert.Single(await DispatchesAsync(store, "manual"));
        Assert.Equal(JobPriorityPolicy.Interactive, back.Priority);
        Assert.Equal(OrderFreshnessGatePolicy.WaitCode, (await AnswerAsync(back)).ErrorCode);
        Assert.Single(await SendsAsync(store));
    }

    // The wait is skipped for a 0 only. A count that commits between that look at the stock and the build's own read would send its number
    // without the order read: nothing is queued or saved, the dispatch waits like any other change and sends once the orders are read.
    [PostgreSqlFact]
    public async Task StockRaisedBetweenTheLookAndTheBuild_WaitsAfterAll()
    {
        var store = await SeedUnreadStoreAsync("N11");
        await SellAsync(store, 10m);
        var job = Assert.Single(await DispatchesAsync(store, "order"));
        var before = await OfferRowAsync(store);
        var count = new CountBetween(() => CountAsync(store, 15m));
        await using (var db = database.CreateContext(count))
            Assert.Equal((JobCompletionKind.Retry, OrderFreshnessGatePolicy.WaitCode), await AnswerOfAsync(Processor(db).ProcessAsync(job.TenantId, job.ConnectionId!.Value, job.JobType, job.PayloadJson, job.CorrelationId, CancellationToken.None, job.Id)));
        Assert.True(count.Fired);
        Assert.Empty(await SendsAsync(store));
        Assert.Equal(before, await OfferRowAsync(store));

        await using (var db = database.CreateContext())
            await db.SyncCursors.Where(x => x.ConnectionId == store.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastAttemptAt, DateTimeOffset.UtcNow).SetProperty(x => x.LastSuccessAt, DateTimeOffset.UtcNow.AddSeconds(1)));
        Assert.Null((await AnswerAsync(job)).ErrorCode);
        Assert.Equal(15m, Assert.Single(Payload(Assert.Single(await SendsAsync(store)).PayloadJson).Lines).Quantity);

        static async Task<(JobCompletionKind, string?)> AnswerOfAsync(Task<JobExecutionResult> run) => (await run) is var result ? (result.Kind, result.ErrorCode) : default;
        async Task<string> OfferRowAsync(Store of)
        {
            await using var db = database.CreateContext();
            return System.Text.Json.JsonSerializer.Serialize(await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == of.Offer.Id));
        }
    }

    // Runs once, after the query that looks whether the variant is sold out.
    private sealed class CountBetween(Func<Task> count) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult> DataReaderClosingAsync(DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            if (Fired || !new[] { "\"Available\"", "\"SafetyStock\"", "\"PlatformCode\"", "LIMIT 1" }.All(part => command.CommandText.Contains(part, StringComparison.Ordinal))) return result;
            Fired = true;
            await count();
            return result;
        }
    }

    private async Task<Store> SeedUnreadStoreAsync(string platform)
    {
        var store = await SeedStoreAsync(platform);
        await AddOrderReadAsync(store, DateTimeOffset.UtcNow.AddMinutes(-1));
        return store;
    }

    private async Task<JobExecutionResult> DispatchAnswerAsync(Store store, string kind) => await AnswerAsync(Assert.Single(await DispatchesAsync(store, kind)));

    // A dispatch run once, whatever it answers.
    private async Task<JobExecutionResult> AnswerAsync(IntegrationJob job)
    {
        await using var db = database.CreateContext();
        return await Processor(db).ProcessAsync(job.TenantId, job.ConnectionId!.Value, job.JobType, job.PayloadJson, job.CorrelationId, CancellationToken.None, job.Id);
    }

    private async Task AssertWaitsAsync(Store store, string kind)
    {
        Assert.Equal(OrderFreshnessGatePolicy.WaitCode, (await DispatchAnswerAsync(store, kind)).ErrorCode);
        Assert.Empty(await SendsAsync(store));
    }
}
