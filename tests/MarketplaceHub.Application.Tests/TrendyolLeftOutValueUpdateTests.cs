using System.Text.Json;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A first Trendyol send goes without an optional field's value Trendyol cannot take (ProductPublicationDraft.LeftOutValues). A send
// that writes the attribute list (an update of it, variants added to the live content) replaces Trendyol's list, so it stops only for
// the values Trendyol may hold (PublicationLeftOutHistory; review of 19 Dec 2026, live MZ048 picture update), naming every one.
public sealed class TrendyolLeftOutValueUpdateTests
{
    private static readonly PublicationLeftOutValue Detail = new("635", "Ürün Detayı", "Yıkamalı", false);
    private static readonly PublicationLeftOutValue Collection = new("710", "Koleksiyon", "Düğün/Nikah", false);
    private static readonly ProductPublicationDraft LeftOut = new(Guid.NewGuid(), "590", "456", "hash", "{\"items\":[]}", []) { LeftOutValues = [Detail] };
    private static readonly ProductPublicationDraft Whole = LeftOut with { LeftOutValues = [] };

    private static ProductUpdateSections Picked(bool attributes, bool title = true) =>
        new(Content: true, Variants: false, Delivery: false, ContentParts: new ProductContentParts(title, false, false, attributes));

    [Fact]
    public void The_whole_card_of_an_unapproved_product_sends_the_list_whatever_was_picked() =>
        Assert.True(ProductUpdateComposer.SendsAttributeList(LeftOut, Picked(attributes: false), unapproved: true));

    [Fact]
    public void An_approved_product_sends_the_list_only_when_Ozellikler_was_picked()
    {
        Assert.True(ProductUpdateComposer.SendsAttributeList(LeftOut, Picked(attributes: true), unapproved: false));
        Assert.False(ProductUpdateComposer.SendsAttributeList(LeftOut, Picked(attributes: false), unapproved: false));
        Assert.False(ProductUpdateComposer.SendsAttributeList(LeftOut, new ProductUpdateSections(false, true, true), unapproved: false));
        Assert.False(ProductUpdateComposer.SendsAttributeList(Whole, Picked(attributes: true), unapproved: true));
    }

    // The owner saw only the first value (19 Dec 2026): every value is named, comma separated, never " · ", with why it stops.
    [Fact]
    public void The_refusal_names_every_value_it_would_delete()
    {
        Assert.Equal("'Ürün Detayı: Yıkamalı' Trendyol'da kayıtlı olabilir ve bu gönderimle silinirdi: panelde Trendyol değeri eşlenmemiş. Eşleştirmeler › Kategori Eşleme'de kategorinin Kategori Özellikleri penceresinden bu panel değerini bir güncel Trendyol değeriyle eşleyin.",
            PublicationValueRefusal.WouldDelete("Trendyol", [Detail]));
        var both = PublicationValueRefusal.WouldDelete("Trendyol", [Detail, Collection with { Stale = true }]);
        Assert.StartsWith("'Ürün Detayı: Yıkamalı', 'Koleksiyon: Düğün/Nikah' Trendyol'da kayıtlı olabilir ve bu gönderimle silinirdi: panelde Trendyol değeri eşlenmemiş ya da eşlemesi güncel değil.", both, StringComparison.Ordinal);
        Assert.Contains("birer güncel Trendyol değeriyle", both, StringComparison.Ordinal);
        Assert.DoesNotContain(" · ", both, StringComparison.Ordinal);
        Assert.Equal("Trendyol'a gönderilmeyecek (eşlenmemiş): Ürün Detayı: Yıkamalı, Koleksiyon: Düğün/Nikah", PublicationValueRefusal.LeftOutNotice("Trendyol", [Detail, Collection]));
    }

    // Known only once a send of the panel carried the list; a field it never carried is not held, one it carried may be.
    [Fact]
    public void The_history_holds_back_only_what_it_cannot_rule_out()
    {
        Assert.Equal([Detail, Collection], PublicationLeftOutHistory.MayHold(new(false, []), [Detail, Collection]));
        Assert.Empty(PublicationLeftOutHistory.MayHold(new(true, ["338"]), [Detail, Collection]));
        Assert.Equal([Collection], PublicationLeftOutHistory.MayHold(new(true, ["338", "710"]), [Detail, Collection]));
    }

    // The fields a kept send carried: a create's items, an update's unapproved or content items; another card's job says nothing.
    [Fact]
    public void A_kept_send_is_read_for_the_fields_its_items_carried()
    {
        var productId = Guid.NewGuid();
        const string Items = "{\"items\":[{\"barcode\":\"1\",\"attributes\":[{\"attributeId\":338,\"attributeValueId\":1},{\"attributeId\":635,\"attributeValueId\":9}]}]}";
        var create = JsonSerializer.Serialize(new ProductPublicationJobPayload(Guid.NewGuid(), productId, Guid.NewGuid(), "SUBMIT", "h", Items, null, null));
        var lists = PublicationLeftOutHistory.AttributeLists("PRODUCT_CREATE", create, productId);
        Assert.Equal(["338", "635"], PublicationLeftOutHistory.FieldIds(Assert.Single(lists!)));
        Assert.Null(PublicationLeftOutHistory.AttributeLists("PRODUCT_CREATE", create, Guid.NewGuid()));

        var picturesOnly = JsonSerializer.Serialize(new ProductUpdateJobPayload(Guid.NewGuid(), productId, Guid.NewGuid(), "SUBMIT", "APPROVED", "h", "", "{\"items\":[{\"barcode\":\"1\",\"images\":[]}]}", "", "", null, null));
        Assert.Empty(PublicationLeftOutHistory.AttributeLists("PRODUCT_UPDATE", picturesOnly, productId)!);
        var unapproved = JsonSerializer.Serialize(new ProductUpdateJobPayload(Guid.NewGuid(), productId, Guid.NewGuid(), "SUBMIT_UNAPPROVED", "UNAPPROVED", "h", Items, "", "", "", null, null));
        Assert.Single(PublicationLeftOutHistory.AttributeLists("PRODUCT_UPDATE", unapproved, productId)!);
        Assert.Null(PublicationLeftOutHistory.AttributeLists("PRODUCT_UPDATE", "{not json", productId));
    }
}
