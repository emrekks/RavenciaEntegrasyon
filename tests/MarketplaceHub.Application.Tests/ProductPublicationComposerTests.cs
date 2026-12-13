using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class ProductPublicationComposerTests
{
    [Theory]
    [InlineData("http://cdn.example.com/product.jpg")]
    [InlineData("https://localhost/product.jpg")]
    [InlineData("https://images.local/product.jpg")]
    [InlineData("https://images.internal/product.jpg")]
    [InlineData("https://192.168.1.20/product.jpg")]
    [InlineData("https://user:password@cdn.example.com/product.jpg")]
    public void PublicationImageUrl_RejectsNonPublicAddresses(string value)
    {
        Assert.False(ProductPublicationComposer.IsPublicHttpsUrl(value));
    }

    [Fact]
    public void ValueMapping_WithSeveralTrendyolValues_UsesTheLatestVerifiedOne()
    {
        static MarketplaceHub.Domain.AttributeValueMapping Mapping(string externalId, DateTimeOffset? verifiedAt, string id) => new()
        {
            Id = Guid.Parse(id),
            ExternalId = externalId,
            Status = "VERIFIED",
            VerifiedAt = verifiedAt
        };
        var older = DateTimeOffset.Parse("2026-10-01T10:00:00Z");
        var newer = DateTimeOffset.Parse("2026-10-10T10:00:00Z");

        Assert.Equal(1015677L, ProductPublicationComposer.ChooseExternalValue([
            Mapping("1393", older, "01990000-0000-7000-8000-000000000002"),
            Mapping("1015677", newer, "01990000-0000-7000-8000-000000000001")]));
        // Same verification time: the later created (time-ordered) mapping wins.
        Assert.Equal(1393L, ProductPublicationComposer.ChooseExternalValue([
            Mapping("1015677", newer, "01990000-0000-7000-8000-000000000001"),
            Mapping("1393", newer, "01990000-0000-7000-8000-000000000002")]));
        // A non-numeric external id is skipped instead of hiding a usable mapping.
        Assert.Equal(1393L, ProductPublicationComposer.ChooseExternalValue([
            Mapping("bad", newer, "01990000-0000-7000-8000-000000000003"),
            Mapping("1393", older, "01990000-0000-7000-8000-000000000002")]));
        Assert.Null(ProductPublicationComposer.ChooseExternalValue([]));
    }

    [Fact]
    public void PublicationImageUrl_AcceptsPublicHttpsAddress()
    {
        Assert.True(ProductPublicationComposer.IsPublicHttpsUrl("https://cdn.example.com/product.jpg"));
    }

    [Fact]
    public void LocalProductMedia_UsesPublicHttpsContentRoute()
    {
        var assetId = Guid.Parse("0190abcd-1234-7123-8123-123456789abc");
        Assert.Equal($"https://panel.ravencia.com/api/v1/public/product-media/{assetId:D}/content",
            ProductPublicationComposer.BuildPublicProductMediaUrl("https://panel.ravencia.com", assetId));
    }

    // Hepsiburada's address is the plain JPEG copy for a JPEG or PNG (live 13 Dec 2026: the bare .../content was refused,
    // then a 2400x3600 ICC JPEG under .../content.jpg); a type the public endpoint does not serve keeps the bare address,
    // and an unusable base still gives none.
    [Theory]
    [InlineData("image/jpeg", "/content-1800.jpg")]
    [InlineData("IMAGE/JPEG", "/content-1800.jpg")]
    [InlineData("image/png", "/content-1800.jpg")]
    [InlineData("image/webp", "/content")]
    [InlineData("image/remote", "/content")]
    [InlineData(null, "/content")]
    public void LocalProductMedia_HepsiburadaGetsThePlainJpegCopy(string? mimeType, string ending)
    {
        var assetId = Guid.Parse("0190abcd-1234-7123-8123-123456789abc");
        Assert.Equal($"https://panel.ravencia.com/api/v1/public/product-media/{assetId:D}{ending}",
            ProductPublicationComposer.BuildMarketplaceJpegPublicProductMediaUrl("https://panel.ravencia.com", assetId, mimeType));
        Assert.Null(ProductPublicationComposer.BuildMarketplaceJpegPublicProductMediaUrl("http://panel.ravencia.com", assetId, mimeType));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://panel.ravencia.com")]
    [InlineData("https://localhost")]
    [InlineData("https://panel.ravencia.com/subpath")]
    [InlineData("https://panel.ravencia.com?tenant=1")]
    public void LocalProductMedia_RejectsUnsafeOrAmbiguousPublicBaseUrls(string? baseUrl)
    {
        Assert.Null(ProductPublicationComposer.BuildPublicProductMediaUrl(baseUrl, Guid.NewGuid()));
    }

    [Fact]
    public void PublicationImages_AreDeduplicatedAndCappedInDisplayOrder()
    {
        var images = Enumerable.Range(1, 10).Select(number => $"https://cdn.example.com/{number}.jpg").ToList();
        images.Insert(1, images[0]);

        var selected = ProductPublicationComposer.SelectPublicationImageUrls(images);

        Assert.Equal(8, selected.Count);
        Assert.Equal(Enumerable.Range(1, 8).Select(number => $"https://cdn.example.com/{number}.jpg"), selected);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(0d, false)]
    [InlineData(-1d, false)]
    [InlineData(0.5d, true)]
    [InlineData(3d, true)]
    public void TrendyolPublication_RequiresAPositiveDesi(double? desi, bool expected) =>
        Assert.Equal(expected, ProductPublicationComposer.HasDesi((decimal?)desi));

    [Theory]
    [InlineData(0d, true)]
    [InlineData(1d, true)]
    [InlineData(10d, true)]
    [InlineData(20d, true)]
    [InlineData(8d, false)]
    [InlineData(18d, false)]
    [InlineData(20.5d, false)]
    [InlineData(100d, false)]
    [InlineData(-1d, false)]
    public void TrendyolPublication_AcceptsOnlyTurkishVatRates(double rate, bool expected) =>
        Assert.Equal(expected, ProductPublicationComposer.IsTrendyolVatRate((decimal)rate));

    // Model Kaydı Faz 2b (owner, 14 Nov 2026: "eşlenmiş olduğuna eklesin"): a new colour card joins the Trendyol product
    // its model is linked to; a card on Trendyol or sent before keeps its code; no link (or an ambiguous model) is today's rule.
    [Theory]
    [InlineData("MZ090", false, null, "TY-MZ-90", "TY-MZ-90")]
    [InlineData("MZ090", false, null, "Mz090", "Mz090")]
    [InlineData("MZ090", false, null, null, "MZ090")]
    [InlineData("MZ090", false, null, "   ", "MZ090")]
    [InlineData("MZ090", false, null, "A123456789012345678901234567890123456789X", "MZ090")]
    [InlineData("MZ090", true, null, "TY-MZ-90", "MZ090")]
    [InlineData("MZ090", true, null, "Mz090", "Mz090")]
    [InlineData("MZ090", false, "MZ090", "TY-MZ-90", "MZ090")]
    [InlineData("MZ090", false, "TY-MZ-90", "TY-MZ-90", "TY-MZ-90")]
    [InlineData("MZ090", false, "OLD-CODE", "TY-MZ-90", "MZ090")]
    [InlineData("MZ090", false, "OLD-CODE", "Mz090", "Mz090")]
    public void TrendyolProductMainId_NewColourJoinsTheLinkedProduct_LiveOrSentCardsKeepTheirs(string panel, bool onMarketplace, string? sentBefore, string? modelLink, string expected) =>
        Assert.Equal(expected, ProductPublicationComposer.ProductMainIdFor(panel, onMarketplace, sentBefore, modelLink));
}
