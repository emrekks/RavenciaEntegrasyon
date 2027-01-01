using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Platformlarda Güncelle" on Hepsiburada (owner, 1 Dec 2026): a colour card whose new sizes are not on Hepsiburada yet
// (no HB code link) still sends the update for its linked variants; the others are left out and named back.
public sealed class HepsiburadaPartialProductUpdateTests
{
    private static readonly Guid V1 = Guid.Parse("0192c0de-0000-7000-8000-000000000001");
    private static readonly Guid V2 = Guid.Parse("0192c0de-0000-7000-8000-000000000002");
    private static readonly Guid V3 = Guid.Parse("0192c0de-0000-7000-8000-000000000003");
    private static readonly Guid V4 = Guid.Parse("0192c0de-0000-7000-8000-000000000004");

    private static readonly PublicationVariantDraft[] Variants =
    [
        new(V1, "SKU-01", "8680000000011"),
        new(V2, "SKU-02", "8680000000028"),
        new(V3, "SKU-03", "8680000000035"),
        new(V4, "SKU-04", "8680000000042")
    ];

    // The publication composer's rows: one per card variant, its values under "attributes".
    private static string Source(IEnumerable<PublicationVariantDraft> variants) => JsonSerializer.Serialize(variants.Select(variant => new
    {
        attributes = new Dictionary<string, object>
        {
            ["merchantSku"] = variant.Sku,
            ["UrunAdi"] = "Kadın Kazak",
            ["UrunAciklamasi"] = "Yumuşak örgü.",
            ["Barcode"] = variant.Barcode,
            ["tax_vat_rate"] = "10",
            ["kg"] = "1",
            ["Image1"] = $"https://cdn.example.com/{variant.Sku}.jpg",
            ["renk_variant_property"] = "Lacivert"
        }
    }));

    private static string Payload(IReadOnlyList<Dictionary<string, object?>> items) => JsonSerializer.Serialize(new { merchantId = "M1", items });

    [Fact]
    public void MixedCard_SendsOnlyTheLinkedVariants_AndNamesTheOthers()
    {
        var links = new Dictionary<Guid, string> { [V1] = "HBV1", [V2] = "HBV2", [V4] = " " };
        var composed = HepsiburadaProductUpdateComposer.ComposeItems(Source(Variants), Variants, links);

        Assert.True(composed.Succeeded);
        Assert.Equal([V1, V2], composed.Value!.Linked.Select(variant => variant.VariantId));
        // No link, and a link with an empty HB code: neither is on Hepsiburada.
        Assert.Equal([V3, V4], composed.Value.Unlinked.Select(variant => variant.VariantId));
        var payload = Payload(composed.Value.Items);
        Assert.True(HepsiburadaHttpClient.ValidProductUpdatePayload(payload, "M1"));
        var items = JsonNode.Parse(payload)!["items"]!.AsArray();
        Assert.Equal(["SKU-01", "SKU-02"], items.Select(item => item!["merchantSku"]!.GetValue<string>()));
        Assert.Equal(["HBV1", "HBV2"], items.Select(item => item!["hbSku"]!.GetValue<string>()));
    }

    // Scan 1 Jan 2027: a product matched under another stock code on Hepsiburada was updated with the panel's code, and refused. Two sizes
    // listed under each other's code keep their own content.
    [Fact]
    public void AVariantListedUnderAnotherStockCode_GoesWithTheCodeHepsiburadaLists()
    {
        var links = new Dictionary<Guid, string> { [V1] = "HBV1", [V2] = "HBV2", [V3] = "HBV3" };
        var listed = new Dictionary<Guid, string> { [V1] = "SKU-02", [V2] = "SKU-01" };
        var composed = HepsiburadaProductUpdateComposer.ComposeItems(Source(Variants), Variants, links, listedSkus: listed);

        var payload = Payload(composed.Value!.Items);
        Assert.True(HepsiburadaHttpClient.ValidProductUpdatePayload(payload, "M1"));
        var items = JsonNode.Parse(payload)!["items"]!.AsArray();
        Assert.Equal([("HBV1", "SKU-02"), ("HBV2", "SKU-01"), ("HBV3", "SKU-03")], items.Select(item => (item!["hbSku"]!.GetValue<string>(), item["merchantSku"]!.GetValue<string>())));

        // The fields Hepsiburada approved are kept for the variant that was sent, not for the one whose panel code reads the same.
        MarketplaceKnownListingValueStore.Listing[] listings = [new(V1, null, "SKU-01", "HBV1"), new(V2, null, "SKU-02", "HBV2"), new(V3, null, "SKU-03", "HBV3")];
        RemoteOperationLine[] lines = [new("SKU-01", true, "HBV1", null, false, "UPDATE_APPROVED") { ApprovedFields = ["NAME"] }];
        Assert.Equal(V1, Assert.Single(MarketplaceKnownListingValueStore.Accepted("HEPSIBURADA", "CONTENT", payload, lines, listings)).VariantId);

        // So is a refused line of the dispatch time, named by the stock code sent or by the HB code.
        ChannelListingVariant[] rows = [.. Variants.Take(3).Select(variant => new ChannelListingVariant { VariantId = variant.VariantId, ExternalSku = variant.Sku, DesiredStatus = "LIVE", ActualStatus = "LIVE" })];
        var codes = new HepsiburadaSentCodes(links, HepsiburadaProductUpdateComposer.DispatchTimePayload("M1", [("HBV1", "SKU-02"), ("HBV2", "SKU-01"), ("HBV3", "SKU-03")], 2));
        Assert.Equal([V2, V1, V3, V1], new[] { "SKU-01", "sku-02", "SKU-03", "hbv1" }.Select(key => codes.ListingOf(rows, key)!.VariantId));
        Assert.Null(codes.ListingOf(rows, "SKU-99"));
    }

    // A file with one code twice, or with a space in one, is refused whole: those variants stay out, the others go.
    [Fact]
    public void CodesHepsiburadasFileCannotCarry_AreNamed()
    {
        Assert.Equal([V2, V3, V4], HepsiburadaListedCodes.Unsendable([(V1, "A"), (V1, "a"), (V2, "B C"), (V3, "D"), (V4, " d "), (Guid.NewGuid(), null), (Guid.NewGuid(), "")]).Order());
    }

    [Fact]
    public void CardWithNoLinkedVariant_IsRefused_AsNotOnHepsiburadaYet()
    {
        var composed = HepsiburadaProductUpdateComposer.ComposeItems(Source(Variants), Variants, new Dictionary<Guid, string>());

        Assert.False(composed.Succeeded);
        Assert.Equal("HEPSIBURADA_HB_SKU_REQUIRED", composed.Error!.Code);
        Assert.Contains("henüz ürün olarak yok", composed.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FullyLinkedCard_SendsEveryVariant_AsBefore()
    {
        var links = new Dictionary<Guid, string> { [V1] = "HBV1", [V2] = "HBV2", [V3] = "HBV3", [V4] = "HBV4" };
        var composed = HepsiburadaProductUpdateComposer.ComposeItems(Source(Variants), Variants, links);

        Assert.True(composed.Succeeded);
        Assert.Empty(composed.Value!.Unlinked);
        Assert.Equal(4, composed.Value.Linked.Count);
        // Each item is exactly UpdateItem of its variant's row, in the card's variant order.
        using var source = JsonDocument.Parse(Source(Variants));
        var expected = source.RootElement.EnumerateArray().Select((row, index) => HepsiburadaProductUpdateComposer.UpdateItem(links[Variants[index].VariantId], Variants[index].Sku,
            row.GetProperty("attributes").EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.OrdinalIgnoreCase))).ToList();
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(composed.Value.Items));
        Assert.True(HepsiburadaHttpClient.ValidProductUpdatePayload(Payload(composed.Value.Items), "M1"));
    }

    [Fact]
    public void TwoLinkedVariantsOnOneHbCode_StillStopTheCard()
    {
        var links = new Dictionary<Guid, string> { [V1] = "HBV1", [V2] = "hbv1" };
        var composed = HepsiburadaProductUpdateComposer.ComposeItems(Source(Variants), Variants, links);

        Assert.False(composed.Succeeded);
        Assert.Equal("HEPSIBURADA_HB_SKU_AMBIGUOUS", composed.Error!.Code);
    }

    [Fact]
    public void SourceRowsMustStillMatchTheWholeCard()
    {
        var links = new Dictionary<Guid, string> { [V1] = "HBV1" };
        var composed = HepsiburadaProductUpdateComposer.ComposeItems(Source(Variants.Take(1)), Variants, links);

        Assert.False(composed.Succeeded);
        Assert.Equal("PRODUCT_UPDATE_PAYLOAD_INVALID", composed.Error!.Code);
    }

    [Fact]
    public void SkippedVariant_IsNamedByItsOptions_WithTheReasonTheJobShowsToo()
    {
        Assert.Equal("Lacivert / 2XL", HepsiburadaProductUpdateComposer.OptionsLabel([(1, "Beden", "2XL"), (0, "Renk", " Lacivert ")]));
        Assert.Null(HepsiburadaProductUpdateComposer.OptionsLabel([]));
        var skipped = HepsiburadaProductUpdateComposer.SkippedVariant("SKU-04", "Lacivert / 2XL");
        Assert.Equal("SKU-04", skipped.Sku);
        Assert.Equal(JobVariantResultPolicy.HepsiburadaNotListedCode, skipped.Code);
        Assert.Equal(JobVariantResultPolicy.HepsiburadaNotListedReason, skipped.Message);
    }

    [Fact]
    public void UpdateJobPayload_CarriesTheVariantsLeftOut_AndAnOlderOneReadsWithout()
    {
        var payload = new ProductUpdateJobPayload(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), "SUBMIT_UNAPPROVED", "UNAPPROVED", "H", "{}", "{}", "{}", "{}", null, null, NotSentVariantIds: [V3, V4]);
        var read = JsonSerializer.Deserialize<ProductUpdateJobPayload>(JsonSerializer.Serialize(payload))!;
        Assert.Equal([V3, V4], read.NotSentVariantIds!);
        // Moving to the next phase keeps them.
        Assert.Equal([V3, V4], ProductJobService.AdvanceUpdate(read with { Phase = "POLL_UNAPPROVED" }, "POLL_UNAPPROVED")!.NotSentVariantIds!);
        const string old = """{"JobId":"0192c0de-0000-7000-8000-000000000001","ProductId":"0192c0de-0000-7000-8000-000000000002","ProfileId":"0192c0de-0000-7000-8000-000000000003","Phase":"SUBMIT_CONTENT","Mode":"APPROVED","PayloadHash":"H","UnapprovedPayloadJson":"{}","ApprovedContentPayloadJson":"{}","ApprovedVariantPayloadJson":"{}","ApprovedDeliveryPayloadJson":"{}","ExternalOperationId":null,"SubmittedAt":null}""";
        Assert.Null(JsonSerializer.Deserialize<ProductUpdateJobPayload>(old)!.NotSentVariantIds);
    }

    // Owner, 12 Dec 2026: Görseller alone sends the identity and the pictures, nothing else; the same linked variants go.
    [Fact]
    public void PicturesOnly_CarriesTheIdentityAndThePicturesAlone_ForTheSameVariants()
    {
        var links = new Dictionary<Guid, string> { [V1] = "HBV1", [V2] = "HBV2" };
        var whole = HepsiburadaProductUpdateComposer.ComposeItems(Source(Variants), Variants, links).Value!;
        var narrow = HepsiburadaProductUpdateComposer.ComposeItems(Source(Variants), Variants, links, Pictures).Value!;

        Assert.Equal(whole.Linked, narrow.Linked);
        Assert.Equal(whole.Unlinked, narrow.Unlinked);
        var payload = Payload(narrow.Items);
        Assert.True(HepsiburadaHttpClient.ValidProductUpdatePayload(payload, "M1"));
        Assert.Equal(
            """{"merchantId":"M1","items":[{"hbSku":"HBV1","merchantSku":"SKU-01","image1":"https://cdn.example.com/SKU-01.jpg"},{"hbSku":"HBV2","merchantSku":"SKU-02","image1":"https://cdn.example.com/SKU-02.jpg"}]}""",
            payload);
    }

    [Fact]
    public void PicturesOnly_ARowWithoutAPictureIsRefused_NeverSentEmpty()
    {
        var source = JsonSerializer.Serialize(Variants.Take(1).Select(variant => new { attributes = new Dictionary<string, object> { ["merchantSku"] = variant.Sku } }));
        var composed = HepsiburadaProductUpdateComposer.ComposeItems(source, [Variants[0]], new Dictionary<Guid, string> { [V1] = "HBV1" }, Pictures);

        Assert.False(composed.Succeeded);
        Assert.Equal("PRODUCT_MEDIA_PUBLIC_URL_REQUIRED", composed.Error!.Code);
    }

    private static readonly ProductContentParts Pictures = new(Title: false, Description: false, Images: true, Attributes: false);

    // Owner, 23 Dec 2026: Ürün Adı and Açıklama go like the pictures, the identity and the picked fields alone. The source rows carry
    // every field of the package (barcode, VAT, desi, attributes); the whole payload is compared, so nothing else can ride along.
    [Theory]
    [InlineData(true, false, false, "\"productName\":\"Kad\\u0131n Kazak\"")]
    [InlineData(false, true, false, "\"productDescription\":\"Yumu\\u015Fak \\u00F6rg\\u00FC.\"")]
    [InlineData(true, true, false, "\"productName\":\"Kad\\u0131n Kazak\",\"productDescription\":\"Yumu\\u015Fak \\u00F6rg\\u00FC.\"")]
    [InlineData(false, true, true, "\"productDescription\":\"Yumu\\u015Fak \\u00F6rg\\u00FC.\",\"image1\":\"https://cdn.example.com/SKU-01.jpg\"")]
    public void ANarrowText_CarriesTheIdentityAndThePickedFieldsAlone(bool title, bool description, bool images, string fields)
    {
        var links = new Dictionary<Guid, string> { [V1] = "HBV1" };
        var narrow = HepsiburadaProductUpdateComposer.ComposeItems(Source(Variants), Variants, links, new(title, description, images, Attributes: false)).Value!;

        var payload = Payload(narrow.Items);
        Assert.Equal("{\"merchantId\":\"M1\",\"items\":[{\"hbSku\":\"HBV1\",\"merchantSku\":\"SKU-01\"," + fields + "}]}", payload);
        Assert.True(HepsiburadaHttpClient.ValidProductUpdatePayload(payload, "M1"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANarrowTextWithoutAValueIsRefused_NeverSentEmpty(bool title)
    {
        var source = JsonSerializer.Serialize(new[] { new { attributes = new Dictionary<string, object> { ["merchantSku"] = "SKU-01", ["UrunAdi"] = " ", ["UrunAciklamasi"] = "" } } });
        var composed = HepsiburadaProductUpdateComposer.ComposeItems(source, [Variants[0]], new Dictionary<Guid, string> { [V1] = "HBV1" }, new(title, !title, Images: false, Attributes: false));
        Assert.Equal("PRODUCT_UPDATE_TEXT_REQUIRED", composed.Error?.Code);
    }

    // editor / list: whether the pick goes narrow from the product's own editor and from the Ürünler list (until the owner's trial on
    // one product is seen, the list sends only Görseller alone narrow).
    [Theory]
    [InlineData(true, true, "IMAGES")]
    [InlineData(true, true, " images ", "ORIGIN")]
    [InlineData(true, false, "TITLE")]
    [InlineData(true, false, "DESCRIPTION")]
    [InlineData(true, false, "TITLE", "DESCRIPTION")]
    [InlineData(true, false, "TITLE", "DESCRIPTION", "IMAGES")]
    [InlineData(false, false, "DESCRIPTION", "WARRANTY")]
    [InlineData(false, false, "TITLE", "ATTRIBUTES")]
    [InlineData(false, false, "DESCRIPTION", "DELIVERY")]
    [InlineData(false, false, "IMAGES", "DELIVERY")]
    [InlineData(false, false, "DELIVERY")]
    public void TheNarrowRequest_IsForNameDescriptionAndPicturesAlone_AndFromTheListForPicturesOnly(bool editor, bool list, params string[] fields)
    {
        Assert.Equal(editor, ProductUpdateFields.Sections(fields).Value!.HepsiburadaNarrow is not null);
        var bulk = ProductUpdateFields.Sections(fields, bulk: true).Value!;
        Assert.Equal(list, bulk.HepsiburadaNarrow is not null);
        Assert.Equal(editor && !list, bulk.HepsiburadaNarrowWaitsForBulk);
    }

    [Fact]
    public void AnUpdateOfEveryField_IsNeverNarrow()
    {
        Assert.Null(ProductUpdateFields.Sections(null).Value!.HepsiburadaNarrow);
        Assert.Null(ProductUpdateSections.All.HepsiburadaNarrow);
        Assert.False(HepsiburadaNarrowContent.BulkEnabled);
    }
}
