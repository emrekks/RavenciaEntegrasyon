using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// n11, 20 Dec 2026 (PlatformProfile.SalePriceReadMayShowDiscount, MarketplaceComparisonPolicy.DiscountShown): the product query's one
// sale price was a campaign's for nine listings the panel had sent and n11 had applied (725/725 read as 656.02/725), so every night
// sent it again and found it "not reflected". Through the real comparison job: such a price reads "Okunamadı" with its reason and the
// nightly plan does not send it; a price n11 never confirmed, another list price, or the same read on Trendyol stay differences.
public sealed partial class MarketplaceComparisonPostgreSqlTests
{
    private async Task<Guid> PricedComparisonAsync(Seeded seed, TimeProvider clock, IReadOnlyList<RemoteCatalogProduct> catalog)
    {
        Guid runId;
        await using (var db = fixture.CreateContext())
        {
            var started = await new MarketplaceComparisonService(db, clock).StartAsync(seed.Tenant.Id, null,
                new([seed.Connection.Id], [MarketplaceComparisonFields.Stock, MarketplaceComparisonFields.SalePrice, MarketplaceComparisonFields.ListPrice]), $"priced-{Guid.NewGuid():N}", "test", CancellationToken.None);
            Assert.True(started.Succeeded, started.Error?.Message);
            runId = started.Value!.Runs[0].Id;
        }
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Catalog = [.. catalog] }, clock)).Succeeded);
        return runId;
    }

    // What the marketplace last confirmed of an offer's prices, at a code (the panel's send log keeps it so).
    private async Task ConfirmedAsync(Seeded seed, ProductVariant variant, string code, decimal sale, decimal list)
    {
        await using var db = fixture.CreateContext();
        await db.ChannelOffers.Where(x => x.TenantId == seed.Tenant.Id && x.VariantId == variant.Id).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.LastSentCode, code).SetProperty(x => x.LastSentSalePrice, sale).SetProperty(x => x.LastSentListPrice, list).SetProperty(x => x.LastSentAt, Start.AddHours(-1)));
    }

    private static RemoteCatalogProduct Priced(ProductVariant variant, decimal stock, decimal sale, decimal list)
    {
        var listing = Sold(variant.Sku, variant.Sku, variant.Barcode, stock, ListingSaleState.OnSale, null);
        return listing with { Variants = [listing.Variants[0] with { SalePrice = sale, ListPrice = list }] };
    }

    [PostgreSqlFact]
    public async Task An_n11_price_shown_below_the_one_n11_took_reads_unknown_and_is_not_sent_again()
    {
        var seed = await Seed("N11");
        var clock = new MovableClock(Start);
        // The panel sells all of them at 120 (list 150). Higher: n11 took 120/150 at its stock code and shows 108.50/150. Safety: n11
        // last took 110/150 (the panel price changed since). Lower: shown 108.50 with another list price.
        await ConfirmedAsync(seed, seed.Higher, seed.Higher.Sku, 120m, 150m);
        await ConfirmedAsync(seed, seed.Safety, seed.Safety.Sku, 110m, 150m);
        await ConfirmedAsync(seed, seed.Lower, seed.Lower.Sku, 120m, 150m);
        var runId = await PricedComparisonAsync(seed, clock, [Priced(seed.Higher, 0m, 108.50m, 150m), Priced(seed.Safety, 4m, 108.50m, 150m), Priced(seed.Lower, 10m, 108.50m, 140m)]);

        await using var check = fixture.CreateContext();
        var rows = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId && x.VariantId != null).ToDictionaryAsync(x => x.VariantId!.Value);
        var shown = rows[seed.Higher.Id];
        Assert.Equal((MarketplaceComparisonOutcomes.Unreadable, MarketplaceComparisonNotes.MarketplaceDiscountShown, (string?)null), (shown.Outcome, shown.Note, shown.DifferingFields));
        var read = await FullStockReconcileNightly.ReadRowsAsync(check, seed.Tenant.Id, runId, CancellationToken.None);
        var sale = read.Single(row => row.VariantId == seed.Higher.Id).Cells.Single(cell => cell.Field == MarketplaceComparisonFields.SalePrice);
        // Both values stay on the cell, so the owner sees what n11 shows.
        Assert.Equal((MarketplaceComparisonOutcomes.Unreadable, 120m, 108.50m, MarketplaceComparisonNotes.MarketplaceDiscountShown), (sale.Outcome, sale.Panel, sale.Marketplace, sale.Note));
        Assert.Equal((MarketplaceComparisonOutcomes.Different, ",SALE_PRICE,"), (rows[seed.Safety.Id].Outcome, rows[seed.Safety.Id].DifferingFields));
        Assert.Equal((MarketplaceComparisonOutcomes.Different, ",SALE_PRICE,LIST_PRICE,"), (rows[seed.Lower.Id].Outcome, rows[seed.Lower.Id].DifferingFields));

        var selection = NightlyDiffPolicy.Select(read, [seed.Higher.Id, seed.Safety.Id, seed.Lower.Id]);
        Assert.Equal(new[] { seed.Safety.Id, seed.Lower.Id }.Order(), selection.Send.Order());
        Assert.Equal(NightlyReadKinds.UnreadableNotSendable, selection.Choices.Single(choice => choice.VariantId == seed.Higher.Id).Kind);
    }

    // Trendyol names a sale price it takes as it is: the same read there stays a difference that goes.
    [PostgreSqlFact]
    public async Task The_same_read_on_trendyol_stays_a_difference()
    {
        var seed = await Seed();
        var clock = new MovableClock(Start);
        await ConfirmedAsync(seed, seed.Higher, seed.Higher.Barcode!, 120m, 150m);
        var listing = Remote(seed.Higher.Barcode!, 0m);
        var runId = await PricedComparisonAsync(seed, clock, [listing with { Variants = [listing.Variants[0] with { SalePrice = 108.50m, ListPrice = 150m }] }]);

        await using var check = fixture.CreateContext();
        var row = await check.MarketplaceComparisonRows.AsNoTracking().SingleAsync(x => x.RunId == runId && x.VariantId == seed.Higher.Id);
        Assert.Equal((MarketplaceComparisonOutcomes.Different, ",SALE_PRICE,"), (row.Outcome, row.DifferingFields));
    }
}
