using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 1 Jan 2027: pulling prices or stock from a store leaves the customer's price and a store's safety stock as they are.
public sealed partial class TrendyolImportRegressionPostgreSqlTests
{
    // A model kept without VAT (10 %): Trendyol's 1,200 TL is stored as the net that grosses up to 1,200 TL again, in the panel and in the
    // store's offer alike, and a second pull of the same price changes nothing. An offer that still says "KDV dahil" beside that net would
    // send 1,090.91: the next pull puts it right, although the panel price itself is right already.
    [PostgreSqlFact]
    public async Task APulledPriceOfAModelKeptWithoutVat_StaysTheCustomersPriceEverywhere()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        await using var db = fixture.CreateContext();
        await db.ProductModels.Where(row => row.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(row => row.VatInclusion, ChannelOfferPricePolicy.VatExcluded));

        for (var pull = 0; pull < 3; pull++)
        {
            if (pull == 2) await OffersSayIncludedAsync();
            await RunAsync(seed, new TrendyolCatalogPort(Read(Repriced(4, 1_200m, 1_500m))), FocusedPrices);

            var variants = await db.ProductVariants.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
            Assert.Equal(Colours.Length * Sizes.Length, variants.Count);
            Assert.All(variants, row => Assert.Equal((1_200m, 1_500m), (Customer(row.DefaultSalePrice!.Value), Customer(row.DefaultListPrice!.Value))));
            var offers = await db.ChannelOffers.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync();
            Assert.Equal(variants.Count, offers.Count);
            Assert.All(offers, row =>
            {
                var variant = variants.Single(item => item.Id == row.VariantId);
                Assert.Equal((variant.DefaultSalePrice, variant.DefaultListPrice, ChannelOfferPricePolicy.VatExcluded), (row.SalePrice, row.ListPrice, row.VatInclusion));
                Assert.Equal(1_200m, ChannelOfferPricePolicy.Outbound(row.SalePrice, row.VatRate, row.VatInclusion, row.RoundingMode));
            });
        }

        // Without a rate nobody knows what to add: the panel price stays, and the offer says it holds no VAT, so its price is not sent at all.
        var before = await db.ProductVariants.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToDictionaryAsync(row => row.Id, row => row.DefaultSalePrice);
        await db.ProductModels.Where(row => row.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(row => row.VatRate, (decimal?)null));
        await OffersSayIncludedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Repriced(4, 1_300m, 1_500m))), FocusedPrices);
        Assert.Equal(before, await db.ProductVariants.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToDictionaryAsync(row => row.Id, row => row.DefaultSalePrice));
        Assert.All(await db.ChannelOffers.AsNoTracking().Where(row => row.TenantId == seed.TenantId).ToListAsync(),
            row => Assert.Equal((before[row.VariantId], ChannelOfferPricePolicy.VatExcluded), (row.SalePrice, row.VatInclusion)));

        Task OffersSayIncludedAsync() => db.ChannelOffers.Where(row => row.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(row => row.VatInclusion, ChannelOfferPricePolicy.VatIncluded));
        static decimal Customer(decimal price) => ChannelOfferPricePolicy.Outbound(price, 10m, ChannelOfferPricePolicy.VatExcluded, null);
    }

    // The net of a pulled price may hold four decimals: it stays as it is when only the other price is changed by hand.
    [Fact]
    public void APriceLeftAsItWas_MayHoldFourDecimals_ATypedOneMayNot()
    {
        var variant = new ProductVariant { Id = Guid.NewGuid(), ProductId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Sku = "S", SkuNormalized = "S", OptionSignature = "", DefaultListPrice = 1_363.6364m, DefaultSalePrice = 1_090.9091m };
        Assert.Null(VariantDefaultPriceWrite.TooFine(variant, new(1_363.6364m, 1_000m)));
        Assert.NotNull(VariantDefaultPriceWrite.TooFine(variant, new(1_363.6364m, 1_000.005m)));
        Assert.NotNull(VariantDefaultPriceWrite.TooFine(variant, new(1_363.6365m, 1_000m)));
    }

    // The same model, first read from the store: the card opens at the customer's price too.
    [PostgreSqlFact]
    public async Task ANewVariantOfAModelKeptWithoutVat_OpensAtTheCustomersPrice()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Colours.Select(entry => Spec(entry.Colour)))), "{\"full\":true}");
        await using var db = fixture.CreateContext();
        await db.ProductModels.Where(row => row.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(row => row.VatInclusion, ChannelOfferPricePolicy.VatExcluded));
        var known = await db.ProductVariants.Where(row => row.TenantId == seed.TenantId).Select(row => row.Id).ToListAsync();

        await RunAsync(seed, new TrendyolCatalogPort(Read(SiyahWithXs())), "{\"full\":true}");

        var opened = await db.ProductVariants.AsNoTracking().SingleAsync(row => row.TenantId == seed.TenantId && !known.Contains(row.Id));
        Assert.Equal(630m, ChannelOfferPricePolicy.Outbound(opened.DefaultSalePrice!.Value, 10m, ChannelOfferPricePolicy.VatExcluded, null));
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(row => row.VariantId == opened.Id);
        Assert.Equal((opened.DefaultSalePrice, ChannelOfferPricePolicy.VatExcluded, 630m),
            (offer.SalePrice, offer.VatInclusion, ChannelOfferPricePolicy.Outbound(offer.SalePrice, offer.VatRate, offer.VatInclusion, offer.RoundingMode)));
    }

    // Ten pieces, two kept back from this store: it shows eight, and reading that eight back leaves ten, however often. Another number is
    // the store's own and is taken as before.
    [PostgreSqlFact]
    public async Task TheStoresOwnNumberReadBack_DoesNotTakeTheSafetyStockOffThePanel()
    {
        var seed = await SeedAsync();
        await RunAsync(seed, new TrendyolCatalogPort(Read(Repriced(10, 630m, 700m))), "{\"full\":true}");
        await using var db = fixture.CreateContext();
        await db.ChannelOffers.Where(row => row.TenantId == seed.TenantId).ExecuteUpdateAsync(set => set.SetProperty(row => row.SafetyStock, 2m));
        var stock = db.InventoryItems.AsNoTracking().Where(row => row.TenantId == seed.TenantId).Select(row => row.OnHand);
        var moves = await db.StockLedgerEntries.CountAsync(row => row.TenantId == seed.TenantId);

        for (var pull = 0; pull < 2; pull++)
        {
            await RunAsync(seed, new TrendyolCatalogPort(Read(Repriced(8, 630m, 700m))), FocusedStock);
            Assert.All(await stock.ToListAsync(), onHand => Assert.Equal(10m, onHand));
        }
        Assert.Equal(moves, await db.StockLedgerEntries.CountAsync(row => row.TenantId == seed.TenantId));

        await RunAsync(seed, new TrendyolCatalogPort(Read(Repriced(5, 630m, 700m))), FocusedStock);
        Assert.All(await stock.ToListAsync(), onHand => Assert.Equal(5m, onHand));
    }
}
