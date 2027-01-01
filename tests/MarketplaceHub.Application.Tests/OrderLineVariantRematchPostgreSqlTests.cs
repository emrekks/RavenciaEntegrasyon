using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Order lines read before their panel variant existed (live 30 Oct 2026: 104 of 111 unmatched lines) are matched by
// every order sync afterwards, without taking stock a second time for orders that already shipped.
[Collection("postgres-integration")]
public sealed class OrderLineVariantRematchPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    [PostgreSqlFact]
    public async Task Rematch_MatchesLateLinesTakesStockOnlyForOpenOrdersAndRaisesAnIssueForCodesWithoutAVariant()
    {
        var tenant = NewTenant("order-line-rematch");
        var hepsiburada = NewConnection(tenant, "HEPSIBURADA");
        var (deliveredProduct, deliveredVariant) = NewVariant(tenant, "KRL01501K04", "KRL01501K04");
        var (openProduct, openVariant) = NewVariant(tenant, "RYP00121", "RYP00121");
        var deliveredOrder = NewOrder(tenant, hepsiburada, "4210000001", "DELIVERED");
        var openOrder = NewOrder(tenant, hepsiburada, "4550000001", "NEW");
        var missingOrder = NewOrder(tenant, hepsiburada, "4090000001", "DELIVERED");
        // Hepsiburada reports no shipped quantity on the line: only the order's status says it was delivered.
        var deliveredLine = NewLine(tenant, deliveredOrder, "KRL01501K04", "00KRL01501K04", """{"sku":"HBCV00008VUNWZ","merchantSku":"KRL01501K04"}""");
        var openLine = NewLine(tenant, openOrder, "RYP00121", "00000RYP00121", """{"sku":"HBCV0000AKL370"}""");
        var missingLine = NewLine(tenant, missingOrder, "KRL44118", "00000KRL44118", """{"sku":"HBCV00006HMJNA"}""");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(hepsiburada);
            seed.Products.AddRange(deliveredProduct, openProduct);
            seed.ProductVariants.AddRange(deliveredVariant, openVariant);
            seed.InventoryItems.AddRange(NewInventory(tenant, deliveredVariant, 10m), NewInventory(tenant, openVariant, 10m));
            seed.Orders.AddRange(deliveredOrder, openOrder, missingOrder);
            seed.OrderLines.AddRange(deliveredLine, openLine, missingLine);
            await seed.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
        {
            var outcome = await Processor(db).RematchUnmatchedOrderLines(tenant.Id, hepsiburada.Id, CancellationToken.None);
            Assert.Equal(new OrderIngestionService.OrderLineRematchOutcome(3, 2, 1), outcome);
        }

        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(deliveredVariant.Id, (await db.OrderLines.AsNoTracking().SingleAsync(x => x.Id == deliveredLine.Id)).VariantId);
            Assert.Equal(openVariant.Id, (await db.OrderLines.AsNoTracking().SingleAsync(x => x.Id == openLine.Id)).VariantId);
            Assert.Null((await db.OrderLines.AsNoTracking().SingleAsync(x => x.Id == missingLine.Id)).VariantId);
            // The delivered order's unit left before the panel tracked it: stock stays, the baseline records it.
            Assert.Equal(10m, (await db.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == deliveredVariant.Id)).OnHand);
            var deliveredLedger = await db.StockLedgerEntries.AsNoTracking().Where(x => x.SourceId == deliveredLine.Id.ToString("D")).ToListAsync();
            Assert.Equal(1m, Assert.Single(deliveredLedger, x => x.MovementType == "ORDER_STOCK_BASELINE").QuantityDelta);
            Assert.DoesNotContain(deliveredLedger, x => x.MovementType == "ORDER_RECEIVED");
            // The open order's unit is still to ship: it leaves stock like a new order's.
            Assert.Equal(9m, (await db.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == openVariant.Id)).OnHand);
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Code == OrderIngestionService.UnmatchedOrderLineIssueCode);
            Assert.Equal(IssueStatus.Open, issue.Status);
            Assert.Contains("4090000001", issue.Summary);
            Assert.Contains("KRL44118", issue.Summary);
        }

        // Idempotent: a second pass changes neither stock nor the issue.
        await using (var db = fixture.CreateContext())
        {
            var outcome = await Processor(db).RematchUnmatchedOrderLines(tenant.Id, hepsiburada.Id, CancellationToken.None);
            Assert.Equal(new OrderIngestionService.OrderLineRematchOutcome(1, 0, 1), outcome);
            Assert.Equal(10m, (await db.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == deliveredVariant.Id)).OnHand);
            Assert.Equal(9m, (await db.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == openVariant.Id)).OnHand);
            Assert.Equal(1, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).OccurrenceCount);
        }

        // The owner maps the code: the next pass matches the line and resolves the issue.
        var (missingProduct, missingVariant) = NewVariant(tenant, "KRL44118", "KRL44118");
        await using (var seed = fixture.CreateContext())
        {
            seed.Products.Add(missingProduct);
            seed.ProductVariants.Add(missingVariant);
            seed.InventoryItems.Add(NewInventory(tenant, missingVariant, 4m));
            await seed.SaveChangesAsync();
        }
        await using (var db = fixture.CreateContext())
        {
            var outcome = await Processor(db).RematchUnmatchedOrderLines(tenant.Id, hepsiburada.Id, CancellationToken.None);
            Assert.Equal(new OrderIngestionService.OrderLineRematchOutcome(1, 1, 0), outcome);
            Assert.Equal(missingVariant.Id, (await db.OrderLines.AsNoTracking().SingleAsync(x => x.Id == missingLine.Id)).VariantId);
            Assert.Equal(4m, (await db.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == missingVariant.Id)).OnHand);
            Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).Status);
        }
    }

    // L52-3 (26 Dec 2026): the sale whose code the panel does not have is a counted problem of its own kind. A new record rings once;
    // one from before the kind takes it on the next pass without a sound; "Görüldü" holds until the panel gets a newer order with
    // the code, which counts again but rings nothing; its age closes none; a code that comes back rings again.
    [PostgreSqlFact]
    public async Task Rematch_CountsAnUnmatchedSaleUnderItsOwnKindAndRingsOnlyForANewRecord()
    {
        var tenant = NewTenant("order-line-unmatched-kind");
        var shopify = NewConnection(tenant, "SHOPIFY");
        var order = NewOrder(tenant, shopify, "#R3001", "NEW");
        var oldKey = $"order-line-variant-unmatched:{shopify.Id:N}:OLD01";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(shopify);
            seed.Orders.Add(order);
            seed.OrderLines.AddRange(NewLine(tenant, order, "OLD01", "OLD01", "{}"), NewLine(tenant, order, "NEW01", "NEW01", "{}"));
            seed.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, DedupeKey = oldKey, Code = OrderIngestionService.UnmatchedOrderLineIssueCode, Summary = "eski", Status = IssueStatus.Open, FirstSeenAt = fixture.Now.AddDays(-42), LastSeenAt = fixture.Now.AddDays(-1), OccurrenceCount = 1 });
            await seed.SaveChangesAsync();
        }
        async Task PassAsync()
        {
            await using var db = fixture.CreateContext();
            await Processor(db).RematchUnmatchedOrderLines(tenant.Id, shopify.Id, CancellationToken.None);
        }
        async Task<List<string>> BellAsync()
        {
            await using var db = fixture.CreateContext();
            await OperationalIssueAlerts.RaiseAsync(db, DateTimeOffset.UtcNow, CancellationToken.None);
            return await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.Message).ToListAsync();
        }
        async Task<OperationalIssue> IssueAsync(string code)
        {
            await using var db = fixture.CreateContext();
            return await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey.EndsWith(code));
        }

        Assert.Empty(await BellAsync());
        await PassAsync();
        var old = await IssueAsync("OLD01");
        Assert.Equal((OperationalIssueKinds.OrderLineUnmatched, "OLD01", shopify.Id), (old.Kind, old.Subject, old.ConnectionId));
        Assert.Contains("NEW01", Assert.Single(await BellAsync()), StringComparison.Ordinal);
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(2, (await OperationalProblems.CountsAsync(db, tenant.Id, CancellationToken.None)).Open);
            Assert.Empty(await OperationalProblems.Others(db, tenant.Id).ToListAsync());
            // Seen, and long not read (a paused store): still open.
            foreach (var issue in await db.OperationalIssues.Where(x => x.TenantId == tenant.Id).ToListAsync())
            {
                SeenMarks.Mark(issue, DateTimeOffset.UtcNow, null, "Sahip");
                issue.LastSeenAt = DateTimeOffset.UtcNow.AddDays(-60);
            }
            await db.SaveChangesAsync();
            await new OperationalIssueRetentionService(db, TimeProvider.System).ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
        }
        await PassAsync();
        Assert.NotNull((await IssueAsync("OLD01")).AcknowledgedAt);

        // A newer order with one of the codes: that one counts again, without a sound.
        var newer = NewOrder(tenant, shopify, "#R3002", "NEW");
        newer.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(1);
        await using (var db = fixture.CreateContext())
        {
            db.Orders.Add(newer);
            db.OrderLines.Add(NewLine(tenant, newer, "OLD01", "OLD01", "{}"));
            await db.SaveChangesAsync();
        }
        await PassAsync();
        old = await IssueAsync("OLD01");
        Assert.Null(old.AcknowledgedAt);
        Assert.Contains("#R3002", old.Summary, StringComparison.Ordinal);
        Assert.NotNull((await IssueAsync("NEW01")).AcknowledgedAt);
        Assert.Single(await BellAsync());

        // Closed (its lines are cancelled) and back again: a new opening, which rings.
        async Task CancelAsync(decimal quantity)
        {
            await using var db = fixture.CreateContext();
            await db.OrderLines.Where(x => x.TenantId == tenant.Id && x.Sku == "OLD01").ExecuteUpdateAsync(set => set.SetProperty(x => x.CancelledQuantity, quantity));
        }
        await CancelAsync(1m);
        await PassAsync();
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), ((old = await IssueAsync("OLD01")).Status, old.ResolutionKind));
        await CancelAsync(0m);
        await PassAsync();
        Assert.Equal(IssueStatus.Open, (await IssueAsync("OLD01")).Status);
        Assert.Equal(2, (await BellAsync()).Count);
    }

    // Live 5 Nov 2026: Shopify #R1013's two lines were cancelled in full and still kept two open notices. A fully cancelled
    // line takes no stock whatever it matches: it raises no notice, and the one it raised before is resolved.
    [PostgreSqlFact]
    public async Task Rematch_RaisesNoNoticeForAFullyCancelledLineAndResolvesItsOldOne()
    {
        var tenant = NewTenant("order-line-rematch-cancelled");
        var shopify = NewConnection(tenant, "SHOPIFY");
        var order = NewOrder(tenant, shopify, "#R1013", "CANCELLED");
        var cancelled = NewLine(tenant, order, "MZ001TK23", "MZ001TK23", "{}");
        cancelled.CancelledQuantity = 1m;
        var key = $"order-line-variant-unmatched:{shopify.Id:N}:MZ001TK23";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(shopify);
            seed.Orders.Add(order);
            seed.OrderLines.Add(cancelled);
            seed.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, DedupeKey = key, Code = OrderIngestionService.UnmatchedOrderLineIssueCode, Summary = "eski", Status = IssueStatus.Open, FirstSeenAt = fixture.Now.AddDays(-6), LastSeenAt = fixture.Now.AddHours(-2), OccurrenceCount = 1 });
            await seed.SaveChangesAsync();
        }

        // SIPARIS-STOK-2: the fully cancelled line is not read at all.
        await using (var db = fixture.CreateContext())
            Assert.Equal(new OrderIngestionService.OrderLineRematchOutcome(0, 0, 0), await Processor(db).RematchUnmatchedOrderLines(tenant.Id, shopify.Id, CancellationToken.None));

        await using var verify = fixture.CreateContext();
        Assert.Null((await verify.OrderLines.AsNoTracking().SingleAsync(x => x.Id == cancelled.Id)).VariantId);
        var issue = await verify.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
        Assert.Equal(IssueStatus.Resolved, issue.Status);
    }

    // A new store's orders come before its products: until those are read no code can match, and that is no problem to tell. One whose products
    // stay unread for days, one that is set up and one connected long ago are told as before.
    [PostgreSqlTheory]
    [InlineData(FirstSendStates.Orders, 1, 0)]
    [InlineData(FirstSendStates.Products, 1, 0)]
    [InlineData(FirstSendStates.Products, 4, 1)]
    [InlineData(FirstSendStates.Scheduled, 1, 1)]
    [InlineData(null, 1, 1)]
    [InlineData(FirstSendStates.Products, null, 1)]
    public async Task Rematch_RaisesNoNoticeWhileANewStoresProductsAreNotRead(string? firstSend, int? daysConnected, int notices)
    {
        var tenant = NewTenant("order-line-rematch-new");
        var store = NewConnection(tenant, "N11");
        (store.FirstSendState, store.ConnectedAt) = (firstSend, daysConnected is { } days ? fixture.Now.AddDays(-days) : null);
        var order = NewOrder(tenant, store, "N-1", "NEW");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(store);
            seed.Orders.Add(order);
            seed.OrderLines.Add(NewLine(tenant, order, "YENI-1", "YENI-1", "{}"));
            await seed.SaveChangesAsync();
        }
        await using (var db = fixture.CreateContext())
            Assert.Equal(new OrderIngestionService.OrderLineRematchOutcome(1, 0, 1), await Processor(db).RematchUnmatchedOrderLines(tenant.Id, store.Id, CancellationToken.None));
        await using var verify = fixture.CreateContext();
        Assert.Equal(notices, await verify.OperationalIssues.CountAsync(x => x.TenantId == tenant.Id));
    }

    // While the products wait nothing new is told, but what was told and is still true stays told, also over a pass of several batches.
    [PostgreSqlFact]
    public async Task Rematch_KeepsAnOpenNoticeWhileANewStoresProductsAreNotRead()
    {
        var tenant = NewTenant("order-line-rematch-new-batches");
        var store = NewConnection(tenant, "N11");
        (store.FirstSendState, store.ConnectedAt) = (FirstSendStates.Products, fixture.Now.AddDays(-1));
        var order = NewOrder(tenant, store, "N-2", "NEW");
        var lines = Enumerable.Range(1, 5).Select(index => { var line = NewLine(tenant, order, $"BEKLE0{index}", $"BEKLE0{index}", "{}"); line.Id = Guid.CreateVersion7(fixture.Now.AddSeconds(index)); return line; }).ToList();
        string Key(string code) => $"order-line-variant-unmatched:{store.Id:N}:{code}";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(store);
            seed.Orders.Add(order);
            seed.OrderLines.AddRange(lines);
            foreach (var code in new[] { "BEKLE01", "GONE01" })
                seed.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, DedupeKey = Key(code), Code = OrderIngestionService.UnmatchedOrderLineIssueCode, Summary = "eski", Status = IssueStatus.Open, FirstSeenAt = fixture.Now.AddDays(-6), LastSeenAt = fixture.Now.AddHours(-2), OccurrenceCount = 1 });
            await seed.SaveChangesAsync();
        }
        for (var batch = 0; batch < 3; batch++)
        {
            await using var db = fixture.CreateContext();
            await Processor(db).RematchUnmatchedOrderLines(tenant.Id, store.Id, CancellationToken.None, batchSize: 2);
        }
        await using var verify = fixture.CreateContext();
        var issues = await verify.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.DedupeKey, x => x.Status);
        Assert.Equal(2, issues.Count);
        Assert.Equal((IssueStatus.Open, IssueStatus.Resolved), (issues[Key("BEKLE01")], issues[Key("GONE01")]));
    }

    // SIPARIS-STOK-2: more unmatched lines than one batch are read in turns after the cursor's last line, so a line
    // beyond the first batch is matched too; the notice of a code no line has any more is resolved only when the whole
    // pass was read, and the notices the pass still saw stay open. Fully cancelled lines do not fill the batch.
    [PostgreSqlFact]
    public async Task Rematch_ReadsPastTheFirstBatch_AndResolvesOnlyAfterAWholePass()
    {
        var tenant = NewTenant("order-line-rematch-batches");
        var shopify = NewConnection(tenant, "SHOPIFY");
        var order = NewOrder(tenant, shopify, "#R2001", "NEW");
        var cancelled = NewLine(tenant, order, "CXL01", "CXL01", "{}");
        cancelled.CancelledQuantity = 1m;
        // Ids in reading order (Version 7 Ids made in the same millisecond do not sort by creation).
        cancelled.Id = Guid.CreateVersion7(fixture.Now.AddSeconds(-10));
        var lines = Enumerable.Range(1, 5).Select(index => { var line = NewLine(tenant, order, $"BATCH0{index}", $"BATCH0{index}", "{}"); line.Id = Guid.CreateVersion7(fixture.Now.AddSeconds(index)); return line; }).ToList();
        var (lastProduct, lastVariant) = NewVariant(tenant, "BATCH05", "BATCH05");
        var gone = $"order-line-variant-unmatched:{shopify.Id:N}:GONE01";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(shopify);
            seed.Products.Add(lastProduct);
            seed.ProductVariants.Add(lastVariant);
            seed.InventoryItems.Add(NewInventory(tenant, lastVariant, 5m));
            seed.Orders.Add(order);
            seed.OrderLines.Add(cancelled);
            seed.OrderLines.AddRange(lines);
            seed.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, DedupeKey = gone, Code = OrderIngestionService.UnmatchedOrderLineIssueCode, Summary = "eski", Status = IssueStatus.Open, FirstSeenAt = fixture.Now.AddDays(-6), LastSeenAt = fixture.Now.AddHours(-2), OccurrenceCount = 1 });
            await seed.SaveChangesAsync();
        }

        async Task<OrderIngestionService.OrderLineRematchOutcome> RunAsync()
        {
            await using var db = fixture.CreateContext();
            return await Processor(db).RematchUnmatchedOrderLines(tenant.Id, shopify.Id, CancellationToken.None, batchSize: 2);
        }
        async Task<IssueStatus> GoneAsync()
        {
            await using var db = fixture.CreateContext();
            return (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == gone)).Status;
        }

        Assert.Equal(new OrderIngestionService.OrderLineRematchOutcome(2, 0, 2), await RunAsync());
        Assert.Equal(IssueStatus.Open, await GoneAsync());
        Assert.Equal(new OrderIngestionService.OrderLineRematchOutcome(2, 0, 2), await RunAsync());
        Assert.Equal(IssueStatus.Open, await GoneAsync());
        // The third run reads the last line, matches it and ends the pass.
        Assert.Equal(new OrderIngestionService.OrderLineRematchOutcome(1, 1, 0), await RunAsync());
        Assert.Equal(IssueStatus.Resolved, await GoneAsync());
        await using (var verify = fixture.CreateContext())
        {
            Assert.Equal(lastVariant.Id, (await verify.OrderLines.AsNoTracking().SingleAsync(x => x.Id == lines[4].Id)).VariantId);
            var open = await verify.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.Status == IssueStatus.Open).Select(x => x.DedupeKey).ToListAsync();
            Assert.Equal(4, open.Count);
            Assert.All(open, key => Assert.Contains(":BATCH0", key));
            Assert.Null((await verify.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ResourceType == OrderIngestionService.OrderLineRematchCursor)).OpaqueCursor);
        }
        // The next pass starts again from the first line.
        Assert.Equal(new OrderIngestionService.OrderLineRematchOutcome(2, 0, 2), await RunAsync());
    }

    [Fact]
    public void The_stock_shortfall_notice_names_the_marketplace_order_and_code()
    {
        var summary = OrderIngestionService.StockShortfallSummary("TRENDYOL", "11700000013", "MZ029YD10", 1m);
        Assert.Contains("Trendyol siparişi 11700000013", summary);
        Assert.Contains("MZ029YD10 kodlu", summary);
        Assert.Contains("1 adet stoktan düşülemedi", summary);
        var bare = OrderIngestionService.StockShortfallSummary(null, null, null, 2m);
        Assert.Contains("Pazaryeri siparişindeki kodsuz ürünün", bare);
        Assert.Contains("2 adet", bare);
    }

    // A line already holding stock movements (a reset's carry rows, or rows of its own) is not given a second baseline.
    [PostgreSqlFact]
    public async Task Rematch_LeavesALineThatAlreadyHasStockRowsToTheProjection()
    {
        var tenant = NewTenant("order-line-rematch-carry");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var (product, variant) = NewVariant(tenant, "RYP00103", "RYP00103");
        var order = NewOrder(tenant, trendyol, "11500000001", "DELIVERED");
        var line = NewLine(tenant, order, "RYP00103", "RYP00103", "{}");
        line.ShippedQuantity = 1m;
        line.DeliveredQuantity = 1m;
        var item = NewInventory(tenant, variant, 7m);
        var carryKey = OrderInventoryStockPolicy.ResetCarryKey(trendyol.Id, order.ExternalOrderId, line.ExternalLineId);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.InventoryItems.Add(item);
            seed.Orders.Add(order);
            seed.OrderLines.Add(line);
            // The deleted line's movements a reset kept under the carry key: it took the unit when it was imported.
            seed.StockLedgerEntries.AddRange(
                new StockLedgerEntry { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InventoryItemId = item.Id, MovementType = "ORDER_STOCK_BASELINE", QuantityDelta = 0m, SourceType = "ORDER_LINE", SourceId = carryKey, SourceEventId = "carried-baseline", IdempotencyKey = $"carried:{Guid.NewGuid():N}", OccurredAt = fixture.Now, RecordedAt = fixture.Now, CorrelationId = "carried" },
                new StockLedgerEntry { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InventoryItemId = item.Id, MovementType = "ORDER_RECEIVED", QuantityDelta = -1m, SourceType = "ORDER_LINE", SourceId = carryKey, SourceEventId = "carried", IdempotencyKey = $"carried:{Guid.NewGuid():N}", OccurredAt = fixture.Now, RecordedAt = fixture.Now, CorrelationId = "carried" });
            await seed.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
            Assert.Equal(1, (await Processor(db).RematchUnmatchedOrderLines(tenant.Id, trendyol.Id, CancellationToken.None)).Matched);

        await using (var verify = fixture.CreateContext())
        {
            // The carried movements became the line's own and no second baseline was written: the unit is not taken again.
            var ledger = await verify.StockLedgerEntries.AsNoTracking().Where(x => x.SourceId == line.Id.ToString("D")).ToListAsync();
            Assert.Contains(ledger, x => x.MovementType == "ORDER_RECEIVED" && x.SourceEventId == "carried");
            Assert.Equal(0m, Assert.Single(ledger, x => x.MovementType == "ORDER_STOCK_BASELINE").QuantityDelta);
            Assert.Equal(7m, (await verify.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == item.Id)).OnHand);
        }
    }

    // First tenant, live 30 Dec 2026: three months of orders were read while the catalog was still being imported, and 23 units of
    // orders delivered weeks before left the stock Trendyol had just named. An order placed before the import opened the card is
    // already missing from that number, whatever its status and whichever way its line is read first; one placed after it is not.
    [PostgreSqlTheory]
    [InlineData(5, true)]
    [InlineData(5, false)]
    [InlineData(0, true)]
    [InlineData(0, false)]
    public async Task An_order_placed_before_the_import_opened_the_card_takes_no_stock_and_a_later_one_does(int openingStock, bool variantKnownAtRead)
    {
        var tenant = NewTenant("order-before-opening");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var (product, variant) = NewVariant(tenant, "RYP00777", "RYP00777");
        var item = NewInventory(tenant, variant, openingStock);
        var openedAt = fixture.Now.AddHours(-1);
        var delivered = NewOrder(tenant, trendyol, "11600000001", "DELIVERED");
        var waiting = NewOrder(tenant, trendyol, "11600000002", "NEW");
        var later = NewOrder(tenant, trendyol, "11600000003", "NEW");
        later.OrderedAt = openedAt.AddMinutes(5);
        var lines = new[] { delivered, waiting, later }.Select(order => NewLine(tenant, order, "RYP00777", "RYP00777", "{}")).ToArray();
        if (variantKnownAtRead) foreach (var line in lines) line.VariantId = variant.Id;
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.InventoryItems.Add(item);
            seed.Orders.AddRange(delivered, waiting, later);
            seed.OrderLines.AddRange(lines);
            seed.StockLedgerEntries.Add(new StockLedgerEntry
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                InventoryItemId = item.Id,
                MovementType = openingStock == 0 ? MarketplaceStockImportPolicy.EmptyOpeningMovementType : ProductActivityTypes.ImportOpening,
                QuantityDelta = openingStock,
                SourceType = MarketplaceStockImportPolicy.SourceType,
                SourceId = trendyol.Id.ToString("D"),
                SourceEventId = $"opening-{item.Id:N}",
                IdempotencyKey = $"opening-{item.Id:N}",
                OccurredAt = openedAt,
                RecordedAt = openedAt.AddMinutes(1),
                CorrelationId = "test"
            });
            await seed.SaveChangesAsync();
        }

        // Twice: the second read moves nothing.
        for (var read = 0; read < 2; read++) await ReadAsync();
        await using (var verify = fixture.CreateContext())
        {
            Assert.Equal(Math.Max(0m, openingStock - 1m), (await verify.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == item.Id)).OnHand);
            var rows = await verify.StockLedgerEntries.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.SourceType == "ORDER_LINE").ToListAsync();
            Assert.Equal([1m, 1m, 0m], lines.Select(line => Assert.Single(rows, x => x.SourceId == line.Id.ToString("D") && x.MovementType == "ORDER_STOCK_BASELINE").QuantityDelta));
            // Only the order placed after the opening took a unit, or had none to take.
            Assert.Equal(lines[2].Id.ToString("D"), Assert.Single(rows, x => x.MovementType is "ORDER_RECEIVED" or OrderInventoryStockPolicy.ShortfallMovementType).SourceId);
            Assert.Equal(openingStock == 0 ? 1 : 0, await verify.OperationalIssues.CountAsync(x => x.TenantId == tenant.Id && x.Code == StockShortfallNotices.IssueCode));
        }

        // The waiting order is cancelled: Trendyol gives its unit back, and so does the panel.
        await using (var db = fixture.CreateContext())
        {
            await db.OrderLines.Where(x => x.Id == lines[1].Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.CancelledQuantity, 1m));
            await ProjectAsync();
            Assert.Equal(openingStock == 0 ? 1m : openingStock, (await db.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == item.Id)).OnHand);
        }

        async Task ReadAsync()
        {
            if (variantKnownAtRead) { await ProjectAsync(); return; }
            await using var db = fixture.CreateContext();
            await Processor(db).RematchUnmatchedOrderLines(tenant.Id, trendyol.Id, CancellationToken.None);
        }
        async Task ProjectAsync()
        {
            await using var db = fixture.CreateContext();
            var stored = await db.OrderLines.Where(x => x.TenantId == tenant.Id).OrderBy(x => x.Id).ToListAsync();
            await new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), fixture.TimeProvider, null, new JobRunContext()).ProjectOrderReservations(tenant.Id, trendyol.Id, stored.Select(line => (line, fixture.Now)), CancellationToken.None);
            await db.SaveChangesAsync();
        }
    }

    private MarketplaceJobProcessor Processor(AppDbContext db) =>
        new(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);

    // Owner, 1 Jan 2027: a code typed by hand comes first. A sale goes to the variant its own listing id is tied to, whatever stock code the
    // marketplace writes; a listing without a tie takes no variant that is tied to another listing, it is told as an unmatched sale.
    [PostgreSqlTheory]
    [InlineData("HEPSIBURADA", "HBCV0000TIED1", """{"sku":"HBCV0000TIED1","merchantSku":"KARISIK-S"}""", """{"sku":"HBCV0000FREE1","merchantSku":"KARISIK-M"}""")]
    [InlineData("SHOPIFY", "44100000001", """{"sku":"KARISIK-S","variant":{"id":"gid://shopify/ProductVariant/44100000001","sku":"KARISIK-S"}}""",
        """{"sku":"KARISIK-M","variant":{"id":"gid://shopify/ProductVariant/44100000002","sku":"KARISIK-M"}}""")]
    public async Task Rematch_FollowsTheTypedCodeBeforeTheStockCode(string platform, string tiedId, string tiedSnapshot, string untiedSnapshot)
    {
        var tenant = NewTenant("order-line-rematch-typed");
        var store = NewConnection(tenant, platform);
        // The listing sold as KARISIK-S is tied by hand to the M variant.
        var (smallProduct, small) = NewVariant(tenant, "KARISIK-S", "868000000001");
        var (mediumProduct, medium) = NewVariant(tenant, "KARISIK-M", "868000000002");
        var order = NewOrder(tenant, store, "T-1", "NEW");
        var tiedLine = NewLine(tenant, order, "KARISIK-S", "868000000001", tiedSnapshot);
        var untiedLine = NewLine(tenant, order, "KARISIK-M", "868000000002", untiedSnapshot);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(store);
            seed.Products.AddRange(smallProduct, mediumProduct);
            seed.ProductVariants.AddRange(small, medium);
            seed.InventoryItems.AddRange(NewInventory(tenant, small, 10m), NewInventory(tenant, medium, 10m));
            seed.MarketplaceVariantLinks.Add(new MarketplaceVariantLink
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = store.Id,
                VariantId = medium.Id,
                ExternalId = tiedId,
                HealthStatus = MarketplaceVariantLinkHealth.Unverified
            });
            seed.Orders.Add(order);
            seed.OrderLines.AddRange(tiedLine, untiedLine);
            await seed.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
            Assert.Equal(new OrderIngestionService.OrderLineRematchOutcome(2, 1, 1), await Processor(db).RematchUnmatchedOrderLines(tenant.Id, store.Id, CancellationToken.None));

        await using var verify = fixture.CreateContext();
        Assert.Equal(medium.Id, (await verify.OrderLines.AsNoTracking().SingleAsync(x => x.Id == tiedLine.Id)).VariantId);
        Assert.Null((await verify.OrderLines.AsNoTracking().SingleAsync(x => x.Id == untiedLine.Id)).VariantId);
        Assert.Equal(10m, (await verify.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == small.Id)).OnHand);
        Assert.Equal(9m, (await verify.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == medium.Id)).OnHand);
        var issue = await verify.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
        Assert.Equal(OrderIngestionService.UnmatchedOrderLineIssueCode, issue.Code);
        Assert.Contains("KARISIK-M", issue.Summary);
    }

    // The link the panel's own publication wrote has the listing's id alone until a pull reads its codes. Hepsiburada reopens the listing
    // under a new id: the sale still finds the variant by its stock code. A code typed by hand since is another listing's and holds it.
    [PostgreSqlTheory]
    [InlineData(null, true)]
    [InlineData(MarketplaceVariantLinkHealth.ListingPending, true)]
    [InlineData(MarketplaceVariantLinkHealth.Unverified, false)]
    public async Task Rematch_FindsAPanelPublishedVariantWhoseListingWasReopened(string? health, bool matched)
    {
        var tenant = NewTenant("order-line-rematch-reopened");
        var store = NewConnection(tenant, "HEPSIBURADA");
        var (product, variant) = NewVariant(tenant, "YENIDEN-S", "868000000003");
        var order = NewOrder(tenant, store, "R-1", "NEW");
        var line = NewLine(tenant, order, "YENIDEN-S", "868000000003", """{"sku":"HBCV0000NEW01","merchantSku":"YENIDEN-S"}""");
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE" };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(store);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.InventoryItems.Add(NewInventory(tenant, variant, 10m));
            seed.ChannelListingProfiles.Add(profile);
            seed.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = "LIVE" });
            seed.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, VariantId = variant.Id, ExternalId = "HBCV0000OLD01", HealthStatus = health });
            seed.Orders.Add(order);
            seed.OrderLines.Add(line);
            await seed.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
            await Processor(db).RematchUnmatchedOrderLines(tenant.Id, store.Id, CancellationToken.None);

        await using var verify = fixture.CreateContext();
        Assert.Equal(matched ? variant.Id : null, (await verify.OrderLines.AsNoTracking().SingleAsync(x => x.Id == line.Id)).VariantId);
        Assert.Equal(matched ? 9m : 10m, (await verify.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == variant.Id)).OnHand);
    }

    private static Tenant NewTenant(string code)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Version = 1 };
        CreatedTenants.Add(tenant.Id);
        return tenant;
    }

    private static PlatformConnection NewConnection(Tenant tenant, string platformCode) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} eşleştirme testi",
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{}"
    };

    private static (Product Product, ProductVariant Variant) NewVariant(Tenant tenant, string sku, string barcode)
    {
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Ürün {sku}", Description = "Eşleştirme testi", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), Barcode = barcode, BarcodeNormalized = barcode.ToUpperInvariant(), ModelCode = sku, OptionSignature = sku, CreatedAt = now, UpdatedAt = now };
        return (product, variant);
    }

    private static InventoryItem NewInventory(Tenant tenant, ProductVariant variant, decimal onHand) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        VariantId = variant.Id,
        LocationCode = "MAIN",
        OnHand = onHand,
        Available = onHand
    };

    private Order NewOrder(Tenant tenant, PlatformConnection connection, string number, string status) => new Order
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        ConnectionId = connection.Id,
        ExternalOrderId = $"ext-{number}",
        OrderNumber = number,
        Currency = "TRY",
        OrderedAt = fixture.Now.AddDays(-10),
        LastRemoteModifiedAt = fixture.Now.AddDays(-5),
        CustomerSnapshotJson = "{}",
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = status,
        CreatedAt = fixture.Now.AddDays(-10),
        UpdatedAt = fixture.Now.AddDays(-5)
    }.Derived();

    private static OrderLine NewLine(Tenant tenant, Order order, string sku, string barcode, string snapshot) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        OrderId = order.Id,
        ExternalLineId = $"line-{Guid.NewGuid():N}",
        Sku = sku,
        Barcode = barcode,
        TitleSnapshot = $"Ürün {sku}",
        SourceSnapshotJson = snapshot,
        OrderedQuantity = 1m,
        UnitPrice = 100m,
        VatRate = 10m,
        RawStatus = order.DerivedStatus
    };
}
