using System.Text.Json;
using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class SaleStatusContractsTests
{
    private static readonly DateTimeOffset Asked = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    // R3: what "the owner closed it from the panel" means. Opened on the marketplace's own panel later: the old closing says nothing any more.
    [Theory]
    [InlineData(ListingSaleState.OffSale, ListingSaleState.OffSale, 30 * 24 * 60, true)]
    [InlineData(ListingSaleState.OffSale, ListingSaleState.OnSale, 5, true)]
    [InlineData(ListingSaleState.OffSale, null, null, true)]
    [InlineData(ListingSaleState.OffSale, ListingSaleState.OnSale, 2 * 24 * 60, false)]
    [InlineData(ListingSaleState.OnSale, ListingSaleState.OffSale, 2 * 24 * 60, false)]
    [InlineData(null, ListingSaleState.OffSale, 0, false)]
    public void AClosingCountsUntilTheOwnerOrTheMarketplaceUndoesIt(string? request, string? listed, int? readAfterMinutes, bool closed) =>
        Assert.Equal(closed, PanelSaleRequests.ClosedFromPanel(request, request is null ? null : Asked, listed, readAfterMinutes is { } minutes ? Asked.AddMinutes(minutes) : null));

    // The panel's switch reads the listed state: a closure for a stock of 0 is no closing anywhere (owner, 6 Nov 2026); where
    // closing archives, only an archive is one, and a block of the marketplace's own leaves the switch unknown.
    [Theory]
    [InlineData(false, ListingSaleState.OnSale, null, ListingSaleState.OnSale)]
    [InlineData(false, ListingSaleState.OffSale, null, ListingSaleState.OffSale)]
    [InlineData(false, ListingSaleState.OffSale, ListingSaleState.StockZero, ListingSaleState.OnSale)]
    [InlineData(false, null, null, null)]
    [InlineData(true, ListingSaleState.OffSale, ListingSaleState.Archived, ListingSaleState.OffSale)]
    [InlineData(true, ListingSaleState.OffSale, ListingSaleState.StockZero, ListingSaleState.OnSale)]
    [InlineData(true, ListingSaleState.OffSale, ListingSaleState.Blacklisted, null)]
    [InlineData(true, ListingSaleState.OffSale, ListingSaleState.Locked, null)]
    [InlineData(true, ListingSaleState.OffSale, null, null)]
    [InlineData(true, ListingSaleState.OnSale, null, ListingSaleState.OnSale)]
    [InlineData(true, null, null, null)]
    public void TheSwitchReadsTheListedState(bool archives, string? state, string? reason, string? expected) =>
        Assert.Equal(expected, new SaleStatusPlatform("X", false, "barcode", false, true, ClosesByArchive: archives).SwitchState(state, reason));

    // A unit sends the link's own id, or the barcode beside it where the link keeps the marketplace's variant id; none is guessed.
    [Fact]
    public void AUnitSendsTheCodeTheLinkHolds()
    {
        var byId = new SaleStatusPlatform("X", false, "barcode", false, true);
        var byBarcode = byId with { LinkCode = SaleStatusLinkCode.ExternalBarcode };

        Assert.Equal("869001", SaleStatusPlatforms.CodeOf(byId, " 869001 ", "ignored"));
        Assert.Equal("869001", SaleStatusPlatforms.CodeOf(byBarcode, "1013134938", " 869001 "));
        Assert.Null(SaleStatusPlatforms.CodeOf(byBarcode, "1013134938", null));
        Assert.Null(SaleStatusPlatforms.CodeOf(byBarcode, "1013134938", "  "));
        Assert.Null(SaleStatusPlatforms.CodeOf(byId, $"{MarketplaceVariantLinkHealth.ListingPlaceholderPrefix}x", null));
    }

    // İşlem Takibi: an opening is not called an archiving, and nothing says that the marketplace already did it.
    [Fact]
    public void TheJobSaysWhatWasAskedNotThatItWasDone()
    {
        static string Payload(bool close) => JsonSerializer.Serialize(new SaleStatusJobPayload(Guid.NewGuid(), ["869"], close, Asked));

        Assert.Equal(("Satışa açma", "Ürünün pazaryerinde satışa açılması istendi."), Said(SaleStatusJobPayload.ChangeOf(MarketplaceJobTypes.ProductArchive, Payload(close: false))));
        Assert.Equal(("Satışa kapatma", "Ürünün pazaryerinde satışa kapatılması istendi."), Said(SaleStatusJobPayload.ChangeOf(MarketplaceJobTypes.ProductArchive, Payload(close: true))));
        // An archive job of a listing, another job type or an unreadable payload keeps its own text.
        Assert.Null(SaleStatusJobPayload.ChangeOf(MarketplaceJobTypes.ProductArchive, """{"productId":"x","phase":"SUBMIT"}"""));
        Assert.Null(SaleStatusJobPayload.ChangeOf(MarketplaceJobTypes.ProductArchive, "not json"));
        Assert.Null(SaleStatusJobPayload.ChangeOf(MarketplaceJobTypes.ProductUpdate, Payload(close: true)));

        static (string, string?) Said(JobChangeView? change) => (change!.Value, change.Detail);
    }

    // Hepsiburada, n11 and Shopify (18 Dec 2026): only the closure the switch makes is a closing there (ByMerchant, Suspended, DRAFT);
    // a block of the marketplace's own or a closure without a reason leaves the switch unknown, and a stock of 0 is no closing.
    [Theory]
    [InlineData(PlatformCodes.Hepsiburada, ListingSaleState.OffSale, ListingSaleState.BySeller, ListingSaleState.OffSale)]
    [InlineData(PlatformCodes.Hepsiburada, ListingSaleState.OffSale, ListingSaleState.StockZero, ListingSaleState.OnSale)]
    [InlineData(PlatformCodes.Hepsiburada, ListingSaleState.OffSale, ListingSaleState.Suspended, null)]
    [InlineData(PlatformCodes.Hepsiburada, ListingSaleState.OffSale, ListingSaleState.Locked, null)]
    [InlineData(PlatformCodes.Hepsiburada, ListingSaleState.OnSale, null, ListingSaleState.OnSale)]
    [InlineData(PlatformCodes.N11, ListingSaleState.OffSale, ListingSaleState.Suspended, ListingSaleState.OffSale)]
    [InlineData(PlatformCodes.N11, ListingSaleState.OffSale, ListingSaleState.BeforeSale, null)]
    [InlineData(PlatformCodes.N11, ListingSaleState.OffSale, null, null)]
    [InlineData(PlatformCodes.N11, ListingSaleState.OffSale, ListingSaleState.StockZero, ListingSaleState.OnSale)]
    [InlineData(PlatformCodes.Shopify, ListingSaleState.OffSale, ListingSaleState.Draft, ListingSaleState.OffSale)]
    [InlineData(PlatformCodes.Shopify, ListingSaleState.OffSale, ListingSaleState.Archived, null)]
    [InlineData(PlatformCodes.Shopify, null, null, null)]
    [InlineData(PlatformCodes.Pazarama, ListingSaleState.OffSale, null, ListingSaleState.OffSale)]
    public void EachMarketplaceKnowsItsOwnClosing(string platform, string? state, string? reason, string? expected) =>
        Assert.Equal(expected, SaleStatusPlatforms.Of(platform)!.SwitchState(state, reason));

    // Shopify's list names a draft and nothing of an active product: the job's own read takes a listed product as open only when its
    // own status reads ACTIVE (UNLISTED, a status Shopify adds later or none read stays unknown); the stored state stays unknown, and
    // the card shows no "being checked" for an opening the list does not show closed.
    [Fact]
    public void ShopifysListNamesOnlyTheDraft()
    {
        var shopify = SaleStatusPlatforms.Of(PlatformCodes.Shopify)!;
        var hepsiburada = SaleStatusPlatforms.Of(PlatformCodes.Hepsiburada)!;

        Assert.Equal(ListingSaleState.OnSale, shopify.ReadState(null, null, listedActive: true));
        Assert.Null(shopify.ReadState(null, null, listedActive: false));
        Assert.Null(shopify.ReadState(null, null));
        Assert.Equal(ListingSaleState.OffSale, shopify.ReadState(ListingSaleState.OffSale, ListingSaleState.Draft, listedActive: false));
        Assert.Null(shopify.ReadState(ListingSaleState.OffSale, ListingSaleState.Archived));
        Assert.Null(hepsiburada.ReadState(null, null, listedActive: true));
        // The card agrees with the job: an opening is done only where the list read the product ACTIVE; UNLISTED or none read keeps it shown.
        Assert.False(shopify.ShowsRequest(ListingSaleState.OnSale, null, ListingSaleState.ListedActive));
        Assert.True(shopify.ShowsRequest(ListingSaleState.OnSale, null, null));
        Assert.True(shopify.ShowsRequest(ListingSaleState.OnSale, ListingSaleState.OffSale, ListingSaleState.Draft));
        Assert.True(shopify.ShowsRequest(ListingSaleState.OffSale, null, ListingSaleState.ListedActive));
        Assert.True(hepsiburada.ShowsRequest(ListingSaleState.OnSale, null, ListingSaleState.ListedActive));
    }

    // R2 per marketplace: where price and stock never pause, or the debt goes before the opening, the opening waits for it.
    [Theory]
    [InlineData(PlatformCodes.Trendyol, true, true)]
    [InlineData(PlatformCodes.PttAvm, false, true)]
    [InlineData(PlatformCodes.Pazarama, true, false)]
    [InlineData(PlatformCodes.Hepsiburada, true, true)]
    [InlineData(PlatformCodes.N11, true, false)]
    [InlineData(PlatformCodes.Shopify, false, true)]
    public void PriceAndStockFollowEachMarketplacesRule(string platform, bool pauses, bool stockFirst)
    {
        var rule = SaleStatusPlatforms.Of(platform)!;
        Assert.Equal((pauses, stockFirst), (rule.PausesPriceStock, rule.SendsStockFirst));
    }

    // A whole-family product's number: PTT AVM's UrunId is an int, Shopify's id a 64-bit number, a global id is read as its number.
    [Theory]
    [InlineData(PlatformCodes.PttAvm, "2000755920", "2000755920")]
    [InlineData(PlatformCodes.PttAvm, "2147483648", null)]
    [InlineData(PlatformCodes.Shopify, "8123456789012", "8123456789012")]
    [InlineData(PlatformCodes.Shopify, "gid://shopify/Product/8123456789012", "8123456789012")]
    [InlineData(PlatformCodes.Shopify, "gid://shopify/ProductVariant/8123456789012", null)]
    [InlineData(PlatformCodes.Shopify, " 77 ", "77")]
    [InlineData(PlatformCodes.Shopify, "0", null)]
    [InlineData(PlatformCodes.Shopify, "MZ036YNC", null)]
    [InlineData(PlatformCodes.Shopify, null, null)]
    [InlineData(PlatformCodes.Shopify, "shop/Product/77", null)]
    [InlineData(PlatformCodes.PttAvm, "2147483647", "2147483647")]
    public void AProductNumberIsAPositiveWholeNumberThePlatformTakes(string platform, string? text, string? expected) =>
        Assert.Equal(expected, SaleStatusPlatforms.Of(platform)!.ProductNumber(text));

    // n11 keeps an item read without a stock code as "n11:{id}": no stock code to send, never guessed.
    [Fact]
    public void AnN11LinkWithoutItsStockCodeSendsNothing()
    {
        var n11 = SaleStatusPlatforms.Of(PlatformCodes.N11)!;

        Assert.Equal("MZ036-SM", SaleStatusPlatforms.CodeOf(n11, " MZ036-SM ", null));
        Assert.Null(SaleStatusPlatforms.CodeOf(n11, "n11:123456", null));
        Assert.Equal("stok kodu", n11.CodeLabel);
    }

    // The adapter's side of the request: each code once with its direction; anything else sends nothing.
    [Fact]
    public void TheAdapterReadsTheRequestBack()
    {
        var hepsiburada = SaleStatusPlatforms.Of(PlatformCodes.Hepsiburada)!;

        Assert.Equal([("HBCV1", true), ("HBCV2", true)], SaleStatusPlatforms.ReadRequest(hepsiburada, SaleStatusPlatforms.Request(hepsiburada, ["HBCV1", " HBCV2 "], close: true)));
        Assert.Null(SaleStatusPlatforms.ReadRequest(hepsiburada, """{"items":[]}"""));
        Assert.Null(SaleStatusPlatforms.ReadRequest(hepsiburada, """{"items":[{"barcode":"HBCV1","archived":true}]}"""));
        Assert.Null(SaleStatusPlatforms.ReadRequest(hepsiburada, """{"items":[{"sku":"HBCV1","archived":true},{"sku":"hbcv1","archived":true}]}"""));
        Assert.Null(SaleStatusPlatforms.ReadRequest(hepsiburada, """{"items":[{"sku":"HBCV1"}]}"""));
        Assert.Null(SaleStatusPlatforms.ReadRequest(hepsiburada, "nope"));
        // One item is a request; at most max of them (the adapter's own limit), one more is none.
        Assert.Equal([("HBCV1", false)], SaleStatusPlatforms.ReadRequest(hepsiburada, SaleStatusPlatforms.Request(hepsiburada, ["HBCV1"], close: false)));
        Assert.Equal(2, SaleStatusPlatforms.ReadRequest(hepsiburada, SaleStatusPlatforms.Request(hepsiburada, ["A", "B"], close: true), max: 2)!.Count);
        Assert.Null(SaleStatusPlatforms.ReadRequest(hepsiburada, SaleStatusPlatforms.Request(hepsiburada, ["A", "B", "C"], close: true), max: 2));
    }

    // A call answered at once carries its lines in its id; another id is none of these.
    [Fact]
    public void AnAnswerGivenAtOnceReadsBackFromItsId()
    {
        var id = SaleStatusAnswers.Of([new("HBCV1", true, "HBCV1", null, false, "DEACTIVATED"), new("HBCV2", false, null, "HEPSIBURADA_REQUEST_REJECTED", false, "reddetti")]);

        var read = SaleStatusAnswers.Read(id)!;

        Assert.Equal("COMPLETED", read.Status);
        Assert.Equal([("HBCV1", true), ("HBCV2", false)], read.Lines.Select(line => (line.ExternalKey, line.Succeeded)));
        Assert.Null(SaleStatusAnswers.Read("aktif:77:1"));
        Assert.Null(SaleStatusAnswers.Read("sale-answered:!!"));
        Assert.Null(SaleStatusAnswers.Read("sale-answered:" + Convert.ToBase64String("not json"u8.ToArray())));
        Assert.Null(SaleStatusAnswers.Read(null));
    }

    // A code the call never sent: not done, not unclear, why in words, and the wait the stop named in whole seconds (at least one).
    [Fact]
    public void ANotSentLineSaysWhyAndHowLongToWait()
    {
        var quota = SaleStatusAnswers.NotSent("HBCV1", " Kota doldu. ", TimeSpan.FromSeconds(2.3));
        var brief = SaleStatusAnswers.NotSent("HBCV2", "  ", TimeSpan.FromMilliseconds(200));
        var plain = SaleStatusAnswers.NotSent("HBCV3", null, null);

        Assert.Equal(("HBCV1", false, null, SaleStatusAnswers.NotSentCode, false, "Gönderilmedi: Kota doldu.", "wait=3"),
            (quota.ExternalKey, quota.Succeeded, quota.ExternalId, quota.ErrorCode, quota.Retryable, quota.Status, quota.ResultCodes));
        Assert.Equal(("Gönderilmedi.", "wait=1"), (brief.Status, brief.ResultCodes));
        Assert.Equal(("Gönderilmedi.", (string?)null), (plain.Status, plain.ResultCodes));
        Assert.Equal((TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), (TimeSpan?)null), (SaleStatusAnswers.WaitOf(quota), SaleStatusAnswers.WaitOf(brief), SaleStatusAnswers.WaitOf(plain)));
        Assert.Null(SaleStatusAnswers.WaitOf(quota with { ResultCodes = "xxxx=7" }));
        Assert.Null(SaleStatusAnswers.WaitOf(quota with { ResultCodes = "wait=-7" }));
    }

    // Each marketplace opens and closes a product its own way, as the owner set them (16 to 18 Dec 2026).
    [Fact]
    public void EachMarketplaceOpensAndClosesItsOwnWay()
    {
        Assert.Equal(new SaleStatusPlatform(PlatformCodes.Trendyol, WholeFamily: false, "barcode", PausesPriceStock: true, ReportsSaleState: true, SaleStatusLinkCode.ExternalBarcode,
            ClosesByArchive: true, ReadBatch: 50, MaxCodeLength: 40)
        { StockBeforeOpening = true }, SaleStatusPlatforms.Of("trendyol"));
        Assert.Equal(new SaleStatusPlatform(PlatformCodes.PttAvm, WholeFamily: true, "productId", PausesPriceStock: false, ReportsSaleState: true,
            ProductWriteReopens: SaleStatusReopeningWrite.ActiveFlag, ClosedTakesPriceStock: true)
        { CodeLabel = "ürün numarası" }, SaleStatusPlatforms.Of(" PTTAVM "));
        Assert.Equal(new SaleStatusPlatform(PlatformCodes.Pazarama, WholeFamily: false, "barcode", PausesPriceStock: true, ReportsSaleState: false), SaleStatusPlatforms.Of(PlatformCodes.Pazarama));
        Assert.Equal(new SaleStatusPlatform(PlatformCodes.Hepsiburada, WholeFamily: false, "sku", PausesPriceStock: true, ReportsSaleState: true)
        { ClosingReason = ListingSaleState.BySeller, StockBeforeOpening = true, StockSendOpens = true, CodeLabel = "SKU'su" }, SaleStatusPlatforms.Of(PlatformCodes.Hepsiburada));
        Assert.Equal(new SaleStatusPlatform(PlatformCodes.N11, WholeFamily: false, "stockCode", PausesPriceStock: true, ReportsSaleState: true)
        { ClosingReason = ListingSaleState.Suspended, NoCodePrefix = "n11:", CodeLabel = "stok kodu" }, SaleStatusPlatforms.Of(PlatformCodes.N11));
        Assert.Equal(new SaleStatusPlatform(PlatformCodes.Shopify, WholeFamily: true, "productId", PausesPriceStock: false, ReportsSaleState: true,
            ProductWriteReopens: SaleStatusReopeningWrite.StatusField)
        {
            ClosingReason = ListingSaleState.Draft,
            OpenWhenUnmarked = true,
            ClosesAsDraft = true,
            CodeLabel = "ürün numarası",
            MaxProductNumber = long.MaxValue,
            ReadsByProductNumber = true
        }, SaleStatusPlatforms.Of(PlatformCodes.Shopify));
        // The defaults a row leaves alone are values of their own: the owner's word for a barcode, an xs:int product number.
        Assert.Equal(("barkodu", (long)int.MaxValue), (SaleStatusPlatforms.Of(PlatformCodes.Pazarama)!.CodeLabel, SaleStatusPlatforms.Of(PlatformCodes.PttAvm)!.MaxProductNumber));
        Assert.Null(SaleStatusPlatforms.Of(PlatformCodes.TrendyolEFaturam));
        Assert.Null(SaleStatusPlatforms.Of(null));
    }

    // One request names every code by the marketplace's own field; archived true closes, false opens.
    [Fact]
    public void TheRequestNamesEachCodeByTheMarketplacesField()
    {
        Assert.Equal("""{"items":[{"productId":"101","archived":true},{"productId":"102","archived":true}]}""",
            SaleStatusPlatforms.Request(SaleStatusPlatforms.Of(PlatformCodes.PttAvm)!, ["101", "102"], close: true));
        Assert.Equal("""{"items":[{"barcode":"869","archived":false}]}""", SaleStatusPlatforms.Request(SaleStatusPlatforms.Of(PlatformCodes.Pazarama)!, ["869"], close: false));
    }

    // Trendyol's archive request takes a barcode of at most 40 characters: a longer one is no code to send (counted, never cut).
    [Fact]
    public void ABarcodeLongerThanTheMarketplaceTakes_IsNoCode()
    {
        var trendyol = SaleStatusPlatforms.Of(PlatformCodes.Trendyol)!;
        var forty = new string('8', 40);
        Assert.Equal(forty, SaleStatusPlatforms.CodeOf(trendyol, "1", forty));
        Assert.Equal(new string('8', 39), SaleStatusPlatforms.CodeOf(trendyol, "1", new string('8', 39)));
        Assert.Null(SaleStatusPlatforms.CodeOf(trendyol, "1", forty + "8"));
    }

    [Fact]
    public void ARequestAsksForTheStateItNames()
    {
        Assert.Equal(ListingSaleState.OffSale, PanelSaleRequests.Of(close: true));
        Assert.Equal(ListingSaleState.OnSale, PanelSaleRequests.Of(close: false));
    }

    // What the panel says of the owner's last request: confirmed by a later read, different within a day, being checked while the
    // marketplace reports its state and a day has not passed, otherwise unreported; nothing without a request or after a day's change.
    [Theory]
    [InlineData(null, null, null, true, 0, null)]
    [InlineData(ListingSaleState.OffSale, ListingSaleState.OffSale, 10, true, 20, PanelSaleRequests.Confirmed)]
    [InlineData(ListingSaleState.OffSale, ListingSaleState.OffSale, 0, true, 20, PanelSaleRequests.Confirmed)]
    [InlineData(ListingSaleState.OffSale, ListingSaleState.OnSale, 24 * 60, true, 2 * 24 * 60, PanelSaleRequests.Different)]
    [InlineData(ListingSaleState.OffSale, ListingSaleState.OnSale, 24 * 60 + 1, true, 2 * 24 * 60, null)]
    [InlineData(ListingSaleState.OffSale, ListingSaleState.OffSale, -1, true, 20, PanelSaleRequests.Checking)]
    [InlineData(ListingSaleState.OffSale, null, null, true, 24 * 60, PanelSaleRequests.Checking)]
    [InlineData(ListingSaleState.OffSale, null, null, true, 24 * 60 + 1, PanelSaleRequests.Unreported)]
    [InlineData(ListingSaleState.OffSale, null, null, false, 20, PanelSaleRequests.Unreported)]
    [InlineData(ListingSaleState.OffSale, null, 10, true, 20, PanelSaleRequests.Checking)]
    public void TheOutcomeOfARequest(string? request, string? listed, int? readAfterMinutes, bool reports, int nowAfterMinutes, string? expected) =>
        Assert.Equal(expected, PanelSaleRequests.Outcome(request, request is null ? null : Asked, listed, readAfterMinutes is { } minutes ? Asked.AddMinutes(minutes) : null,
            reports, Asked.AddMinutes(nowAfterMinutes)));

    [Fact]
    public void AJobPayloadIsReadWhateverTheCaseOfItsNames()
    {
        var change = SaleStatusJobPayload.ChangeOf(MarketplaceJobTypes.ProductArchive, """{"jobId":"00000000-0000-0000-0000-000000000001","saleStatusBarcodes":["869"],"close":true,"startedAt":"2026-12-16T09:00:00Z"}""");
        Assert.Equal(new JobChangeView("Yapılan değişiklik", "Satışa kapatma", "Ürünün pazaryerinde satışa kapatılması istendi."), change);
        Assert.Equal("Yapılan değişiklik", SaleStatusJobPayload.ChangeOf(MarketplaceJobTypes.ProductArchive, JsonSerializer.Serialize(new SaleStatusJobPayload(Guid.NewGuid(), ["869"], false, Asked)))!.Label);
    }
}
