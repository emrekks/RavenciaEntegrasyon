using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Trendyol's archive as the panel's "Satışa Aç / Kapat" (TrendyolArchiveState): what may be sent, and how an archived product is read.
public sealed class TrendyolArchiveStateTests
{
    private static string Items(params (string Barcode, bool Archived)[] items) =>
        SaleStatusPlatforms.Request(SaleStatusPlatforms.Of(PlatformCodes.Trendyol)!, items.Select(item => item.Barcode), items[0].Archived);

    // The panel's own request (SaleStatusPlatforms.Request) is exactly the archive-state body Trendyol documents.
    [Fact]
    public void ThePanelsRequestIsTheDocumentedBody()
    {
        Assert.Equal("""{"items":[{"barcode":"MZ036-SM","archived":true},{"barcode":"MZ036-SL","archived":true}]}""", Items(("MZ036-SM", true), ("MZ036-SL", true)));
        Assert.True(TrendyolArchiveState.Valid(Items(("MZ036-SM", false))));
        Assert.Null(TrendyolArchiveState.Refusal(Items(("MZ036-SM", true))));
    }

    // Anything else is refused before a request goes: no items, too many, an empty or too long barcode, another field, no flag.
    [Theory]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"items":[{"barcode":"","archived":true}]}""")]
    [InlineData("""{"items":[{"barcode":"12345678901234567890123456789012345678901","archived":true}]}""")]
    [InlineData("""{"items":[{"barcode":"MZ036-SM","archived":"true"}]}""")]
    [InlineData("""{"items":[{"barcode":"MZ036-SM"}]}""")]
    [InlineData("""{"items":[{"barcode":"MZ036-SM","archived":true,"quantity":0}]}""")]
    [InlineData("""{"items":[{"productId":"1","archived":true}]}""")]
    [InlineData("""[]""")]
    [InlineData("not json")]
    public async Task AnythingElseIsRefusedBeforeItGoes(string payload)
    {
        Assert.False(TrendyolArchiveState.Valid(payload));
        var refusal = await TrendyolArchiveState.Refusal(payload)!;
        Assert.Equal((AdapterErrorClass.Validation, TrendyolArchiveState.PayloadInvalidCode), (refusal.Error!.Class, refusal.Error.Code));
    }

    [Fact]
    public void AThousandBarcodesGoAndOneMoreDoesNot()
    {
        Assert.True(TrendyolArchiveState.Valid(Items([.. Enumerable.Range(0, 1000).Select(index => ($"B{index}", true))])));
        Assert.False(TrendyolArchiveState.Valid(Items([.. Enumerable.Range(0, 1001).Select(index => ($"B{index}", true))])));
    }

    // status=archived only when a read asks for archived products, and never on the list of products awaiting approval.
    [Fact]
    public void TheSaleReadFiltersAreAskedOnlyWhenAReadNeedsThem()
    {
        var barcode = new ProductReadFilter(null, Barcode: "MZ036-SM");
        Assert.DoesNotContain("status=archived", TrendyolHttpClient.CatalogQuery(TrendyolCatalogPass.Approved, null, 100, barcode));
        Assert.Contains("status=archived", TrendyolHttpClient.CatalogQuery(TrendyolCatalogPass.Approved, null, 100, barcode with { ArchivedOnly = true }));
        Assert.DoesNotContain("status=archived", TrendyolHttpClient.CatalogQuery(TrendyolCatalogPass.PendingApproval, null, 100, barcode with { ArchivedOnly = true }));
        // Several barcodes in one read: the "barcodes" parameter once per barcode, at most 50.
        var many = TrendyolHttpClient.CatalogQuery(TrendyolCatalogPass.Approved, null, 100, new ProductReadFilter(null, Barcodes: [.. Enumerable.Range(0, 60).Select(index => $"B {index}")]));
        Assert.Equal(50, many.Count(part => part.StartsWith("barcodes=", StringComparison.Ordinal)));
        Assert.Contains("barcodes=B%200", many);
    }
}
