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
