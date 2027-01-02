using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Gathered sends (PriceSendGathering) on the marketplaces that take the whole request at once (Trendyol, Hepsiburada, n11) or line by line
// (Shopify): what goes, and what becomes of the lines when a request or a line does not.
public sealed partial class StockDecreaseFirstPostgreSqlTests
{
    public static TheoryData<string> GatheringPlatforms => ["TRENDYOL", "HEPSIBURADA", "N11", "SHOPIFY"];

    [Theory]
    [InlineData(null, null, "TRENDYOL", false)]
    [InlineData(null, "TRENDYOL", "TRENDYOL", true)]
    [InlineData(null, "trendyol , N11", "N11", true)]
    [InlineData(null, "TRENDYOL", "HEPSIBURADA", false)]
    [InlineData("true", null, "TRENDYOL", false)]
    [InlineData("true", null, "PAZARAMA", true)]
    [InlineData(null, "true", "TRENDYOL", false)]
    public void OnlyANamedMarketplaceGathers(string? pazarama, string? platforms, string platform, bool gathers) =>
        Assert.Equal(gathers, PriceSendGathering.Enabled(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [PriceSendGathering.PazaramaSetting] = pazarama,
            [PriceSendGathering.PlatformsSetting] = platforms
        }).Build(), platform));

    // Every line answered as taken: each offer is marked sent, as after its own send.
    [PostgreSqlTheory]
    [MemberData(nameof(GatheringPlatforms))]
    public async Task AGatheredSendTakenWhole_MarksEveryOfferSent(string platform)
    {
        var (store, offers, send) = await GatheredAsync(platform);

        Assert.True((await AnswerAsync(send, Takes, line => Line(platform, line, true))).Succeeded);

        await using var db = database.CreateContext();
        Assert.Equal(offers.OrderBy(x => x.Key).Select(x => (x.Key, (decimal?)x.Value, (decimal?)10m)),
            (await db.ChannelOffers.AsNoTracking().Where(x => x.ConnectionId == store.Connection.Id).ToListAsync()).OrderBy(x => x.Id).Select(x => (x.Id, x.LastSentSalePrice, x.LastSentQuantity)));
        Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == store.Tenant.Id));
        Assert.Empty(await DispatchesAsync(store, "superseded"));
    }

    // One refused line: it alone is refused, the others are marked sent.
    [PostgreSqlTheory]
    [MemberData(nameof(GatheringPlatforms))]
    public async Task ALineRefusedInAGatheredSend_IsTheOnlyRefusedOne(string platform)
    {
        var (store, _, send) = await GatheredAsync(platform);

        Assert.Equal("PRICE_INVENTORY_PARTIAL_FAILURE", (await AnswerAsync(send, Takes, line => Line(platform, line, line.OfferId != store.Offer.Id))).ErrorCode);

        await using var db = database.CreateContext();
        var rows = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.ConnectionId == store.Connection.Id).ToListAsync();
        Assert.Equal([store.Offer.Id], rows.Where(x => x.Result == PriceStockSendResults.Rejected).Select(x => x.OfferId));
        Assert.Equal(2, rows.Count(x => x.Result == PriceStockSendResults.Applied));
        Assert.Equal(1, await db.OperationalIssues.CountAsync(x => x.TenantId == store.Tenant.Id));
        Assert.Empty(await DispatchesAsync(store, "superseded"));
    }

    // A request refused whole names no line: none is refused or marked sent, and each goes by itself, where a bad one gets its own refusal.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", true)]
    [InlineData("HEPSIBURADA", true)]
    [InlineData("HEPSIBURADA", false)]
    [InlineData("N11", true)]
    [InlineData("N11", false)]
    [InlineData("SHOPIFY", true)]
    public async Task AGatheredRequestRefusedWhole_IsSentLineByLine(string platform, bool atTheSend)
    {
        var (store, offers, send) = await GatheredAsync(platform);

        var result = atTheSend
            ? (await RunAsync(send, Refuses(AdapterErrorClass.Validation))).Result
            : await AnswerAsync(send, Takes, null, "REJECTED");

        Assert.Equal((JobCompletionKind.Succeeded, PriceSendGathering.LeftToOwnSendCode), (result.Kind, result.ErrorCode));
        await EndAsync(send);
        await AssertAllLeftUnsentAsync(store, 3);
        var own = await DispatchesAsync(store, "superseded");
        Assert.Equal(3, own.Count);
        foreach (var dispatch in own) await RunDispatchAsync(dispatch, gather: true);
        var sends = (await SendsAsync(store)).Where(x => Payload(x.PayloadJson).GatheredVariantIds is null).ToList();
        Assert.Equal(offers.OrderBy(x => x.Key).Select(x => (x.Key, x.Value)), sends.Select(x => Assert.Single(Payload(x.PayloadJson).Lines)).OrderBy(x => x.OfferId).Select(x => (x.OfferId, x.SalePrice)));
        // Alone, the refusal is the line's own: it is not sent again.
        Assert.Equal("GOLDEN_REFUSED", (await RunAsync(sends[0], Refuses(AdapterErrorClass.Validation))).Result.ErrorCode);
        Assert.Equal(3, (await DispatchesAsync(store, "superseded")).Count);
    }

    // A refusal that is not about the lines (a refused sign-in) stands as it is: five hundred sends would meet the same.
    [PostgreSqlFact]
    public async Task AGatheredSendRefusedForTheSignIn_IsNotSplit()
    {
        var (store, _, send) = await GatheredAsync("TRENDYOL");

        Assert.Equal("GOLDEN_REFUSED", (await RunAsync(send, Refuses(AdapterErrorClass.Authentication))).Result.ErrorCode);

        Assert.Empty(await DispatchesAsync(store, "superseded"));
    }

    // The store's writes closed while the send was under way: no send of their own can be queued, so none is promised and the refusal stands.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("N11")]
    public async Task AGatheredRequestRefusedAfterTheWritesClosed_KeepsItsRefusal(string platform)
    {
        var (store, _, send) = await GatheredAsync(platform);

        var result = await AnswerAsync(send, Takes, null, "REJECTED", beforeAnswer: () => CloseWritesAsync(store));

        Assert.Equal("PRICE_INVENTORY_REJECTED", result.ErrorCode);
        Assert.Empty(await DispatchesAsync(store, "superseded"));
    }

    // The same when the answer refuses one line and leaves the others: not every line was refused, and the job does not say so.
    [PostgreSqlFact]
    public async Task AnUploadFailedAfterTheWritesClosed_SaysThatAPartWasNotApplied()
    {
        var (store, _, send) = await GatheredAsync("HEPSIBURADA");

        var result = await AnswerAsync(send, Takes, line => line.OfferId == store.Offer.Id ? Line("HEPSIBURADA", line, false) : null, unlistedUnconfirmed: true, beforeAnswer: () => CloseWritesAsync(store));

        Assert.Equal("PRICE_INVENTORY_PARTIAL_FAILURE", result.ErrorCode);
        Assert.Empty(await DispatchesAsync(store, "superseded"));
    }

    // A closed write switch is no line's fault, also where the adapter names it a Validation error.
    [PostgreSqlFact]
    public async Task AGatheredSendMeetingAClosedSwitch_IsNotSplit()
    {
        var (store, _, send) = await GatheredAsync("N11");

        Assert.Equal("N11_EXTERNAL_WRITES_DISABLED", (await RunAsync(send, Refuses(AdapterErrorClass.Validation, "N11_EXTERNAL_WRITES_DISABLED"))).Result.ErrorCode);

        Assert.Empty(await DispatchesAsync(store, "superseded"));
    }

    // Shopify takes the lines one by one: of a send cut off part-way the lines written stay written, the others go by themselves at once,
    // without a problem record.
    [PostgreSqlFact]
    public async Task AGatheredShopifySendCutOffPartWay_LeavesTheRestToTheirOwnSends()
    {
        var (store, _, send) = await GatheredAsync("SHOPIFY");

        var result = await AnswerAsync(send, Takes, line => line.OfferId == store.Offer.Id ? Line("SHOPIFY", line, true) : new(line.Barcode, false, null, "SHOPIFY_RATE_LIMIT", true, PriceStockService.NotSentLineStatus));

        Assert.Equal((JobCompletionKind.Succeeded, PriceSendGathering.LeftToOwnSendCode), (result.Kind, result.ErrorCode));
        await using var db = database.CreateContext();
        Assert.Equal([store.Offer.Id], await db.ChannelOffers.AsNoTracking().Where(x => x.ConnectionId == store.Connection.Id && x.LastSentSalePrice != null).Select(x => x.Id).ToListAsync());
        Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == store.Tenant.Id));
        Assert.Equal(2, (await DispatchesAsync(store, "superseded")).Count);
    }

    // A failed Hepsiburada upload names some lines: those are refused, the ones it leaves out go by themselves.
    [PostgreSqlFact]
    public async Task AFailedHepsiburadaUpload_RefusesItsNamedLine_AndLeavesTheRestToTheirOwnSends()
    {
        var (store, _, send) = await GatheredAsync("HEPSIBURADA");

        var result = await AnswerAsync(send, Takes, line => line.OfferId == store.Offer.Id ? Line("HEPSIBURADA", line, false) : null, unlistedUnconfirmed: true);

        Assert.Equal("PRICE_INVENTORY_PARTIAL_FAILURE", result.ErrorCode);
        Assert.Contains("2 satır tek tek gönderilecek, 1 satır uygulanmadı", result.ErrorSummary);
        await using var db = database.CreateContext();
        // Left out of a failed upload is not proof that it did not go: the row says so, and the old value is no longer taken as confirmed.
        Assert.Equal(2, await db.PriceStockSendLogs.CountAsync(x => x.ConnectionId == store.Connection.Id && x.OfferId != store.Offer.Id && x.ErrorCode == "PRICE_INVENTORY_UPLOAD_FAILED"));
        Assert.Equal(1, await db.OperationalIssues.CountAsync(x => x.TenantId == store.Tenant.Id));
        var own = await DispatchesAsync(store, "superseded");
        Assert.Equal(2, own.Count);
        Assert.DoesNotContain(own, x => x.CorrelationId == StockProjectionOutbox.CorrelationId(store.Variant.Id));
    }

    // Two variants tied to one marketplace code cannot go in one request: they go by themselves, the others together.
    [PostgreSqlFact]
    public async Task VariantsSharingAMarketplaceCode_StayOutOfTheGatheredSend()
    {
        var store = await SeedStoreAsync("TRENDYOL");
        await EditPricesOfThreeAsync(store);
        await AddWaitingEditsAsync(store, 1);
        await using (var db = database.CreateContext())
        {
            var twins = await db.ProductVariants.Where(x => x.TenantId == store.Tenant.Id && (x.Sku == "SD-2" || x.Sku == "SD-3")).Select(x => x.Id).ToListAsync();
            await db.MarketplaceVariantLinks.Where(x => x.ConnectionId == store.Connection.Id && twins.Contains(x.VariantId)).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalBarcode, "869300000199"));
        }

        await RunDispatchesAsync(store, gather: true);

        Assert.Equal([1, 1, 2], (await SendsAsync(store)).Select(send => Payload(send.PayloadJson).Lines.Count).Order());
    }

    // A sale goes first on every marketplace: the sold variant stays out of the gathered send.
    [PostgreSqlTheory]
    [MemberData(nameof(GatheringPlatforms))]
    public async Task ASaleIsNeverGathered(string platform)
    {
        var store = await SeedStoreAsync(platform);
        await EditPricesOfThreeAsync(store);
        await SellAsync(store, 1m);
        await RunDispatchAsync((await DispatchesAsync(store, "price")).Last(), gather: true);

        var batch = Payload(Assert.Single(await SendsAsync(store)).PayloadJson);
        Assert.Equal(2, batch.Lines.Count);
        Assert.DoesNotContain(batch.Lines, line => line.VariantId == store.Variant.Id);
        Assert.Equal((JobStatus.Pending, JobPriorityPolicy.Realtime), Assert.Single((await DispatchesAsync(store, "order")).Select(x => (x.Status, x.Priority))));
    }

    // Shopify takes its lines one by one, and a sale waits for the send under way: its gathered sends stay small.
    [PostgreSqlFact]
    public async Task ShopifyGathersInSmallSends()
    {
        var store = await SeedStoreAsync("SHOPIFY");
        await EditPriceAsync(store, store.Offer.Id, 130m);
        await AddWaitingEditsAsync(store, 29);

        await RunDispatchesAsync(store, gather: true);

        Assert.Equal([5, 25], (await SendsAsync(store)).Select(send => Payload(send.PayloadJson).Lines.Count).Order());
    }

    private async Task<(Store Store, Dictionary<Guid, decimal> Offers, IntegrationJob Send)> GatheredAsync(string platform)
    {
        var store = await SeedStoreAsync(platform);
        var offers = await EditPricesOfThreeAsync(store);
        await RunDispatchesAsync(store, gather: true);
        return (store, offers, Assert.Single(await SendsAsync(store)));
    }

    private static AdapterResult<RemoteOperationRef> Takes() => AdapterResult<RemoteOperationRef>.Success(new("op-1", "PRICE_INVENTORY", DateTimeOffset.UtcNow));

    private static Func<AdapterResult<RemoteOperationRef>> Refuses(AdapterErrorClass error, string code = "GOLDEN_REFUSED") => () => AdapterResult<RemoteOperationRef>.Failure(new(error, code, "Pazaryeri isteği reddetti.", 400, null, null));

    // One line of an answer as the marketplace names it; Hepsiburada names the refused ones alone.
    private static RemoteOperationLine? Line(string platform, PriceInventoryPushLine line, bool taken) => platform == "HEPSIBURADA"
        ? taken ? null : new(line.MerchantSku!, false, line.HepsiburadaSku, "GOLDEN_LINE", false, "REJECTED")
        : new(line.Barcode, taken, null, taken ? null : "GOLDEN_LINE", false, taken ? "SUCCESS" : "REJECTED");

    private async Task<(JobExecutionResult Result, GoldenMarketplace Port)> RunAsync(IntegrationJob send, Func<AdapterResult<RemoteOperationRef>> submit, GoldenMarketplace? port = null)
    {
        port ??= new();
        port.Answers["inventory.Push"] = _ => submit();
        await using var db = database.CreateContext();
        var payload = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == send.Id).Select(x => x.PayloadJson).SingleAsync();
        return (await GatheringProcessor(db, true, port).ProcessAsync(send.TenantId, send.ConnectionId!.Value, send.JobType, payload, send.CorrelationId, CancellationToken.None, send.Id), port);
    }

    // The send, then its answer.
    private async Task<JobExecutionResult> AnswerAsync(IntegrationJob send, Func<AdapterResult<RemoteOperationRef>> submit, Func<PriceInventoryPushLine, RemoteOperationLine?>? answer, string status = "COMPLETED", bool unlistedUnconfirmed = false,
        Func<Task>? beforeAnswer = null)
    {
        var (submitted, port) = await RunAsync(send, submit);
        Assert.Equal("PRICE_INVENTORY_BATCH_PENDING", submitted.ErrorCode);
        var lines = Payload(send.PayloadJson).Lines.Select(line => answer?.Invoke(line)).OfType<RemoteOperationLine>().ToList();
        port.Answers["products.GetOperation"] = _ => AdapterResult<RemoteOperationStatus>.Success(new("op-1", status, lines, UnlistedLinesUnconfirmed: unlistedUnconfirmed));
        if (beforeAnswer is not null) await beforeAnswer();
        return (await RunAsync(send, submit, port)).Result;
    }

    private async Task CloseWritesAsync(Store store)
    {
        await using var db = database.CreateContext();
        await db.PlatformConnections.Where(x => x.Id == store.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, "{\"ExternalWritesEnabled\":false}"));
    }

    private async Task EndAsync(IntegrationJob send)
    {
        await using var db = database.CreateContext();
        await db.IntegrationJobs.Where(x => x.Id == send.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded).SetProperty(x => x.CompletedAt, DateTimeOffset.UtcNow));
    }
}
