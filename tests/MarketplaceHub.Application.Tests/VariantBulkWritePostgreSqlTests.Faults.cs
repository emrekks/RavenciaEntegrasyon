using System.Net;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static System.FormattableString;
using World = MarketplaceHub.Application.Tests.QuickEditPriceSavePostgreSqlTests.World;

namespace MarketplaceHub.Application.Tests;

// The bulk write's ways out of a chunk that cannot be saved as it was read (review of 19 Dec 2026): another writer moving a
// row between the chunk's read and its save, a save that fails as a whole, and the limit of the answer the Idempotency-Key
// keeps. The service is run over the API host's own services with a hook between read and save (BeforePriceSave,
// BeforeStockSave) that plays the other writer.
public sealed partial class VariantBulkWritePostgreSqlTests
{
    private VariantBulkWriteService Service(Func<CancellationToken, Task>? beforePriceSave = null, Func<CancellationToken, Task>? beforeStockSave = null) =>
        new(fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<VariantBulkWriteService>.Instance)
        {
            BeforePriceSave = beforePriceSave,
            BeforeStockSave = beforeStockSave
        };

    private async Task<Guid> OperationsUserAsync()
    {
        await using var db = NewContext();
        var email = fixture.Email(MembershipRole.Operations);
        return await db.Users.Where(x => x.Email == email).Select(x => x.Id).SingleAsync();
    }

    private static UpdateChannelOfferCommand OfferCommand(decimal price) => new(price, price, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", Reason, true);

    private static VariantBulkWriteRow PriceRow(World world, int variant, decimal price = 925m) =>
        new(world.Variant(variant), new VariantBulkPanelPrice(1, price, price), null,
            [.. Enumerable.Range(0, world.Connections.Length).Select(c => new VariantBulkOfferWrite(world.Offers[(variant, c)], 1, OfferCommand(price)))]);

    private static string Answer(VariantBulkWriteResult? result) => result is null ? "-" : $"{result.Status}{(result.Code is null ? "" : $":{result.Code}")}";

    // Another tab saves variant 2's price after the chunk read it: the chunk's save is refused as a whole (the variant's version
    // moved), the chunk is read again and only variant 2 is refused, its followers unsent; the other rows are saved and sent once.
    [PostgreSqlFact]
    public async Task APriceRowChangedBetweenReadAndSave_IsReadAgainAndRefusedAlone()
    {
        var connections = await SeedConnectionsAsync();
        var world = await SeedWorldAsync(connections, "VF-R", 1, 4);
        var saves = 0;
        var service = Service(beforePriceSave: async _ =>
        {
            if (++saves > 1) return;
            await using var other = NewContext();
            var variant = await other.ProductVariants.SingleAsync(x => x.Id == world.Variant(2));
            variant.DefaultSalePrice = 850m; variant.BumpVersion();
            await other.SaveChangesAsync();
        });
        var result = await service.WriteAsync(fixture.TenantId, await OperationsUserAsync(), new([.. Enumerable.Range(0, 4).Select(variant => PriceRow(world, variant))], Reason),
            $"bulk-writes:{Guid.NewGuid():N}", "test", CancellationToken.None);

        Assert.Equal(2, saves);
        var rows = result.Value!.Rows;
        Assert.Equal(["200", "200", "412:CONCURRENCY_CONFLICT", "200"], rows.Select(row => Answer(row.PanelPrice)));
        Assert.Empty(rows[2].Offers);
        Assert.All(rows.Where((_, index) => index != 2).SelectMany(row => row.Offers), offer => Assert.Equal(200, offer.Status));
        var snapshot = await SnapshotAsync(fixture.TenantId, world);
        Assert.Equal(["variant 0 list=925.00 sale=925.00 v2", "variant 1 list=925.00 sale=925.00 v2", "variant 2 list=900.00 sale=850.00 v2", "variant 3 list=925.00 sale=925.00 v2"],
            snapshot.Where(x => x.StartsWith("variant ", StringComparison.Ordinal)));
        Assert.Equal(3 * 6, snapshot.Count(x => x.StartsWith("price-history ", StringComparison.Ordinal)));
        Assert.Equal(3 * 6, snapshot.Count(x => x.StartsWith($"job {MarketplaceJobTypes.StockProjectionDispatch} ", StringComparison.Ordinal) && x.Contains("key-ok=True source-ok=True", StringComparison.Ordinal)));
        Assert.DoesNotContain(snapshot, x => x.StartsWith("job ", StringComparison.Ordinal) && x.Contains(" 2@", StringComparison.Ordinal));
    }

    // A chunk whose save fails for another reason (here a dispatch with the same dedup key queued meanwhile: a unique key the
    // chunk did not see) is not answered as failed: each of its writes runs as its single request, which sees that dispatch and
    // queues no second one. Every write is saved; the marketplace gets one send per repriced offer.
    [PostgreSqlFact]
    public async Task APriceChunkThatFailsAsAWhole_IsWrittenOneByOne()
    {
        var connections = await SeedConnectionsAsync();
        var world = await SeedWorldAsync(connections, "VF-W", 1, 4);
        var saves = 0;
        var service = Service(beforePriceSave: async _ =>
        {
            if (++saves > 1) return;
            await using var other = NewContext();
            var (variantId, connectionId) = (world.Variant(1), connections[0]);
            var key = StockProjectionOutboxPolicy.PriceChangeDedupKey(connectionId, variantId, 2, 2);
            var payload = JsonSerializer.Serialize(new { variantId, sourceEventId = $"price:{world.Offers[(1, 0)]:N}:p2" });
            JobEnqueuer.Add(other, new IntegrationJobRequest(fixture.TenantId, connectionId, MarketplaceJobTypes.StockProjectionDispatch, payload, key, $"stock:{variantId:N}", DateTimeOffset.UtcNow) { MaxAttempts = 10 });
            await other.SaveChangesAsync();
        });
        var result = await service.WriteAsync(fixture.TenantId, await OperationsUserAsync(), new([.. Enumerable.Range(0, 4).Select(variant => PriceRow(world, variant))], Reason),
            $"bulk-writes:{Guid.NewGuid():N}", "test", CancellationToken.None);

        Assert.Equal(1, saves);
        Assert.All(result.Value!.Rows, row => Assert.Equal("200", Answer(row.PanelPrice)));
        Assert.All(result.Value.Rows.SelectMany(row => row.Offers), offer => Assert.Equal(200, offer.Status));
        var snapshot = await SnapshotAsync(fixture.TenantId, world);
        Assert.Equal(4, snapshot.Count(x => x.StartsWith("variant ", StringComparison.Ordinal) && x.Contains("list=925.00 sale=925.00 v2", StringComparison.Ordinal)));
        Assert.Equal(4 * 6, snapshot.Count(x => x.StartsWith("offer ", StringComparison.Ordinal) && x.Contains("sale=925.00 v2 p2", StringComparison.Ordinal)));
        Assert.Equal(4 * 6, snapshot.Count(x => x.StartsWith($"job {MarketplaceJobTypes.StockProjectionDispatch} ", StringComparison.Ordinal) && x.Contains("key-ok=True source-ok=True", StringComparison.Ordinal)));
    }

    private async Task MoveStockAsync(World world, int variant, decimal onHand)
    {
        await using var other = NewContext();
        var item = await other.InventoryItems.SingleAsync(x => x.VariantId == world.Variant(variant) && x.LocationCode == "MAIN");
        item.OnHand = onHand; item.Available = onHand; item.ProjectionVersion++; item.BumpVersion();
        await other.SaveChangesAsync();
    }

    private static VariantBulkWriteCommand StockRows(World world, int count) =>
        new([.. Enumerable.Range(0, count).Select(variant => new VariantBulkWriteRow(world.Variant(variant), null, new VariantBulkStock(12m, 5m)))], StockReason);

    // A sale takes a unit of variant 1 after the stock chunk read it: PostgreSQL refuses the chunk's SERIALIZABLE save (40001),
    // the chunk runs again on fresh values and only variant 1 is refused as changed meanwhile (409 STOCK_CHANGED, with its stock
    // now); the others are set and queued once.
    [PostgreSqlFact]
    public async Task AStockRowChangedBetweenReadAndSave_IsRefusedAsChanged()
    {
        var connections = await SeedConnectionsAsync();
        var world = await SeedWorldAsync(connections, "VF-S", 1, 4);
        var saves = 0;
        var service = Service(beforeStockSave: async _ => { if (++saves == 1) await MoveStockAsync(world, 1, 4m); });
        var result = await service.WriteAsync(fixture.TenantId, await OperationsUserAsync(), StockRows(world, 4), $"bulk-writes:{Guid.NewGuid():N}", "test", CancellationToken.None);

        Assert.Equal(2, saves);
        var rows = result.Value!.Rows;
        Assert.Equal(["200", "409:STOCK_CHANGED", "200", "200"], rows.Select(row => Answer(row.Stock)));
        Assert.Contains("güncel stok 4", rows[1].Stock!.Message, StringComparison.Ordinal);
        var stock = await StockSnapshotAsync(world);
        Assert.Equal(["item 0 onHand=12", "item 1 onHand=4", "item 2 onHand=12", "item 3 onHand=12"], stock.Where(x => x.StartsWith("item ", StringComparison.Ordinal)).Select(x => x[..x.IndexOf(" available", StringComparison.Ordinal)]));
        Assert.Equal(3, stock.Count(x => x.StartsWith("ledger ", StringComparison.Ordinal)));
        Assert.Equal(3 * 6, stock.Count(x => x.StartsWith("job ", StringComparison.Ordinal) && x.Contains("manual=True", StringComparison.Ordinal)));
    }

    // A stock chunk that collides on every attempt (a sale meanwhile each time, SerializableWriteRetry's three) is not answered as
    // failed: each row runs as its single write, which reads the stock now and sets it or refuses it as changed.
    [PostgreSqlFact]
    public async Task AStockChunkThatKeepsColliding_IsWrittenRowByRow()
    {
        var connections = await SeedConnectionsAsync();
        var world = await SeedWorldAsync(connections, "VF-C", 1, 4);
        var saves = 0;
        var service = Service(beforeStockSave: async _ => { saves++; if (saves <= 3) await MoveStockAsync(world, saves, 4m); });
        var result = await service.WriteAsync(fixture.TenantId, await OperationsUserAsync(), StockRows(world, 4), $"bulk-writes:{Guid.NewGuid():N}", "test", CancellationToken.None);

        Assert.Equal(3, saves);
        Assert.Equal(["200", "409:STOCK_CHANGED", "409:STOCK_CHANGED", "409:STOCK_CHANGED"], result.Value!.Rows.Select(row => Answer(row.Stock)));
        var stock = await StockSnapshotAsync(world);
        Assert.Equal(["item 0 onHand=12", "item 1 onHand=4", "item 2 onHand=4", "item 3 onHand=4"], stock.Where(x => x.StartsWith("item ", StringComparison.Ordinal)).Select(x => x[..x.IndexOf(" available", StringComparison.Ordinal)]));
        Assert.Single(stock, x => x.StartsWith("ledger ", StringComparison.Ordinal));
    }

    // The answer the Idempotency-Key keeps is at most 1 MiB (IdempotentResponse.MaximumStoredBodyBytes); a longer one would replay
    // as an empty 200 and the window would call saved writes failed. At the request limit, with every offer refused with its
    // message (the longest answer a request can have), the answer is kept and a resend under the same key gets it back.
    [PostgreSqlFact]
    public async Task TheLongestAnswerAtTheLimit_IsKeptForItsReplay()
    {
        var connections = await SeedConnectionsAsync();
        var perRow = 1 + connections.Length;
        var count = Math.Min(VariantBulkWriteService.MaxRows, VariantBulkWriteService.MaxWrites / perRow);
        var world = await SeedWorldAsync(connections, "VF-L", count / 20 + (count % 20 == 0 ? 0 : 1), 20);
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        // Every offer at a version it no longer has: each answers 412 with its message.
        var body = new
        {
            reason = Reason,
            rows = Enumerable.Range(0, count).Select(variant => new
            {
                variantId = world.Variant(variant),
                panelPrice = new { expectedVersion = 1, listPrice = 925m, salePrice = 925m },
                offers = Enumerable.Range(0, connections.Length).Select(c => new { offerId = world.Offers[(variant, c)], expectedVersion = 9, command = OfferBody(world.Variant(variant), 925m, 925m) })
            })
        };
        var key = $"bulk-writes:{Guid.NewGuid():N}";
        var (rows, answer) = await PostBulkAsync(client, csrf, body, key);
        output.WriteLine(Invariant($"{count} rows, {count * perRow} writes, every offer refused: answer {answer.Length} bytes of {MarketplaceHub.Api.Catalog.IdempotentResponse.MaximumStoredBodyBytes}"));
        Assert.All(rows.EnumerateArray().SelectMany(row => row.GetProperty("offers").EnumerateArray()), offer => Assert.Equal(412, offer.GetProperty("status").GetInt32()));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(answer) <= MarketplaceHub.Api.Catalog.IdempotentResponse.MaximumStoredBodyBytes);

        var resend = ApiTestHost.Json(HttpMethod.Post, "/api/v1/variants/bulk-writes", csrf, body);
        resend.Headers.Add("Idempotency-Key", key);
        using var replayed = await client.SendAsync(resend);
        Assert.Equal(HttpStatusCode.OK, replayed.StatusCode);
        Assert.Equal("true", replayed.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal(answer, await replayed.Content.ReadAsStringAsync());
    }
}
