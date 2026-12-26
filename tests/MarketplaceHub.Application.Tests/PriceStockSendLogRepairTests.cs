using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The send log's request key and the repair's proof rules, without a database.
public sealed class PriceStockSendLogRepairTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 18, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Sent = Now.AddHours(-3);
    private const string Barcode = "SHOPIFY-SKU-0001-BLACK-XL";

    private static string ShopifyId(params string[] barcodes) => ShopifyHttpClient.EncodeCompletedOperation(
        barcodes.Select(code => new RemoteOperationLine(code, true, "gid://shopify/ProductVariant/48000000000001", null, false, "COMPLETED")).ToList());

    [Fact]
    public void RequestKey_KeepsAnIdThatFitsAndNeverSharesAKeyBetweenTwoLongOnes()
    {
        Assert.Equal("LISTING_INVENTORY:81", PriceStockSendLogPolicy.RequestKey("  LISTING_INVENTORY:81 "));
        Assert.Null(PriceStockSendLogPolicy.RequestKey(" "));
        var prefix = new string('A', 300);

        var first = PriceStockSendLogPolicy.RequestKey(prefix + "1")!;
        var second = PriceStockSendLogPolicy.RequestKey(prefix + "2")!;

        Assert.Equal(256, first.Length);
        Assert.NotEqual(first, second);
        Assert.Equal(first, PriceStockSendLogPolicy.RequestKey(prefix + "1"));
        // What the rows held before: the id cut off at 256 characters, equal for both.
        Assert.Equal(PriceStockSendLogPolicy.LegacyRequestKey(prefix + "1"), PriceStockSendLogPolicy.LegacyRequestKey(prefix + "2"));
    }

    // The cause on live: a Shopify operation id carries the whole answer, so a request of two or three lines is longer than
    // the 256 characters the column keeps, and the rows were written with a cut-off id the poll never asked for.
    [Fact]
    public void AShopifyIdOfSeveralLinesIsLongerThanTheColumn()
    {
        Assert.True(ShopifyId(Barcode).Length < 400);
        Assert.All(new[] { ShopifyId(Barcode, "SHOPIFY-SKU-0002"), ShopifyId(Barcode, "SHOPIFY-SKU-0002", "SHOPIFY-SKU-0003") }, id => Assert.True(id.Length > 256));
        var long3 = ShopifyId(Barcode, "SHOPIFY-SKU-0002", "SHOPIFY-SKU-0003");

        Assert.NotEqual(PriceStockSendLogPolicy.LegacyRequestKey(long3), PriceStockSendLogPolicy.RequestKey(long3));
        Assert.Equal(PriceStockSendLogPolicy.RequestKey(long3), PriceStockSendLogPolicy.RequestKey(long3));
    }

    private static PriceStockSendLog Row(string? requestId, decimal? quantity = 5, decimal? sale = 120, decimal? list = 150) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = Guid.Empty,
        JobId = Guid.Empty,
        OfferId = Guid.Empty,
        PlatformCode = "SHOPIFY",
        Barcode = Barcode,
        Currency = "TRY",
        Trigger = "AUTOMATIC",
        Result = PriceStockSendResults.Submitted,
        NewQuantity = quantity,
        NewSalePrice = sale,
        NewListPrice = list,
        ExternalRequestId = PriceStockSendLogPolicy.RequestKey(requestId),
        CreatedAt = Sent
    };

    private static PriceStockSendLogRepair.JobFacts Job(JobStatus status, string? operationId, DateTimeOffset? submitted = null, string? errorCode = null, DateTimeOffset? completed = null) => new(
        Guid.Empty, Guid.Empty, status, completed ?? Sent.AddMinutes(1), Sent, errorCode,
        JsonSerializer.Serialize(new PriceInventoryJobPayload(Guid.Empty, Guid.Empty, "POLL", "h", "{}", [], operationId, submitted ?? Sent)));

    private static PriceStockSendLogRepair.OfferFacts Offer(DateTimeOffset? sentAt, string? code = Barcode, decimal? quantity = 5, decimal? sale = 120, decimal? list = 150) =>
        new(Guid.Empty, Guid.Empty, code, quantity, sale, list, sentAt);

    [Fact]
    public void AShopifyRowIsSettledFromTheStoredAnswerOfItsOwnRequest()
    {
        var id = ShopifyId(Barcode, "SHOPIFY-SKU-0002", "SHOPIFY-SKU-0003");

        var decision = PriceStockSendLogRepair.Decide(Row(id), Job(JobStatus.Succeeded, id), null, Now);

        Assert.Equal(PriceStockSendResults.Applied, decision!.Result);
    }

    [Fact]
    public void AShopifyRowWhoseLineTheStoredAnswerRefusedOrDidNotSendIsNotApplied()
    {
        string Answer(RemoteOperationLine line) => ShopifyHttpClient.EncodeCompletedOperation([line]);
        var refused = Answer(new(Barcode, false, null, "SHOPIFY_INVENTORY_REJECTED", false, "stok reddedildi"));
        var notSent = Answer(new(Barcode, false, null, "RATE_LIMIT", true, "NOT_SENT"));
        var other = Answer(new("SOMETHING-ELSE", true, "gid://shopify/ProductVariant/1", null, false, "COMPLETED"));

        Assert.Equal(PriceStockSendResults.Rejected, PriceStockSendLogRepair.Decide(Row(refused), Job(JobStatus.ManualReview, refused), null, Now)!.Result);
        var priceWritten = Answer(new(Barcode, false, null, PriceStockService.StockRefusedPriceWrittenCode, false, "Stock refused."));
        var half = PriceStockSendLogRepair.Decide(Row(priceWritten), Job(JobStatus.ManualReview, priceWritten), null, Now)!;
        Assert.Equal((PriceStockSendResults.Rejected, PriceStockService.StockRefusedPriceWrittenCode, "Fiyat yazıldı, stok reddedildi: Stock refused."), (half.Result, half.Code, half.Message));
        Assert.Equal(PriceStockSendResults.Failed, PriceStockSendLogRepair.Decide(Row(notSent), Job(JobStatus.Succeeded, notSent), null, Now)!.Result);
        Assert.Equal(PriceStockSendResults.Unknown, PriceStockSendLogRepair.Decide(Row(other), Job(JobStatus.Succeeded, other), null, Now)!.Result);
    }

    [Fact]
    public void ARowOfAnEarlierRequestOfTheSameJobGetsNoOutcomeOfTheLatterOne()
    {
        var earlier = ShopifyId(Barcode);
        var latest = ShopifyId(Barcode, "SHOPIFY-SKU-0002");

        var decision = PriceStockSendLogRepair.Decide(Row(earlier), Job(JobStatus.Succeeded, latest), null, Now);

        Assert.Equal((PriceStockSendResults.Unknown, PriceStockSendLogRepair.UnrecordedCode), (decision!.Result, decision.Code));
    }

    [Fact]
    public void WithoutAStoredAnswerOnlyTheOffersOwnMarksOfThisSendProveIt()
    {
        const string id = "BATCH-1";
        var row = Row(id);

        // Applied: this job's poll wrote the marks (LastSentAt is its SubmittedAt) and they equal what the row carried.
        Assert.Equal(PriceStockSendResults.Applied, PriceStockSendLogRepair.Decide(row, Job(JobStatus.Succeeded, id), Offer(Sent), Now)!.Result);
        // A later send of the same values wrote the marks at another time: nothing proves this row's send.
        Assert.Equal(PriceStockSendResults.Unknown, PriceStockSendLogRepair.Decide(row, Job(JobStatus.Succeeded, id), Offer(Sent.AddMinutes(5)), Now)!.Result);
        // Other values, another code, no marks at all.
        Assert.Equal(PriceStockSendResults.Unknown, PriceStockSendLogRepair.Decide(row, Job(JobStatus.Succeeded, id), Offer(Sent, quantity: 6), Now)!.Result);
        Assert.Equal(PriceStockSendResults.Unknown, PriceStockSendLogRepair.Decide(row, Job(JobStatus.Succeeded, id), Offer(Sent, code: "OTHER"), Now)!.Result);
        Assert.Equal(PriceStockSendResults.Unknown, PriceStockSendLogRepair.Decide(row, Job(JobStatus.Succeeded, id), Offer(null), Now)!.Result);
        Assert.Equal(PriceStockSendResults.Unknown, PriceStockSendLogRepair.Decide(row, Job(JobStatus.Succeeded, id), null, Now)!.Result);
        // A job that did not succeed proves no application, whatever the marks say.
        Assert.Equal(PriceStockSendResults.Unknown, PriceStockSendLogRepair.Decide(row, Job(JobStatus.Dead, id), Offer(Sent), Now)!.Result);
        // A value the row left out is not compared.
        Assert.Equal(PriceStockSendResults.Applied, PriceStockSendLogRepair.Decide(Row(id, quantity: null), Job(JobStatus.Succeeded, id), Offer(Sent, quantity: 9), Now)!.Result);
    }

    [Fact]
    public void AnUnprovenRowIsUnknownWithATruthfulMessage()
    {
        var decision = PriceStockSendLogRepair.Decide(Row("BATCH-1"), Job(JobStatus.ManualReview, "BATCH-1"), Offer(Sent), Now)!;

        Assert.Equal((PriceStockSendResults.Unknown, PriceStockSendLogRepair.UnrecordedCode), (decision.Result, decision.Code));
        Assert.Contains("Sonuç kaydı tamamlanamadı", decision.Message);
    }

    [Fact]
    public void AJobBlockedByTheMarketplaceRefusingTheWholeRequestRejectsItsRows()
    {
        var decision = PriceStockSendLogRepair.Decide(Row("BATCH-1"), Job(JobStatus.Blocked, "BATCH-1", errorCode: "PRICE_INVENTORY_REJECTED"), null, Now)!;

        Assert.Equal((PriceStockSendResults.Rejected, "PRICE_INVENTORY_REJECTED"), (decision.Result, decision.Code));
    }

    [Theory]
    [InlineData(JobStatus.Pending)]
    [InlineData(JobStatus.Leased)]
    [InlineData(JobStatus.RetryScheduled)]
    public void ARowOfAJobThatStillRunsIsLeftToItsOwnPoll(JobStatus status) =>
        Assert.Null(PriceStockSendLogRepair.Decide(Row("BATCH-1"), Job(status, "BATCH-1"), Offer(Sent), Now));

    [Fact]
    public void AJobThatJustEndedAndAJobPurgedRecentlyAreLeftAlone()
    {
        Assert.Null(PriceStockSendLogRepair.Decide(Row("BATCH-1"), Job(JobStatus.Succeeded, "BATCH-1", completed: Now.AddMinutes(-1)), Offer(Sent), Now));
        Assert.Null(PriceStockSendLogRepair.Decide(Row("BATCH-1"), null, null, Now));
        var old = Row("BATCH-1"); old.CreatedAt = Now.AddDays(-2);
        Assert.Equal(PriceStockSendResults.Unknown, PriceStockSendLogRepair.Decide(old, null, null, Now)!.Result);
    }
}
