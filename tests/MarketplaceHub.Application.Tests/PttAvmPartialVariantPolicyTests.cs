using System.Xml.Linq;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// PTT AVM sends of the changed variants alone (owner, 2 Dec 2026): the request shape and the check of the first sends.
public sealed class PttAvmPartialVariantPolicyTests
{
    private static readonly PttAvmPartialProduct Product = new("PS-MODEL", [Guid.NewGuid()], SentQuantity: 4, FamilyQuantity: 14, PreviousFamilyQuantity: 15);
    private static readonly string[] Entries = ["PS-MODEL/1", "PS-MODEL/2"];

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
        Assert.Equal(PttAvmPartialVerdict.Verified, PttAvmPartialVariantPolicy.Judge(Product, new(15m, Entries), new(14m, Entries)).Verdict);

    // PTT AVM counted its own sale before the send: it already held the total being sent.
    [Fact]
    public void AProductAlreadyAtTheNewTotal_StillHoldsOnlyWhenItStaysThere()
    {
        Assert.Equal(PttAvmPartialVerdict.Verified, PttAvmPartialVariantPolicy.Judge(Product, new(14m, Entries), new(14m, Entries)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(Product, new(14m, Entries), new(4m, Entries)).Verdict);
    }

    [Fact]
    public void TheProductStockAtTheSentVariantsTotal_IsUnsafe()
    {
        var (verdict, reason) = PttAvmPartialVariantPolicy.Judge(Product, new(15m, Entries), new(4m, Entries));

        Assert.Equal(PttAvmPartialVerdict.Unsafe, verdict);
        Assert.Contains("14", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AVariantEntryGone_IsUnsafe() =>
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(Product, new(15m, Entries), new(14m, ["PS-MODEL/1"])).Verdict);

    [Fact]
    public void AProductStockThePanelCannotExplainBeforeTheSend_ProvesNothing() =>
        Assert.Equal(PttAvmPartialVerdict.Inconclusive, PttAvmPartialVariantPolicy.Judge(Product, new(9m, Entries), new(4m, Entries)).Verdict);

    [Fact]
    public void AReadThatFailed_ProvesNothing()
    {
        Assert.Equal(PttAvmPartialVerdict.Unreadable, PttAvmPartialVariantPolicy.Judge(Product, null, new(14m, Entries)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Unreadable, PttAvmPartialVariantPolicy.Judge(Product, new(15m, Entries), null).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Unreadable, PttAvmPartialVariantPolicy.Judge(Product, new(15m, Entries), new(null, Entries)).Verdict);
    }

    // Review of 2 Dec 2026: PTT AVM's stock also changes outside the panel; the product's stock must then move as the sent
    // variant did against what PTT AVM last confirmed for it (5 → 4: one less).
    private static readonly PttAvmPartialProduct Confirmed = Product with { SentPreviousQuantity = 5 };

    [Fact]
    public void AProductStockThatMovedByTheChangeSent_Holds() =>
        Assert.Equal(PttAvmPartialVerdict.Verified, PttAvmPartialVariantPolicy.Judge(Confirmed, new(30m, Entries), new(29m, Entries)).Verdict);

    [Fact]
    public void AProductStockDownToTheSentVariant_IsUnsafeEvenOutsideThePanelsTotal() =>
        Assert.Equal(PttAvmPartialVerdict.Unsafe, PttAvmPartialVariantPolicy.Judge(Confirmed, new(30m, Entries), new(4m, Entries)).Verdict);

    [Fact]
    public void AnUnexplainedChange_ProvesNothingAndWithoutAConfirmedStockTheDifferenceIsNotUsed()
    {
        Assert.Equal(PttAvmPartialVerdict.Inconclusive, PttAvmPartialVariantPolicy.Judge(Confirmed, new(30m, Entries), new(27m, Entries)).Verdict);
        Assert.Equal(PttAvmPartialVerdict.Inconclusive, PttAvmPartialVariantPolicy.Judge(Product, new(30m, Entries), new(29m, Entries)).Verdict);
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
        Assert.True(PttAvmPartialVariantPolicy.CheckDue(state with { Verified = 30 }, now.AddDays(7)));
        Assert.False(PttAvmPartialVariantPolicy.PartialAllowed(state with { TrialAt = now.AddDays(7) }, now.AddDays(7).AddHours(1)));
        // A check that holds ends the streak and the pause.
        var verified = PttAvmPartialVariantPolicy.AfterVerified(state, "C");
        Assert.Equal((0, (DateTimeOffset?)null), (verified.Unproven, verified.PausedAt));
        Assert.True(PttAvmPartialVariantPolicy.PartialAllowed(verified, now));
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(19, 0, true)]
    [InlineData(20, 0, false)]
    [InlineData(20, 48, false)]
    [InlineData(20, 49, true)]
    public void EachOfTheFirstTwentyAndThenEveryFiftieth_IsChecked(int verified, int sinceCheck, bool due) =>
        Assert.Equal(due, PttAvmPartialVariantPolicy.CheckDue(new(verified, sinceCheck)));
}
