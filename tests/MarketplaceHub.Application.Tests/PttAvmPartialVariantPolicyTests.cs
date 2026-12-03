using System.Xml.Linq;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// PTT AVM sends of the changed variants alone (owner, 2 Dec 2026): the request shape and the check of the first sends.
public sealed class PttAvmPartialVariantPolicyTests
{
    // The small size (record 1) was sent; the medium (record 2, 10 TL dearer) was not.
    private static readonly PttAvmPartialProduct Product = new("PS-MODEL", [Guid.NewGuid()], SentQuantity: 4, FamilyQuantity: 14, PreviousFamilyQuantity: 15, SentCodes: ["PS-MODEL/1"]);
    private static readonly string[] Entries = ["PS-MODEL/1", "PS-MODEL/2"];

    // A read of the product: its stock, its price 120 and each record with its difference (record 2: 10) and stock.
    private static PttAvmProductStockRead R(decimal? quantity, decimal? price = 120m, string[]? keys = null, decimal? difference = 10m, decimal? unsentStock = 0m) =>
        new(quantity, price, (keys ?? Entries).Select(key => new PttAvmVariantRecordRead(key, key.EndsWith("/2", StringComparison.Ordinal) ? difference : 0m, key.EndsWith("/2", StringComparison.Ordinal) ? unsentStock : 0m)).ToList());

    [Fact]
    public void AStockOnlyVariantSend_CarriesNeitherTheProductPriceNorAnyDifference()
    {
        var item = new PttAvmPriceInventoryRules.Item("PS-MODEL", null, null, null, [new([new("Renk", "Siyah"), new("Beden", "S")], 4, null)]);

        var payload = PttAvmPriceInventoryRules.Payload([item]);
        var items = PttAvmPriceInventoryRules.Items(payload)!;

        Assert.Equal(item, Assert.Single(items));
        Assert.Equal("""{"items":[{"barcode":"PS-MODEL","variants":[{"attributes":[{"definition":"Renk","value":"Siyah"},{"definition":"Beden","value":"S"}],"quantity":4}]}]}""", payload);
        var request = XElement.Parse($"<root>{PttAvmPriceInventoryRules.ItemsXml(items)}</root>").Elements().Single();
        Assert.Equal(["Barcode", "Variants"], request.Elements().Select(x => x.Name.LocalName));
        Assert.Equal(["Attributes", "Quantity"], request.Descendants().First(x => x.Name.LocalName == "Variant").Elements().Select(x => x.Name.LocalName));
    }

    // A request that mixes a price with a stock-only variant, or a stock-only product with a VAT rate, is refused: PTT AVM would
    // otherwise reprice the variant left without its difference.
    [Theory]
    [InlineData("""{"items":[{"barcode":"a","priceWithVat":10,"variants":[{"attributes":[{"definition":"Renk","value":"Mavi"}],"quantity":1}]}]}""")]
    [InlineData("""{"items":[{"barcode":"a","variants":[{"attributes":[{"definition":"Renk","value":"Mavi"}],"quantity":1,"price":0}]}]}""")]
    [InlineData("""{"items":[{"barcode":"a","vatRate":20,"variants":[{"attributes":[{"definition":"Renk","value":"Mavi"}],"quantity":1}]}]}""")]
    [InlineData("""{"items":[{"barcode":"a","quantity":1}]}""")]
    [InlineData("""{"items":[{"barcode":"a","variants":[{"attributes":[{"definition":"Renk","value":"Mavi"}],"quantity":1,"price":null}]}]}""")]
    public void AMixedStockOnlyPayloadIsRefused(string payload) => Assert.Null(PttAvmPriceInventoryRules.Items(payload));

    [Fact]
    public void TheProductStockAtTheFamilyTotal_Holds() =>
        Assert.Equal(PttAvmPartialVerdict.Verified, PttAvmPartialVariantPolicy.Judge(Product, R(15m), R(14m)).Verdict);

    // PTT AVM counted its own sale before the send: it already held the total being sent.
    [Fact]
    public void AProductAlreadyAtTheNewTotal_StillHoldsOnlyWhenItStaysThere()
    {
        Assert.Equal(PttAvmPartialVerdict.Verified, PttAvmPartialVariantPolicy.Judge(Product, R(14m), R(14m)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(Product, R(14m), R(4m)).Verdict);
    }

    [Fact]
    public void TheProductStockAtTheSentVariantsTotal_IsUnsafe()
    {
        var (verdict, reason) = PttAvmPartialVariantPolicy.Judge(Product, R(15m), R(4m));

        Assert.Equal(PttAvmPartialVerdict.Unsafe, verdict);
        Assert.Contains("14", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AVariantEntryGone_IsUnsafe() =>
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(Product, R(15m), R(14m, keys: ["PS-MODEL/1"])).Verdict);

    [Fact]
    public void AProductStockThePanelCannotExplainBeforeTheSend_ProvesNothing() =>
        Assert.Equal(PttAvmPartialVerdict.Inconclusive, PttAvmPartialVariantPolicy.Judge(Product, R(9m), R(6m)).Verdict);

    // Delta review of 2 Dec 2026: of the stock differences only the zeroing signature (the product down to exactly the sent
    // variants' stock while the panel holds more) is unsafe; any other miss of the family total proves nothing (another
    // sale on PTT AVM, a send between the two reads).
    [Fact]
    public void AStockOffTheFamilyTotal_IsUnsafeOnlyWithTheZeroingSignature()
    {
        Assert.Equal(PttAvmPartialVerdict.Inconclusive, PttAvmPartialVariantPolicy.Judge(Product, R(15m), R(13m)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(Product, R(9m), R(4m)).Verdict);
    }

    // Something else moved the family between the two reads: a stock or price difference proves nothing; a record gone stays
    // unsafe.
    [Fact]
    public void AFamilyThatMovedBetweenTheReads_ProvesNothingButARecordGoneStaysUnsafe()
    {
        Assert.Equal(PttAvmPartialVerdict.Inconclusive, PttAvmPartialVariantPolicy.Judge(Product, R(15m), R(4m), interfered: true).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Inconclusive, PttAvmPartialVariantPolicy.Judge(Product, R(15m), R(14m, price: 110m), interfered: true).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Inconclusive, PttAvmPartialVariantPolicy.Judge(Product, R(15m), R(14m), interfered: true).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(Product, R(15m), R(14m, keys: ["PS-MODEL/1"]), interfered: true).Verdict);
    }

    // Delta review of 2 Dec 2026: A=5, B=5; A went out at 4, PTT AVM zeroed B (Miktar 4) and the read after never came. The
    // next order sends A=3: before 4 (= A's last confirmed), after 3. The difference rule would hold (-1 = -1); the zeroing
    // signature is looked at first, and a product whose unsent variants PTT AVM already holds at 0 proves nothing anyway.
    [Fact]
    public void AnEarlierZeroingIsNotTakenForAHoldingDifference()
    {
        var second = new PttAvmPartialProduct("PS-MODEL", [Guid.NewGuid()], SentQuantity: 3, FamilyQuantity: 8, PreviousFamilyQuantity: 9, SentPreviousQuantity: 4, SentCodes: ["PS-MODEL/1"]);

        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(second, R(4m), R(3m)).Verdict);
        Assert.NotEqual(PttAvmPartialVerdict.Verified, PttAvmPartialVariantPolicy.Judge(second, R(4m), R(4m)).Verdict);
    }

    // Record stock is evidence only when every sent variant is found among the records by its code.
    [Fact]
    public void RecordStockCountsOnlyWhenTheSentRecordsAreFound()
    {
        var unmatched = Product with { SentCodes = ["PS-S"] };

        Assert.Equal(PttAvmPartialVerdict.Verified, PttAvmPartialVariantPolicy.Judge(unmatched, R(15m, unsentStock: 3m), R(14m, unsentStock: 0m)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(Product, R(15m, unsentStock: 3m), R(14m, unsentStock: 0m)).Verdict);
    }

    [Fact]
    public void AReadThatFailed_ProvesNothing()
    {
        Assert.Equal(PttAvmPartialVerdict.Unreadable, PttAvmPartialVariantPolicy.Judge(Product, null, R(14m)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Unreadable, PttAvmPartialVariantPolicy.Judge(Product, R(15m), null).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Unreadable, PttAvmPartialVariantPolicy.Judge(Product, R(15m), R(null)).Verdict);
    }

    // Review of 2 Dec 2026: PTT AVM's stock also changes outside the panel; the product's stock must then move as the sent
    // variant did against what PTT AVM last confirmed for it (5 → 4: one less).
    private static readonly PttAvmPartialProduct Confirmed = Product with { SentPreviousQuantity = 5 };

    [Fact]
    public void AProductStockThatMovedByTheChangeSent_Holds() =>
        Assert.Equal(PttAvmPartialVerdict.Verified, PttAvmPartialVariantPolicy.Judge(Confirmed, R(30m), R(29m)).Verdict);

    [Fact]
    public void AProductStockDownToTheSentVariant_IsUnsafeEvenOutsideThePanelsTotal() =>
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(Confirmed, R(30m), R(4m)).Verdict);

    [Fact]
    public void AnUnexplainedChange_ProvesNothingAndWithoutAConfirmedStockTheDifferenceIsNotUsed()
    {
        Assert.Equal(PttAvmPartialVerdict.Inconclusive, PttAvmPartialVariantPolicy.Judge(Confirmed, R(30m), R(27m)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Inconclusive, PttAvmPartialVariantPolicy.Judge(Product, R(30m), R(29m)).Verdict);
    }

    [Fact]
    public void ThreeUnprovenProducts_PauseOnceAndOneProductCountsOnce()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, paused) = PttAvmPartialVariantPolicy.AfterUnproven(new(), "A", now);
        Assert.False(paused);
        // A second miss of the same product takes it off the partial path but does not count again.
        (state, paused) = PttAvmPartialVariantPolicy.AfterUnproven(state, "A", now);
        Assert.False(paused);
        Assert.Equal(1, state.Unproven);
        Assert.False(PttAvmPartialVariantPolicy.ProductAllowed(state, "A"));
        (state, paused) = PttAvmPartialVariantPolicy.AfterUnproven(state, "B", now);
        Assert.False(paused);
        (state, paused) = PttAvmPartialVariantPolicy.AfterUnproven(state, "C", now);
        Assert.True(paused);
        Assert.False(PttAvmPartialVariantPolicy.PartialAllowed(state, now.AddDays(6)));
        // A week later one try; once it went, the others wait for its answer.
        Assert.True(PttAvmPartialVariantPolicy.PartialAllowed(state, now.AddDays(7)));
        Assert.False(PttAvmPartialVariantPolicy.PartialAllowed(state with { TrialAt = now.AddDays(7) }, now.AddDays(7).AddHours(1)));
        // A check that holds ends the streak and the pause.
        var verified = PttAvmPartialVariantPolicy.AfterVerified(state, "C");
        Assert.Equal((0, (DateTimeOffset?)null), (verified.Unproven, verified.PausedAt));
        Assert.True(PttAvmPartialVariantPolicy.PartialAllowed(verified, now));
    }

    // Review of 2 Dec 2026: nothing sent a price, so the product price and every record's difference must stay; a record not
    // sent must keep its stock where PTT AVM gives one; a read missing one of them proves nothing.
    [Fact]
    public void APriceThatMovedWithoutBeingSent_IsUnsafe()
    {
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(Product, R(15m), R(14m, price: 110m)).Verdict);
        var (verdict, reason) = PttAvmPartialVariantPolicy.Judge(Product, R(15m), R(14m, difference: 0m));
        Assert.Equal(PttAvmPartialVerdict.Unsafe, verdict);
        Assert.Contains("fiyat farkı", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ARecordNotSentDownToZero_IsUnsafeAndOneThatMovedOtherwiseProvesNothing()
    {
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(Product, R(15m, unsentStock: 3m), R(14m, unsentStock: 0m)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Inconclusive, PttAvmPartialVariantPolicy.Judge(Product, R(15m, unsentStock: 3m), R(14m, unsentStock: 2m)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Verified, PttAvmPartialVariantPolicy.Judge(Product, R(15m, unsentStock: 3m), R(14m, unsentStock: 3m)).Verdict);
    }

    [Fact]
    public void AReadWithoutThePriceOrADifference_ProvesNothing()
    {
        Assert.False(PttAvmPartialVariantPolicy.Complete(R(15m, price: null)));
        Assert.False(PttAvmPartialVariantPolicy.Complete(R(15m, difference: null)));
        Assert.False(PttAvmPartialVariantPolicy.Complete(R(15m, keys: [])));
        Assert.Equal(PttAvmPartialVerdict.Unreadable, PttAvmPartialVariantPolicy.Judge(Product, R(15m), R(14m, price: null)).Verdict);
    }

    // Review of 2 Dec 2026: one partial product per request until three checks in a row held, then three; an unproven check
    // starts the trial over.
    [Fact]
    public void TheTrialAllowsOneProductUntilThreeChecksInARowHeld()
    {
        var state = new PttAvmPartialVariantState();
        foreach (var expected in new[] { 1, 1, 1, PttAvmPartialVariantPolicy.MaxCheckedPerRequest })
        {
            Assert.Equal(expected, PttAvmPartialVariantPolicy.PartialLimit(state));
            state = PttAvmPartialVariantPolicy.AfterVerified(state, "A");
        }
        Assert.Equal(1, PttAvmPartialVariantPolicy.PartialLimit(PttAvmPartialVariantPolicy.AfterUnproven(state, "B", DateTimeOffset.UtcNow).State));
    }

    [Fact]
    public void ALeaseHeldByAnotherJob_HoldsUntilItRunsOut()
    {
        var now = DateTimeOffset.UtcNow;
        var holder = Guid.NewGuid();
        var state = new PttAvmPartialVariantState(CheckJobId: holder, CheckUntil: now.AddHours(1));
        Assert.True(PttAvmPartialVariantPolicy.LeasedToOther(state, Guid.NewGuid(), now));
        Assert.False(PttAvmPartialVariantPolicy.LeasedToOther(state, holder, now));
        Assert.False(PttAvmPartialVariantPolicy.LeasedToOther(state, Guid.NewGuid(), now.AddHours(2)));
        // The lease and the streak survive the state's JSON.
        Assert.Equal(state with { Streak = 2 }, PttAvmPartialVariantState.Parse((state with { Streak = 2 }).ToJson()));
    }

    // 3 Dec 2026: a read before the send that cannot be judged says why, in the order the check asks, and Complete is unchanged.
    [Fact]
    public void AnIncompleteRead_NamesWhatItLacks()
    {
        Assert.Equal(PttAvmReadFallbackReasons.ReadFailed, PttAvmPartialVariantPolicy.IncompleteReason(null));
        Assert.Equal(PttAvmReadFallbackReasons.QuantityMissing, PttAvmPartialVariantPolicy.IncompleteReason(R(null, price: null)));
        Assert.Equal(PttAvmReadFallbackReasons.PriceMissingOrZero, PttAvmPartialVariantPolicy.IncompleteReason(R(15m, price: null)));
        Assert.Equal(PttAvmReadFallbackReasons.NoVariantRecords, PttAvmPartialVariantPolicy.IncompleteReason(R(15m, keys: [])));
        Assert.Equal(PttAvmReadFallbackReasons.PriceDifferenceMissing, PttAvmPartialVariantPolicy.IncompleteReason(R(15m, difference: null)));
        Assert.Null(PttAvmPartialVariantPolicy.IncompleteReason(R(15m)));
        Assert.True(PttAvmPartialVariantPolicy.Complete(R(15m)));
        Assert.False(PttAvmPartialVariantPolicy.Complete(R(15m, difference: null)));
    }

    [Fact]
    public void AFallback_CountsTheRecordsAndMarksThePriceAndStock()
    {
        var product = Product with { FamilyVariantIds = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()] };
        var read = R(0m, price: null, difference: null) with { PriceWithVatState = PttAvmReadValueStates.Zero, RawEntries = 2 };

        var fallback = PttAvmPartialVariantPolicy.DescribeFallback(product, new(product.ProductCode, read, null), null);

        Assert.Equal(new PttAvmReadFallback("PS-MODEL", PttAvmReadFallbackReasons.PriceMissingOrZero, null, 2, 3, 1, PttAvmReadValueStates.Zero, PttAvmReadValueStates.Zero, 2, true), fallback);
        var failed = PttAvmPartialVariantPolicy.DescribeFallback(product, null, "PTTAVM_REMOTE_FAULT");
        Assert.Equal(new PttAvmReadFallback("PS-MODEL", PttAvmReadFallbackReasons.ReadFailed, "PTTAVM_REMOTE_FAULT", 0, 3, 0, PttAvmReadValueStates.Unread, PttAvmReadValueStates.Unread, null, false), failed);
        var note = PttAvmPartialVariantPolicy.FallbackNote([fallback, failed]);
        Assert.Contains("PS-MODEL PRICE_MISSING_OR_ZERO, kayıt 2/3, boş fiyat farkı 1, KDVli zero, Miktar zero", note, StringComparison.Ordinal);
        Assert.Contains("READ_FAILED (PTTAVM_REMOTE_FAULT)", note, StringComparison.Ordinal);
    }

    // The last fallback is an additive field of the state's JSON: the counters keep their names and an old row still parses.
    [Fact]
    public void TheLastFallback_SurvivesTheStatesJsonBesideTheCounters()
    {
        var at = new DateTimeOffset(2026, 12, 3, 13, 28, 0, TimeSpan.Zero);
        var state = new PttAvmPartialVariantState(Verified: 1, LastFallback: new(PttAvmReadFallbackReasons.PriceDifferenceMissing, at, "PS-MODEL"));

        var json = state.ToJson();

        Assert.Equal("""{"verified":1,"unproven":0,"streak":0,"lastFallback":{"reason":"PRICE_DIFFERENCE_MISSING","at":"2026-12-03T13:28:00+00:00","product":"PS-MODEL"},"inconclusive":0}""", json);
        Assert.Equal(state, PttAvmPartialVariantState.Parse(json));
        Assert.Null(PttAvmPartialVariantState.Parse("""{"verified":0,"unproven":0,"streak":0}""").LastFallback);
        Assert.Equal(state.LastFallback, PttAvmPartialVariantPolicy.AfterVerified(state, "X").LastFallback);
    }

    [Fact]
    public void TheReadNote_GoesOnlyOnAJobWithNothingElseToSay()
    {
        PttAvmReadFallback[] fallbacks = [new("PS-MODEL", PttAvmReadFallbackReasons.NoVariantRecords, null, 0, 3, 0, "present", "present", 0, true)];

        var noted = MarketplaceHub.Infrastructure.Persistence.PriceStockService.PttAvmReadFallbackNote(JobExecutionResult.Success(), fallbacks);
        Assert.True(noted.Succeeded);
        Assert.Equal(PttAvmReadFallbackReasons.NoteCode, noted.ErrorCode);
        var review = JobExecutionResult.ManualReview("X", "y", null);
        Assert.Same(review, MarketplaceHub.Infrastructure.Persistence.PriceStockService.PttAvmReadFallbackNote(review, fallbacks));
        var plain = JobExecutionResult.Success();
        Assert.Same(plain, MarketplaceHub.Infrastructure.Persistence.PriceStockService.PttAvmReadFallbackNote(plain, null));
    }

    [Fact]
    public void TheAdapterRead_MarksAPriceOfZeroApartFromAMissingOne()
    {
        static XElement Row(string? price) => XElement.Parse($"<StokKontrolDetay><Barkod>PS-MODEL</Barkod><Miktar>5</Miktar>{(price is null ? "" : $"<KDVli>{price}</KDVli>")}</StokKontrolDetay>");

        Assert.Equal(PttAvmReadValueStates.Zero, PttAvmHttpClient.ProductStockRead("PS-MODEL", Row("0"), []).PriceWithVatState);
        Assert.Equal(PttAvmReadValueStates.Missing, PttAvmHttpClient.ProductStockRead("PS-MODEL", Row(null), []).PriceWithVatState);
        var priced = PttAvmHttpClient.ProductStockRead("PS-MODEL", Row("120"), []);
        Assert.Equal(PttAvmReadValueStates.Present, priced.PriceWithVatState);
        Assert.Equal(0, priced.RawEntries);
        Assert.Null(priced.RecordFields);
    }

    // Review of 3 Dec 2026: three inconclusive results in a row pause partial sends for a day (never the unsafe mark); a check
    // that held between them starts the count over.
    [Fact]
    public void ThreeInconclusiveResultsInARow_PauseForADay()
    {
        var now = new DateTimeOffset(2026, 12, 3, 20, 0, 0, TimeSpan.Zero);
        var state = new PttAvmPartialVariantState(Streak: 2);

        var (once, pausedOnce) = PttAvmPartialVariantPolicy.AfterInconclusive(state, now);
        var (twice, pausedTwice) = PttAvmPartialVariantPolicy.AfterInconclusive(once, now);
        Assert.False(pausedOnce || pausedTwice);
        Assert.Equal((2, 0), (twice.Inconclusive, twice.Streak));
        Assert.True(PttAvmPartialVariantPolicy.PartialAllowed(twice, now));
        Assert.Equal(0, PttAvmPartialVariantPolicy.AfterVerified(twice, "A").Inconclusive);

        var (paused, pausedNow) = PttAvmPartialVariantPolicy.AfterInconclusive(twice, now);
        Assert.True(pausedNow);
        Assert.Equal((0, now.AddHours(24), (DateTimeOffset?)null), (paused.Inconclusive, paused.PausedUntil!.Value, paused.PausedAt));
        Assert.False(PttAvmPartialVariantPolicy.PartialAllowed(paused, now.AddHours(23)));
        Assert.True(PttAvmPartialVariantPolicy.PartialAllowed(paused, now.AddHours(24)));
        Assert.Equal(paused, PttAvmPartialVariantState.Parse(paused.ToJson()));
    }

    // Live (SLR005LD, 3 Dec 2026 19:05Z): a product with variants answers KDVli 0 with KDVsiz and KDVOran set, and its records
    // are its colour and size values (VariantId, Limit, PriceDifference 0, Quantity 0), not its combinations.
    private static PttAvmProductStockRead Live(decimal? quantity = 15m, decimal? withoutVat = 100m, decimal? vatRate = 20m, string[]? keys = null, decimal limit = 5m, decimal difference = 0m) =>
        new(quantity, null, (keys ?? ["SLR/1", "SLR/2", "SLR/3"]).Select(key => new PttAvmVariantRecordRead(key, key == "SLR/2" ? difference : 0m, 0m, key == "SLR/2" ? limit : 5m)).ToList(), withoutVat, vatRate);

    [Fact]
    public void ALiveReadWithoutKdvli_IsCompleteOnKdvsizAndKdvOran()
    {
        Assert.True(PttAvmPartialVariantPolicy.Complete(Live()));
        Assert.Equal(PttAvmReadFallbackReasons.PriceMissingOrZero, PttAvmPartialVariantPolicy.IncompleteReason(Live(withoutVat: null)));
        Assert.Equal(PttAvmReadFallbackReasons.PriceMissingOrZero, PttAvmPartialVariantPolicy.IncompleteReason(Live(withoutVat: 0m)));
        Assert.Equal(PttAvmReadFallbackReasons.PriceMissingOrZero, PttAvmPartialVariantPolicy.IncompleteReason(Live(vatRate: null)));
    }

    [Fact]
    public void ALiveRead_IsJudgedOnKdvsizKdvOranAndEachValueRecord()
    {
        var product = new PttAvmPartialProduct("SLR", [Guid.NewGuid()], SentQuantity: 4, FamilyQuantity: 14, PreviousFamilyQuantity: 15, SentCodes: ["SLR01"]);

        Assert.Equal(PttAvmPartialVerdict.Verified, PttAvmPartialVariantPolicy.Judge(product, Live(15m), Live(14m)).Verdict);
        // The zeroing signature is still the only unsafe stock result; any other miss proves nothing.
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(product, Live(15m), Live(4m)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Inconclusive, PttAvmPartialVariantPolicy.Judge(product, Live(15m), Live(10m)).Verdict);
        // No price was sent: the price without VAT, the VAT rate, each record's difference and limit stay as they were.
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(product, Live(15m), Live(14m, withoutVat: 90m)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(product, Live(15m), Live(14m, vatRate: 10m)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(product, Live(15m), Live(14m, difference: 5m)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(product, Live(15m), Live(14m, limit: 0m)).Verdict);
        // A value record gone is unsafe; one more record after the send leaves the two reads unequal: nothing proven.
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(product, Live(15m), Live(14m, keys: ["SLR/1", "SLR/2"])).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Inconclusive, PttAvmPartialVariantPolicy.Judge(product, Live(15m), Live(14m, keys: ["SLR/1", "SLR/2", "SLR/3", "SLR/4"])).Verdict);
        // A price without VAT the read after the send lacks cannot be compared: unknown, never verified.
        Assert.Equal(PttAvmPartialVerdict.Unreadable, PttAvmPartialVariantPolicy.Judge(product, Live(15m), Live(14m) with { PriceWithVat = 120m, PriceWithoutVat = null }).Verdict);
        // KDVli is compared as before whenever either read gives one.
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(product, Live(15m) with { PriceWithVat = 120m }, Live(14m) with { PriceWithVat = 110m }).Verdict);
    }

    [Fact]
    public void TheAdapterRead_TakesKdvsizKdvOranAndTheRecordLimitFromTheLiveShape()
    {
        var row = XElement.Parse("<StokKontrolDetay><Barkod>SLR</Barkod><KDVOran>10</KDVOran><KDVli>0</KDVli><KDVsiz>681.82</KDVsiz><Miktar>15</Miktar><VariantListesi/></StokKontrolDetay>");
        XElement[] entries = [XElement.Parse("<Variant><Limit>3</Limit><PriceDifference>0</PriceDifference><Quantity>0</Quantity><VariantId>7</VariantId><VariantName>Siyah</VariantName></Variant>")];

        var read = PttAvmHttpClient.ProductStockRead("SLR", row, entries);

        Assert.Equal((15m, (decimal?)null, 681.82m, 10m), (read.Quantity!.Value, read.PriceWithVat, read.PriceWithoutVat!.Value, read.VatRate!.Value));
        Assert.Equal(new PttAvmVariantRecordRead("SLR/7", 0m, 0m, 3m), Assert.Single(read.Variants));
        Assert.True(PttAvmPartialVariantPolicy.Complete(read));
    }

    // Second diagnosis (3 Dec 2026): the shape of the answer, field names and how each was answered, never a value.
    [Fact]
    public void TheAdapterRead_DescribesTheAnswersFieldsWithoutTheirValues()
    {
        XNamespace i = "http://www.w3.org/2001/XMLSchema-instance";
        var row = XElement.Parse("<StokKontrolDetay><Barkod>MZ1</Barkod><Miktar>12</Miktar><KDVli>0</KDVli><KDVsiz>0.00</KDVsiz><UrunAdi></UrunAdi><VariantListesi><a/><b/></VariantListesi></StokKontrolDetay>");
        row.Add(new XElement("Iskonto", new XAttribute(i + "nil", "true")));
        XElement[] entries = [XElement.Parse("<Variant><PriceDifference>12.5</PriceDifference><Quantity>0</Quantity><VariantId>7</VariantId><VariantName>Siyah</VariantName></Variant>"),
            XElement.Parse("<Variant><PriceDifference>0</PriceDifference><Quantity>0</Quantity><VariantId>8</VariantId><VariantName>Siyah / S</VariantName></Variant>")];

        var read = PttAvmHttpClient.ProductStockRead("MZ1", row, entries);

        Assert.Equal("Barkod:set,Miktar:set,KDVli:zero,KDVsiz:zero,UrunAdi:empty,VariantListesi:list2,Iskonto:nil", read.RowFields);
        Assert.Equal("PriceDifference:set,Quantity:zero,VariantId:set,VariantName:set", read.RecordFields);
        Assert.Equal(1, read.CombinationNamedRecords);
        var fallback = PttAvmPartialVariantPolicy.DescribeFallback(Product, new("MZ1", read, null), null);
        Assert.Equal(PttAvmReadFallbackReasons.PriceMissingOrZero, fallback.Reason);
        Assert.Equal(read.RowFields, fallback.RowFields);
        Assert.Equal(read.RecordFields, fallback.RecordFields);
        Assert.Equal(1, fallback.CombinationNamedRecords);
        Assert.DoesNotContain("MZ1", fallback.RowFields, StringComparison.Ordinal);
        Assert.DoesNotContain("12", fallback.RowFields + fallback.RecordFields, StringComparison.Ordinal);
    }
}
