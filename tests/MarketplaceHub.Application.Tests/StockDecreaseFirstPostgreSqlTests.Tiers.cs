using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The three places of a store's price and stock queue (17 Dec 2026): a sale's decrease, then any other decrease, then price
// edits and increases. A tier changes only when a send goes, never what it carries.
public sealed partial class StockDecreaseFirstPostgreSqlTests
{
    private const int FileDecreases = 300;

    // A stock file lowers 300 sizes of the store an hour before a sale: the sale's dispatch and the send it makes are leased
    // first, and the file's decreases keep their own place, still ahead of any price edit.
    [PostgreSqlFact]
    public async Task ASaleBehindThreeHundredFileDecreases_IsLeasedNext_AndSoIsItsSend()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        var sizes = await AddSizesAsync(store, FileDecreases);
        await LowerFromFileAsync(store, sizes, 4m, DateTimeOffset.UtcNow.AddHours(-1));
        await SellAsync(store, 1m);

        var dispatch = await LeaseNextWriteAsync();
        Assert.Equal((MarketplaceJobTypes.StockProjectionDispatch, JobPriorityPolicy.Realtime), (dispatch?.JobType, dispatch?.Priority));
        Assert.Single(await DispatchesAsync(store, "order"), job => job.Id == dispatch!.Id);
        await RunAsync(dispatch!);

        var send = await LeaseNextWriteAsync();
        Assert.Equal((MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.Realtime), (send?.JobType, send?.Priority));
        Assert.Equal((store.Variant.Id, 9m), (Payload(send!.PayloadJson).VariantId, Assert.Single(Payload(send.PayloadJson).Lines).Quantity));

        await using var db = database.CreateContext();
        Assert.Equal(FileDecreases, await db.IntegrationJobs.CountAsync(x => x.JobType == MarketplaceJobTypes.StockProjectionDispatch && x.Status == JobStatus.Pending
            && x.Priority == JobPriorityPolicy.Writes));
    }

    // Before 17 Dec 2026 a sale whose values the owner had just sent with "Gönder" waited behind every queued price edit: the
    // dispatch found the owner's send (-3) under its key, added nothing, and the "yazma" lane takes -3 last. That send is raised
    // to the sale's place now, nothing else of it changes, and it still answers to the same id.
    [PostgreSqlTheory]
    [InlineData(JobStatus.Pending)]
    [InlineData(JobStatus.RetryScheduled)]
    public async Task AnOwnersSendOfTheSaleValuesThatWaits_IsRaisedToTheSalesPlace(JobStatus status)
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await SellAsync(store, 1m);
        var owners = await OwnerSendsAsync(store);
        await using (var db = database.CreateContext())
        {
            var tried = status == JobStatus.RetryScheduled;
            await db.IntegrationJobs.Where(x => x.Id == owners.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status)
                .SetProperty(x => x.AttemptCount, tried ? 2 : 0).SetProperty(x => x.LastErrorCode, tried ? "REMOTE_TRANSIENT" : null));
            owners = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == owners.Id);
        }
        await QueuePriceJobsAsync(store, QueuedPriceJobs);

        var dispatch = await LeaseNextWriteAsync();
        Assert.Equal((MarketplaceJobTypes.StockProjectionDispatch, JobPriorityPolicy.Realtime), (dispatch?.JobType, dispatch?.Priority));
        await RunAsync(dispatch!);

        var raised = Assert.Single(await SendsAsync(store));
        Assert.Equal((owners.Id, JobPriorityPolicy.Realtime, owners.Version + 1, "user"), (raised.Id, raised.Priority, raised.Version, raised.TriggerType));
        Assert.Equal(Snapshot(owners), Snapshot(raised));
        Assert.Equal(owners.Id, (await LeaseNextWriteAsync())?.Id);
    }

    // The same with a stock file's decrease: the owner's send goes to the place of a decrease, behind any sale.
    [PostgreSqlFact]
    public async Task AnOwnersSendOfAFileDecreasesValues_IsRaisedToADecreasesPlace()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await LowerFromFileAsync(store, [store.Variant.Id], 7m, DateTimeOffset.UtcNow.AddMinutes(-5));
        var owners = await OwnerSendsAsync(store);
        await QueuePriceJobsAsync(store, 3);

        var dispatch = await LeaseNextWriteAsync();
        Assert.Equal((MarketplaceJobTypes.StockProjectionDispatch, JobPriorityPolicy.Writes), (dispatch?.JobType, dispatch?.Priority));
        await RunAsync(dispatch!);

        var next = await LeaseNextWriteAsync();
        Assert.Equal((owners.Id, JobPriorityPolicy.Writes), (next?.Id ?? default, next?.Priority ?? default));
    }

    // A sale's send stopped because a price edit came after it; the owner pressed "Gönder" after that, so his send carries the
    // lowered stock and the new price: it takes the sale's place too. An owner's send queued before the stopped one read its
    // values before the sale and keeps its own.
    [PostgreSqlFact]
    public async Task ADecreaseOvertakenByAPriceEdit_HandsItsPlaceToTheOwnersLaterSendToo()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        var earlier = await OwnerSendsAsync(store);
        await SellAsync(store, 1m);
        await RunAsync((await LeaseNextWriteAsync())!);
        var decrease = Assert.Single(await SendsAsync(store), job => job.Id != earlier.Id);
        await EditPriceAsync(store, store.Offer.Id, 130m);
        var edit = Assert.Single(await DispatchesAsync(store, "price"));
        // The edit's dispatch has run elsewhere: only the owner's send carries the new values.
        await using (var db = database.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == edit.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
        var owners = await OwnerSendsAsync(store);
        await QueuePriceJobsAsync(store, QueuedPriceJobs);

        var overtaken = await LeaseNextWriteAsync();
        Assert.Equal(decrease.Id, overtaken?.Id);
        var result = await ProcessAsync(overtaken!);
        Assert.Equal("PRICE_INVENTORY_SUPERSEDED", result.ErrorCode);
        await CompleteAsync(overtaken!, result);

        var next = await LeaseNextWriteAsync();
        Assert.Equal((owners.Id, JobPriorityPolicy.Realtime), (next?.Id ?? default, next?.Priority ?? default));
        var line = Assert.Single(Payload(next!.PayloadJson).Lines);
        Assert.Equal((store.Variant.Id, 9m, 130m), (line.VariantId, line.Quantity, line.SalePrice));
        await using var check = database.CreateContext();
        Assert.Equal(JobPriorityPolicy.UserAction, await check.IntegrationJobs.Where(x => x.Id == earlier.Id).Select(x => x.Priority).SingleAsync());
        // 07-3: the overtaken send reads "İptal Edildi" in İşler, not a failure; its code says why.
        var ended = await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == decrease.Id);
        Assert.Equal((JobStatus.Cancelled, "PRICE_INVENTORY_SUPERSEDED"), (ended.Status, ended.LastErrorCode));
    }

    // A stopped sale's send hands its place to the owner's later sends of its variant that carry the stock, chosen in the
    // database: many waiting sends of other variants, a price-only one, one whose stock was left out as confirmed, one queued
    // before the stopped send and one of another store stay where they are, and no more than OwnerSendCap are raised.
    [PostgreSqlFact]
    public async Task AStoppedSale_RaisesOnlyTheOwnersLaterSendsThatCarryItsStock_AtMostTheCap()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        var other = await AddConnectionAsync(store, "PTTAVM");
        var stoppedAt = DateTimeOffset.UtcNow.AddMinutes(-30);
        var stopped = new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = store.Tenant.Id,
            ConnectionId = store.Connection.Id,
            JobType = MarketplaceJobTypes.PriceInventorySync,
            PayloadJson = "{}",
            PayloadHash = "-",
            JobDedupKey = "stopped",
            EffectIdempotencyKey = "stopped",
            CorrelationId = "stopped",
            Priority = JobPriorityPolicy.Realtime,
            CreatedAt = stoppedAt
        };
        var carrying = new List<Guid>();
        var kept = new List<Guid>();
        await using (var db = database.CreateContext())
        {
            Guid Add(Guid connection, Guid variant, DateTimeOffset at, bool quantityOmitted = false, bool stockHeld = false)
            {
                var id = Guid.CreateVersion7();
                var line = new PriceInventoryPushLine(variant, Guid.CreateVersion7(), "869300000101", 9m, 150m, 120m, "TRY", 2, 1, "hash", QuantityOmitted: quantityOmitted, StockHeld: stockHeld);
                var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(id, connection, "SUBMIT", "hash", "{}", [line], null, null, variant, null, true));
                JobEnqueuer.Add(db, new IntegrationJobRequest(store.Tenant.Id, connection, MarketplaceJobTypes.PriceInventorySync, payload, $"owner:{id:N}", "owner-send", at)
                {
                    Id = id,
                    Priority = JobPriorityPolicy.UserAction,
                    TriggerType = "user",
                    CreatedAt = at
                });
                return id;
            }
            for (var number = 0; number < 300; number++) kept.Add(Add(store.Connection.Id, Guid.CreateVersion7(), stoppedAt.AddSeconds(1)));
            for (var number = 0; number < StockDecreaseFirst.OwnerSendCap + 5; number++) carrying.Add(Add(store.Connection.Id, store.Variant.Id, stoppedAt.AddSeconds(10 + number)));
            kept.Add(Add(store.Connection.Id, store.Variant.Id, stoppedAt.AddSeconds(2), stockHeld: true));
            kept.Add(Add(store.Connection.Id, store.Variant.Id, stoppedAt.AddSeconds(3), quantityOmitted: true));
            kept.Add(Add(store.Connection.Id, store.Variant.Id, stoppedAt.AddSeconds(-1)));
            kept.Add(Add(other.Connection.Id, store.Variant.Id, stoppedAt.AddSeconds(4)));
            await db.SaveChangesAsync();
        }

        await using (var db = database.CreateContext())
            await StockDecreaseFirst.RaiseReplacementsAsync(db, stopped, [new PriceInventoryPushLine(store.Variant.Id, store.Offer.Id, "869300000101", 9m, 150m, 120m, "TRY", 2, 1, "hash")], CancellationToken.None);

        await using var check = database.CreateContext();
        var priorities = await check.IntegrationJobs.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Priority);
        Assert.Equal(carrying.Take(StockDecreaseFirst.OwnerSendCap), carrying.Where(id => priorities[id] == JobPriorityPolicy.Realtime));
        Assert.All(carrying.Skip(StockDecreaseFirst.OwnerSendCap), id => Assert.Equal(JobPriorityPolicy.UserAction, priorities[id]));
        Assert.All(kept, id => Assert.Equal(JobPriorityPolicy.UserAction, priorities[id]));
    }

    // A sale's send stopped because a price edit came after it, and the owner then sent the product from "Platformlarda Güncelle".
    // With the stock picked his send carries the lowered stock and takes the sale's place; with the price alone it carries no
    // stock (StockHeld) and keeps its own.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADecreaseOvertakenByAPriceEdit_RaisesTheOwnersProductSendOnlyWhenItCarriesTheStock(bool stockPicked)
    {
        var store = await SeedStoreAsync("TRENDYOL");
        await SellAsync(store, 1m);
        await RunAsync((await LeaseNextWriteAsync())!);
        var decrease = Assert.Single(await SendsAsync(store));
        await EditPriceAsync(store, store.Offer.Id, 130m);
        await using (var db = database.CreateContext())
            await db.IntegrationJobs.Where(x => x.JobType == MarketplaceJobTypes.StockProjectionDispatch && x.ConnectionId == store.Connection.Id && x.Status == JobStatus.Pending).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
        Guid owners;
        await using (var db = database.CreateContext())
        {
            var queued = await Inventory(db).EnqueueProductPriceInventorySyncAsync(store.Tenant.Id, store.Product.Id, store.Connection.Id, $"owner-{Guid.NewGuid():N}", "owner-send", CancellationToken.None, price: true, stock: stockPicked);
            Assert.True(queued.Succeeded, queued.Error?.Message);
            owners = queued.Value;
            var line = Assert.Single(Payload((await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == owners)).PayloadJson).Lines);
            Assert.Equal(!stockPicked, line.StockHeld);
        }
        await QueuePriceJobsAsync(store, 3);

        var overtaken = await LeaseNextWriteAsync();
        Assert.Equal(decrease.Id, overtaken?.Id);
        var result = await ProcessAsync(overtaken!);
        Assert.Equal("PRICE_INVENTORY_SUPERSEDED", result.ErrorCode);
        await CompleteAsync(overtaken!, result);

        await using var check = database.CreateContext();
        Assert.Equal(stockPicked ? JobPriorityPolicy.Realtime : JobPriorityPolicy.UserAction, await check.IntegrationJobs.Where(x => x.Id == owners).Select(x => x.Priority).SingleAsync());
    }

    // A price edit that has waited longer than PriceSendAging is leased as another decrease: ahead of a decrease queued after
    // it, of its own store and of another (a fresh manual decrease too, by design); a younger one stays behind. A sale still goes
    // first, and the stored priority stays.
    [PostgreSqlTheory]
    [InlineData("price-dispatch", 16, true)]
    [InlineData("price-send", 16, true)]
    [InlineData("price-send", 14, false)]
    public async Task APriceEditWaitingLongerThanTheAging_IsLeasedAheadOfAFreshDecrease_AYoungerOneBehind(string kind, int waitedMinutes, bool ahead)
    {
        var store = await SeedStoreAsync("PAZARAMA");
        var other = await AddConnectionAsync(store, "PTTAVM");
        var now = DateTimeOffset.UtcNow;
        var priceType = kind == "price-dispatch" ? MarketplaceJobTypes.StockProjectionDispatch : MarketplaceJobTypes.PriceInventorySync;
        await using (var db = database.CreateContext())
        {
            void Add(Guid connection, string type, int priority, string key, DateTimeOffset at) =>
                JobEnqueuer.Add(db, new IntegrationJobRequest(store.Tenant.Id, connection, type, "{}", key, "test", at) { Priority = priority, CreatedAt = at });
            Add(store.Connection.Id, priceType, JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease), "price", now.AddMinutes(-waitedMinutes));
            Add(store.Connection.Id, MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.ForStockSend(StockSendTier.Decrease), "decrease", now.AddMinutes(-1));
            Add(other.Connection.Id, MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.ForStockSend(StockSendTier.Decrease), "other-store-decrease", now.AddMinutes(-1));
            Add(store.Connection.Id, MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.ForStockSend(StockSendTier.Sale), "sale", now);
            // Waiting longer still, but none of them a price edit's or an increase's dispatch or send at 2: each keeps its own rank,
            // behind a fresh decrease (they pin the job type and priority conditions of the rank; no dispatch is queued at 3 today).
            Add(store.Connection.Id, MarketplaceJobTypes.ReturnAction, JobPriorityPolicy.Interactive, "return-action", now.AddMinutes(-20));
            Add(store.Connection.Id, MarketplaceJobTypes.ProductUpdate, JobPriorityPolicy.For(MarketplaceJobTypes.ProductUpdate, userInitiated: true), "product-update", now.AddMinutes(-20));
            Add(store.Connection.Id, MarketplaceJobTypes.StockProjectionDispatch, JobPriorityPolicy.Default, "dispatch-at-three", now.AddMinutes(-20));
            await db.SaveChangesAsync();
        }

        var order = new List<string>();
        while (await LeaseNextWriteAsync() is { } job)
        {
            await using (var db = database.CreateContext()) order.Add(await db.IntegrationJobs.Where(x => x.Id == job.Id).Select(x => x.JobDedupKey).SingleAsync());
            await CompleteAsync(job, JobExecutionResult.Success());
        }
        Assert.Equal("sale", order.First(key => key is "sale" or "price" or "decrease"));
        var ofStore = order.Where(key => key is "price" or "decrease").ToList();
        Assert.Equal(ahead ? ["price", "decrease"] : ["decrease", "price"], ofStore);
        Assert.Equal(ahead, order.IndexOf("price") < order.IndexOf("other-store-decrease"));
        foreach (var kept in new[] { "return-action", "product-update", "dispatch-at-three" })
            Assert.True(order.IndexOf(kept) > Math.Max(order.IndexOf("decrease"), order.IndexOf("other-store-decrease")), $"{kept}: {string.Join(", ", order)}");
        await using var check = database.CreateContext();
        Assert.Equal(JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease), await check.IntegrationJobs.Where(x => x.JobDedupKey == "price").Select(x => x.Priority).SingleAsync());
    }

    // The owner's "Gönder" of one barcode on the store (InventoryService.EnqueuePriceInventorySyncAsync): the panel's own send at
    // -3, built from the values as they are now. Returns its job.
    private async Task<IntegrationJob> OwnerSendsAsync(Store store)
    {
        await using var db = database.CreateContext();
        var queued = await Inventory(db).EnqueuePriceInventorySyncAsync(store.Tenant.Id, store.Connection.Id, $"owner-{Guid.NewGuid():N}", "owner-send", CancellationToken.None, store.Variant.Barcode);
        Assert.True(queued.Succeeded, queued.Error?.Message);
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == queued.Value);
        Assert.Equal((JobPriorityPolicy.UserAction, "user"), (job.Priority, job.TriggerType));
        return job;
    }

    // More sizes of the product in the store, each with 10 in stock and on sale there; returns their variant ids.
    private async Task<List<Guid>> AddSizesAsync(Store store, int count)
    {
        await using var db = database.CreateContext();
        var ids = new List<Guid>();
        for (var number = 0; number < count; number++)
        {
            var variant = NewVariant(store.Tenant, store.Product, $"SD-F{number}", $"8693001{number:D6}", $"Beden=F{number}");
            db.ProductVariants.Add(variant);
            db.InventoryItems.Add(NewStock(store.Tenant, variant));
            db.ChannelOffers.Add(NewOffer(store.Tenant, store.Connection, variant));
            db.MarketplaceVariantLinks.Add(NewLink(store.Tenant, store.Connection, variant));
            ids.Add(variant.Id);
        }
        await db.SaveChangesAsync();
        return ids;
    }

    // What a product file with a lower stock count does (ProductTransferService.WriteStock, then TouchProductsAndQueueSendsAsync):
    // one save, the owner's count set through the one stock writer, the dispatches queued at the file's time.
    private async Task LowerFromFileAsync(Store store, IReadOnlyCollection<Guid> variants, decimal onHand, DateTimeOffset at)
    {
        await using var db = database.CreateContext();
        var items = await db.InventoryItems.Where(x => variants.Contains(x.VariantId)).ToListAsync();
        var apply = Guid.CreateVersion7();
        var projections = items.Select(item =>
        {
            var sourceEventId = $"product-transfer:{apply:N}:{item.VariantId:N}";
            return StockMovementWriter.SetOnHand(db, item, onHand,
                new StockLedgerSource("MANUAL_ADJUSTMENT", "MANUAL", "Ürün dosyası", sourceEventId, sourceEventId, at, at, "test", Actor), $"manual:{sourceEventId}");
        }).ToList();
        await StockProjectionOutbox.EnqueueAsync(db, store.Tenant.Id, projections, at, CancellationToken.None);
        await db.SaveChangesAsync();
    }
}
