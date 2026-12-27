using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Stok ve Fiyat Yeniden Deneme" (plan of 2 Dec 2026, §9.4): the retry pass sends a first-ever price as any other (owner,
// 28 Dec 2026), once: the next pass has nothing to send again.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    // Every offer is due (marks cleared). Only A-M has a price the marketplace confirmed for its code (PTT AVM: card A's
    // product, both its sizes). The first pass sends every offer with its price and stock. The send's answer moves the marks as the
    // real result handler does; the next pass, fifteen minutes later, has nothing to send.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    public async Task RetryPass_SendsFirstEverPrices_AndDoesNotSendThemAgain(string platform)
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
            var build = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { Automatic = true }, CancellationToken.None);
            Assert.True(build.Succeeded, build.Error?.Message);
            first = build.Value!;
        }
        var lines = first.Lines.ToDictionary(x => x.VariantId);
        foreach (var key in new[] { "A-M", "A-S", "B-S" })
        {
            var line = lines[seed.Variants[key]];
            Assert.False(line.PriceOmitted || line.PriceHeld || line.QuantityOmitted, key);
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
            var again = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { Automatic = true }, CancellationToken.None);
            Assert.False(again.Succeeded, again.Succeeded ? $"{again.Value!.Lines.Count} line(s) sent again" : null);
            Assert.Equal("NO_EXTERNAL_CHANGES", again.Error!.Code);
        }
        await using (var db = fixture.CreateContext())
            after = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).ToDictionaryAsync(x => x.Id, x => (x.LastPriceHash, x.LastStockProjectionVersion));
        Assert.Equal(before, after);
    }

    // Review of 3 Dec 2026: the retry pass queues its batch and the batch's SUBMIT rebuilds the request; that rebuild must be the
    // same request or the batch is blocked as superseded every fifteen minutes. End to end: B-S (price never confirmed) changes
    // stock and price in the panel; the retry pass queues one batch, SUBMIT and POLL succeed, B-S's stock and price go, no notice
    // asks for an approval, and the next pass queues nothing.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    public async Task RetryPass_EndToEnd_SendsTheStockAndTheFirstEverPrice_AndQueuesNothingNext(string platform)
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
            Assert.False(line.PriceOmitted || line.PriceHeld);
            Assert.Equal(450m, offer.LastSentSalePrice);
            Assert.NotEqual(priceMarkBefore, offer.LastPriceHash);
            Assert.Equal(0, await db.PanelNotifications.CountAsync(x => x.TenantId == seed.Run.Tenant.Id));
        }

        // Fifteen minutes later: nothing to send, no second batch.
        var again = await seed.Run.RunAsync("retry-2", MarketplaceJobTypes.StockReconciliation, port, "{}", seed.Run.NewId());
        Assert.Equal(JobCompletionKind.Succeeded, again.Kind);
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(1, await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync));
        }
        Assert.Single(pushes);
    }

    // A link the owner removed (UNLINKED, "Eşleştirmeyi Kaldır") takes no write from the retry pass either: B-S changes stock
    // and price with its price never confirmed, the pass queues no batch for it.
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
        }
    }

    // A due automatic send (StockProjectionDispatch, PRICE_EDIT…) carries the price in force with the stock (owner rule of
    // 18 Nov 2026), a first-ever one too.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public async Task EventSend_CarriesAFirstEverPrice(string platform)
    {
        var seed = await SeedAsync(platform);
        await using var db = fixture.CreateContext();
        await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastPriceHash, (string?)null).SetProperty(x => x.LastStockProjectionVersion, (long?)null));
        var build = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { Automatic = true }, CancellationToken.None);
        Assert.True(build.Succeeded, build.Error?.Message);
        Assert.All(build.Value!.Lines, line => Assert.False(line.PriceOmitted || line.PriceHeld));
    }

    // Going by itself does not make a missing price a price: an offer without one sends its stock alone, first send or not
    // (Trendyol: an offer stored at 0 without a panel price does not go at all).
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    public async Task RetryPass_NeverSendsAZeroPrice_TheStockGoesAlone(string platform)
    {
        var seed = await SeedAsync(platform);
        await using var db = fixture.CreateContext();
        await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastPriceHash, (string?)null).SetProperty(x => x.LastStockProjectionVersion, (long?)null));
        await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["B-S"]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SalePrice, 0m).SetProperty(x => x.ListPrice, 0m));
        var build = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { Automatic = true }, CancellationToken.None);
        Assert.True(build.Succeeded, build.Error?.Message);
        var lines = build.Value!.Lines.ToDictionary(x => x.VariantId);
        if (platform == "TRENDYOL") Assert.False(lines.ContainsKey(seed.Variants["B-S"]));
        else Assert.Equal((true, false), (lines[seed.Variants["B-S"]].PriceOmitted, lines[seed.Variants["B-S"]].QuantityOmitted));
        Assert.False(lines[seed.Variants["A-M"]].PriceOmitted);
    }

    // Pazarama refuses a whole request over one price equal to its own: a first-ever price the last deep read already saw there is
    // settled without a request; one it saw different goes, and so does any price when that read is old, or a price was sent since.
    [PostgreSqlTheory]
    [InlineData(500, 600, 2, false, false)]
    [InlineData(480, 600, 2, false, true)]
    [InlineData(500, 650, 2, false, true)]
    [InlineData(500, 600, 30, false, true)]
    [InlineData(500, 600, 2, true, true)]
    [InlineData(null, null, 2, false, true)]
    public async Task RetryPass_AFirstPricePazaramaAlreadyShows_IsSettledWithoutARequest(int? sale, int? list, int hoursAgo, bool sentSince, bool goes)
    {
        var seed = await SeedAsync("PAZARAMA");
        var (tenantId, bs) = (seed.Run.Tenant.Id, seed.Variants["B-S"]);
        var now = DateTimeOffset.UtcNow;
        await using var db = fixture.CreateContext();
        // Only B-S's price is due: its stock is already sent.
        foreach (var offer in await db.ChannelOffers.Where(x => x.TenantId == tenantId).ToListAsync())
        {
            offer.LastPriceHash = offer.VariantId == bs ? null : PriceInventoryComposer.CurrentPriceHash("PAZARAMA", offer);
            offer.LastStockProjectionVersion = await db.InventoryItems.Where(x => x.TenantId == tenantId && x.VariantId == offer.VariantId).Select(x => x.ProjectionVersion).SingleAsync();
        }
        await db.SaveChangesAsync();
        var target = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.VariantId == bs);
        db.OfferWriteStates.Add(new OfferWriteState
        {
            OfferId = target.Id,
            TenantId = tenantId,
            ConnectionId = target.ConnectionId,
            VariantId = bs,
            PlatformCode = "PAZARAMA",
            StockMode = "SEND",
            StockConfirmedState = OfferConfirmedStates.None,
            PriceDesiredSale = 500m,
            PriceDesiredList = 600m,
            PriceKnown = true,
            PriceDesiredVersion = 1,
            PriceConfirmedState = OfferConfirmedStates.None,
            ObservedSale = sale,
            ObservedList = list,
            ObservedAt = now.AddHours(-hoursAgo),
            CreatedAt = now,
            UpdatedAt = now
        });
        if (sentSince)
            db.PriceStockSendLogs.Add(new PriceStockSendLog { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = target.ConnectionId, PlatformCode = "PAZARAMA", JobId = Guid.CreateVersion7(), VariantId = bs, OfferId = target.Id, Barcode = "x", NewSalePrice = 490m, NewListPrice = 600m, Currency = "TRY", Trigger = "test", Result = PriceStockSendResults.Unknown, CreatedAt = now.AddMinutes(-10) });
        await db.SaveChangesAsync();

        var build = await new PriceInventoryComposer(db).BuildAsync(tenantId, seed.Run.Connection.Id, new() { Automatic = true }, CancellationToken.None);

        await using var after = fixture.CreateContext();
        var mark = await after.ChannelOffers.Where(x => x.Id == target.Id).Select(x => x.LastPriceHash).SingleAsync();
        if (goes)
        {
            Assert.True(build.Succeeded, build.Error?.Message);
            var line = Assert.Single(build.Value!.Lines);
            Assert.Equal((bs, false, true, 500m), (line.VariantId, line.PriceOmitted, line.QuantityOmitted, line.SalePrice));
            Assert.Null(mark);
        }
        else
        {
            Assert.Equal("NO_EXTERNAL_CHANGES", build.Error?.Code);
            Assert.Equal(PriceInventoryComposer.CurrentPriceHash("PAZARAMA", target), mark);
        }
    }
}
