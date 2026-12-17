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
}
