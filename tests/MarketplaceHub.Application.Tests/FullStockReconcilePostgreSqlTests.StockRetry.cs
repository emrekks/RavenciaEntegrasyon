using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Stok ve Fiyat Yeniden Deneme" (plan of 2 Dec 2026, §9.4): the retry pass never sends a first-ever price by itself, and a
// held price beside a stock already sent is not sent again on every pass (the loop shield).
public sealed partial class FullStockReconcilePostgreSqlTests
{
    // Every offer is due (marks cleared). Only A-M has a price the marketplace confirmed for its code (PTT AVM: card A's
    // product, both its sizes). The first pass sends A-M with its price and the others stock only, their price held (PTT AVM:
    // product A whole, product B left out). The send's answer moves the marks as the real result handler does; the next pass,
    // fifteen minutes later, has nothing to send: no stock-only line goes again and nothing held is settled.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    public async Task RetryPass_HoldsFirstEverPrices_AndDoesNotSendTheHeldLineAgain(string platform)
    {
        var seed = await SeedAsync(platform);
        var ptt = platform == "PTTAVM";
        if (ptt) await SplitPttProductsAsync(seed);
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, ptt ? new() { ["A-M"] = 500m, ["A-S"] = 500m } : new() { ["A-M"] = 500m });
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastPriceHash, (string?)null).SetProperty(x => x.LastStockProjectionVersion, (long?)null));

        PriceInventoryDraft first;
        await using (var db = fixture.CreateContext())
        {
            var build = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None, automatic: true, holdFirstPrices: true);
            Assert.True(build.Succeeded, build.Error?.Message);
            first = build.Value!;
        }
        var lines = first.Lines.ToDictionary(x => x.VariantId);
        Assert.False(lines[seed.Variants["A-M"]].PriceOmitted);
        if (ptt)
        {
            // PTT AVM takes no stock without its price: product B, holding a first-ever price, stays out whole.
            Assert.False(lines[seed.Variants["A-S"]].PriceOmitted);
            Assert.False(lines.ContainsKey(seed.Variants["B-S"]));
        }
        else
            foreach (var key in new[] { "A-S", "B-S" })
            {
                var held = lines[seed.Variants[key]];
                Assert.True(held.PriceOmitted && held.PriceHeld && !held.QuantityOmitted, key);
            }

        // The marketplace took every line: the marks move as PriceStockService does for an accepted line.
        await using (var db = fixture.CreateContext())
        {
            var offerIds = first.Lines.Select(x => x.OfferId).ToArray();
            var offers = await db.ChannelOffers.Where(x => offerIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id);
            foreach (var line in first.Lines)
            {
                var offer = offers[line.OfferId];
                if (!line.PriceHeld) offer.LastPriceHash = line.PriceHash;
                if (!line.StockHeld) offer.LastStockProjectionVersion = line.ProjectionVersion;
                PriceInventorySendPolicy.RecordSent(offer, line, Start);
                offer.Version++;
            }
            await db.SaveChangesAsync();
        }

        Dictionary<Guid, (string? PriceHash, long? Stock)> before, after;
        await using (var db = fixture.CreateContext())
            before = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).ToDictionaryAsync(x => x.Id, x => (x.LastPriceHash, x.LastStockProjectionVersion));
        await using (var db = fixture.CreateContext())
        {
            var again = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None, automatic: true, holdFirstPrices: true);
            Assert.False(again.Succeeded, again.Succeeded ? $"{again.Value!.Lines.Count} line(s) sent again" : null);
            Assert.Equal("NO_EXTERNAL_CHANGES", again.Error!.Code);
        }
        await using (var db = fixture.CreateContext())
            after = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).ToDictionaryAsync(x => x.Id, x => (x.LastPriceHash, x.LastStockProjectionVersion));
        // Nothing held was settled: a held price still reads as not sent.
        Assert.Equal(before, after);
    }

    // Outside the retry pass nothing changes: a due automatic send (StockProjectionDispatch, PRICE_EDIT…) still carries the
    // price in force with the stock (owner rule of 18 Nov 2026), a first-ever one too.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public async Task EventSend_StillCarriesAFirstEverPrice(string platform)
    {
        var seed = await SeedAsync(platform);
        await using var db = fixture.CreateContext();
        await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastPriceHash, (string?)null).SetProperty(x => x.LastStockProjectionVersion, (long?)null));
        var build = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None, automatic: true);
        Assert.True(build.Succeeded, build.Error?.Message);
        Assert.All(build.Value!.Lines, line => Assert.False(line.PriceOmitted || line.PriceHeld));
    }
}
