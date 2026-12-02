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

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(19, 0, true)]
    [InlineData(20, 0, false)]
    [InlineData(20, 48, false)]
    [InlineData(20, 49, true)]
    public void EachOfTheFirstTwentyAndThenEveryFiftieth_IsChecked(int verified, int sinceCheck, bool due) =>
        Assert.Equal(due, PttAvmPartialVariantPolicy.CheckDue(new(verified, sinceCheck)));
}
