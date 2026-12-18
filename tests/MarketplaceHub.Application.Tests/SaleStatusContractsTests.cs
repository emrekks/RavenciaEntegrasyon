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

    // The three marketplaces that open and close a product on their own, as the owner set them (16 and 17 Dec 2026).
    [Fact]
    public void EachMarketplaceOpensAndClosesItsOwnWay()
    {
        Assert.Equal(new SaleStatusPlatform(PlatformCodes.Trendyol, WholeFamily: false, "barcode", PausesPriceStock: true, ReportsSaleState: true, SaleStatusLinkCode.ExternalBarcode,
            ClosesByArchive: true, ReadBatch: 50, MaxCodeLength: 40), SaleStatusPlatforms.Of("trendyol"));
        Assert.Equal(new SaleStatusPlatform(PlatformCodes.PttAvm, WholeFamily: true, "productId", PausesPriceStock: false, ReportsSaleState: true,
            ProductWriteReopens: SaleStatusReopeningWrite.ActiveFlag, ClosedTakesPriceStock: true), SaleStatusPlatforms.Of(" PTTAVM "));
        Assert.Equal(new SaleStatusPlatform(PlatformCodes.Pazarama, WholeFamily: false, "barcode", PausesPriceStock: true, ReportsSaleState: false), SaleStatusPlatforms.Of(PlatformCodes.Pazarama));
        Assert.Null(SaleStatusPlatforms.Of(PlatformCodes.Hepsiburada));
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
