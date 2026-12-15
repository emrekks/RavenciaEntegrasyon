using System.Text.Json;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The rules of "Stoğu Pazaryerlerine Yeniden Gönder" that need no database (StockResendPolicy).
public sealed class StockResendPolicyTests
{
    [Theory]
    [InlineData("TRENDYOL", false, true)]
    [InlineData("HEPSIBURADA", false, true)]
    [InlineData("SHOPIFY", false, true)]
    [InlineData("N11", false, false)]
    [InlineData("PAZARAMA", false, false)]
    [InlineData("PTTAVM", true, false)]
    public void OnlyPttAvmSendsThePriceWithTheStock(string platform, bool sendsPrice, bool holdsInRequest)
    {
        Assert.Equal(sendsPrice, StockResendPolicy.SendsPrice(platform));
        Assert.Equal(holdsInRequest, StockResendPolicy.HoldsPriceInRequest(platform));
    }

    [Fact]
    public void TheResendTriggerIsKnownAndKeptByTheSendLog()
    {
        Assert.Contains(PriceStockSendTriggers.Resend, PriceStockSendTriggers.All);
        Assert.Equal(PriceStockSendTriggers.Resend, PriceStockSendTriggers.ForJob(PriceStockSendTriggers.Resend, manual: false, automatic: true, userTriggered: true, singleVariant: false));
    }

    [Fact]
    public void ARequestsDedupKeysShareItsPrefixAndNoOtherRequestsOnes()
    {
        var connection = Guid.NewGuid();
        Assert.StartsWith(StockResendPolicy.RequestPrefix("aaaa"), StockResendPolicy.DedupKey("aaaa", connection), StringComparison.Ordinal);
        Assert.DoesNotContain(StockResendPolicy.RequestPrefix("aaab"), StockResendPolicy.DedupKey("aaaa", connection), StringComparison.Ordinal);
        Assert.StartsWith(StockResendPolicy.DedupPrefix, StockResendPolicy.DedupKey("aaaa", connection), StringComparison.Ordinal);
    }

    // A job of every other send carries no resend list: its payload JSON stays as it was before the field existed.
    [Fact]
    public void AnOrdinaryJobPayloadCarriesNoResendField()
    {
        var payload = new PriceInventoryJobPayload(Guid.NewGuid(), Guid.NewGuid(), "SUBMIT", "h", "{}", [], null, null);
        Assert.DoesNotContain("ResendVariantIds", JsonSerializer.Serialize(payload), StringComparison.Ordinal);
        var resend = payload with { ResendVariantIds = [Guid.NewGuid()] };
        Assert.Contains("ResendVariantIds", JsonSerializer.Serialize(resend), StringComparison.Ordinal);
    }

    // Review of 30 Nov 2026 (O2): "prices do not change" is not said when PTT AVM is written, where the panel's price goes.
    [Theory]
    [InlineData(new[] { "TRENDYOL", "N11" }, "Fiyatlar değişmez; yalnız stok gönderilir.")]
    [InlineData(new[] { "PTTAVM" }, "PttAVM stoğu fiyatsız almaz: stokla birlikte paneldeki geçerli fiyat da PttAVM'ye yazılır. PttAVM'de elle değiştirilmiş bir fiyat bu fiyatla değişir.")]
    [InlineData(new[] { "TRENDYOL", "PTTAVM", "HEPSIBURADA" }, "Trendyol ve Hepsiburada fiyatları değişmez, yalnız stok gönderilir. PttAVM stoğu fiyatsız almaz: stokla birlikte paneldeki geçerli fiyat da PttAVM'ye yazılır. PttAVM'de elle değiştirilmiş bir fiyat bu fiyatla değişir.")]
    [InlineData(new[] { "SHOPIFY", "PAZARAMA", "N11", "PTTAVM", "TRENDYOL", "HEPSIBURADA" }, "Trendyol, Hepsiburada, N11, Pazarama ve Shopify fiyatları değişmez, yalnız stok gönderilir. PttAVM stoğu fiyatsız almaz: stokla birlikte paneldeki geçerli fiyat da PttAVM'ye yazılır. PttAVM'de elle değiştirilmiş bir fiyat bu fiyatla değişir.")]
    public void ThePriceNoteNamesWherePricesStayAndThatPttAvmGetsThePanelPrice(string[] platforms, string expected)
    {
        Assert.Equal(expected, StockResendPolicy.PriceNote(platforms));
        Assert.Equal(platforms.Contains("PTTAVM"), !StockResendPolicy.PriceNote(platforms).StartsWith("Fiyatlar değişmez", StringComparison.Ordinal));
    }

    [Fact]
    public void TheCapsAndTheWarningAreTheOnesTheOwnerWasShown()
    {
        Assert.Equal(50, StockResendPolicy.MaxModels);
        Assert.Equal(1000, StockResendPolicy.MaxVariants);
        Assert.Equal("Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur.", StockResendPolicy.Warning);
    }

    // Review of 15 Dec 2026 (D-1): a choice with nothing but empty ids is refused, never read as "every marketplace"; the
    // list the build and the request key read drops empty ids and repeats, in one order.
    [Fact]
    public void AChoiceOfOnlyEmptyIds_IsEmpty_AndTheChosenListIsFilteredOnce()
    {
        var (a, b) = (Guid.Parse("00000000-0000-0000-0000-00000000000b"), Guid.Parse("00000000-0000-0000-0000-00000000000a"));
        Assert.True(StockResendPolicy.ChoiceIsEmpty(new([Guid.NewGuid()], ConnectionIds: [Guid.Empty])));
        Assert.False(StockResendPolicy.ChoiceIsEmpty(new([Guid.NewGuid()], ConnectionIds: [])));
        Assert.False(StockResendPolicy.ChoiceIsEmpty(new([Guid.NewGuid()])));
        Assert.False(StockResendPolicy.ChoiceIsEmpty(new([Guid.NewGuid()], ConnectionIds: [Guid.Empty, a])));
        Assert.Equal([b, a], StockResendPolicy.ChosenConnectionIds(new([Guid.NewGuid()], ConnectionIds: [a, Guid.Empty, b, a])));
        Assert.Empty(StockResendPolicy.ChosenConnectionIds(new([Guid.NewGuid()])));
    }
}
