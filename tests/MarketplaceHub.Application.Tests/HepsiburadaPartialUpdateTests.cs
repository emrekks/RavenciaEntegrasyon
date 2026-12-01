using System.Text.Json;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Platformlarda Güncelle" on Hepsiburada (owner, 1 Dec 2026): a card with variants not on Hepsiburada yet (no HB code
// link) still sends its linked variants; the others are left out and named. Live case: RYP003T, 18 of 28 variants linked.
public sealed class HepsiburadaPartialUpdateTests
{
    private static readonly PublicationVariantDraft Small = new(Guid.Parse("00000000-0000-0000-0000-000000000001"), "RYP003T-01", "8690000000011");
    private static readonly PublicationVariantDraft Medium = new(Guid.Parse("00000000-0000-0000-0000-000000000002"), "RYP003T-02", "8690000000028");
    private static readonly PublicationVariantDraft Large = new(Guid.Parse("00000000-0000-0000-0000-000000000003"), "RYP003T-04", "8690000000035");
    private static readonly PublicationVariantDraft[] Card = [Small, Medium, Large];

    private static string SourceRow(PublicationVariantDraft variant, string size) =>
        $$$"""{"attributes":{"merchantSku":"{{{variant.Sku}}}","UrunAdi":"Kadın Lacivert Kazak","UrunAciklamasi":"Yumuşak triko.","Barcode":"{{{variant.Barcode}}}","tax_vat_rate":"10","kg":"1","Image1":"https://cdn.example.com/{{{variant.Sku}}}.jpg","renk_variant_property":"Lacivert","Boy":"{{{size}}}"}}""";

    private static readonly string Source = $"[{SourceRow(Small, "S")},{SourceRow(Medium, "M")},{SourceRow(Large, "2XL")}]";

    private static string Payload(IEnumerable<Dictionary<string, object?>> items) => JsonSerializer.Serialize(new { merchantId = "merchant-17", items });

    [Fact]
    public void MixedCard_SendsOnlyTheLinkedVariantsAndNamesTheOthers()
    {
        var links = new Dictionary<Guid, string> { [Small.VariantId] = "HBV-S", [Medium.VariantId] = "HBV-M" };

        var composed = HepsiburadaProductUpdateComposer.ComposeItems(Source, Card, links);

        Assert.True(composed.Succeeded);
        Assert.Equal([Small, Medium], composed.Value!.Linked);
        Assert.Equal([Large], composed.Value.Unlinked);
        var payload = Payload(composed.Value.Items);
        Assert.True(HepsiburadaHttpClient.ValidProductUpdatePayload(payload, "merchant-17"));
        using var document = JsonDocument.Parse(payload);
        var items = document.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["RYP003T-01", "RYP003T-02"], items.Select(item => item.GetProperty("merchantSku").GetString()));
        Assert.Equal(["HBV-S", "HBV-M"], items.Select(item => item.GetProperty("hbSku").GetString()));
        Assert.DoesNotContain("RYP003T-04", payload, StringComparison.Ordinal);
        // The dispatch time upload carries the same reduced set.
        var dispatch = HepsiburadaProductUpdateComposer.DispatchTimePayload("merchant-17", composed.Value.Linked.Select(variant => (links[variant.VariantId], variant.Sku)), 3);
        Assert.DoesNotContain("RYP003T-04", dispatch!, StringComparison.Ordinal);
        Assert.True(HepsiburadaHttpClient.ValidShippingInfoPayload(dispatch!, "merchant-17"));
    }

    // A link row with an empty HB code is no link.
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void EmptyHbCode_CountsAsNotOnHepsiburada(string hbSku)
    {
        var links = new Dictionary<Guid, string> { [Small.VariantId] = "HBV-S", [Medium.VariantId] = hbSku, [Large.VariantId] = "HBV-L" };

        var composed = HepsiburadaProductUpdateComposer.ComposeItems(Source, Card, links);

        Assert.True(composed.Succeeded);
        Assert.Equal([Medium], composed.Value!.Unlinked);
        Assert.Equal(2, composed.Value.Items.Count);
    }

    [Fact]
    public void CardWithNoLinkedVariant_IsRefusedAsNotOnHepsiburadaYet()
    {
        var composed = HepsiburadaProductUpdateComposer.ComposeItems(Source, Card, new Dictionary<Guid, string> { [Large.VariantId] = " " });

        Assert.False(composed.Succeeded);
        Assert.Equal("HEPSIBURADA_HB_SKU_REQUIRED", composed.Error!.Code);
        Assert.Equal(409, composed.Error.Status);
        Assert.Contains("Hepsiburada'da henüz ürün olarak yok", composed.Error.Message, StringComparison.Ordinal);
        Assert.Contains("Yayınla", composed.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FullyLinkedCard_SendsWhatItSentBefore()
    {
        var links = new Dictionary<Guid, string> { [Small.VariantId] = "HBV-S", [Medium.VariantId] = "HBV-M", [Large.VariantId] = "HBV-L" };

        var composed = HepsiburadaProductUpdateComposer.ComposeItems(Source, Card, links);

        Assert.True(composed.Succeeded);
        Assert.Empty(composed.Value!.Unlinked);
        Assert.Equal(Card, composed.Value.Linked);
        // One item per card variant in the card's order, each the source row's UpdateItem: the payload of before.
        using var source = JsonDocument.Parse(Source);
        var before = Card.Select((variant, index) => HepsiburadaProductUpdateComposer.UpdateItem(links[variant.VariantId], variant.Sku,
            source.RootElement[index].GetProperty("attributes").EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.OrdinalIgnoreCase)));
        var payload = Payload(composed.Value.Items);
        Assert.Equal(Payload(before), payload);
        Assert.True(HepsiburadaHttpClient.ValidProductUpdatePayload(payload, "merchant-17"));
        // And the hash input of before: no left-out variant adds nothing to it.
        Assert.Equal(payload + "\n", HepsiburadaProductUpdateComposer.PayloadIdentity(payload, null, []));
        Assert.Equal(payload + "\n{}", HepsiburadaProductUpdateComposer.PayloadIdentity(payload, "{}", []));
    }

    [Fact]
    public void SharedHbCode_IsCheckedAmongTheLinkedVariants()
    {
        var shared = new Dictionary<Guid, string> { [Small.VariantId] = "HBV-S", [Medium.VariantId] = "hbv-s" };
        var composed = HepsiburadaProductUpdateComposer.ComposeItems(Source, Card, shared);
        Assert.False(composed.Succeeded);
        Assert.Equal("HEPSIBURADA_HB_SKU_AMBIGUOUS", composed.Error!.Code);
    }

    // The source rows are still one per card variant; a card whose rows do not match its variants is refused as before.
    [Fact]
    public void SourceRows_MustStillCoverTheWholeCard()
    {
        var links = new Dictionary<Guid, string> { [Small.VariantId] = "HBV-S" };
        var twoRows = $"[{SourceRow(Small, "S")},{SourceRow(Medium, "M")}]";
        Assert.Equal("PRODUCT_UPDATE_PAYLOAD_INVALID", HepsiburadaProductUpdateComposer.ComposeItems(twoRows, Card, links).Error!.Code);
        var otherSku = $"[{SourceRow(Small with { Sku = "OTHER" }, "S")},{SourceRow(Medium, "M")},{SourceRow(Large, "2XL")}]";
        Assert.Equal("PRODUCT_UPDATE_SKU_MISMATCH", HepsiburadaProductUpdateComposer.ComposeItems(otherSku, Card, links).Error!.Code);
    }

    [Fact]
    public void LeftOutVariants_ChangeTheJobIdentity()
    {
        var one = HepsiburadaProductUpdateComposer.PayloadIdentity("{}", null, [Large.VariantId]);
        var two = HepsiburadaProductUpdateComposer.PayloadIdentity("{}", null, [Large.VariantId, Medium.VariantId]);
        Assert.NotEqual(HepsiburadaProductUpdateComposer.PayloadIdentity("{}", null, []), one);
        Assert.NotEqual(one, two);
        Assert.Equal(two, HepsiburadaProductUpdateComposer.PayloadIdentity("{}", null, [Medium.VariantId, Large.VariantId]));
    }

    [Fact]
    public void LeftOutVariant_IsNamedByItsOptionsWithAReasonTheOwnerCanActOn()
    {
        Assert.Equal("Lacivert / 2XL", HepsiburadaProductUpdateComposer.OptionsLabel([(2, "Beden", " 2XL "), (1, "Renk", "Lacivert")]));
        Assert.Null(HepsiburadaProductUpdateComposer.OptionsLabel([]));
        var skipped = HepsiburadaProductUpdateComposer.SkippedVariant("RYP003T-04", "Lacivert / 2XL");
        Assert.Equal(JobVariantResultPolicy.HepsiburadaNotListedCode, skipped.Code);
        Assert.Equal("Hepsiburada'da henüz ürün olarak yok (HB kodu bağlantısı yok); bu güncellemeye alınmadı. Önce Yayınla ile Hepsiburada'ya gönderin.", skipped.Message);

        // The preview's line: options where the variant has them, else its stock code.
        Assert.Equal(
            "Hepsiburada'da henüz ürün olarak yok (HB kodu bağlantısı yok): Lacivert / 2XL, RYP003T11. Bu varyantlar gönderilmez, diğerleri gönderilir; eksikleri önce Yayınla ile Hepsiburada'ya gönderin.",
            ProductUpdatePreviewService.SkippedSummary([skipped, HepsiburadaProductUpdateComposer.SkippedVariant("RYP003T11", null)]));
        Assert.Null(ProductUpdatePreviewService.SkippedSummary([]));
    }

    // The job's per-variant answer: a left-out variant is one NOT_SENT row keyed by its barcode (else its stock code),
    // and never takes the key of a variant the job sent.
    [Fact]
    public void LeftOutVariants_BecomeNotSentRowsBesideTheSentOnes()
    {
        var noBarcode = Guid.NewGuid();
        var clash = Guid.NewGuid();
        var nameless = Guid.NewGuid();
        var rows = JobVariantResultPolicy.NotListedRows(
            [(Large.VariantId, Large.Sku, Large.Barcode), (noBarcode, " RYP003T11 ", " "), (clash, "RYP003T12", Small.Barcode), (nameless, " ", null), (Guid.NewGuid(), "DUP", Large.Barcode)],
            [Small.Barcode, Medium.Barcode, null]);

        Assert.Equal([(Large.VariantId, Large.Barcode, (string?)Large.Sku), (noBarcode, "RYP003T11", "RYP003T11")], rows);
    }

    // A payload written before this change (no NotSentVariantIds) reads as "nothing left out", and the list survives the
    // job's own rewrites of its payload between phases.
    [Fact]
    public void JobPayload_KeepsTheLeftOutVariantsAcrossPhases()
    {
        var old = JsonSerializer.Deserialize<ProductUpdateJobPayload>("""{"JobId":"00000000-0000-0000-0000-00000000000a","ProductId":"00000000-0000-0000-0000-00000000000b","ProfileId":"00000000-0000-0000-0000-00000000000c","Phase":"SUBMIT_CONTENT","Mode":"APPROVED","PayloadHash":"H","UnapprovedPayloadJson":"{}","ApprovedContentPayloadJson":"{}","ApprovedVariantPayloadJson":"{}","ApprovedDeliveryPayloadJson":"{}","ExternalOperationId":null,"SubmittedAt":null}""")!;
        Assert.Null(old.NotSentVariantIds);

        var poll = old with { NotSentVariantIds = [Large.VariantId], Phase = "POLL_CONTENT", ExternalOperationId = "trace-1" };
        var read = JsonSerializer.Deserialize<ProductUpdateJobPayload>(JsonSerializer.Serialize(poll))!;
        Assert.Equal([Large.VariantId], read.NotSentVariantIds);
        var approval = JsonSerializer.Deserialize<ProductApprovalReconciliationJobPayload>(JsonSerializer.Serialize(
            new ProductApprovalReconciliationJobPayload(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "H", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(7), "trace-1", read.NotSentVariantIds)))!;
        Assert.Equal([Large.VariantId], approval.NotSentVariantIds);
    }
}
