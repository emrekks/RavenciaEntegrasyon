using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 24 Dec 2026: a store price the product file names while Özel Fiyat is off is kept, the panel price goes on being sent, and the kept
// price goes once Özel Fiyat is turned on. The file never turns it on.
public sealed partial class StockDecreaseFirstPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AFilePriceWithOwnPriceOff_Waits_WhileThePanelPriceGoes_AndGoesOnceTurnedOn()
    {
        var store = await SeedStoreAsync("TRENDYOL");
        await PanelPriceAsync(store, 200m, 210m, followsPanel: null);

        var applied = await ApplyFileAsync(store, new(store.Offer.Id, 1, 749m, 799m));

        Assert.Equal((0, 1), (applied.PricesUpdated, applied.OwnPricesKept));
        Assert.Equal((120m, 150m, 749m, 799m, 1L, (bool?)null), await OfferAsync(store));
        Assert.Empty(await DispatchesAsync(store, "price"));
        await using (var db = database.CreateContext())
            Assert.False(await db.ChannelPriceHistory.AnyAsync(x => x.OfferId == store.Offer.Id));

        // A stock change meanwhile carries the panel price.
        await CountAsync(store, 12m);
        await RunUnleasedAsync(Assert.Single(await DispatchesAsync(store, "manual")), ended: true);
        Assert.Equal((200m, 210m), Assert.Single(Payload(Assert.Single(await SendsAsync(store)).PayloadJson).Lines) is var before ? (before.SalePrice, before.ListPrice) : default);

        // The file downloaded now shows the kept price: loaded back unedited it changes nothing.
        await using (var db = database.CreateContext())
        {
            var transfer = new ProductTransferService(db, TimeProvider.System);
            var file = await transfer.ExportAsync(store.Tenant.Id, ProductTransferExportFilter.All, null, null, CancellationToken.None);
            var preview = await transfer.PreviewAsync(store.Tenant.Id, "urunler.xlsx", new MemoryStream(file.Value!), [ProductTransferFields.Prices], CancellationToken.None);
            Assert.True(preview.Succeeded, preview.Error?.Message);
            Assert.Empty(preview.Value!.Changes);
        }

        // Turned on on the screen, with the price it offers.
        await using (var db = database.CreateContext())
        {
            var turnedOn = await Inventory(db).UpdateOfferAsync(store.Tenant.Id, Actor, store.Offer.Id, 1, new(799m, 749m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Özel Fiyat", FollowsPanelPrice: false), CancellationToken.None);
            Assert.True(turnedOn.Succeeded, turnedOn.Error?.Message);
        }
        Assert.Equal((749m, 799m, null, null, 2L, false), await OfferAsync(store));
        await RunUnleasedAsync(Assert.Single(await DispatchesAsync(store, "price")), ended: true);
        Assert.Equal(749m, Assert.Single(Payload((await SendsAsync(store)).Last().PayloadJson).Lines).SalePrice);
    }

    // Özel Fiyat on, or no panel price saved at all: the file's price is the one in force, written and sent as before.
    [PostgreSqlTheory]
    [InlineData(200, false)]
    [InlineData(null, null)]
    public async Task AFilePriceInForce_IsWrittenAndSent(int? panel, bool? followsPanel)
    {
        var store = await SeedStoreAsync("TRENDYOL");
        await PanelPriceAsync(store, panel, panel, followsPanel);

        var applied = await ApplyFileAsync(store, new(store.Offer.Id, 1, 749m, 799m));

        Assert.Equal((1, 0), (applied.PricesUpdated, applied.OwnPricesKept));
        Assert.Equal((749m, 799m, null, null, 2L, followsPanel), await OfferAsync(store));
        Assert.Single(await DispatchesAsync(store, "price"));
    }

    // One file with both prices: the offer follows the new panel price, the store price waits.
    [PostgreSqlFact]
    public async Task AFileWithBothPrices_SendsThePanelPrice_AndKeepsTheStorePrice()
    {
        var store = await SeedStoreAsync("TRENDYOL");
        await PanelPriceAsync(store, 200m, 210m, followsPanel: true);

        await ApplyFileAsync(store, new(store.Offer.Id, 1, 749m, 799m), new(300m, 320m));

        Assert.Equal((300m, 320m, 749m, 799m, 2L, true), await OfferAsync(store));
        await RunUnleasedAsync(Assert.Single(await DispatchesAsync(store, "price")), ended: true);
        Assert.Equal(300m, Assert.Single(Payload(Assert.Single(await SendsAsync(store)).PayloadJson).Lines).SalePrice);
    }

    // A panel price from a file for a model kept without VAT: the store's offer holds it without VAT too, so the VAT is added when it goes.
    [PostgreSqlFact]
    public async Task AFilePanelPriceOfAModelKeptWithoutVat_GoesToTheOfferWithoutVat()
    {
        var store = await SeedStoreAsync("TRENDYOL");
        await PanelPriceAsync(store, 200m, 210m, followsPanel: true);
        await using var db = database.CreateContext();
        await db.ProductModels.Where(x => x.TenantId == store.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.VatInclusion, ChannelOfferPricePolicy.VatExcluded));

        await ApplyFileAsync(store, null, new(300m, 320m));

        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == store.Offer.Id);
        Assert.Equal((300m, 320m, ChannelOfferPricePolicy.VatExcluded), (offer.SalePrice, offer.ListPrice, offer.VatInclusion));
    }

    // The first panel price of a variant whose Özel Fiyat was never chosen, with a store price in the same file: the panel price goes too.
    [PostgreSqlFact]
    public async Task AFirstPanelPriceWithAStorePrice_SendsThePanelPrice_WhenTheChoiceWasNeverStored()
    {
        var store = await SeedStoreAsync("TRENDYOL");
        await PanelPriceAsync(store, null, null, followsPanel: null);

        var applied = await ApplyFileAsync(store, new(store.Offer.Id, 1, 749m, 799m), new(300m, 320m));

        Assert.Equal((0, 1), (applied.PricesUpdated, applied.OwnPricesKept));
        Assert.Equal((300m, 320m, 749m, 799m, 2L, (bool?)null), await OfferAsync(store));
        await RunUnleasedAsync(Assert.Single(await DispatchesAsync(store, "price")), ended: true);
        Assert.Equal(300m, Assert.Single(Payload(Assert.Single(await SendsAsync(store)).PayloadJson).Lines).SalePrice);
    }

    // Özel Fiyat saved with its price and turned off again: the kept price was used up, so it does not come back.
    [PostgreSqlFact]
    public async Task AKeptPrice_DoesNotComeBack_AfterOwnPriceWasSavedAndTurnedOff()
    {
        var store = await SeedStoreAsync("TRENDYOL");
        await PanelPriceAsync(store, 200m, 210m, followsPanel: true);
        await ApplyFileAsync(store, new(store.Offer.Id, 1, 749m, 799m));
        await using (var db = database.CreateContext())
        {
            var saved = await Inventory(db).UpdateOfferAsync(store.Tenant.Id, Actor, store.Offer.Id, 1, new(650m, 600m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Özel Fiyat", FollowsPanelPrice: false), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
        }

        await using (var db = database.CreateContext())
        {
            var turnedOff = await Inventory(db).SetOfferPanelFollowAsync(store.Tenant.Id, new(store.Connection.Id, [store.Variant.Id], true), CancellationToken.None);
            Assert.True(turnedOff.Succeeded, turnedOff.Error?.Message);
        }

        var offer = await OfferAsync(store);
        Assert.Equal((null, null, true), (offer.OwnSale, offer.OwnList, offer.Follows));
    }

    private async Task PanelPriceAsync(Store store, decimal? sale, decimal? list, bool? followsPanel)
    {
        await using var db = database.CreateContext();
        await db.ProductVariants.Where(x => x.Id == store.Variant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DefaultSalePrice, sale).SetProperty(x => x.DefaultListPrice, list));
        await db.ChannelOffers.Where(x => x.Id == store.Offer.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.FollowsPanelPrice, followsPanel));
    }

    private async Task<ProductTransferApplyResult> ApplyFileAsync(Store store, ProductTransferPriceChange? price, ProductTransferPanelPriceChange? panel = null)
    {
        await using var db = database.CreateContext();
        var applied = await new ProductTransferService(db, TimeProvider.System).ApplyAsync(store.Tenant.Id, Actor,
            new([new(store.Variant.Id, 1, false, null, false, null, Prices: price is null ? null : [price], PanelPrice: panel)], ConfirmLargePriceChange: true), "own-price", CancellationToken.None);
        Assert.True(applied.Succeeded, applied.Error?.Message);
        return applied.Value!;
    }

    private async Task<(decimal Sale, decimal List, decimal? OwnSale, decimal? OwnList, long PriceVersion, bool? Follows)> OfferAsync(Store store)
    {
        await using var db = database.CreateContext();
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == store.Offer.Id);
        return (offer.SalePrice, offer.ListPrice, offer.OwnSalePrice, offer.OwnListPrice, offer.PriceVersion, offer.FollowsPanelPrice);
    }
}
