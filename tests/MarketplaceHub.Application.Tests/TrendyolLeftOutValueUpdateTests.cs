using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A first Trendyol send goes without an optional field's value Trendyol cannot take (ProductPublicationDraft.LeftOutValues); an
// update that sends the attribute list stops instead, since Trendyol replaces the whole list and the value would be deleted there
// ("Attribute'lardan herhangi biri güncellenecekse tüm attribute ve değerleri gönderilmelidir", review of 19 Dec 2026).
public sealed class TrendyolLeftOutValueUpdateTests
{
    private const string Refusal = "'Ürün Detayı: Yıkamalı' için doğrulanmış Trendyol değer eşlemesi yok.";
    private static readonly ProductPublicationDraft LeftOut = new(Guid.NewGuid(), "590", "456", "hash", "{\"items\":[]}", []) { LeftOutValues = [Refusal] };
    private static readonly ProductPublicationDraft Whole = LeftOut with { LeftOutValues = [] };

    private static ProductUpdateSections Picked(bool attributes, bool title = true) =>
        new(Content: true, Variants: false, Delivery: false, ContentParts: new ProductContentParts(title, false, false, attributes));

    [Fact]
    public void The_whole_card_of_an_unapproved_product_stops_whatever_was_picked() =>
        Assert.Equal(Refusal, ProductUpdateComposer.LeftOutValueRefusal(LeftOut, Picked(attributes: false), unapproved: true));

    [Fact]
    public void An_approved_product_stops_only_when_Ozellikler_was_picked()
    {
        Assert.Equal(Refusal, ProductUpdateComposer.LeftOutValueRefusal(LeftOut, Picked(attributes: true), unapproved: false));
        Assert.Null(ProductUpdateComposer.LeftOutValueRefusal(LeftOut, Picked(attributes: false), unapproved: false));
        Assert.Null(ProductUpdateComposer.LeftOutValueRefusal(LeftOut, new ProductUpdateSections(false, true, true), unapproved: false));
    }

    [Fact]
    public void A_card_without_a_left_out_value_goes_as_before()
    {
        Assert.Null(ProductUpdateComposer.LeftOutValueRefusal(Whole, Picked(attributes: true), unapproved: false));
        Assert.Null(ProductUpdateComposer.LeftOutValueRefusal(Whole, Picked(attributes: true), unapproved: true));
    }
}
