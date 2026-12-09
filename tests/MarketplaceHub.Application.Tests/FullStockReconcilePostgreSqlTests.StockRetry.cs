using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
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
    // both products whole with their prices, no hold there). The send's answer moves the marks as the real result handler does; the next pass,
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
            var build = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { Automatic = true, HoldFirstPrices = true }, CancellationToken.None);
            Assert.True(build.Succeeded, build.Error?.Message);
            first = build.Value!;
        }
        var lines = first.Lines.ToDictionary(x => x.VariantId);
        Assert.False(lines[seed.Variants["A-M"]].PriceOmitted);
        if (ptt)
        {
            // PTT AVM takes no stock without its price and stock safety comes first (owner, 3 Dec 2026): the retry pass holds
            // no PTT AVM price, so product B goes whole with its first-ever price, as before the retry rule.
            Assert.False(lines[seed.Variants["A-S"]].PriceOmitted);
            Assert.False(lines[seed.Variants["B-S"]].PriceOmitted || lines[seed.Variants["B-S"]].PriceHeld);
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
            var again = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { Automatic = true, HoldFirstPrices = true }, CancellationToken.None);
            Assert.False(again.Succeeded, again.Succeeded ? $"{again.Value!.Lines.Count} line(s) sent again" : null);
            Assert.Equal("NO_EXTERNAL_CHANGES", again.Error!.Code);
        }
        await using (var db = fixture.CreateContext())
            after = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).ToDictionaryAsync(x => x.Id, x => (x.LastPriceHash, x.LastStockProjectionVersion));
        // Nothing held was settled: a held price still reads as not sent.
        Assert.Equal(before, after);
    }

    // Review of 3 Dec 2026: the retry pass queues its batch and the batch's SUBMIT rebuilds the request; that rebuild must hold
    // the same first-ever prices (the job carries HoldFirstPrices) or the hashes differ and the batch is blocked as superseded
    // every fifteen minutes, its stock never going. End to end: B-S (price never confirmed) changes stock and price in the
    // panel; the retry pass queues one batch, SUBMIT and POLL succeed, B-S's stock goes and its price does not (PTT AVM: the
    // product goes whole with its price, owner decision of 3 Dec 2026), one notice names the held price, and the next pass
    // queues nothing and notifies nothing new.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    public async Task RetryPass_EndToEnd_SendsTheStock_HoldsTheFirstEverPrice_AndQueuesNothingNext(string platform)
    {
        var seed = await SeedAsync(platform);
        var ptt = platform == "PTTAVM";
        if (ptt) await SplitPttProductsAsync(seed);
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, ptt ? new() { ["A-M"] = 500m, ["A-S"] = 500m } : new() { ["A-M"] = 500m });
        var bs = seed.Variants["B-S"];
        await using (var db = fixture.CreateContext())
        {
            await db.InventoryItems.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == bs).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Available, 7m).SetProperty(x => x.OnHand, 7m).SetProperty(x => x.ProjectionVersion, 5));
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == bs).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SalePrice, 450m).SetProperty(x => x.PriceVersion, x => x.PriceVersion + 1));
        }
        string? priceMarkBefore;
        await using (var db = fixture.CreateContext())
            priceMarkBefore = await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == bs).Select(x => x.LastPriceHash).SingleAsync();

        var keys = new List<string>();
        var pushes = new List<string>();
        var port = new GoldenMarketplace();
        port.Answers["inventory.Push"] = args =>
        {
            var json = (string)args[0]!;
            pushes.Add(json);
            var id = $"batch-{pushes.Count}";
            // Pazarama's operation names its price and stock requests and their sizes (PazaramaBatchMapper.ParseOperation).
            if (platform == "PAZARAMA")
            {
                var (price, stock) = MarketplaceHub.Infrastructure.Adapters.Pazarama.PazaramaBatchMapper.PayloadCodeLists(json);
                id = string.Join("|", new[] { price.Count > 0 ? $"p:price{pushes.Count}:{price.Count}" : null, stock.Count > 0 ? $"s:stock{pushes.Count}:{stock.Count}" : null }.Where(part => part is not null));
            }
            return AdapterResult<RemoteOperationRef>.Success(new(id, "PRICE_INVENTORY", Start.AddMinutes(1)));
        };
        port.Answers["products.GetOperation"] = args => AdapterResult<RemoteOperationStatus>.Success(new((string)args[0]!, "COMPLETED", keys.Select(key => new RemoteOperationLine(key, true, null, null, false)).ToList()));

        var pass = await seed.Run.RunAsync("retry-1", MarketplaceJobTypes.StockReconciliation, port, "{}", seed.Run.NewId());
        Assert.Equal(JobCompletionKind.Succeeded, pass.Kind);
        IntegrationJob batch;
        await using (var db = fixture.CreateContext())
            batch = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync);
        var queued = JsonSerializer.Deserialize<PriceInventoryJobPayload>(batch.PayloadJson)!;
        Assert.True(queued.HoldFirstPrices);
        keys.AddRange(queued.Lines.Select(line => platform switch { "HEPSIBURADA" => line.MerchantSku!, "PTTAVM" => line.ExternalVariantId ?? line.Barcode, _ => line.Barcode }));

        var sent = await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "retry-batch");
        Assert.True(sent!.Kind == JobCompletionKind.Succeeded, $"{sent.Kind} {sent.ErrorCode}: {sent.ErrorSummary}");
        Assert.Single(pushes);
        var line = queued.Lines.Single(x => x.VariantId == bs);
        Assert.False(line.QuantityOmitted);
        Assert.Equal(7m, line.Quantity);
        await using (var db = fixture.CreateContext())
        {
            var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == bs);
            Assert.Equal(5, offer.LastStockProjectionVersion);
            var notices = await db.PanelNotifications.AsNoTracking().CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey.Contains(":first-price:"));
            if (ptt)
            {
                // PTT AVM: the product went whole with its price; nothing held, nothing to announce.
                Assert.False(line.PriceOmitted);
                Assert.Equal(450m, offer.LastSentSalePrice);
                Assert.Equal(0, notices);
            }
            else
            {
                Assert.True(line.PriceOmitted && line.PriceHeld);
                Assert.Null(offer.LastSentSalePrice);
                Assert.Equal(priceMarkBefore, offer.LastPriceHash);
                Assert.Equal(1, notices);
            }
        }

        // Fifteen minutes later: nothing to send, no second batch, no second notice for the same held price.
        var again = await seed.Run.RunAsync("retry-2", MarketplaceJobTypes.StockReconciliation, port, "{}", seed.Run.NewId());
        Assert.Equal(JobCompletionKind.Succeeded, again.Kind);
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(1, await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync));
            Assert.Equal(ptt ? 0 : 1, await db.PanelNotifications.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey.Contains(":first-price:")));
        }
        Assert.Single(pushes);
    }

    // A link the owner removed (UNLINKED, "Eşleştirmeyi Kaldır") takes no write from the retry pass either: B-S changes stock
    // and price with its price never confirmed, the pass queues no batch for it and announces no held price for it.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    public async Task RetryPass_WritesNothingToAnUnlinkedVariant(string platform)
    {
        var seed = await SeedAsync(platform);
        if (platform == "PTTAVM") await SplitPttProductsAsync(seed);
        var bs = seed.Variants["B-S"];
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == bs).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Unlinked));
            await db.InventoryItems.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == bs).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Available, 7m).SetProperty(x => x.OnHand, 7m).SetProperty(x => x.ProjectionVersion, 5));
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == bs).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SalePrice, 450m).SetProperty(x => x.PriceVersion, x => x.PriceVersion + 1));
        }
        var port = new GoldenMarketplace();
        var pass = await seed.Run.RunAsync("retry-unlinked", MarketplaceJobTypes.StockReconciliation, port, "{}", seed.Run.NewId());
        Assert.Equal(JobCompletionKind.Succeeded, pass.Kind);
        await using (var check = fixture.CreateContext())
        {
            var batches = await check.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync).Select(x => x.PayloadJson).ToListAsync();
            Assert.DoesNotContain(batches, payload => JsonSerializer.Deserialize<PriceInventoryJobPayload>(payload)!.Lines.Any(line => line.VariantId == bs));
            Assert.Equal(0, await check.PanelNotifications.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey.Contains(":first-price:")));
        }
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
        var build = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { Automatic = true }, CancellationToken.None);
        Assert.True(build.Succeeded, build.Error?.Message);
        Assert.All(build.Value!.Lines, line => Assert.False(line.PriceOmitted || line.PriceHeld));
    }
}
