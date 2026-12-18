using System.Text.Json;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The rules of "Stok ve Fiyatı Yeniden Gönder" that need no database (StockResendPolicy).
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
    // ---- "Ne Gönderilsin?" (owner, 18 Dec 2026: "İster tek stok, ister fiyat, ister ikisi de") ----

    // A request names its kind; an older web's IncludePrice still reads as before; anything else is refused, never guessed.
    [Theory]
    [InlineData(null, false, "STOCK")]
    [InlineData(null, true, "STOCK_AND_PRICE")]
    [InlineData("STOCK", true, "STOCK")]
    [InlineData("price", false, "PRICE")]
    [InlineData(" STOCK_AND_PRICE ", false, "STOCK_AND_PRICE")]
    [InlineData("PRICE_ONLY", false, null)]
    [InlineData("", true, null)]
    public void TheKind_IsReadFromTheRequest_AndAnUnknownOneIsRefused(string? kind, bool includePrice, string? expected)
    {
        var request = new StockResendRequest([Guid.NewGuid()], IncludePrice: includePrice, Kind: kind);
        Assert.Equal(expected, StockResendPolicy.KindOf(request));
        Assert.Equal(expected is null ? StockResendPolicy.UnknownKindMessage : null, StockResendPolicy.Refusal(request));
    }

    // Only Trendyol takes a price line without its stock (offline docs, PlatformProfile.TakesPriceWithoutStock); "Fiyat" holds the
    // stock there and sends the panel stock with the price everywhere else, with the same composer options "Stok ve Fiyat" has.
    [Theory]
    [InlineData("TRENDYOL", "PRICE", false, true, true, false, true)]
    [InlineData("HEPSIBURADA", "PRICE", false, false, true, true, true)]
    [InlineData("N11", "PRICE", false, false, true, true, true)]
    [InlineData("PAZARAMA", "PRICE", false, false, true, true, true)]
    [InlineData("PTTAVM", "PRICE", false, false, true, true, true)]
    [InlineData("SHOPIFY", "PRICE", false, false, true, true, true)]
    [InlineData("TRENDYOL", "STOCK_AND_PRICE", false, false, true, true, true)]
    [InlineData("TRENDYOL", "STOCK", true, false, false, true, false)]
    [InlineData("N11", "STOCK", false, false, false, true, false)]
    [InlineData("PTTAVM", "STOCK", false, false, false, true, true)]
    public void EachKind_PicksTheComposerOptionsOfASendFromThePanel(string platform, string kind, bool holdPrice, bool holdStock, bool resendPrice, bool writesStock, bool writesPrice)
    {
        Assert.Equal(new StockResendBuildOptions(holdPrice, holdStock, resendPrice), StockResendPolicy.BuildOptions(kind, platform));
        Assert.Equal(writesStock, StockResendPolicy.WritesStock(kind, platform));
        Assert.Equal(writesPrice, StockResendPolicy.WritesPrice(kind, platform));
        Assert.Equal(platform == "TRENDYOL", StockResendPolicy.TakesPriceAlone(platform));
        // HoldPrice and HoldStock together would send nothing: no kind asks for both.
        Assert.False(holdPrice && holdStock);
    }

    // "Fiyat" says, for each store, whether the price goes alone or with the panel stock (one short line, never silently).
    [Fact]
    public void ThePriceKind_SaysPerStoreWhetherTheStockGoesWithThePrice()
    {
        Assert.Equal(StockResendPolicy.PriceAloneStoreNote, StockResendPolicy.StoreNote(StockResendKinds.Price, "TRENDYOL"));
        Assert.Equal("Hepsiburada fiyatı stokla birlikte alır: fiyatla birlikte paneldeki güncel stok da gönderilir.", StockResendPolicy.StoreNote(StockResendKinds.Price, "HEPSIBURADA"));
        Assert.Equal("PttAVM fiyatı stokla birlikte alır: fiyatla birlikte paneldeki güncel stok da gönderilir.", StockResendPolicy.StoreNote(StockResendKinds.Price, "PTTAVM"));
        Assert.Equal(StockResendPolicy.WithPriceNote, StockResendPolicy.StoreNote(StockResendKinds.StockAndPrice, "N11"));
        Assert.Equal(StockResendPolicy.PttAvmPriceNote, StockResendPolicy.StoreNote(StockResendKinds.Stock, "PTTAVM"));
        Assert.Null(StockResendPolicy.StoreNote(StockResendKinds.Stock, "TRENDYOL"));
        Assert.Equal(StockResendPolicy.PriceOnlyNote, StockResendPolicy.RequestNote(StockResendKinds.Price, ["TRENDYOL"]));
        StockResendConnectionPreview Store(bool writesStock) => new(Guid.NewGuid(), "X", "X", true, null, null, 1, [], WritesStock: writesStock, WritesPrice: true);
        Assert.Equal(StockResendPolicy.PriceWarning, StockResendPolicy.RequestWarning(StockResendKinds.Price, [Store(false)]));
        Assert.Equal(StockResendPolicy.PriceWithStockWarning, StockResendPolicy.RequestWarning(StockResendKinds.Price, [Store(false), Store(true)]));
        Assert.Equal(StockResendPolicy.Warning, StockResendPolicy.RequestWarning(StockResendKinds.StockAndPrice, [Store(false)]));
    }

    // Each kind has keys of its own under the one prefix the open-job check reads; a stock-only key is as before.
    [Fact]
    public void EachKind_HasItsOwnKeys_UnderTheSharedPrefix()
    {
        var connection = Guid.NewGuid();
        var keys = new[] { StockResendKinds.Stock, StockResendKinds.Price, StockResendKinds.StockAndPrice }.Select(kind => StockResendPolicy.DedupKey("aaaa", connection, kind)).ToList();
        Assert.Equal(3, keys.Distinct().Count());
        Assert.All(keys, key => Assert.StartsWith(StockResendPolicy.DedupPrefix, key, StringComparison.Ordinal));
        Assert.Equal($"stock-resend:aaaa:{connection:N}", keys[0]);
        Assert.Equal($"stock-resend:priceonly:aaaa:{connection:N}", keys[1]);
        Assert.Equal($"stock-resend:price:aaaa:{connection:N}", keys[2]);
        // No kind's request prefix is a prefix of another kind's key (a replay finds its own jobs only).
        foreach (var kind in new[] { StockResendKinds.Stock, StockResendKinds.Price, StockResendKinds.StockAndPrice })
            Assert.Single(keys, key => key.StartsWith(StockResendPolicy.RequestPrefix("aaaa", kind), StringComparison.Ordinal));
    }

    // The job names its kind; an ordinary job's JSON carries no such field.
    [Fact]
    public void AResendJobNamesItsKind_AnOrdinaryJobDoesNot()
    {
        var payload = new PriceInventoryJobPayload(Guid.NewGuid(), Guid.NewGuid(), "SUBMIT", "h", "{}", [], null, null);
        Assert.DoesNotContain("ResendKind", JsonSerializer.Serialize(payload), StringComparison.Ordinal);
        Assert.Contains("\"ResendKind\":\"PRICE\"", JsonSerializer.Serialize(payload with { ResendKind = StockResendKinds.Price }), StringComparison.Ordinal);
        // A job queued before (no ResendKind) reads back with none; its build reads HoldPrice, HoldStock and ResendPrice as before.
        var before = JsonSerializer.Serialize(payload with { ResendVariantIds = [Guid.NewGuid()], ResendPrice = true });
        Assert.Null(JsonSerializer.Deserialize<PriceInventoryJobPayload>(before)!.ResendKind);
    }

    // "Platformlarda Güncelle" with the price alone (review of 18 Dec 2026, F3): only Trendyol gets the price alone; elsewhere,
    // Hepsiburada included, the panel stock goes with it. A pick of the stock, or of nothing, is left as it was.
    [Theory]
    [InlineData("TRENDYOL", true, false, false)]
    [InlineData("HEPSIBURADA", true, false, true)]
    [InlineData("N11", true, false, true)]
    [InlineData("PAZARAMA", true, false, true)]
    [InlineData("SHOPIFY", true, false, true)]
    [InlineData("HEPSIBURADA", false, true, true)]
    [InlineData("HEPSIBURADA", true, true, true)]
    [InlineData("TRENDYOL", false, true, true)]
    public void APriceAlone_TakesThePanelStockAlong_ExceptOnTrendyol(string platform, bool price, bool stock, bool expected) =>
        Assert.Equal(expected, PriceStockParts.Stock(platform, price, stock));
}
