using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The price rows a card's first publication on a store starts from (scan rows 94-2 and VD3-1).
public sealed class PublicationOfferPlanTests
{
    private static readonly Guid Tenant = Guid.NewGuid(), Store = Guid.NewGuid(), OtherStore = Guid.NewGuid();

    private static CatalogCard Card(decimal? sale = null, decimal? list = null, decimal? vat = 20, string? inclusion = "INCLUDED") =>
        new() { Id = Guid.NewGuid(), TenantId = Tenant, Title = "Elbise", Description = "Elbise", DefaultSalePrice = sale, DefaultListPrice = list, VatRate = vat, VatInclusion = inclusion };

    private static ProductVariant Variant(CatalogCard card, string sku, ProductStatus status = ProductStatus.Active) =>
        new() { Id = Guid.NewGuid(), TenantId = Tenant, ProductId = card.Id, Sku = sku, SkuNormalized = sku, OptionSignature = sku, Status = status };

    private static ChannelOffer Offer(ProductVariant variant, decimal sale, decimal list, string inclusion) =>
        new() { Id = Guid.NewGuid(), TenantId = Tenant, ConnectionId = OtherStore, VariantId = variant.Id, SalePrice = sale, ListPrice = list, Currency = "TRY", VatRate = 20, VatInclusion = inclusion, RoundingMode = "HALF_EVEN", Status = "ACTIVE" };

    private static (List<ChannelOffer> Offers, ServiceError? Refusal) Plan(CatalogCard card, ProductVariant[] variants, params ChannelOffer[] known) =>
        PublicationOfferPlan.Missing(Tenant, Store, card, variants, known, _ => null);

    // 94-2: the marketplace gets the price the other store's row stands for, not that figure read by the card's "KDV dahil".
    [Fact]
    public void APriceFromTheVariantsOfferKeepsTheOffersVatInclusion()
    {
        var card = Card();
        var small = Variant(card, "S");

        var (offers, refusal) = Plan(card, [small], Offer(small, 100, 150, "EXCLUDED"));

        Assert.Null(refusal);
        var planned = Assert.Single(offers);
        Assert.Equal("EXCLUDED", planned.VatInclusion);
        Assert.Equal(120m, PriceInventoryComposer.OutboundSalePrice(planned));
    }

    [Fact]
    public void AGeneralPriceKeepsTheCardsVatInclusion()
    {
        var card = Card(sale: 100, list: 150);
        var small = Variant(card, "S");

        var planned = Assert.Single(Plan(card, [small], Offer(small, 90, 95, "EXCLUDED")).Offers);

        Assert.Equal((100m, 150m, "INCLUDED"), (planned.SalePrice, planned.ListPrice, planned.VatInclusion));
    }

    [Fact]
    public void ASaleAndAListPriceOnDifferentVatBasesStop()
    {
        var card = Card(sale: 100);
        var small = Variant(card, "S");

        var (offers, refusal) = Plan(card, [small], Offer(small, 90, 150, "EXCLUDED"));

        Assert.Empty(offers);
        Assert.Equal("CHANNEL_OFFER_REQUIRED", refusal!.Code);
        Assert.Contains("KDV dahil", refusal.Message, StringComparison.Ordinal);
    }

    // The rate is the model's alone: the other store's row keeps 20, and neither replaces the model's nor stands in for a missing one.
    [Theory]
    [InlineData(10)]
    [InlineData(null)]
    public void TheVatRateIsTheModelsAlone(int? modelRate)
    {
        var card = Card(vat: modelRate);
        var small = Variant(card, "S");

        var (offers, refusal) = Plan(card, [small], Offer(small, 100, 150, "INCLUDED"));

        Assert.Equal(modelRate is null ? OfferModelVat.RequiredCode : null, refusal?.Code);
        Assert.Equal(modelRate is null ? [] : new decimal?[] { modelRate }, offers.Select(offer => (decimal?)offer.VatRate));
    }

    // VD3-1: a size with no price of its own asks for one; it never goes with another size's price.
    [Fact]
    public void ASizeWithoutAnyPriceStopsInsteadOfTakingAnotherSizesPrice()
    {
        var card = Card();
        var small = Variant(card, "S");
        var large = Variant(card, "XXL");

        var (_, refusal) = Plan(card, [small, large], Offer(small, 100, 150, "INCLUDED"));

        Assert.Equal("CHANNEL_OFFER_REQUIRED", refusal!.Code);
        Assert.Contains("'XXL' için genel satış fiyatı yok", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnArchivedSizeWithoutAPriceStopsNothing()
    {
        var card = Card();
        var small = Variant(card, "S");

        var (offers, refusal) = Plan(card, [small, Variant(card, "XXL", ProductStatus.Archived)], Offer(small, 100, 150, "INCLUDED"));

        Assert.Null(refusal);
        Assert.Equal(small.Id, Assert.Single(offers).VariantId);
    }
}
